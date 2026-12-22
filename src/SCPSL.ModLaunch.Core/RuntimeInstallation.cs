using System.Text;
using System.Text.Json;
using SCPSL.ModLaunch.Core.Provisioning;
using Tomlet;
using Tomlet.Models;

namespace SCPSL.ModLaunch.Core;

public sealed class RuntimeOwnership
{
    public LoaderMode Mode { get; set; }
    public int SchemaVersion { get; set; } = 1;
    public List<string> OwnedPaths { get; set; } = [];
    public string Fingerprint { get; set; } = "";
    // Before split updates, Fingerprint identified the Full archive for both components.
    public string? ModdingArchiveSha256 { get; set; }
    // Upstream uses the official fingerprint plus one DLL from a separately updated fork archive.
    public string? CompatibilityArchiveSha256 { get; set; }
    public List<PreparedFile> Files { get; set; } = [];
    public List<string>? InstalledPaths { get; set; }
}

internal readonly record struct RuntimeStatus(bool Loader, bool Tool, bool Layer = true)
{
    internal bool Complete => Loader && Tool && Layer;
    internal bool Includes(string path) => path == FastResources.Executable ? Tool :
        path == RuntimeInstallation.CompatibilityLayer ? Layer :
        Loader && path.StartsWith("MelonLoader/", StringComparison.Ordinal);
}

public static class RuntimeInstallation
{
    public const string GeneratorConfig = "MelonLoader/Dependencies/Il2CppAssemblyGenerator/Config.cfg";
    internal const string BootstrapPluginPath = "Plugins/SCPSL.ML.Bootstrap.dll";
    private const string GeneratedAssemblies = "MelonLoader/Il2CppAssemblies/";
    internal const string Bootstrap = "MelonLoader/net6/MelonLoader.Bootstrap.dll";
    internal const string CompatibilityLayer = "MelonLoader/Dependencies/CompatibilityLayers/Northwood_SCPSL_Il2Cpp.dll";
    private const int DistributionSchema = 4;
    private static readonly string[] LegacyComponents = [BootstrapPluginPath, "SCPSL.Modding.Core.dll", "SCPSL.Modding.Patch.dll",
        ".modding/core/SCPSL.Modding.Core.dll", ".modding/patch/SCPSL.Modding.Patch.dll"];
    private static readonly string[] ProxyNames = ["version.dll", "winhttp.dll", "winmm.dll", "dinput8.dll", "dsound.dll", "dxgi.dll", "d3d11.dll", "opengl32.dll", "xinput1_3.dll", "xinput9_1_0.dll", "doorstop_config.ini"];
    private static readonly string[] RequiredRuntimePaths =
        ["MelonLoader/net6/MelonLoader.dll", "MelonLoader/net6/Il2CppInterop.Runtime.dll", "MelonLoader/net6/MelonLoader.runtimeconfig.json", "MelonLoader/net6/MelonLoader.deps.json"];
    private const string Generator = "MelonLoader/Dependencies/Il2CppAssemblyGenerator/Il2CppAssemblyGenerator";
    internal static readonly string[] UpstreamLoaderPaths =
    [
        "MelonLoader/net6/MelonLoader.dll", "MelonLoader/net6/MelonLoader.NativeHost.dll",
        "MelonLoader/net6/MelonLoader.runtimeconfig.json", "MelonLoader/net6/Il2CppInterop.Runtime.dll",
        "MelonLoader/net6/MonoMod.RuntimeDetour.dll", "MelonLoader/Dependencies/SupportModules/Il2Cpp.dll",
        Generator + ".dll", Generator + ".deps.json", "MelonLoader/Documentation/LICENSE.md", "MelonLoader/Documentation/NOTICE.txt"
    ];
    internal static readonly string[] RequiredLoaderPaths =
    [
        Bootstrap, .. UpstreamLoaderPaths, CompatibilityLayer,
        Generator + ".exe", Generator + ".runtimeconfig.json"
    ];
    internal static readonly string[] RequiredDistributionPaths = [FastResources.Executable, .. RequiredLoaderPaths];

