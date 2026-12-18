namespace SCPSL.ModLaunch.Core.Provisioning;

public sealed class PersistentInstallation(string root, PersistentTools tools, Func<string, Stream?> embedded, Action<string> log)
{
    private const string Adapter = "SCPSL-ModLaunch.ModPatch.Headless.exe";
    internal const string PendingRuntimePath = ".modlaunch/pending-modding.json";
    internal const string LegacyPendingRuntimePath = ".modlaunch/pending-melonloader.json";
    private readonly string cache = FileOps.SafePath(root, ".modlaunch");
    private readonly GameFileBackup backup = new(root);
    private readonly Func<HostRuntimeInfo> resolveHost = HostRuntime.Resolve;
    private readonly RunTool runTool = ToolRunner.RunAsync;

    internal PersistentInstallation(string root, PersistentTools tools, Func<string, Stream?> embedded, Action<string> log,
        Func<HostRuntimeInfo> resolveHost, RunTool runTool)
        : this(root, tools, embedded, log)
    {
        this.resolveHost = resolveHost;
        this.runTool = runTool;
    }

    public async Task PrepareAsync(bool patchOnly, bool createBackup, bool checkUpdates, Func<string, bool> confirm, CancellationToken ct)
    {
        backup.RecoverInstallation(log);
        string pendingPath = FileOps.SafePath(root, PendingRuntimePath);
        string legacyPending = FileOps.SafePath(root, LegacyPendingRuntimePath);
        var pending = File.Exists(pendingPath) ? FileOps.ReadJson<ModdingRelease>(pendingPath) : null;
        if (patchOnly && (pending != null || File.Exists(legacyPending)))
            throw new IOException("A previous installation is unfinished. Use Launch to complete it or Restore to recover the originals.");
        if (patchOnly && !createBackup)
        {
            if (!backup.IsAvailable()) throw new IOException("Run --modlaunch-backup before --modlaunch-patch.");
            backup.ValidateRecordedOriginals();
        }

        using var package = await tools.Modding.ResolveAsync(pending, checkUpdates, ct);
        var selected = (await tools.ResolvePatchAsync(checkUpdates, confirm, ct)).WithPlayer(package.PlayerSha256);
        var runtime = resolveHost();
        string digest = package.Release.ArchiveSha256;
        string work = FileOps.SafePath(cache, $"temporary/runtime-{Guid.NewGuid():N}");
        try
        {
            ct.ThrowIfCancellationRequested();
            bool install = !patchOnly && !RuntimeInstallation.ValidatePersistentRuntime(root, digest, package.RuntimePaths);
            var files = install ? package.StageRuntime(work) : null;
            backup.EnsureIdle();
            RuntimeInstallation.PreflightDistribution(root, log);
            await backup.PatchAsync(createBackup, selected, async (receipt, originalMetadata) =>
            {
                using var resource = embedded("adapter-bundled.zip") ??
                    throw new InvalidDataException("The packaged headless companion is missing.");
                string adapter = FileOps.SafePath(BundledAdapterInstallation.InstallPersistent(cache, resource), Adapter);
                string player = package.StagePlayer(work);
                log("Applying ModPatch with the verified SCPSL.Modding player.");
                await runTool(adapter,
                    ["patch-live", "--game-dir", root, "--tool-dir", selected.Directory,
                     "--patch-revision", selected.DefinitionRevision, "--result", receipt,
                     "--clean-launcher", player, "--clean-launcher-sha256", package.PlayerSha256,
                     "--modpatch-version", selected.ModPatchVersion, "--patch-info-sha256", selected.PatchInfoSha256,
                     "--original-metadata", originalMetadata],
                    root, runtime.DotnetRoot, log, TimeSpan.FromMinutes(12), ct);
            });
            if (patchOnly) return;

            ct.ThrowIfCancellationRequested();
            backup.EnsureIdle();
            if (files != null) FileOps.WriteJson(pendingPath, package.Release);
            foreach (string name in new[] { "Mods", "Plugins", "UserLibs", "UserData" })
                Directory.CreateDirectory(FileOps.SafePath(root, name));
            LoaderConfig.Update(FileOps.SafePath(root, "UserData/Loader.cfg"), runtime);
            if (files != null)
            {
                RuntimeInstallation.InstallPersistentRuntime(root, work, files, digest, log);
                if (!RuntimeInstallation.ValidatePersistentRuntime(root, digest, package.RuntimePaths))
                    throw new InvalidDataException("The installed SCPSL.Modding distribution is incomplete.");
                log("Installed MelonLoader and FastResources. First startup may download dependencies and generate interop assemblies.");
            }
            ct.ThrowIfCancellationRequested();
            backup.CompleteInstallation();
            File.Delete(pendingPath);
            File.Delete(legacyPending);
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
