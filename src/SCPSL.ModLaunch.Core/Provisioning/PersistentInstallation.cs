namespace SCPSL.ModLaunch.Core.Provisioning;

public sealed class PersistentInstallation(string root, PersistentTools tools, string launcherPath, Action<string> log)
{
    public const string WorkerArgument = "--modlaunch-patch-worker";
    internal const string PendingRuntimePath = ".modlaunch/pending-modding.json";
    internal const string LegacyPendingRuntimePath = ".modlaunch/pending-melonloader.json";
    private readonly string cache = FileOps.SafePath(root, ".modlaunch");
    private readonly GameFileBackup backup = new(root);
    private readonly Func<HostRuntimeInfo> resolveHost = HostRuntime.Resolve;
    private readonly RunTool runTool = ToolRunner.RunAsync;
#if DEBUG
    public bool SimulatePatchFailure { get; init; }
    public bool SimulateMissingLayer { get; init; }
#endif

    internal PersistentInstallation(string root, PersistentTools tools, string launcherPath, Action<string> log,
        Func<HostRuntimeInfo> resolveHost, RunTool runTool)
        : this(root, tools, launcherPath, log)
    {
        this.resolveHost = resolveHost;
        this.runTool = runTool;
    }

    public async Task<GameFileBackup.RuntimeFallback?> PrepareAsync(bool patchOnly, bool createBackup, LoaderMode mode, UpdatePolicy policy,
        Func<string, bool> confirm, CancellationToken ct)
    {
        backup.EnsureIdle();
        backup.FinishPendingRestore();
        string pendingPath = FileOps.SafePath(root, PendingRuntimePath);
        string legacyPending = FileOps.SafePath(root, LegacyPendingRuntimePath);
        var pending = File.Exists(pendingPath) ? RuntimeRelease.ReadPending(pendingPath) : null;
        if (patchOnly && (pending != null || File.Exists(legacyPending)))
            throw new IOException("A previous installation is unfinished. Use Launch to complete it or Restore to recover the originals.");
        if (patchOnly && !createBackup)
        {
            if (!backup.IsAvailable()) throw new IOException("Run --modlaunch-backup before --modlaunch-patch.");
            backup.ValidateRecordedOriginals();
        }

        if (pending != null)
        {
            log($"Completing the interrupted {pending.Mode} installation.");
            var resumed = await InstallAsync(pending.Mode, pending, policy == UpdatePolicy.Offline ? policy : UpdatePolicy.Repair);
            if (pending.Mode == mode && policy != UpdatePolicy.Update) return resumed;
            // Resolve newer releases only after the pinned installation verifies and its journal is cleared.
            if (policy == UpdatePolicy.Update) log("Recovery complete. Checking for requested updates.");
        }
        return await InstallAsync(mode, null, policy);

        async Task<GameFileBackup.RuntimeFallback?> InstallAsync(LoaderMode target, RuntimeRelease? resume, UpdatePolicy updates)
        {
            var fallback = await PrepareRuntimeAsync(patchOnly, createBackup, target, updates, resume, confirm, ct);
            if (patchOnly) return null;
            File.Delete(pendingPath);
            File.Delete(legacyPending);
            return fallback;
        }
    }

