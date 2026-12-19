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

    internal PersistentInstallation(string root, PersistentTools tools, string launcherPath, Action<string> log,
        Func<HostRuntimeInfo> resolveHost, RunTool runTool)
        : this(root, tools, launcherPath, log)
    {
        this.resolveHost = resolveHost;
        this.runTool = runTool;
    }

    public async Task PrepareAsync(bool patchOnly, bool createBackup, bool checkUpdates, Func<string, bool> confirm, CancellationToken ct)
    {
        backup.RecoverInstallation(log);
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

        var package = await tools.Modding.ResolveAsync(pending?.Modding, checkUpdates, ct);
        var loader = patchOnly ? null : await tools.Modding.ResolveLoaderAsync(pending?.MelonLoader, checkUpdates, ct);
        var selected = (await tools.ResolvePatchAsync(checkUpdates, confirm, ct)).WithPlayer(package.PlayerSha256);
        var runtime = resolveHost();
        string work = FileOps.SafePath(cache, $"temporary/runtime-{Guid.NewGuid():N}");
        try
        {
            ct.ThrowIfCancellationRequested();
            RuntimeStatus current = default;
            var files = new List<PreparedFile>();
            if (loader != null)
            {
                current = RuntimeInstallation.CheckPersistentRuntime(root, loader.Release.ArchiveSha256,
                    package.Release.ArchiveSha256, loader.LoaderPaths);
                if (!current.Loader) files.AddRange(loader.StageLoader(work));
                if (!current.Tool) files.Add(package.StageFastResources(work));
            }
            backup.EnsureIdle();
            RuntimeInstallation.PreflightDistribution(root, log);
            await backup.PatchAsync(createBackup, selected, async (receipt, originalMetadata) =>
            {
                string player = package.StagePlayer(work);
                log("Applying ModPatch with the verified SCPSL.Modding player.");
                await runTool(launcherPath,
                    [WorkerArgument, "--game-dir", root, "--tool-dir", selected.Directory,
                     "--patch-revision", selected.DefinitionRevision, "--result", receipt,
                     "--clean-launcher", player, "--clean-launcher-sha256", package.PlayerSha256,
                     "--modpatch-version", selected.ModPatchVersion, "--patch-info-sha256", selected.PatchInfoSha256,
                     "--original-metadata", originalMetadata],
                    root, runtime.DotnetRoot, log, TimeSpan.FromMinutes(12), ct);
            });
            if (loader == null) return;

            ct.ThrowIfCancellationRequested();
            backup.EnsureIdle();
            if (!current.Complete) FileOps.WriteJson(pendingPath, new RuntimeRelease(package.Release, loader.Release));
            foreach (string name in new[] { "Mods", "Plugins", "UserLibs", "UserData" })
                Directory.CreateDirectory(FileOps.SafePath(root, name));
            LoaderConfig.Update(FileOps.SafePath(root, "UserData/Loader.cfg"), runtime);
            if (!current.Complete)
            {
                RuntimeInstallation.InstallPersistentRuntime(root, work, files, loader.Release.ArchiveSha256, log,
                    package.Release.ArchiveSha256, current);
                if (!RuntimeInstallation.CheckPersistentRuntime(root, loader.Release.ArchiveSha256,
                    package.Release.ArchiveSha256, loader.LoaderPaths).Complete)
                    throw new InvalidDataException("The installed runtime is incomplete.");
                if (!current.Loader) log("Installed MelonLoader. First startup may download dependencies and generate interop assemblies.");
                if (!current.Tool) log("Installed FastResources.");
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
