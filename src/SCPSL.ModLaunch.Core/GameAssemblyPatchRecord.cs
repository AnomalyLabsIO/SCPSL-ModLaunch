using System.Text.Json;
using SCPSL.ModPatch.Format;

namespace SCPSL.ModLaunch.Core;

/// <summary>The validated schema-v1 ModPatch record in a GameAssembly PE resource.</summary>
internal sealed record GameAssemblyPatchRecord(string BaseDllSha256, string ModPatchVersion, string PatchInfoSha256,
    string Profile, string? GameVersion, string? GameBuildType, string? UnityVersion, int MetadataVersion,
    IReadOnlyDictionary<int, string> ConfiguredPatches, IReadOnlyList<GameAssemblyPatchRecord.VersionWrite> VersionWrites)
{
    internal sealed record VersionWrite(string Method, string Source, int FileOffset, byte Before, byte After);

    internal bool HasConfiguredPatches => ConfiguredPatches.Count != 0;

    internal static GameAssemblyPatchRecord? Read(string path)
    {
        FileOps.RejectLink(path);
        using var file = File.OpenRead(path);
        try
        {
            byte[]? payload = ModPatchResourceReader.ReadPayload(file);
            if (payload == null) return null;
            using var document = JsonDocument.Parse(payload);
            return Parse(document.RootElement, file);
        }
        catch (Exception ex) when (ex is JsonException or BadImageFormatException or InvalidDataException or
            ArgumentException or OverflowException)
        {
            throw new InvalidDataException($"Unable to validate the ModPatch resource in {path}: {ex.Message}", ex);
        }
    }

    private static GameAssemblyPatchRecord Parse(JsonElement record, Stream file)
    {
        if (Integer(record, "schemaVersion") != 1)
            throw new InvalidDataException("Unsupported GameAssembly patch record schema.");

        int metadataVersion = Integer(record, "metadataVersion");
        if (metadataVersion <= 0) throw Invalid("metadataVersion");

        var configured = new Dictionary<int, string>();
        var versionWrites = new List<VersionWrite>();
        var methods = new HashSet<string>(StringComparer.Ordinal);
        var offsets = new HashSet<int>();
        foreach (var group in Array(record, "patches").EnumerateArray())
        {
            string method = String(group, "method");
            if (!methods.Add(method)) throw Invalid("duplicate patch method");
            var writes = Array(group, "writes");
            if (writes.GetArrayLength() == 0) throw Invalid("empty method writes");
            foreach (var write in writes.EnumerateArray())
            {
                if (Property(write, "verified").ValueKind != JsonValueKind.True) throw Invalid("verified");
                if (write.TryGetProperty("patchMethodIndex", out _))
                {
                    int index = Integer(write, "patchMethodIndex");
                    if (index < 0 || !configured.TryAdd(index, method) || write.TryGetProperty("source", out _) ||
                        write.TryGetProperty("fileOffset", out _) || write.TryGetProperty("beforeHex", out _) ||
                        write.TryGetProperty("afterHex", out _))
                        throw Invalid("configured patch write");
                    continue;
                }

                string source = String(write, "source");
                int offset = Integer(write, "fileOffset");
                byte before = HexByte(write, "beforeHex");
                byte after = HexByte(write, "afterHex");
                if (source is not ("gameVersionEdit" or "buildTypeOverride") || offset < 0 || offset >= file.Length ||
                    !offsets.Add(offset))
                    throw Invalid("version patch write");
                file.Position = offset;
                if (file.ReadByte() != after)
                    throw new InvalidDataException($"Recorded ModPatch write at file offset {offset} disagrees with GameAssembly.dll.");
                versionWrites.Add(new VersionWrite(method, source, offset, before, after));
            }
        }

        return new GameAssemblyPatchRecord(Hash(record, "baseDllSha256"), String(record, "modPatchVersion"),
            Hash(record, "patchInfoSha256"), String(record, "profile"), NullableString(record, "gameVersion"),
            NullableString(record, "gameBuildType"), NullableString(record, "unityVersion"), metadataVersion,
            configured, versionWrites);
    }

    private static JsonElement Property(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : throw Invalid(name);

    private static string String(JsonElement parent, string name) => NullableString(parent, name) ?? throw Invalid(name);

    private static string? NullableString(JsonElement parent, string name)
    {
        var value = Property(parent, name);
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)) return text;
        throw Invalid(name);
    }

    private static int Integer(JsonElement parent, string name)
    {
        var value = Property(parent, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int result) ? result : throw Invalid(name);
    }

    private static JsonElement Array(JsonElement parent, string name)
    {
        var value = Property(parent, name);
        return value.ValueKind == JsonValueKind.Array ? value : throw Invalid(name);
    }

    private static string Hash(JsonElement parent, string name)
    {
        string value = String(parent, name);
        return value.Length == 64 && value.All(Uri.IsHexDigit) ? value : throw Invalid(name);
    }

    private static byte HexByte(JsonElement parent, string name)
    {
        string value = String(parent, name);
        return value.Length == 2 && value.All(Uri.IsHexDigit) ? Convert.FromHexString(value)[0] : throw Invalid(name);
    }

    private static InvalidDataException Invalid(string field) => new($"Invalid GameAssembly patch record field {field}.");
}