    private async Task<GameFileBackup.RuntimeFallback?> PrepareRuntimeAsync(bool patchOnly, bool createBackup, LoaderMode mode, UpdatePolicy policy,
        RuntimeRelease? pending, Func<string, bool> confirm, CancellationToken ct)
    {
        bool upstream = mode == LoaderMode.Upstream;
        string? unity = upstream ? tools.UnityVersion(root) : null;
        var package = upstream ? null : await tools.Modding.ResolveAsync(ModdingSource.Snapshot, pending?.Modding, policy, ct);
        ModdingPackage? loader = null;
        try
        {
            if (!patchOnly) loader = await tools.Modding.ResolveAsync(upstream ? ModdingSource.Official : ModdingSource.Loader,
                pending?.MelonLoader, policy, ct);
        }
        catch (Exception ex) when (!upstream && ex is IOException or InvalidDataException &&
            !File.Exists(FileOps.SafePath(root, RuntimeInstallation.CompatibilityLayer)))
        {
            throw new PatchFallbackUnavailableException($"Cannot install the missing SCP:SL compatibility layer. {ex.Message}", ex);
        }
        var compatibility = !upstream || patchOnly ? null : await tools.Modding.ResolveAsync(
            ModdingSource.Loader, pending?.Compatibility, policy, ct, forUpstreamLayer: true);
        string? compatibilityDigest = compatibility?.Release.ArchiveSha256;
        PatchTools? patch = null;
        try { patch = await tools.ResolvePatchAsync(policy, confirm, ct, unity); }
        catch (PersistentTools.MissingPackageException ex) when (!patchOnly && pending?.PatchFingerprint == null)
        {
            log($"ERROR: {ex.Message}");
            if (upstream) throw new PatchFallbackUnavailableException("The upstream loader requires the ModPatch package.");
        }
        var clean = upstream ? ModPatchBundle.Read(patch!.Directory, verifyPackage: false).CleanPlayer(patch.Directory, unity!) : null;
        string playerHash = clean?.Sha256 ?? package!.PlayerSha256;
        var selected = patch?.WithPlayer(playerHash, mode);
        if (pending?.PatchFingerprint is { } pinned && !FileOps.HashEquals(selected?.Fingerprint, pinned) &&
            (upstream || patch == null || !patch.MatchesPreviousStandalone(playerHash, pinned)))
            throw new IOException("The patch tools or player changed during an interrupted installation. Restore before switching.");
        var runtime = resolveHost();
        string work = FileOps.SafePath(cache, $"temporary/runtime-{Guid.NewGuid():N}");
        try
        {
            ct.ThrowIfCancellationRequested();
            string player = FileOps.SafePath(work, ModdingPackage.Player);
            if (clean != null)
            {
                FileOps.CopyVerified(FileOps.SafePath(patch!.Directory, clean.RelativePath), player, clean.Sha256);
                using var stream = File.OpenRead(player);
                if (!FileOps.HashEquals(ModdingPackage.VerifyPlayer(stream), clean.Sha256))
                    throw new InvalidDataException("The staged ModPatch player changed.");
            }
            else package!.StagePlayer(work);
            RuntimeStatus current = default;
            var files = new List<PreparedFile>();
            if (loader != null)
            {
                current = RuntimeInstallation.CheckPersistentRuntime(root, loader.Release.ArchiveSha256,
                    package?.Release.ArchiveSha256, loader.LoaderPaths, mode, compatibilityDigest);
                if (!current.Loader) files.AddRange(loader.StageLoader(work));
                if (!current.Layer && compatibility != null) files.Add(compatibility.StageCompatibilityLayer(work));
                if (!current.Tool && package != null) files.Add(package.StageFastResources(work));
            }
            ct.ThrowIfCancellationRequested();
            backup.EnsureIdle();
            backup.RecoverInstallation(log, current.Loader ? loader?.Proxy?.Sha256 : null);
            RuntimeInstallation.PreflightDistribution(root, log, allowProxy: upstream && current.Loader);
            if (createBackup && !backup.IsAvailable()) backup.Create();
            // A failed audio restore must leave the user free to stay on standalone.
            if (upstream) await new FastResources(root, log, runTool, resolveHost).UninstallAsync(ct, tools, policy);
            if (upstream) RuntimeInstallation.RetireBootstrap(root, log);
            async Task RunPatchAsync(string receipt, string originalMetadata)
            {
                log(upstream ? "Applying ModPatch with the matching clean Unity player." :
                    "Applying ModPatch with the verified SCPSL.Modding player.");
#if DEBUG
                if (SimulatePatchFailure) throw new IOException("Simulated ModPatch worker failure.");
#endif
                await runTool(launcherPath,
                    [WorkerArgument, "--game-dir", root, "--tool-dir", selected!.Directory,
                     "--patch-revision", selected.DefinitionRevision, "--result", receipt,
                     "--loader-mode", mode.ToString(), "--clean-launcher", player, "--clean-launcher-sha256", selected.PlayerSha256!,
                     "--modpatch-version", selected.ModPatchVersion, "--patch-info-sha256", selected.PatchInfoSha256,
                     "--original-metadata", originalMetadata],
                    root, runtime.DotnetRoot, log, TimeSpan.FromMinutes(12), ct);
            }
            if (loader == null)
            {
                await backup.PatchAsync(createBackup, selected!, RunPatchAsync);
                return null;
            }
            bool forcePatch = false;
#if DEBUG
            // Bypass receipt reuse without changing the identity pinned for recovery.
            forcePatch = SimulatePatchFailure && selected != null;
#endif
            var fallback = await backup.PrepareLaunchAsync(selected, player, playerHash, mode, RunPatchAsync, log, ct, forcePatch);

            ct.ThrowIfCancellationRequested();
            backup.EnsureIdle();
            // A failed upstream patch must leave the user free to switch back to
            // standalone. Pin the loader only once installation is about to begin.
            if (!current.Complete && (pending == null || upstream && pending.Compatibility == null))
                FileOps.WriteJson(FileOps.SafePath(root, PendingRuntimePath),
                    new RuntimeRelease(package?.Release, loader.Release, mode, selected?.Fingerprint, compatibility?.Release));
            foreach (string name in new[] { "Mods", "Plugins", "UserLibs", "UserData" })
                Directory.CreateDirectory(FileOps.SafePath(root, name));
            LoaderConfig.Update(FileOps.SafePath(root, "UserData/Loader.cfg"), runtime);
            if (!current.Complete)
            {
                RuntimeInstallation.InstallPersistentRuntime(root, work, files, loader.Release.ArchiveSha256, log,
                    package?.Release.ArchiveSha256, current, mode, compatibilityDigest);
                if (!RuntimeInstallation.CheckPersistentRuntime(root, loader.Release.ArchiveSha256,
                    package?.Release.ArchiveSha256, loader.LoaderPaths, mode, compatibilityDigest).Complete)
                    throw new InvalidDataException("The installed runtime is incomplete.");
                if (!current.Loader) log("Installed MelonLoader. First startup may download dependencies and generate interop assemblies.");
                if (!current.Layer && compatibility != null) log("Installed the SCP:SL compatibility layer for upstream MelonLoader.");
                if (!current.Tool && package != null) log("Installed FastResources.");
            }
            ct.ThrowIfCancellationRequested();
#if DEBUG
            if (fallback != null && SimulateMissingLayer)
                throw new PatchFallbackUnavailableException("Simulated missing SCP:SL compatibility layer.");
#endif
            backup.CompleteInstallation(fallback);
            if (loader.Proxy is { } proxy) backup.InstallProxy(loader.ProxySource, proxy.Sha256);
            backup.VerifyLaunch(log, mode, fallback);
            if (fallback != null) log("Using the SCP:SL compatibility layer for offline runtime patching (--skip-patch).");
            return fallback;
        }
        finally
        {
            if (Directory.Exists(work))
            {
                _ = PersistentTools.Inventory(work).ToList();
                Directory.Delete(work, recursive: true);
            }
        }
    }
}
