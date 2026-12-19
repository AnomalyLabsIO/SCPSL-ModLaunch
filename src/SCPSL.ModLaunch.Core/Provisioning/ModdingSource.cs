using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace SCPSL.ModLaunch.Core.Provisioning;

internal sealed record ModdingRelease(string? Tag, string ArchiveSha256, DateTimeOffset? PublishedAt = null);

internal sealed record RuntimeRelease(ModdingRelease Modding, ModdingRelease MelonLoader)
{
    internal static RuntimeRelease ReadPending(string path)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        // Older launchers pinned one Full ZIP for both components.
        if (json.RootElement.TryGetProperty("archiveSha256", out _))
        {
            var full = json.RootElement.Deserialize<ModdingRelease>(JsonDefaults.Options)!;
            return new(full, full);
        }
        var pending = json.RootElement.Deserialize<RuntimeRelease>(JsonDefaults.Options);
        return pending is { Modding: not null, MelonLoader: not null } ? pending :
            throw new InvalidDataException("Incomplete pending runtime installation.");
    }
}

// Online installs and extracted distributions use the same verified files. Recheck
// the recorded hash when staging so concurrent changes cannot enter the game.
internal sealed class ModdingPackage
{
    internal const string Player = "SCPSL.exe";
    private readonly string directory;
    private readonly Dictionary<string, PreparedFile> files;
    internal ModdingRelease Release { get; }
    private readonly string? playerSha256;
    internal string PlayerSha256 => playerSha256 ?? throw new InvalidOperationException("This package has no player.");
    internal IEnumerable<string> LoaderPaths => files.Keys.Where(path => path.StartsWith("MelonLoader/", StringComparison.Ordinal));

    internal ModdingPackage(string directory, ModdingRelease release, string asset, List<PreparedFile> inventory)
    {
        this.directory = directory;
        Release = release;
        files = inventory.ToDictionary(file => file.RelativePath, StringComparer.Ordinal);
        foreach (string name in files.Keys)
            if (!Include(asset, name)) throw new InvalidDataException($"Unexpected {asset} file: {name}.");
        if (asset != ModdingSource.Minimal)
            foreach (string name in RuntimeInstallation.RequiredLoaderPaths) Require(name);
        if (asset == ModdingSource.Standalone) return;
        Require(FastResources.Executable);
        using var player = File.OpenRead(Require(Player));
        if (player.Length > 128 * 1024 * 1024) throw new InvalidDataException("The player exceeds the staging size limit.");
        playerSha256 = VerifyPlayer(player);
        if (!FileOps.HashEquals(playerSha256, files[Player].Sha256))
            throw new InvalidDataException("SCPSL.exe changed during verification.");

        string Require(string name)
        {
            string path = FileOps.SafePath(directory, name);
            if (!files.ContainsKey(name) || new FileInfo(path).Length == 0)
                throw new InvalidDataException($"Missing or empty {asset} entry: {name}.");
            return path;
        }
    }

    internal static bool Include(string asset, string name)
    {
        if (asset == ModdingSource.Standalone && IsUnusedLoaderFile(name)) return false;
        bool allowed = name is Player or FastResources.Executable
            ? asset != ModdingSource.Standalone : asset != ModdingSource.Minimal && RuntimeInstallation.IsDistributionPath(name);
        if (!allowed) throw new InvalidDataException($"Unexpected {asset} entry: {name}.");
        return true;
    }

    // Match the Windows IL2CPP selection in SCPSL.Modding's package.ps1.
    private static bool IsUnusedLoaderFile(string path)
    {
        const string layers = "MelonLoader/Dependencies/CompatibilityLayers/";
        const string modules = "MelonLoader/Dependencies/SupportModules/";
        return path.StartsWith("MelonLoader/net35/", StringComparison.Ordinal) ||
            path.StartsWith("MelonLoader/net472/", StringComparison.Ordinal) ||
            path.StartsWith("MelonLoader/Dependencies/MonoBleedingEdgePatches/", StringComparison.Ordinal) ||
            path.StartsWith("MelonLoader/Dependencies/NetStandardPatches/", StringComparison.Ordinal) ||
            path.StartsWith(layers, StringComparison.Ordinal) && !path.StartsWith(layers + "Northwood_SCPSL_Il2Cpp.", StringComparison.Ordinal) ||
            path.StartsWith(modules, StringComparison.Ordinal) && !path.StartsWith(modules + "Il2Cpp.", StringComparison.Ordinal) ||
            path.StartsWith("MelonLoader/", StringComparison.Ordinal) &&
                (path.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase));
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