    internal static bool IsDistributionPath(string path)
    {
        if (path == FastResources.Executable) return true;
        if (!path.StartsWith("MelonLoader/", StringComparison.Ordinal) || IsGeneratedAssembly(path) || IsMutable(path) ||
            ProxyNames.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)) return false;
        // The distribution contains only direct children. Subdirectories can hold loader downloads.
        return path[..path.LastIndexOf('/')] is "MelonLoader/net6" or "MelonLoader/Documentation" or
            "MelonLoader/Dependencies/CompatibilityLayers" or "MelonLoader/Dependencies/SupportModules" or
            "MelonLoader/Dependencies/Il2CppAssemblyGenerator";
    }

    public static void Preflight(string root, bool skipMelonLoader = false, bool allowBoundVersionProxy = false)
        => CheckConflicts(root, skipMelonLoader, allowBoundVersionProxy ? new HashSet<string> { "version.dll" } : null);

    internal static void PreflightDistribution(string root, Action<string> log, bool allowProxy = false)
    {
        CheckConflicts(root, false, allowProxy ? new HashSet<string> { GameFileBackup.ProxyPath } : null, adoptMelonLoader: true);
        if (File.Exists(FileOps.SafePath(root, "MelonLoader")))
            throw new InvalidDataException("A file occupies the MelonLoader runtime directory.");
        var owner = ReadOwnership(root);
        foreach (string relative in LegacyComponents)
        {
            string path = RuntimePath(root, relative);
            if (!File.Exists(path)) continue;
            var recorded = owner.Files.SingleOrDefault(file => file.RelativePath == relative);
            string observed = FileOps.Hash(path);
            // The player now bootstraps MelonLoader directly. Archive this exact legacy
            // plugin even on installs that predate our runtime ownership manifest.
            if (relative != BootstrapPluginPath && (recorded == null || !owner.OwnedPaths.Contains(relative) ||
                !FileOps.HashEquals(observed, recorded.Sha256)))
            {
                log($"Leaving unowned file in place: {relative}.");
                continue;
            }
            ArchiveFile(root, relative, observed, log);
            log($"Retired {relative}.");
        }
    }

    internal static void RetireBootstrap(string root, Action<string> log)
    {
        if (ObserveRuntimeFile(RuntimePath(root, Bootstrap)) is { } hash) ArchiveFile(root, Bootstrap, hash, log);
    }

    private static void CheckConflicts(string root, bool skipMelonLoader, IReadOnlySet<string>? allowedProxyPaths, bool adoptMelonLoader = false)
    {
        foreach (string proxy in ProxyNames)
        {
            string path = FileOps.SafePath(root, proxy);
            bool allowed = proxy is "version.dll" or "winhttp.dll" && allowedProxyPaths?.Contains(proxy) == true;
            if (Directory.Exists(path) || (File.Exists(path) && !allowed))
                throw new InvalidDataException($"An existing loader/hook conflicts with SCPSL-ModLaunch: {proxy}. Begin with a clean Steam installation.");
        }
        if (Directory.Exists(FileOps.SafePath(root, "BepInEx"))) throw new InvalidDataException("An existing BepInEx installation conflicts with SCPSL-ModLaunch.");
        string marker = FileOps.SafePath(root, ".modlaunch/runtime-owner.json");
        if (!skipMelonLoader && !adoptMelonLoader && Directory.Exists(FileOps.SafePath(root, "MelonLoader")) && !File.Exists(marker))
            throw new InvalidDataException("An existing MelonLoader installation is not owned by SCPSL-ModLaunch. Remove its runtime before using this tool; preserve your user folders.");
    }

    internal static bool ValidatePersistentRuntime(string root, string fingerprint) =>
        CheckPersistentRuntime(root, fingerprint, fingerprint).Complete;

    internal static RuntimeStatus CheckPersistentRuntime(string root, string loaderDigest, string? moddingDigest,
        IEnumerable<string>? expectedLoader = null, LoaderMode mode = LoaderMode.Standalone, string? compatibilityDigest = null)
    {
        var owner = ReadOwnership(root);
        if (owner.SchemaVersion != DistributionSchema || owner.Mode != mode) return default;
        var installed = owner.InstalledPaths?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (installed == null || installed.Count != owner.InstalledPaths!.Count) return default;
        var owned = owner.OwnedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var identities = owner.Files.ToDictionary(file => file.RelativePath, StringComparer.OrdinalIgnoreCase);
        bool upstream = mode == LoaderMode.Upstream;
        bool layer = upstream && installed.Remove(CompatibilityLayer) && ArtifactCache.IsHash(compatibilityDigest) &&
            FileOps.HashEquals(owner.CompatibilityArchiveSha256, compatibilityDigest) && Matches(CompatibilityLayer);
        bool tool = upstream ? !installed.Contains(FastResources.Executable) :
            installed.Remove(FastResources.Executable) && !string.IsNullOrWhiteSpace(moddingDigest) &&
            (owner.ModdingArchiveSha256 ?? owner.Fingerprint) == moddingDigest && Matches(FastResources.Executable);
        bool loader = !string.IsNullOrWhiteSpace(loaderDigest) && owner.Fingerprint == loaderDigest &&
            (upstream ? UpstreamLoaderPaths : RequiredLoaderPaths).All(installed.Contains) &&
            (!upstream || !installed.Contains(Bootstrap)) && (expectedLoader == null || installed.SetEquals(expectedLoader)) &&
            installed.All(Matches);
        return new(loader, tool, upstream ? layer : loader);

        bool Matches(string relative)
        {
            if (!IsDistributionPath(relative) || !owned.Contains(relative) ||
                !identities.TryGetValue(relative, out var file)) return false;
            string path = RuntimePath(root, relative);
            return File.Exists(path) && (relative == Bootstrap ? new FileInfo(path).Length > 0 : FileOps.HashEquals(FileOps.Hash(path), file.Sha256));
        }
    }

    public static void InstallPersistentFiles(string root, PreparedSession prepared, Action<string>? log = null, FileVerificationCache? verification = null)
    {
        if (!ValidateInstalled(root, prepared.RuntimeFiles, prepared.Fingerprint, verification))
            throw new InvalidDataException("The installed MelonLoader runtime changed after preparation. Restart ModLaunch to repair it.");
        log?.Invoke("Using the installed MelonLoader runtime and generated assemblies.");
        foreach (string folder in new[] { "Mods", "Plugins", "UserData", "UserLibs" }) Directory.CreateDirectory(FileOps.SafePath(root, folder));
    }

    public static void InstallFromStage(string root, string stage, IReadOnlyList<PreparedFile> files, string fingerprint, Action<string>? log = null)
        => InstallFromStage(root, stage, files, fingerprint, delegateGeneration: false, log);

    internal static void InstallPersistentRuntime(string root, string stage, IReadOnlyList<PreparedFile> files, string fingerprint,
        Action<string>? log = null, string? moddingDigest = null, RuntimeStatus reuse = default, LoaderMode mode = LoaderMode.Standalone,
        string? compatibilityDigest = null)
        => InstallFromStage(root, stage, files, fingerprint, delegateGeneration: true, log,
            mode == LoaderMode.Upstream ? null : moddingDigest ?? fingerprint, reuse, mode, compatibilityDigest);

    private static void InstallFromStage(string root, string stage, IReadOnlyList<PreparedFile> files, string fingerprint,
        bool delegateGeneration, Action<string>? log, string? moddingDigest = null, RuntimeStatus reuse = default,
        LoaderMode mode = LoaderMode.Standalone, string? compatibilityDigest = null)
    {
        string marker = FileOps.SafePath(root, ".modlaunch/runtime-owner.json");
        RuntimeOwnership ownership = ReadOwnership(root);
        var previous = ownership.Files.ToDictionary(x => x.RelativePath, StringComparer.OrdinalIgnoreCase);
        var owned = ownership.OwnedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var incoming = new Dictionary<string, PreparedFile>(StringComparer.OrdinalIgnoreCase);
        // Retain the verified component in the ownership inventory without staging or writing it.
        foreach (string path in ownership.InstalledPaths ?? [])
            if (reuse.Includes(path))
                incoming.Add(path, previous[path]);
        var observed = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var displaced = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            string target = RuntimePath(root, file.RelativePath);
            if (!incoming.TryAdd(file.RelativePath, file) || !IsHash(file.Sha256)) throw new InvalidDataException("Invalid or duplicate runtime output.");
            if (delegateGeneration && !IsDistributionPath(file.RelativePath))
                throw new InvalidDataException($"Invalid distribution destination: {file.RelativePath}");
            if (delegateGeneration)
            {
                string? hash = ObserveRuntimeFile(target);
                observed.Add(file.RelativePath, hash);
                if (hash != null && !FileOps.HashEquals(hash, file.Sha256) &&
                    (!owned.Contains(file.RelativePath) || !previous.TryGetValue(file.RelativePath, out var old) ||
                        !FileOps.HashEquals(hash, old.Sha256)))
                    displaced.Add(file.RelativePath, hash);
            }
            else if (File.Exists(target) && !owned.Contains(file.RelativePath))
                throw new InvalidDataException($"A runtime output conflicts with an unowned file: {file.RelativePath}");
            string source = FileOps.SafePath(stage, file.SourcePath ?? file.RelativePath);
            if (!FileOps.HashEquals(FileOps.Hash(source), file.Sha256)) throw new InvalidDataException($"Corrupted prepared runtime: {file.RelativePath}");
        }
        bool upstream = mode == LoaderMode.Upstream;
        if (delegateGeneration && (!(upstream ? UpstreamLoaderPaths : RequiredDistributionPaths).All(incoming.ContainsKey) ||
            upstream && (incoming.ContainsKey(Bootstrap) || incoming.ContainsKey(FastResources.Executable) ||
                !incoming.ContainsKey(CompatibilityLayer) || !ArtifactCache.IsHash(compatibilityDigest))))
            throw new InvalidDataException("The staged MelonLoader runtime is incomplete.");

        foreach (var (relative, hash) in displaced) PreserveRuntimeFile(root, relative, hash, log);

        bool sameFingerprint = ownership.Fingerprint == fingerprint;
        if (delegateGeneration && ownership.Mode != mode)
            InvalidateGeneration(root, log);
        // Claim paths before writes, retain old retirement identities, and mark complete only
        // after installation. A partial installation remains dormant and can be repaired.
        var merged = new Dictionary<string, PreparedFile>(previous, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files) merged[file.RelativePath] = file with { SourcePath = null };
        ownership.SchemaVersion = delegateGeneration ? DistributionSchema : 2;
        ownership.Mode = mode;
        ownership.Fingerprint = reuse.Loader ? fingerprint : "";
        ownership.ModdingArchiveSha256 = reuse.Tool ? moddingDigest : "";
        ownership.CompatibilityArchiveSha256 = reuse.Layer ? compatibilityDigest : null;
        ownership.Files = merged.Values.ToList();
        ownership.OwnedPaths = owned.Union(incoming.Keys).OrderBy(x => x, StringComparer.Ordinal).ToList();
        FileOps.WriteJson(marker, ownership);
        log?.Invoke(delegateGeneration ? $"Installing runtime files ({files.Count})..." :
            $"Installing {files.Count} persistent MelonLoader runtime/generated files...");
        foreach (var file in files)
        {
            string target = RuntimePath(root, file.RelativePath);
            string source = FileOps.SafePath(stage, file.SourcePath ?? file.RelativePath);
            if (delegateGeneration)
            {
                RequireRuntimeObservation(target, observed[file.RelativePath]);
                if (FileOps.HashEquals(observed[file.RelativePath], file.Sha256)) continue;
                FileOps.CopyVerified(source, target, file.Sha256);
                continue;
            }
            if (IsMutable(file.RelativePath) && File.Exists(target))
            {
                if (!sameFingerprint) MergeGenerationConfig(source, target);
                continue;
            }
            if (File.Exists(target) && FileOps.HashEquals(FileOps.Hash(target), file.Sha256)) continue;
            FileOps.CopyVerified(source, target, file.Sha256);
        }
        foreach (string stale in owned.Except(incoming.Keys, StringComparer.OrdinalIgnoreCase).ToArray())
        {
            if (reuse.Includes(stale)) continue;
            string target = RuntimePath(root, stale);
            if (!delegateGeneration && IsMutable(stale)) continue;
            if (File.Exists(target) && !IsMutable(stale) && (!delegateGeneration || IsDistributionPath(stale)))
            {
                if (!previous.TryGetValue(stale, out var old) || !IsHash(old.Sha256) || !FileOps.HashEquals(FileOps.Hash(target), old.Sha256))
                {
                    log?.Invoke($"Preserving changed or unverified retired runtime file: {stale}");
                    continue;
                }
                File.Delete(target);
            }
            ownership.OwnedPaths.RemoveAll(x => x.Equals(stale, StringComparison.OrdinalIgnoreCase));
            ownership.Files.RemoveAll(x => x.RelativePath.Equals(stale, StringComparison.OrdinalIgnoreCase));
        }
        ownership.Fingerprint = fingerprint;
        ownership.ModdingArchiveSha256 = moddingDigest;
        ownership.CompatibilityArchiveSha256 = compatibilityDigest;
        ownership.InstalledPaths = incoming.Keys.OrderBy(x => x, StringComparer.Ordinal).ToList();
        FileOps.WriteJson(marker, ownership);
        foreach (string folder in new[] { "Mods", "Plugins", "UserData", "UserLibs" }) Directory.CreateDirectory(FileOps.SafePath(root, folder));
    }

    public static bool ValidateInstalled(string root, IReadOnlyList<PreparedFile> files, string fingerprint, FileVerificationCache? verification = null)
    {
        if (files.Count == 0 || string.IsNullOrWhiteSpace(fingerprint)) return false;
        RuntimeOwnership owner = ReadOwnership(root);
        if (owner.SchemaVersion != 2 || owner.Fingerprint != fingerprint) return false;
        var owned = owner.OwnedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            string path = RuntimePath(root, file.RelativePath);
            if (!seen.Add(file.RelativePath) || !owned.Contains(file.RelativePath) || !IsHash(file.Sha256) || !File.Exists(path)) return false;
            if (IsMutable(file.RelativePath)) continue;
            string actual = verification?.Hash(path) ?? FileOps.Hash(path);
            if (FileOps.HashEquals(actual, file.Sha256)) continue;
            // Older manifests pin the stock generator. Accept the exact patched file
            // so the one-file migration can happen without regenerating assemblies.
            if (!file.RelativePath.Equals(MelonGeneratorStartup.RelativePath, StringComparison.OrdinalIgnoreCase) ||
                !FileOps.HashEquals(file.Sha256, MelonGeneratorStartup.StockHash) || actual != MelonGeneratorStartup.PatchedHash)
                return false;
        }
        foreach (string required in RequiredRuntimePaths)
            if (!seen.Contains(required)) return false;
        return true;
    }

    public static bool IsMutable(string path) => path.Equals(GeneratorConfig, StringComparison.OrdinalIgnoreCase);

    // The two generators can see the same GameAssembly hash. Keep their output list
    // and user settings, but force the next generator to validate its own inputs.
    private static void InvalidateGeneration(string root, Action<string>? log)
    {
        string path = RuntimePath(root, GeneratorConfig);
        if (!File.Exists(path)) return;
        string hash = FileOps.Hash(path);
        PreserveRuntimeFile(root, GeneratorConfig, hash, log);
        var config = TomlParser.ParseFile(path);
        if (!config.TryGetValue("Il2CppAssemblyGenerator", out var value) || value is not TomlTable generator) return;
        generator.PutValue("GameAssemblyHash", new TomlString(""));
        if (generator.ContainsKey("ParserMetadataIdentity")) generator.PutValue("ParserMetadataIdentity", new TomlString(""));
        RequireRuntimeObservation(path, hash);
        FileOps.WriteBytes(path, Encoding.UTF8.GetBytes(config.SerializedValue));
        log?.Invoke("Reset interop generation for the selected loader.");
    }

    internal static bool IsGeneratedAssembly(string path) => path.StartsWith(GeneratedAssemblies, StringComparison.OrdinalIgnoreCase) ||
        path.Equals(GeneratedAssemblies.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static string? ObserveRuntimeFile(string path)
    {
        if (Directory.Exists(path)) throw new InvalidDataException($"A directory occupies the MelonLoader runtime file path: {path}");
        return File.Exists(path) ? FileOps.Hash(path) : null;
    }

    private static void RequireRuntimeObservation(string path, string? expected)
    {
        if (!FileOps.HashEquals(ObserveRuntimeFile(path), expected))
            throw new IOException($"A MelonLoader file changed during installation: {path}");
    }

    internal static string ArchiveFile(string root, string relative, string expectedHash, Action<string>? log = null)
    {
        string preserved = PreserveRuntimeFile(root, relative, expectedHash, log);
        string path = FileOps.SafePath(root, relative);
        RequireRuntimeObservation(path, expectedHash);
        File.Delete(path);
        return preserved;
    }

    internal static string PreserveRuntimeFile(string root, string relative, string expectedHash, Action<string>? log = null)
    {
        if (!IsHash(expectedHash)) throw new InvalidDataException("Cannot preserve a runtime file without a SHA-256 hash.");
        string source = FileOps.SafePath(root, relative);
        string preserved = FileOps.SafePath(root, $".modlaunch/runtime-history/{expectedHash.ToUpperInvariant()}/{relative}.bak");
        if (File.Exists(preserved))
        {
            if (!FileOps.HashEquals(FileOps.Hash(preserved), expectedHash))
                throw new InvalidDataException($"The preserved runtime file failed hash verification: {preserved}");
            return preserved;
        }

        FileOps.CopyVerified(source, preserved, expectedHash);
        log?.Invoke($"Preserved existing MelonLoader file {relative} in .modlaunch/runtime-history.");
        return preserved;
    }

    /// <summary>Records only the outputs explicitly listed by a completed owned generator run.</summary>
    public static bool CaptureGeneratedFiles(string root, Action<string>? log = null, FileVerificationCache? verification = null)
    {
        try
        {
            if (File.Exists(FileOps.SafePath(root, ".modlaunch/session.json")) || File.Exists(FileOps.SafePath(root, "version.dll")))
                throw new InvalidOperationException("Generated-file ownership can only be captured after successful restoration.");
            string marker = FileOps.SafePath(root, ".modlaunch/runtime-owner.json");
            if (!File.Exists(marker)) return false;
            RuntimeOwnership owner = ReadOwnership(root);
            if (owner.SchemaVersion != 2 || string.IsNullOrWhiteSpace(owner.Fingerprint)) return false;
            var owned = owner.OwnedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var identities = owner.Files.ToDictionary(file => file.RelativePath, StringComparer.OrdinalIgnoreCase);
            // A marker alone cannot authorize adoption from an unrelated or incomplete loader.
            // Capture always hashes contents and also refreshes the verification metadata.
            foreach (string required in RequiredRuntimePaths)
            {
                if (!owned.Contains(required) || !identities.TryGetValue(required, out var identity)) return false;
                string path = RuntimePath(root, required);
                if (!File.Exists(path) || !FileOps.HashEquals(verification?.HashFresh(path) ?? FileOps.Hash(path), identity.Sha256)) return false;
            }
            string configPath = RuntimePath(root, GeneratorConfig);
            if (!File.Exists(configPath)) return false;
            var config = TomlParser.ParseFile(configPath);
            if (!config.TryGetValue("Il2CppAssemblyGenerator", out var section) || section is not TomlTable generator ||
                !generator.TryGetValue("OldFiles", out var value) || value is not TomlArray oldFiles || oldFiles.Count is 0 or > 2000) return false;
            var outputs = new Dictionary<string, PreparedFile>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in oldFiles.ArrayValues)
            {
                if (item is not TomlString name || string.IsNullOrWhiteSpace(name.Value) || name.Value.IndexOfAny(new[] { '/', '\\', ':' }) >= 0)
                    throw new InvalidDataException("Generator OldFiles must contain only simple filenames.");
                string relative = "MelonLoader/Il2CppAssemblies/" + name.Value;
                string path = RuntimePath(root, relative);
                if (!File.Exists(path)) throw new InvalidDataException($"Generator output is missing: {name.Value}.");
                if (!outputs.TryAdd(relative, new PreparedFile(relative, verification?.HashFresh(path) ?? FileOps.Hash(path))))
                    throw new InvalidDataException("Generator OldFiles contains duplicate filenames.");
            }
            // Do not refresh known immutable hashes: a file changed outside the generator must
            // retain its prior identity so later retirement cannot erase somebody else's edits.
            foreach (var output in outputs.Values)
                if (!owned.Contains(output.RelativePath))
                {
                    owned.Add(output.RelativePath);
                    identities[output.RelativePath] = output;
                }
            if (owned.Add(GeneratorConfig)) identities[GeneratorConfig] = new PreparedFile(GeneratorConfig, verification?.HashFresh(configPath) ?? FileOps.Hash(configPath));
            owner.OwnedPaths = owned.OrderBy(path => path, StringComparer.Ordinal).ToList();
            owner.Files = identities.Values.OrderBy(file => file.RelativePath, StringComparer.Ordinal).ToList();
            FileOps.WriteJson(marker, owner);
            log?.Invoke($"Recorded ownership of {outputs.Count} generated assembly files.");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException or JsonException or Tomlet.Exceptions.TomlException)
        {
            log?.Invoke("Generated-file ownership was left unchanged: " + ex.Message);
            return false;
        }
    }

    private static void MergeGenerationConfig(string source, string target)
    {
        var prepared = TomlParser.ParseFile(source);
        var existing = TomlParser.ParseFile(target);
        const string section = "Il2CppAssemblyGenerator";
        if (!prepared.ContainsKey(section)) return;
        if (!existing.ContainsKey(section)) existing.PutValue(section, prepared.GetSubTable(section));
        else
        {
            var from = prepared.GetSubTable(section);
            var to = existing.GetSubTable(section);
            foreach (string key in new[] { "GameAssemblyHash", "UnityVersion", "DumperVersion", "DumperSCRSVersion", "OldFiles" })
                if (from.TryGetValue(key, out var value)) to.PutValue(key, value);
        }
        FileOps.WriteBytes(target, Encoding.UTF8.GetBytes(existing.SerializedValue));
    }

    internal static RuntimeOwnership ReadOwnership(string root)
    {
        string marker = FileOps.SafePath(root, ".modlaunch/runtime-owner.json");
        var owner = File.Exists(marker) ? FileOps.ReadJson<RuntimeOwnership>(marker) : new RuntimeOwnership();
        if (!Enum.IsDefined(owner.Mode) || owner.SchemaVersion is not (1 or 2 or 3 or DistributionSchema) || owner.OwnedPaths is null || owner.Files is null)
            throw new InvalidDataException("Unknown or incomplete runtime ownership format.");
        var ownedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in owner.OwnedPaths)
        {
            _ = RuntimePath(root, path);
            if (!ownedPaths.Add(path)) throw new InvalidDataException("Duplicate runtime ownership path.");
        }
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in owner.Files)
        {
            if (file is null) throw new InvalidDataException("Incomplete runtime ownership identity.");
            _ = RuntimePath(root, file.RelativePath);
            if (!paths.Add(file.RelativePath) || !IsHash(file.Sha256)) throw new InvalidDataException("Invalid runtime ownership identity.");
        }
        if (owner.SchemaVersion == 1) owner.Files = FindLegacyHashes(root, owner.OwnedPaths);
        return owner;
    }

    private static List<PreparedFile> FindLegacyHashes(string root, List<string> owned)
    {
        var found = new Dictionary<string, PreparedFile>(StringComparer.OrdinalIgnoreCase);
        string cache = FileOps.SafePath(root, ".modlaunch/prepared");
        if (!Directory.Exists(cache)) return [];
        foreach (string directory in Directory.EnumerateDirectories(cache))
        {
            string manifest = FileOps.SafePath(cache, Path.GetFileName(directory) + "/prepared.json");
            if (!File.Exists(manifest)) continue;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                var session = document.RootElement.GetProperty("session").Deserialize<PreparedSession>(JsonDefaults.Options);
                foreach (var file in session?.Files ?? [])
                    if (owned.Contains(file.RelativePath, StringComparer.OrdinalIgnoreCase) && IsHash(file.Sha256))
                    {
                        string target = RuntimePath(root, file.RelativePath);
                        if (File.Exists(target) && FileOps.HashEquals(FileOps.Hash(target), file.Sha256)) found[file.RelativePath] = file with { SourcePath = null };
                    }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidDataException) { }
        }
        return found.Values.ToList();
    }

    private static string RuntimePath(string root, string relative)
    {
        if (relative != FastResources.Executable && !LegacyComponents.Contains(relative) &&
            (string.IsNullOrWhiteSpace(relative) || !relative.StartsWith("MelonLoader/", StringComparison.Ordinal)))
            throw new InvalidDataException("Invalid runtime ownership path.");
        return FileOps.SafePath(root, relative);
    }

    private static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
}
