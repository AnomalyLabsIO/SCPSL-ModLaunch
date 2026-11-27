using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

namespace SCPSL.ModLaunch.Core.Provisioning;

public sealed class PersistentInstallation(string root, PersistentTools tools, Func<string, Stream?> embedded, Action<string> log)
{
    private const string Adapter = "SCPSL-ModLaunch.ModPatch.Headless.exe";
    internal const string BootstrapPluginResource = "SCPSL.ML.Bootstrap.dll";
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
        if (patchOnly && !createBackup)
        {
            if (!backup.IsAvailable()) throw new IOException("Run --modlaunch-backup before --modlaunch-patch.");
            backup.ValidateRecordedOriginals();
        }
        Dictionary<string, string>? externalProxies = null;
        if (!patchOnly)
        {
            var owned = backup.GetOwnedProxyPaths(PersistentTools.BootstrapSha256);
            externalProxies = IdentifyExternalMelonLoaderProxies(owned);
            RuntimeInstallation.Preflight(root, owned.Concat(externalProxies.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase));
        }

        var selected = await tools.ResolvePatchAsync(checkUpdates, confirm, ct);
        var runtime = resolveHost();
        string downloads = FileOps.SafePath(cache, "downloads");
        string AdapterPath()
        {
            using var resource = embedded("adapter-bundled.zip") ??
                throw new InvalidDataException("The packaged headless companion is missing.");
            return FileOps.SafePath(BundledAdapterInstallation.InstallPersistent(cache, resource), Adapter);
        }

        string? archive = null;
        string? bootstrap = null;
        byte[] plugin = [];
        if (!patchOnly)
        {
            ct.ThrowIfCancellationRequested();
            using var resource = embedded(BootstrapPluginResource) ??
                throw new InvalidDataException("The packaged SCP:SL MelonLoader plugin is missing.");
            using var contents = new MemoryStream();
            resource.CopyTo(contents);
            plugin = contents.ToArray();
            if (plugin.Length == 0) throw new InvalidDataException("The packaged SCP:SL MelonLoader plugin is empty.");
            archive = tools.ResolveMelonArchive();
            bootstrap = tools.ResolveMelonBootstrap(archive);
            if (backup.MigrateLegacyInstallation(externalProxies?.GetValueOrDefault(GameFileBackup.LegacyProxyPath)))
            {
                externalProxies?.Remove(GameFileBackup.LegacyProxyPath);
                log("Restored the verified originals for the MelonLoader 0.7.4 upgrade.");
            }
        }

        bool recoveredWrite = backup.RecoverInstallationByHash(bootstrap is { } bootstrapPath
            ? hash => tools.ResolvePendingMelonBootstrap(hash, bootstrapPath) : null);
        if (!patchOnly && recoveredWrite)
            externalProxies = IdentifyExternalMelonLoaderProxies(backup.GetOwnedProxyPaths(PersistentTools.BootstrapSha256));
        await backup.PatchAsync(createBackup, selected, async (receipt, originalMetadata) =>
        {
            log("Applying ModPatch to the game directory.");
            await runTool(AdapterPath(),
                ["patch-live", "--game-dir", root, "--tool-dir", selected.Directory,
                   "--patch-revision", selected.DefinitionRevision, "--cache-dir", downloads, "--result", receipt,
                   "--modpatch-version", selected.ModPatchVersion, "--patch-info-sha256", selected.PatchInfoSha256,
                   "--original-metadata", originalMetadata],
                root, runtime.DotnetRoot, log, TimeSpan.FromMinutes(12), ct);
        });
        if (patchOnly) return;
        ct.ThrowIfCancellationRequested();

        string pluginHash = Convert.ToHexString(SHA256.HashData(plugin));
        string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"persistent-alpha-v2\n{PersistentTools.MelonSha256}\n{pluginHash}")));
        foreach (string name in new[] { "Mods", "Plugins", "UserLibs", "UserData" })
            Directory.CreateDirectory(FileOps.SafePath(root, name));
        bool migrateLegacyOfflineSetting = File.Exists(FileOps.SafePath(cache, "runtime-owner.json")) &&
            !RuntimeInstallation.HasAlphaOwnership(root);
        LoaderConfig.Update(FileOps.SafePath(root, "UserData/Loader.cfg"), runtime, migrateLegacyOfflineSetting);

        if (!RuntimeInstallation.ValidatePersistentRuntime(root, fingerprint))
        {
            string work = FileOps.SafePath(cache, $"temporary/runtime-{Guid.NewGuid():N}");
            Directory.CreateDirectory(work);
            try
            {
                string proxyHash = ArtifactCache.ExtractMelonRuntime(archive!, work, GameFileBackup.ProxyPath);
                if (!FileOps.HashEquals(proxyHash, PersistentTools.BootstrapSha256))
                    throw new InvalidDataException("The MelonLoader runtime archive contains a different bootstrap.");
                FileOps.WriteBytes(FileOps.SafePath(work, RuntimeInstallation.BootstrapPluginPath), plugin);
                var files = PersistentTools.Inventory(work).ToArray();
                ct.ThrowIfCancellationRequested();
                backup.EnsureIdle();
                RuntimeInstallation.InstallPersistentRuntime(root, work, files, fingerprint, log);
                if (!RuntimeInstallation.ValidatePersistentRuntime(root, fingerprint))
                    throw new InvalidDataException("The installed MelonLoader runtime failed validation.");
                log($"Installed the SCP:SL MelonLoader plugin in {RuntimeInstallation.BootstrapPluginPath}.");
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

        ct.ThrowIfCancellationRequested();
        backup.CompleteInstallation(bootstrap!, PersistentTools.BootstrapSha256, externalProxies);
    }

    private Dictionary<string, string> IdentifyExternalMelonLoaderProxies(IReadOnlySet<string> owned)
    {
        var recognized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string relative in new[] { GameFileBackup.ProxyPath, GameFileBackup.LegacyProxyPath })
        {
            string path = FileOps.SafePath(root, relative);
            if (owned.Contains(relative) || !File.Exists(path)) continue;
            byte[] image = File.ReadAllBytes(path);
            string hash = Convert.ToHexString(SHA256.HashData(image));
            if (FileOps.HashEquals(hash, PersistentTools.BootstrapSha256) ||
                FileOps.HashEquals(hash, PersistentTools.PreviousBootstrapSha256) ||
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
