using System.Text.Json;

namespace SCPSL.ModLaunch.Core;

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
}

public sealed record FileIdentity(string RelativePath, string? Sha256);
public sealed record PreparedFile(string RelativePath, string Sha256, string? SourcePath = null);
public sealed record PatchAttempt(string Method, string Status, string? Detail = null);

public static class GameFileContract
{
    public const string BundleVersionPath = "SCPSL_Data/globalgamemanagers";
    public const string BundleVersionPatchName = "PlayerSettings.bundleVersion";
    public const string BootConfigPath = "SCPSL_Data/boot.config";
    private static readonly System.Text.RegularExpressions.Regex DirectStorageSetting = new(
        @"(?m)^((?:\A\xEF\xBB\xBF)?[ \t]*enable-directstorage[ \t]*=[ \t]*)[^ \t\r\n#;]*");

    internal static byte[] DisableDirectStorage(byte[] original) => System.Text.Encoding.Latin1.GetBytes(
        DirectStorageSetting.Replace(System.Text.Encoding.Latin1.GetString(original), "${1}False"));

    // Upstream Cpp2IL reads the file directly. Only the four-byte version field may differ.
    internal static bool VerifyMetadata(string root, string backup, string originalHash, int version)
    {
        byte[] original = File.ReadAllBytes(backup);
        if (original.Length < 8 || !FileOps.HashEquals(Provisioning.PersistentTools.Hash(original), originalHash))
            throw new InvalidDataException("The original metadata changed during Patch.");
        var word = original.AsSpan(4, 4);
        bool changed = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(word) != version;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(word, version);
        if (!FileOps.HashEquals(Provisioning.PersistentTools.Hash(original),
            FileOps.Hash(FileOps.SafePath(root, SessionTransaction.RuntimeMetadataPath))))
            throw new InvalidDataException("ModPatch did not produce the expected metadata header or changed other metadata bytes.");
        return changed;
    }
}

/// <summary>Verified ModPatch output identity; ModLaunch does not parse or edit Unity settings.</summary>
public sealed record BundleVersionCorrection(string Before, string After, string Status, string Sha256)
{
    // Match ModPatch's three decimal byte fields and minimum supported major.
    private static bool Supported(string? value) =>
        Version.TryParse(value, out var v) && v.Major is >= 10 and <= 255 && v.Minor <= 255 &&
        v.Build is >= 0 and <= 255 && v.Revision < 0 &&
        value.Split('.').All(part => part.Length is >= 1 and <= 3 && part.All(c => c is >= '0' and <= '9'));

    public bool Matches(string gameVersion, string sha256) =>
        Supported(Before) && Supported(gameVersion) &&
        After == gameVersion && Status == (Before == After ? "already-correct" : "applied") &&
        Sha256 is { Length: 64 } && Sha256.All(Uri.IsHexDigit) &&
        string.Equals(Sha256, sha256, StringComparison.OrdinalIgnoreCase);
}

public sealed class PatchResult
{
    public int SchemaVersion { get; set; } = 1;
    public string AdapterVersion { get; set; } = "0.3.0";
    public string GameVersion { get; set; } = "";
    public string UnityVersion { get; set; } = "";
    public string PatchRevision { get; set; } = "";
    public int MetadataVersion { get; set; }
    public List<PatchAttempt> Patches { get; set; } = [];
    public List<PreparedFile> Files { get; set; } = [];
    public BundleVersionCorrection? BundleVersion { get; set; }
}

public sealed class PreparedSession
{
    // Missing on old manifests: they must be prepared again rather than mistaken for layout 2.
    public int LayoutVersion { get; set; }
    public string PreparedDirectory { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public string GameVersion { get; set; } = "";
    public string UnityVersion { get; set; } = "";
    public string DotnetRoot { get; set; } = "";
    public string AdapterDirectory { get; set; } = "";
    public string? PatchEngine { get; set; }
    public string? AdapterFingerprint { get; set; }
    public bool SkipMelonLoader { get; set; }
    public string MelonLoaderArchive { get; set; } = "";
    public string BootstrapHash { get; set; } = "";
    // Optional launch-only native bootstrap selection; never persisted in preparation manifests.
    [System.Text.Json.Serialization.JsonIgnore]
    internal byte[]? BootstrapArchiveContents { get; set; }
    public string? BootstrapArchive { get; set; }
    public string? BootstrapArchiveSha256 { get; set; }
    public List<FileIdentity> Inputs { get; set; } = [];
    public List<PreparedFile> Files { get; set; } = [];
    public List<PreparedFile> RuntimeFiles { get; set; } = [];
    public BundleVersionCorrection? BundleVersion { get; set; }
}

internal sealed record LauncherDistribution(bool Development)
{
    internal const string FileName = "distribution.json";
}

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
public enum LoaderMode { Standalone, Upstream }

public enum UpdatePolicy { Repair, Update, Offline }

public sealed class ModLaunchSettings
{
    public string MelonLoaderVersion { get; set; } = "0.7.3";
    public string AdapterRepository { get; set; } = "AnomalyLabsIO/SCPSL-ModLaunch";
    // Kept for settings files shared with older launchers. Each invocation now selects its own policy.
    public bool CheckForUpdates { get; set; } = true;
    public LoaderMode LoaderMode { get; set; } = LoaderMode.Standalone;
    public bool EnableFastResources { get; set; } = true;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CopySource { get; set; }

    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? OtherSettings { get; set; }

    public static ModLaunchSettings Load(string root)
    {
        string path = FileOps.SafePath(root, ".modlaunch/settings.json");
        if (File.Exists(path))
        {
            var settings = FileOps.ReadJson<ModLaunchSettings>(path);
            if (!Enum.IsDefined(settings.LoaderMode)) throw new InvalidDataException("Unknown MelonLoader selection.");
            return settings;
        }
        // Do not immediately replace local development builds with public snapshots.
        string distribution = FileOps.SafePath(root, ".modlaunch/" + LauncherDistribution.FileName);
        return new ModLaunchSettings
        {
            CheckForUpdates = !File.Exists(distribution) || !FileOps.ReadJson<LauncherDistribution>(distribution).Development
        };
    }

    public void Save(string root) => FileOps.WriteJson(FileOps.SafePath(root, ".modlaunch/settings.json"), this);
}
