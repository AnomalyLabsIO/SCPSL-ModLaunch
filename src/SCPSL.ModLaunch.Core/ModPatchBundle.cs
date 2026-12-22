using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SCPSL.ModLaunch.Core;

/// <summary>Identity and inputs of the MIT ModPatch .NET 6 compatibility package.</summary>
public sealed class ModPatchBundle
{
    public const string Repository = "AnomalyLabsIO/SCPSL-ModPatch";
    public const string Executable = "SCPSL ModPatch.exe";
    public const string Manifest = "patchinfo.json";
    public const string BundleVersionCapability = "bundle-version-correction";
    public const string PatchRecordCapability = "gameassembly-patch-record-v1";
    public const string TypeTreeEmbeddingCapability = "unity-type-tree-embedding";
    public int SchemaVersion { get; set; }
    public string SourceRepository { get; set; } = "";
    public string SourceRevision { get; set; } = "";
    public string SourceSha256 { get; set; } = "";
    public string TargetFramework { get; set; } = "";
    public string RuntimeIdentifier { get; set; } = "";
    public string EntryPoint { get; set; } = "";
    public bool? SelfContained { get; set; }
    public bool SingleFile { get; set; }
    public List<string> Capabilities { get; set; } = [];
    public List<PreparedFile> Files { get; set; } = [];

    internal bool SupportsPatchRecord => Capabilities.Contains(PatchRecordCapability, StringComparer.Ordinal) &&
        !Capabilities.Contains(TypeTreeEmbeddingCapability, StringComparer.Ordinal);

    internal string ExecutableSha256 => Files.Single(file => file.RelativePath.Equals(Executable, StringComparison.OrdinalIgnoreCase)).Sha256;

    public static ModPatchBundle Read(string directory, bool verifyPackage = true)
    {
        var bundle = ReadInventory(FileOps.SafePath(directory, "bundle.json"));
        bundle.CheckFiles(directory, verifyPackage);
        return bundle;
    }

    internal static ModPatchBundle? ReadInstalled(string directory)
    {
        string path = FileOps.SafePath(directory, "bundle.json");
        if (!File.Exists(path)) return null;
        ModPatchBundle bundle;
        try { bundle = ReadInventory(path); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return null; }
        bundle.CheckFiles(directory, verifyPackage: false);
        return bundle;
    }