    internal PreparedFile[] StageLoader(string stage) => LoaderPaths.Select(path => Extract(stage, path)).ToArray();

    internal PreparedFile StageFastResources(string stage) => Extract(stage, FastResources.Executable);

    private PreparedFile Extract(string stage, string name)
    {
        var file = files[name];
        FileOps.CopyVerified(FileOps.SafePath(directory, name), FileOps.SafePath(stage, name), file.Sha256);
        return file;
    }
}

internal sealed class ModdingSource(string cache, ArtifactCache artifacts, Action<string> log)
{
    internal const string Archive = "SCPSL.Modding.win-x64.zip";
    internal const string Minimal = "SCPSL.Modding.Minimal.win-x64.zip";
    internal const string Standalone = "MelonLoader.win-x64.zip";
    private static readonly Feed Snapshot = new("SCPSL.Modding", "snapshot-latest", Minimal);
    private static readonly Feed Loader = new("MelonLoader", "standalone-latest", Standalone);

    private sealed record Feed(string Project, string Tag, string Asset)
    {
        internal string Metadata => $"tools/{Project}/{Tag}.json";
        internal string Api => $"https://api.github.com/repos/AnomalyLabsIO/{Project}/releases/tags/{Tag}";
    }

    internal Task<ModdingPackage> ResolveAsync(ModdingRelease? pending, bool checkUpdates, CancellationToken ct) =>
        ResolveAsync(Snapshot, pending, checkUpdates, ct);

    internal Task<ModdingPackage> ResolveLoaderAsync(ModdingRelease? pending, bool checkUpdates, CancellationToken ct) =>
        ResolveAsync(Loader, pending, checkUpdates, ct);

    private async Task<ModdingPackage> ResolveAsync(Feed feed, ModdingRelease? pending, bool checkUpdates, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (pending != null)
        {
            log($"Resuming the interrupted {feed.Project} installation.");
            return await OpenAsync(pending.Tag == feed.Tag ? feed : null, pending, checkUpdates, ct);
        }

        var cached = ReadCached(feed.Metadata, ct);
        if (cached?.Tag != feed.Tag) cached = null;
        Exception? failure = null;
        if (checkUpdates)
        {
            try
            {
                var latest = await LatestAsync(feed, cached, ct);
                if (!(latest.PublishedAt < cached?.PublishedAt))
                {
                    var package = await OpenAsync(feed, latest, true, ct);
                    if (cached != latest) FileOps.WriteJson(FileOps.SafePath(cache, feed.Metadata), latest);
                    return package;
                }
            }
            catch (Exception ex) when (Unavailable(ex, ct))
            {
                failure = ex;
                log($"{feed.Project} update unavailable: {ex.Message}");
            }
        }

        if (cached != null)
        {
            try { return await OpenAsync(feed, cached, false, ct); }
            catch (Exception ex) when (Unavailable(ex, ct))
            {
                failure ??= ex;
                log($"Cached {feed.Project} unavailable: {ex.Message}");
            }
        }

        // Either component can fall back to a previously verified Full package independently.
        var full = ReadCached("tools/SCPSL.Modding/release.json", ct);
        if (full != null)
        {
            try { return await OpenAsync(null, full, false, ct); }
            catch (Exception ex) when (Unavailable(ex, ct)) { log($"Cached Full package unavailable: {ex.Message}"); }
        }
        // Older offline launches cached the Full ZIP by digest without a release index.
        string ownerPath = FileOps.SafePath(cache, "runtime-owner.json");
        if (File.Exists(ownerPath))
        {
            var owner = FileOps.ReadJson<RuntimeOwnership>(ownerPath);
            string digest = feed == Loader ? owner.Fingerprint : owner.ModdingArchiveSha256 ?? owner.Fingerprint;
            if (ArtifactCache.IsHash(digest) && File.Exists(FileOps.SafePath(cache, $"tools/SCPSL.Modding/{digest}.zip")))
                return await OpenAsync(null, new ModdingRelease(null, digest), false, ct);
        }
        throw new IOException($"No verified {feed.Project} package is available. Enable updates with internet access or extract the complete SCPSL-ModLaunch ZIP.", failure);
    }

