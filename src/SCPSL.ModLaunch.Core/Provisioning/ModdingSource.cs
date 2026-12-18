using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace SCPSL.ModLaunch.Core.Provisioning;

internal sealed record ModdingRelease(string? Tag, string ArchiveSha256, DateTimeOffset? PublishedAt = null);

// Keep the verified ZIP open until both ModPatch and the runtime installer have consumed it.
internal sealed class ModdingPackage : IDisposable
{
    internal const string Player = "SCPSL.exe";
    private readonly ZipArchive archive;
    private readonly Dictionary<string, ZipArchiveEntry> files;
    internal ModdingRelease Release { get; }
    internal string PlayerSha256 { get; }
    internal IEnumerable<string> RuntimePaths => files.Keys.Where(path => path != Player);

    internal ModdingPackage(string path, ModdingRelease release)
    {
        var stream = File.OpenRead(path);
        try
        {
            if (!FileOps.HashEquals(FileOps.Hash(stream), release.ArchiveSha256))
                throw new InvalidDataException("SCPSL.Modding ZIP digest mismatch.");
            stream.Position = 0;
            archive = new ZipArchive(stream, ZipArchiveMode.Read);
            files = ArtifactCache.ValidateArchive(archive, Path.GetDirectoryName(path)!)
                .ToDictionary(entry => entry.Relative, entry => entry.Entry, StringComparer.Ordinal);
            foreach (string name in files.Keys)
                if (name != Player && !RuntimeInstallation.IsDistributionPath(name))
                    throw new InvalidDataException($"Unexpected SCPSL.Modding ZIP entry: {name}.");
            foreach (string name in RuntimeInstallation.RequiredDistributionPaths.Append(Player))
                if (!files.TryGetValue(name, out var file) || file.Length == 0)
                    throw new InvalidDataException($"Missing or empty SCPSL.Modding ZIP entry: {name}.");
            // Reject unusable players before promoting a release to the offline cache.
            var player = files[Player];
            if (player.Length > 128 * 1024 * 1024) throw new InvalidDataException("The player exceeds the staging size limit.");
            using var image = new MemoryStream((int)player.Length);
            using (var input = player.Open()) input.CopyTo(image);
            if (image.Length != player.Length) throw new InvalidDataException("Incomplete SCPSL.exe ZIP entry.");
            image.Position = 0;
            PlayerSha256 = VerifyPlayer(image);
            Release = release;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static string VerifyPlayer(Stream stream)
    {
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        var header = pe.PEHeaders.CoffHeader;
        if (header.Machine != Machine.Amd64 || pe.PEHeaders.PEHeader?.Subsystem != Subsystem.WindowsGui ||
            !header.Characteristics.HasFlag(Characteristics.ExecutableImage) || header.Characteristics.HasFlag(Characteristics.Dll))
            throw new InvalidDataException("The player must be a Windows x64 GUI executable.");
        stream.Position = 0;
        return FileOps.Hash(stream);
    }

    internal string StagePlayer(string stage)
    {
        var player = Extract(stage, Player);
        if (!FileOps.HashEquals(player.Sha256, PlayerSha256))
            throw new InvalidDataException("The staged SCPSL.exe differs from the verified distribution.");
        return FileOps.SafePath(stage, Player);
    }

    internal PreparedFile[] StageRuntime(string stage) => RuntimePaths.Select(path => Extract(stage, path)).ToArray();

    private PreparedFile Extract(string stage, string name)
    {
        string path = FileOps.SafePath(stage, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        files[name].ExtractToFile(path);
        if (new FileInfo(path).Length != files[name].Length)
            throw new InvalidDataException($"Incomplete ZIP entry: {name}.");
        return new PreparedFile(name, FileOps.Hash(path));
    }

    public void Dispose() => archive.Dispose();
}

internal sealed class ModdingSource(string cache, ArtifactCache artifacts, Func<string, Stream?> embedded, Action<string> log)
{
    internal const string Archive = "SCPSL.Modding.win-x64.zip";
    private const string Repository = "AnomalyLabsIO/SCPSL.Modding";
    private const string DirectoryName = "tools/SCPSL.Modding";
    private string Current => FileOps.SafePath(cache, DirectoryName + "/release.json");

    internal async Task<ModdingPackage> ResolveAsync(ModdingRelease? pending, bool checkUpdates, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (pending != null)
        {
            log("Resuming the interrupted SCPSL.Modding installation.");
            return await OpenAsync(pending, checkUpdates, ct);
        }

        ModdingRelease? cached = null;
        if (File.Exists(Current))
        {
            try { cached = FileOps.ReadJson<ModdingRelease>(Current); }
            catch (Exception ex) when (Unavailable(ex, ct)) { log($"Ignoring unreadable release metadata: {ex.Message}"); }
        }

        if (checkUpdates)
        {
            try
            {
                var latest = await LatestAsync(ct);
                if (latest != null && !(latest.PublishedAt < cached?.PublishedAt))
                {
                    var package = await OpenAsync(latest, true, ct);
                    try
                    {
                        if (cached != latest) FileOps.WriteJson(Current, latest);
                        return package;
                    }
                    catch { package.Dispose(); throw; }
                }
            }
            catch (Exception ex) when (Unavailable(ex, ct))
            {
                log($"SCPSL.Modding update unavailable, using local files: {ex.Message}");
            }
        }

        if (cached != null)
        {
            try { return await OpenAsync(cached, false, ct); }
            catch (Exception ex) when (Unavailable(ex, ct)) { log($"Cached release unavailable: {ex.Message}"); }
        }

        using var checksum = embedded(Archive + ".sha256") ?? throw new InvalidDataException("Missing SCPSL.Modding checksum.");
        using var reader = new StreamReader(checksum);
        return await OpenAsync(new ModdingRelease(null, ParseChecksum(reader.ReadToEnd())), false, ct);
    }

    private async Task<ModdingPackage> OpenAsync(ModdingRelease release, bool allowDownload, CancellationToken ct)
    {
        if (!ArtifactCache.IsHash(release.ArchiveSha256)) throw new InvalidDataException("Invalid SCPSL.Modding release identity.");
        string digest = release.ArchiveSha256.ToUpperInvariant();
        string path = FileOps.SafePath(cache, $"{DirectoryName}/{digest}.zip");
        if (release.Tag == null)
        {
            if (!ArtifactCache.Matches(path, digest))
            {
                using var resource = embedded(Archive) ?? throw new InvalidDataException("Missing bundled SCPSL.Modding ZIP.");
                if (File.Exists(path)) File.Move(path, path + ".invalid-" + Guid.NewGuid().ToString("N"));
                PersistentTools.WriteResource(path, resource, digest);
            }
        }
        else if (allowDownload && !ArtifactCache.Matches(path, digest))
            await artifacts.DownloadAsync(AssetUrl(release.Tag, Archive), path, digest, false, ct);
        var package = new ModdingPackage(path, release);
        log($"Using SCPSL.Modding {release.Tag ?? "bundle"} ({digest[..12]}).");
        return package;
    }

    private async Task<ModdingRelease?> LatestAsync(CancellationToken ct)
    {
        using var response = JsonDocument.Parse(await artifacts.GetTextAsync(
            $"https://api.github.com/repos/{Repository}/releases/latest", ct));
        var release = response.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;
        string tag = release.GetProperty("tag_name").GetString() ?? "";
        ValidateTag(tag);
        var assets = release.GetProperty("assets").EnumerateArray().ToArray();
        var asset = assets.Single(a => a.GetProperty("name").GetString() == Archive);
        string? digest = asset.TryGetProperty("digest", out var hash) ? hash.GetString() : null;
        if (digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true)
            digest = digest[7..];
        else digest = null;
        if (assets.Any(a => a.GetProperty("name").GetString() == Archive + ".sha256"))
        {
            string checksum = ParseChecksum(await artifacts.GetTextAsync(AssetUrl(tag, Archive + ".sha256"), ct));
            if (digest != null && !FileOps.HashEquals(digest, checksum))
                throw new InvalidDataException("GitHub and the SCPSL.Modding checksum disagree.");
            digest = checksum;
        }
        if (!ArtifactCache.IsHash(digest)) throw new InvalidDataException("Missing SCPSL.Modding release digest.");
        DateTimeOffset? published = release.TryGetProperty("published_at", out var date) ? date.GetDateTimeOffset() : null;
        return new ModdingRelease(tag, digest!.ToUpperInvariant(), published);
    }

    private static void ValidateTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag) || tag is "." or ".." || tag.Contains('/') || tag.Contains('\\'))
            throw new InvalidDataException("Invalid GitHub release tag.");
    }

    private static string AssetUrl(string tag, string name)
    {
        ValidateTag(tag);
        return $"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(tag)}/{name}";
    }

    private static string ParseChecksum(string text)
    {
        string[] parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 2 || !ArtifactCache.IsHash(parts[0]) ||
            parts.Length == 2 && parts[1].TrimStart('*') != Archive)
            throw new InvalidDataException("Invalid SCPSL.Modding SHA-256 sidecar.");
        return parts[0].ToUpperInvariant();
    }

    private static bool Unavailable(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested &&
        ex is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException or JsonException
            or KeyNotFoundException or InvalidOperationException or OperationCanceledException or FormatException or OverflowException or BadImageFormatException;
}