    private static ModPatchBundle ReadInventory(string path)
    {
        var bundle = FileOps.ReadJson<ModPatchBundle>(path);
        if (bundle.SchemaVersion != 2 || bundle.SourceRepository != Repository ||
            !IsHash(bundle.SourceRevision, 40) || !IsHash(bundle.SourceSha256, 64) ||
            bundle.TargetFramework != "net6.0-windows" || bundle.RuntimeIdentifier != "win-x64" ||
            bundle.EntryPoint != Executable || bundle.SelfContained != false || !bundle.SingleFile ||
            bundle.Capabilities is null || (!bundle.SupportsPatchRecord && !bundle.Capabilities.Contains(BundleVersionCapability, StringComparer.Ordinal)))
            throw new InvalidDataException("The ModPatch .NET 6 bundle has an unsupported identity.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (bundle.Files is null) throw new InvalidDataException("The ModPatch bundle has no inventory.");
        foreach (var file in bundle.Files)
            if (file == null || string.IsNullOrWhiteSpace(file.RelativePath) || !paths.Add(file.RelativePath) || !IsHash(file.Sha256, 64))
                throw new InvalidDataException($"The ModPatch .NET 6 bundle is incomplete or changed: {file?.RelativePath}.");
        if (!paths.Contains(Executable) || !paths.Contains(Manifest))
            throw new InvalidDataException("The ModPatch executable or pattern manifest is missing from the bundle.");
        return bundle;
    }

    private void CheckFiles(string directory, bool verifyPackage)
    {
        foreach (var file in Files)
        {
            string path = FileOps.SafePath(directory, file.RelativePath);
            if (verifyPackage && (!File.Exists(path) || !FileOps.HashEquals(FileOps.Hash(path), file.Sha256)))
                throw new InvalidDataException($"The ModPatch .NET 6 bundle is incomplete or changed: {file.RelativePath}.");
        }
    }

    internal static string UnityVersion(string? productVersion)
    {
        string value = Regex.Match(productVersion ?? "", @"^\d+\.\d+\.\d+(?:[abfp]\d+|\.\d+)?(?=$|[^0-9A-Za-z.])").Value;
        return value.Length > 0 ? value : throw new InvalidDataException("UnityPlayer.dll has no supported Unity identity.");
    }

    internal static bool IsIl2CppProfile(JsonElement profile) =>
        !profile.TryGetProperty("backend", out var backend) || backend.ValueKind == JsonValueKind.Null ||
        string.Equals(backend.GetString(), "il2cpp", StringComparison.OrdinalIgnoreCase);

    internal static string SelectLauncher(JsonElement manifest, string unity)
    {
        var paths = manifest.GetProperty("versionRanges").EnumerateArray().Where(IsIl2CppProfile)
            .Select(profile => LauncherPath(profile.GetProperty("cleanLauncherPath").GetString()!))
            .Where(path => path.Split('/')[1] == unity).Distinct(StringComparer.Ordinal).ToArray();
        if (paths.Length != 1) throw new InvalidDataException($"No unambiguous clean launcher for Unity {unity} in the pattern manifest.");
        return paths[0];
    }

    internal PreparedFile CleanPlayer(string directory, string unity)
    {
        if (!Capabilities.Contains(BundleVersionCapability))
            throw new InvalidDataException("The upstream loader requires ModPatch bundle version correction.");
        using var manifest = JsonDocument.Parse(File.ReadAllText(FileOps.SafePath(directory, Manifest)),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        string path = SelectLauncher(manifest.RootElement, unity);
        return Files.SingleOrDefault(file => file.RelativePath == path)
            ?? throw new InvalidDataException($"The ModPatch bundle lacks a verified clean player for Unity {unity}.");
    }

    public static string LauncherPath(string manifestPath)
    {
        string path = manifestPath.Replace('\\', '/');
        if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        if (!Regex.IsMatch(path, @"^clean_launchers/[0-9]+\.[0-9]+\.[0-9]+[abfp][0-9]+/SCPSL\.exe$"))
            throw new InvalidDataException("The pattern manifest has an unsupported clean launcher path.");
        return path;
    }

    public static JsonObject PinPatternManifest(string text, string revision)
    {
        if (!TryPinPatternManifest(text, revision, out var document))
            throw new InvalidDataException("Expected the ModPatch pattern manifest, not the legacy offset feed.");
        return document;
    }

    internal static bool TryPinPatternManifest(string text, string revision, out JsonObject document)
    {
        if (!IsHash(revision, 40)) throw new InvalidDataException("ModPatch resources require an immutable source revision.");
        // Match the definition syntax ModPatch accepts, then emit ordinary JSON after pinning.
        if (text.StartsWith('\uFEFF')) text = text[1..];
        document = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
            { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })?.AsObject()
            ?? throw new InvalidDataException("Missing pattern manifest.");
        if (document["versionRanges"] is not JsonArray ranges || ranges.Count == 0)
            throw new InvalidDataException("The pattern manifest has no patch targets.");
        bool hasPatterns = false;
        foreach (var node in ranges)
        {
            var profile = node?.AsObject() ?? throw new InvalidDataException("Invalid pattern target.");
            // The canonical manifest also contains Mono profiles. Preserve their order
            // and contents: ModPatch reports indices into this complete manifest.
            if (profile["backend"] is JsonValue backend && backend.TryGetValue<string>(out var backendName) &&
                backendName.Equals("mono", StringComparison.OrdinalIgnoreCase)) continue;
            string launcher = LauncherPath(profile["cleanLauncherPath"]?.GetValue<string>() ?? "");
            // The fork retains upstream launcher paths in its source manifest. Resolve assets
            // from the same fork revision as the feed; never follow mutable embedded URLs.
            profile["cleanLauncherUrl"] = $"https://raw.githubusercontent.com/{Repository}/{revision}/Shared_Files/{launcher}";
            if (profile["methods"]?["patchMethods"] is not JsonArray patches || patches.Count == 0)
                throw new InvalidDataException("A pattern target has no patches.");
            foreach (var patchNode in patches)
            {
                if (patchNode is not JsonObject patch ||
                    patch["name"] is not JsonValue name || !name.TryGetValue<string>(out var methodName) || string.IsNullOrWhiteSpace(methodName) ||
                    patch["patchData"] is not JsonValue data || !data.TryGetValue<string>(out var patchData) || string.IsNullOrWhiteSpace(patchData))
                    throw new InvalidDataException("A patch target has an invalid patch entry.");
                if (patch["patchPattern"] != null)
                {
                    if (patch["patchPattern"] is not JsonValue pattern || !pattern.TryGetValue<string>(out var bytes) || string.IsNullOrWhiteSpace(bytes))
                        throw new InvalidDataException("A patch target has an invalid byte pattern.");
                    hasPatterns = true;
                }
            }
        }
        return hasPatterns;
    }

    private static bool IsHash(string? value, int length) => value?.Length == length && value.All(Uri.IsHexDigit);
}