    private ModdingRelease? ReadCached(string relative, CancellationToken ct)
    {
        try
        {
            string path = FileOps.SafePath(cache, relative);
            return File.Exists(path) ? FileOps.ReadJson<ModdingRelease>(path) : null;
        }
        catch (Exception ex) when (Unavailable(ex, ct))
        {
            log($"Ignoring unreadable {relative}: {ex.Message}");
            return null;
        }
    }

    internal async Task ImportAsync(string zip, string digest, CancellationToken ct)
    {
        var feed = Path.GetFileName(zip) switch
        {
            Minimal => Snapshot,
            Standalone => Loader,
            _ => throw new InvalidDataException("Expected the SCPSL.Modding Minimal or MelonLoader standalone package.")
        };
        var release = new ModdingRelease(feed.Tag, digest);
        await OpenAsync(feed, release, false, ct, zip);
        FileOps.WriteJson(FileOps.SafePath(cache, feed.Metadata), release);
    }

    private async Task<ModdingPackage> OpenAsync(Feed? feed, ModdingRelease release, bool allowDownload, CancellationToken ct,
        string? localZip = null)
    {
        ct.ThrowIfCancellationRequested();
        string project = feed?.Project ?? Snapshot.Project;
        string asset = feed?.Asset ?? Archive;
        if (!ArtifactCache.IsHash(release.ArchiveSha256))
            throw new InvalidDataException($"Invalid {project} release identity.");
        string digest = release.ArchiveSha256.ToUpperInvariant();
        // Keep Explorer extraction paths short. The manifest always checks the entire digest.
        string directory = FileOps.SafePath(cache, $"tools/{project}/{digest[..16]}");
        var files = ArtifactCache.VerifiedInventory(directory, digest);
        if (files == null)
        {
            string zip = localZip ?? FileOps.SafePath(cache, $"tools/{project}/{digest}.zip");
            bool download = localZip == null && allowDownload && release.Tag != null && !ArtifactCache.Matches(zip, digest);
            if (download)
                await artifacts.DownloadAsync(AssetUrl(project, release.Tag!, asset), zip, digest, false, ct);
            ArtifactCache.ExtractVerified(zip, directory, digest, name => ModdingPackage.Include(asset, name));
            files = ArtifactCache.VerifiedInventory(directory, digest) ??
                throw new InvalidDataException($"Failed to verify the extracted {project} files.");
            if (download) File.Delete(zip);
        }
        var package = new ModdingPackage(directory, release, asset, files);
        log($"Using {project} {release.Tag ?? "legacy"} ({digest[..12]}).");
        return package;
    }

    private async Task<ModdingRelease> LatestAsync(Feed feed, ModdingRelease? cached, CancellationToken ct)
    {
        using var response = JsonDocument.Parse(await artifacts.GetTextAsync(feed.Api, ct));
        var release = response.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("tag_name").GetString() != feed.Tag)
            throw new InvalidDataException($"Expected the published {feed.Tag} release.");
        var assets = release.GetProperty("assets").EnumerateArray().ToArray();
        var asset = assets.Single(a => a.GetProperty("name").GetString() == feed.Asset);
        string digest = await artifacts.ReleaseDigestAsync(asset, assets, AssetUrl(feed.Project, feed.Tag, feed.Asset),
            ct, cached?.ArchiveSha256);
        // A rolling release keeps the same tag and publication date when its assets are replaced.
        DateTimeOffset? published = asset.TryGetProperty("updated_at", out var date) ||
            release.TryGetProperty("published_at", out date) ? date.GetDateTimeOffset() : null;
        return new ModdingRelease(feed.Tag, digest, published);
    }

    private static string AssetUrl(string project, string tag, string name)
    {
        if (string.IsNullOrWhiteSpace(tag) || tag is "." or ".." || tag.Contains('/') || tag.Contains('\\'))
            throw new InvalidDataException("Invalid GitHub release tag.");
        return $"https://github.com/AnomalyLabsIO/{project}/releases/download/{Uri.EscapeDataString(tag)}/{name}";
    }

    private static bool Unavailable(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested &&
        ex is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException or JsonException
            or KeyNotFoundException or InvalidOperationException or OperationCanceledException or FormatException or OverflowException or BadImageFormatException;
}
