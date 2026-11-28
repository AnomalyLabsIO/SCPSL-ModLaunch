using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SCPSL.ModLaunch.Core.Provisioning;

public sealed class PersistentInstallation(string root, PersistentTools tools, Func<string, Stream?> embedded, Action<string> log)
{
    private const string Adapter = "SCPSL-ModLaunch.ModPatch.Headless.exe";
    internal const string BootstrapPluginResource = "SCPSL.ML.Bootstrap.dll";
    internal const string PendingRuntimePath = ".modlaunch/pending-melonloader.json";
    private readonly string cache = FileOps.SafePath(root, ".modlaunch");
    private readonly GameFileBackup backup = new(root);
    private readonly Func<HostRuntimeInfo> resolveHost = HostRuntime.Resolve;
    private readonly Func<string, IEnumerable<string>, string, string, Action<string>, TimeSpan, CancellationToken, Task<string>>
        runTool = ToolRunner.RunAsync;

    internal PersistentInstallation(string root, PersistentTools tools, Func<string, Stream?> embedded, Action<string> log,
        Func<HostRuntimeInfo> resolveHost,
        Func<string, IEnumerable<string>, string, string, Action<string>, TimeSpan, CancellationToken, Task<string>> runTool)
        : this(root, tools, embedded, log)
    {
        this.resolveHost = resolveHost;
        this.runTool = runTool;
    }

    public async Task PrepareAsync(bool patchOnly, bool createBackup, bool checkUpdates, Func<string, bool> confirm, CancellationToken ct)
    {
        backup.EnsureIdle();
        string pendingPath = FileOps.SafePath(root, PendingRuntimePath);
        if (patchOnly && File.Exists(pendingPath))
            throw new IOException("A previous MelonLoader installation is unfinished. Use Launch to complete it or Restore to recover the originals.");
        if (patchOnly && !createBackup)
        {
            if (!backup.IsAvailable()) throw new IOException("Run --modlaunch-backup before --modlaunch-patch.");
            backup.ValidateRecordedOriginals();
        }
        Dictionary<string, string>? externalProxies = null;
        string work = FileOps.SafePath(cache, $"temporary/runtime-{Guid.NewGuid():N}");
        try
        {
            StagedRuntime? loader = null;
            if (!patchOnly)
            {
                externalProxies = PreflightLoader();
                if (backup.RecoverInstallationByHash(tools.MelonLoader.ResolveProxy, deferLegacyMigration: true))
                    externalProxies = PreflightLoader();
                loader = await PrepareRuntimeAsync(pendingPath, work, checkUpdates, ct);
            }
            else
                backup.RecoverInstallationByHash(null);

            var selected = await tools.ResolvePatchAsync(checkUpdates, confirm, ct);
            var runtime = resolveHost();
            ct.ThrowIfCancellationRequested();
            if (!patchOnly && backup.MigrateLegacyInstallation(externalProxies?.GetValueOrDefault(GameFileBackup.LegacyProxyPath)))
            {
                externalProxies?.Remove(GameFileBackup.LegacyProxyPath);
                log("Restored the verified originals for the MelonLoader alpha upgrade.");
            }

            string downloads = FileOps.SafePath(cache, "downloads");
            await backup.PatchAsync(createBackup, selected, async (receipt, originalMetadata) =>
            {
                using var resource = embedded("adapter-bundled.zip") ??
                    throw new InvalidDataException("The packaged headless companion is missing.");
                string adapter = FileOps.SafePath(BundledAdapterInstallation.InstallPersistent(cache, resource), Adapter);
                log("Applying ModPatch to the game directory.");
                await runTool(adapter,
                    ["patch-live", "--game-dir", root, "--tool-dir", selected.Directory,
                     "--patch-revision", selected.DefinitionRevision, "--cache-dir", downloads, "--result", receipt,
                     "--modpatch-version", selected.ModPatchVersion, "--patch-info-sha256", selected.PatchInfoSha256,
                     "--original-metadata", originalMetadata],
                    root, runtime.DotnetRoot, log, TimeSpan.FromMinutes(12), ct);
            });
            if (loader == null) return;
            ct.ThrowIfCancellationRequested();

            if (loader.Files != null || loader.Proxy != null)
                FileOps.WriteJson(pendingPath, loader.Target);
            foreach (string name in new[] { "Mods", "Plugins", "UserLibs", "UserData" })
                Directory.CreateDirectory(FileOps.SafePath(root, name));
            bool migrateLegacyOfflineSetting = File.Exists(FileOps.SafePath(cache, "runtime-owner.json")) &&
                !RuntimeInstallation.HasAlphaOwnership(root);
            LoaderConfig.Update(FileOps.SafePath(root, "UserData/Loader.cfg"), runtime, migrateLegacyOfflineSetting);

            if (loader.Files != null)
            {
                backup.EnsureIdle();
                RuntimeInstallation.InstallPersistentRuntime(root, work, loader.Files, loader.Fingerprint, log, loader.Target.Build);
                if (!RuntimeInstallation.ValidatePersistentRuntime(root, loader.Fingerprint))
                    throw new InvalidDataException("The installed MelonLoader runtime failed validation.");
                log($"Installed MelonLoader {loader.Target.Build.Version} and the SCP:SL Bootstrap plugin.");
            }
            ct.ThrowIfCancellationRequested();
            backup.CompleteInstallation(loader.Proxy, loader.Target.Build.ProxySha256, externalProxies);
            if (File.Exists(pendingPath)) File.Delete(pendingPath);
        }
        finally { ClearStage(work); }
    }

