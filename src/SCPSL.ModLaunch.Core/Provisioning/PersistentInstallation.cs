using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SCPSL.ModLaunch.Core.Provisioning;

public sealed class PersistentInstallation(string root, PersistentTools tools, Func<string, Stream?> embedded, Action<string> log)
{
    private const string Adapter = "SCPSL-ModLaunch.ModPatch.Headless.exe";
    private const string BootstrapResource = "native-bootstrap-pr13.zip";
    private const string ManagedLoaderPath = "MelonLoader/net6/MelonLoader.dll";
    private const string PlayerSettingsUnityVersion = "6000.4.11f1";
    private const string PlayerSettingsLoaderResource = "MelonLoader-0.7.3.unity-6000.4.11f1.dll";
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
        if (!patchOnly) RuntimeInstallation.Preflight(root, allowBoundVersionProxy: true);

        var selected = await tools.ResolvePatchAsync(checkUpdates, confirm, ct);
        var runtime = resolveHost();
        string downloads = FileOps.SafePath(cache, "downloads");
        string AdapterPath()
        {
            using var resource = embedded("adapter-bundled.zip") ??
                throw new InvalidDataException("The packaged headless companion is missing.");
            return FileOps.SafePath(BundledAdapterInstallation.InstallPersistent(cache, resource), Adapter);
        }

        backup.RecoverInstallation(patchOnly ? null : ResolveBootstrap);
        var patched = await backup.PatchAsync(createBackup, selected.Fingerprint, async receipt =>
        {
            log("Applying ModPatch to the game directory.");
            await runTool(AdapterPath(),
                ["patch-live", "--game-dir", root, "--tool-dir", selected.Directory,
                 "--patch-revision", selected.DefinitionRevision, "--cache-dir", downloads, "--result", receipt],
                root, runtime.DotnetRoot, log, TimeSpan.FromMinutes(12), ct);
        });
        if (patchOnly) return;
        ct.ThrowIfCancellationRequested();

        var melon = await tools.ResolveMelonRuntimeAsync(ct);
        byte[]? loaderWithSchema = null;
        if (patched.UnityVersion == PlayerSettingsUnityVersion)
        {
            using var resource = embedded(PlayerSettingsLoaderResource) ??
                throw new InvalidDataException("The packaged MelonLoader PlayerSettings mapping is missing.");
            using var contents = new MemoryStream();
            resource.CopyTo(contents);
            loaderWithSchema = contents.ToArray();
        }
        string schemaFingerprint = loaderWithSchema == null ? "" : "\n" + Convert.ToHexString(SHA256.HashData(loaderWithSchema));
        string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"persistent-v1\n{patched.Attempt}\n{PersistentTools.MelonSha256}\n{melon.Fingerprint}{schemaFingerprint}")));
        if (!RuntimeInstallation.ValidatePersistentRuntime(root, fingerprint))
        {
            string work = FileOps.SafePath(cache, $"temporary/runtime-{Guid.NewGuid():N}");
            Directory.CreateDirectory(work);
            try
            {
                ArtifactCache.ExtractMelonRuntime(melon.Archive!, work);
                foreach (var file in melon.Files.Where(file => !PreparationService.IsGenerationScratch(file.RelativePath) &&
                    !file.RelativePath.StartsWith("MelonLoader/Il2CppAssemblies/", StringComparison.OrdinalIgnoreCase)))
                {
                    // Preserve the pinned generator and the qualified loader for the schema overlay.
                    if (file.RelativePath.Equals(MelonGeneratorStartup.RelativePath, StringComparison.OrdinalIgnoreCase) ||
                        file.RelativePath.Equals("MelonLoader/net6/Il2CppInterop.Generator.dll", StringComparison.OrdinalIgnoreCase) ||
                        (loaderWithSchema != null && file.RelativePath.Equals(ManagedLoaderPath, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    FileOps.CopyVerified(FileOps.SafePath(melon.Directory!, file.RelativePath),
                        FileOps.SafePath(work, file.RelativePath), file.Sha256);
                }
                if (!FileOps.HashEquals(FileOps.Hash(FileOps.SafePath(work, "MelonLoader/net6/Il2CppInterop.Generator.dll")),
                    PersistentTools.StockInteropGeneratorSha256))
                    throw new InvalidDataException("The pinned archive does not contain the stock Il2CppInterop generator.");
                await runTool(AdapterPath(),
                    ["generate-interop", "--game-dir", root, "--runtime-dir", work, "--unity-version", patched.UnityVersion,
                     "--metadata-version", patched.MetadataVersion.ToString(CultureInfo.InvariantCulture), "--cache-dir", downloads],
                    root, runtime.DotnetRoot, log, TimeSpan.FromMinutes(30), ct);
                if (loaderWithSchema != null)
                {
                    FileOps.WriteBytes(FileOps.SafePath(work, ManagedLoaderPath), loaderWithSchema);
                    log($"Installed the MelonLoader PlayerSettings mapping for Unity {patched.UnityVersion}.");
                }
                var files = PersistentTools.Inventory(work).Where(file =>
                    file.RelativePath.StartsWith("MelonLoader/", StringComparison.Ordinal) &&
                    !PreparationService.IsGenerationScratch(file.RelativePath)).ToArray();
                if (!files.Any(file => file.RelativePath.StartsWith("MelonLoader/Il2CppAssemblies/", StringComparison.Ordinal)) ||
                    !files.Any(file => file.RelativePath == MelonGeneratorStartup.RelativePath &&
                        FileOps.HashEquals(file.Sha256, MelonGeneratorStartup.StockHash)))
                    throw new InvalidDataException("Generation did not produce verified assemblies with the stock MelonLoader 0.7.3 generator.");
                backup.EnsureIdle();
                RuntimeInstallation.InstallFromStage(root, work, files, fingerprint, log);
                if (!RuntimeInstallation.ValidatePersistentRuntime(root, fingerprint))
                    throw new InvalidDataException("The installed MelonLoader runtime or generated assemblies failed validation.");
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

        foreach (string name in new[] { "Mods", "Plugins", "UserLibs", "UserData" })
            Directory.CreateDirectory(FileOps.SafePath(root, name));
        LoaderConfig.Update(FileOps.SafePath(root, "UserData/Loader.cfg"), runtime);
        backup.CompleteInstallation(ResolveBootstrap(), BundledNativeBootstrap.NativeDllSha256);
    }

    private string ResolveBootstrap()
    {
        string path = FileOps.SafePath(cache, $"bootstrap/{BundledNativeBootstrap.NativeDllSha256}/version.dll");
        if (File.Exists(path))
        {
            if (!FileOps.HashEquals(FileOps.Hash(path), BundledNativeBootstrap.NativeDllSha256))
                throw new InvalidDataException($"The cached bootstrap was modified and has been preserved: {path}");
            return path;
        }
        using var resource = embedded(BootstrapResource) ??
            throw new InvalidDataException("The packaged native bootstrap is missing.");
        BundledNativeBootstrap.ExtractPinned(path, resource);
        return path;
    }
}