    private Dictionary<string, string> PreflightLoader()
    {
        var owned = backup.GetOwnedProxyPaths();
        var external = IdentifyExternalMelonLoaderProxies(owned);
        RuntimeInstallation.Preflight(root, owned.Concat(external.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase));
        return external;
    }

    private async Task<StagedRuntime> PrepareRuntimeAsync(string pendingPath, string work, bool checkUpdates, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var pending = File.Exists(pendingPath) ? FileOps.ReadJson<PendingRuntime>(pendingPath) : null;
        if (pending != null && (!MelonLoaderSource.IsValid(pending.Build) || !ArtifactCache.IsHash(pending.PluginSha256)))
            throw new InvalidDataException("Invalid pending MelonLoader installation. Use Restore before retrying.");
        var owner = RuntimeInstallation.ReadPersistentOwnership(root);
        var recordedPlugin = owner?.Files.SingleOrDefault(file => file.RelativePath == RuntimeInstallation.BootstrapPluginPath)?.Sha256;
        var recordedBuild = RecordedBuild(owner, recordedPlugin);
        bool runtimeValid = recordedBuild != null && RuntimeInstallation.ValidatePersistentRuntime(root, owner!, owner!.Fingerprint) &&
            MelonLoaderSource.TryReadRuntimeVersion(FileOps.SafePath(root, MelonLoaderSource.RuntimeAssembly)) == recordedBuild.Version;
        string? installedProxy = backup.GetInstalledProxyHash();
        bool installed = runtimeValid && FileOps.HashEquals(installedProxy, recordedBuild!.ProxySha256);
        using var resource = embedded(BootstrapPluginResource) ??
            throw new InvalidDataException("The packaged SCP:SL MelonLoader plugin is missing.");
        using var contents = new MemoryStream();
        resource.CopyTo(contents);
        byte[] plugin = contents.ToArray();
        if (plugin.Length == 0) throw new InvalidDataException("The packaged SCP:SL MelonLoader plugin is empty.");
        string pluginHash = PersistentTools.Hash(plugin);

        if (pending != null)
        {
            log($"Resuming MelonLoader {pending.Build.Version} installation.");
            return Stage(pending);
        }

        int minimum = recordedBuild?.Version.Revision ?? 1;
        Exception? acquisitionFailure = null;
        if (checkUpdates)
        {
            var update = await OnlineAsync(installed ? minimum : minimum - 1);
            if (update != null) return update;
        }
        if (installed)
        {
            log($"Using installed MelonLoader {recordedBuild!.Version}.");
            return Stage(new(recordedBuild, pluginHash));
        }
        if (runtimeValid && FromLocal(recordedBuild!) is { } retained)
            return retained;
        if (tools.MelonLoader.FindCached(minimum) is { } cached && FromLocal(cached) is { } local)
            return local;
        if (!checkUpdates && await OnlineAsync(minimum - 1) is { } required)
            return required;
        throw new InvalidDataException("A verified MelonLoader alpha build is required. Check the connection and try Launch again.", acquisitionFailure);

        StagedRuntime? FromLocal(MelonLoaderBuild build)
        {
            try
            {
                var local = Stage(new(build, pluginHash));
                log($"Using local MelonLoader {build.Version}.");
                return local;
            }
            catch (Exception ex) when (IsAcquisitionFailure(ex, ct))
            {
                acquisitionFailure = ex;
                ClearStage(work);
                log($"Local MelonLoader {build.Version} is unavailable: {ex.Message}");
                return null;
            }
        }

        async Task<StagedRuntime?> OnlineAsync(int minimumExclusive)
        {
            try
            {
                var candidate = await tools.MelonLoader.DownloadLatestAsync(minimumExclusive, ct);
                return candidate == null ? null : Stage(new(candidate, pluginHash));
            }
            catch (Exception ex) when (IsAcquisitionFailure(ex, ct))
            {
                acquisitionFailure = ex;
                ClearStage(work);
                log($"Could not acquire a MelonLoader alpha update: {ex.Message}");
                return null;
            }
        }

        StagedRuntime Stage(PendingRuntime target)
        {
            ct.ThrowIfCancellationRequested();
            var build = target.Build;
            bool reuseRuntime = runtimeValid && recordedBuild == build;
            string fingerprint = Fingerprint(build, target.PluginSha256);
            bool needRuntime = !reuseRuntime || !FileOps.HashEquals(recordedPlugin, target.PluginSha256);
            bool needsProxy = !FileOps.HashEquals(installedProxy, build.ProxySha256);
            if (!needRuntime && !needsProxy)
                return new(target, fingerprint, null, null);

            if (!reuseRuntime)
                tools.MelonLoader.Stage(build, work);
            string? proxy = needsProxy ? tools.MelonLoader.ResolveProxy(build.ProxySha256) : null;
            if (!needRuntime)
                return new(target, fingerprint, null, proxy);

            if (reuseRuntime)
            {
                var installedPaths = owner!.InstalledPaths!.ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var file in owner.Files.Where(file => installedPaths.Contains(file.RelativePath) &&
                    file.RelativePath != RuntimeInstallation.BootstrapPluginPath))
                    FileOps.CopyVerified(FileOps.SafePath(root, file.RelativePath), FileOps.SafePath(work, file.RelativePath), file.Sha256);
            }

            string pluginCache = FileOps.SafePath(cache, $"bootstrap/{target.PluginSha256}/{BootstrapPluginResource}");
            if (FileOps.HashEquals(pluginHash, target.PluginSha256) && !File.Exists(pluginCache))
                FileOps.WriteBytes(pluginCache, plugin);
            string stagedPlugin = FileOps.SafePath(work, RuntimeInstallation.BootstrapPluginPath);
            FileOps.CopyVerified(pluginCache, stagedPlugin, target.PluginSha256);
            var files = PersistentTools.Inventory(work).ToArray();
            return new(target, fingerprint, files, proxy);
        }
    }

    private static bool IsAcquisitionFailure(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && (ex is HttpRequestException or IOException or InvalidDataException or
            UnauthorizedAccessException or JsonException or BadImageFormatException or OperationCanceledException);

    private static MelonLoaderBuild? RecordedBuild(RuntimeOwnership? owner, string? plugin)
    {
        if (owner == null || plugin == null) return null;
        if (owner.MelonLoader is { } persisted)
            return MelonLoaderSource.IsValid(persisted) && FileOps.HashEquals(owner.Fingerprint, Fingerprint(persisted, plugin))
                ? persisted : null;
        foreach (var legacy in new[] { MelonLoaderSource.LegacyBundleBuild, MelonLoaderSource.LegacyPreviousBuild })
            if (FileOps.HashEquals(owner.Fingerprint, Fingerprint(legacy, plugin))) return legacy;
        return null;
    }

    internal static string Fingerprint(MelonLoaderBuild build, string pluginHash) =>
        PersistentTools.Hash(Encoding.UTF8.GetBytes($"persistent-alpha-v2\n{build.ArchiveSha256}\n{pluginHash}"));

    private static void ClearStage(string work)
    {
        if (!Directory.Exists(work)) return;
        _ = PersistentTools.Inventory(work).ToList();
        Directory.Delete(work, recursive: true);
    }

    private sealed record PendingRuntime(MelonLoaderBuild Build, string PluginSha256);
    private sealed record StagedRuntime(PendingRuntime Target, string Fingerprint, IReadOnlyList<PreparedFile>? Files, string? Proxy);

    private Dictionary<string, string> IdentifyExternalMelonLoaderProxies(IReadOnlySet<string> owned)
    {
        var recognized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string relative in new[] { GameFileBackup.ProxyPath, GameFileBackup.LegacyProxyPath })
        {
            string path = FileOps.SafePath(root, relative);
            if (owned.Contains(relative) || !File.Exists(path)) continue;
            byte[] image = File.ReadAllBytes(path);
            string hash = Convert.ToHexString(SHA256.HashData(image));
            if (FileOps.HashEquals(hash, MelonLoaderSource.LegacyBundleBuild.ProxySha256) ||
                FileOps.HashEquals(hash, MelonLoaderSource.LegacyPreviousBuild.ProxySha256) ||
                FileOps.HashEquals(hash, BundledNativeBootstrap.NativeDllSha256) || IsMelonLoaderProxy(image))
                recognized.Add(relative, hash);
        }
        return recognized;
    }

    private static bool IsMelonLoaderProxy(byte[] image)
    {
        // Stock native proxies from both supported generations identify the bootstrap
        // assembly and the managed host. Inspect the bytes without loading the DLL.
        if (image.AsSpan().IndexOf("MelonLoader.Bootstrap"u8) < 0 ||
            image.AsSpan().IndexOf(Encoding.Unicode.GetBytes("MelonLoader.NativeHost")) < 0)
            return false;

        try
        {
            using var pe = new PEReader(new MemoryStream(image, writable: false));
            return pe.PEHeaders.PEHeader is { Magic: PEMagic.PE32Plus } &&
                pe.PEHeaders.CoffHeader.Machine == Machine.Amd64 && pe.PEHeaders.IsDll;
        }
        catch (BadImageFormatException) { return false; }
    }
}
