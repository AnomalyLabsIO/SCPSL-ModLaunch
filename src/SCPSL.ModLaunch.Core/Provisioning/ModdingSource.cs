using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace SCPSL.ModLaunch.Core.Provisioning;

internal sealed record ModdingRelease(string? Tag, string ArchiveSha256, DateTimeOffset? PublishedAt = null);

internal sealed record RuntimeRelease(ModdingRelease? Modding, ModdingRelease MelonLoader,
    LoaderMode Mode = LoaderMode.Standalone, string? PatchFingerprint = null, ModdingRelease? Compatibility = null)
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
        return pending is { MelonLoader: not null } && Enum.IsDefined(pending.Mode) &&
            (pending.Mode == LoaderMode.Upstream) == (pending.Modding == null) &&
            (pending.Compatibility == null || pending.Mode == LoaderMode.Upstream &&
                pending.Compatibility.Tag == ModdingSource.Loader.Tag && ArtifactCache.IsHash(pending.Compatibility.ArchiveSha256)) &&
            (pending.PatchFingerprint == null || ArtifactCache.IsHash(pending.PatchFingerprint)) ? pending :
            throw new InvalidDataException("Incomplete pending runtime installation.");
    }
}

// Online installs and extracted distributions use the same verified files. Recheck
// the recorded hash when staging so concurrent changes cannot enter the game.
internal sealed class ModdingPackage
{
    internal const string Player = "SCPSL.exe";
    internal const string ProxyPayload = "winhttp.dll.bin";
    internal PreparedFile? Proxy => files.GetValueOrDefault(ProxyPayload);
    internal string ProxySource => FileOps.SafePath(directory, ProxyPayload);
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
            if (!(asset == ModdingSource.Upstream && name == ProxyPayload) && !Include(asset, name))
                throw new InvalidDataException($"Unexpected {asset} file: {name}.");
        if (asset == ModdingSource.Upstream)
        {
            Require(ProxyPayload);
            foreach (string name in RuntimeInstallation.UpstreamLoaderPaths) Require(name);
            return;
        }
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
        bool loader = asset is ModdingSource.Standalone or ModdingSource.Upstream;
        if (asset == ModdingSource.Upstream && (name.Equals(RuntimeInstallation.Bootstrap, StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("MelonLoader/Dependencies/CompatibilityLayers/Northwood_SCPSL_Il2Cpp.", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"Unexpected standalone component in the upstream loader: {name}.");
        if (loader && IsUnusedLoaderFile(name)) return false;
        bool allowed = name is Player or FastResources.Executable
            ? !loader : asset != ModdingSource.Minimal && RuntimeInstallation.IsDistributionPath(name);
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

    internal PreparedFile StageCompatibilityLayer(string stage) => Extract(stage, RuntimeInstallation.CompatibilityLayer);

    // Older bundles have the same filename but enable standalone hooks under the proxy.
    internal void RequireUpstreamCompatibility()
    {
        using var stream = File.OpenRead(FileOps.SafePath(directory, RuntimeInstallation.CompatibilityLayer));
        using var pe = new PEReader(stream);
        if (!pe.HasMetadata || ModAssemblyMetadata.ReadAssemblyMetadata(pe.GetMetadataReader(), "SCPSL.GameVersion") != "GameCore.Version")
            throw new InvalidDataException("This SCP:SL layer predates upstream support. Update the standalone MelonLoader bundle.");
    }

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
    internal const string Upstream = "MelonLoader.x64.zip";
    internal static readonly Feed Snapshot = new("AnomalyLabsIO/SCPSL.Modding", "snapshot-latest", Minimal);
    internal static readonly Feed Loader = new("AnomalyLabsIO/MelonLoader", "standalone-latest", Standalone);
    internal static readonly Feed Official = new("LavaGang/MelonLoader", null, Upstream);
    internal static readonly ModdingRelease Baseline = new("v0.7.5", "D9907A43F57B8301E5564273E06C143B2ACFF10DF1DFA3722F07EF7AD628E9FC");

    internal sealed record Feed(string Repository, string? Tag, string Asset)
    {
        internal string Project => Repository.Split('/')[1];
        internal string Metadata => $"tools/{Project}/{Tag ?? "upstream"}.json";
        internal string Api => $"https://api.github.com/repos/{Repository}/releases/" + (Tag == null ? "latest" : "tags/" + Tag);
        internal bool Accepts(string? tag) => Tag != null ? tag == Tag :
            LauncherUpdater.TryReleaseVersion(tag, out var version) && version >= new Version(0, 7, 5);
        internal bool IsOlder(ModdingRelease incoming, ModdingRelease? installed) => Tag == null
            ? LauncherUpdater.TryReleaseVersion(installed?.Tag, out var current) &&
                LauncherUpdater.TryReleaseVersion(incoming.Tag, out var next) && next < current
            : incoming.PublishedAt < installed?.PublishedAt;
    }

    internal Task<ModdingPackage> ResolveAsync(ModdingRelease? pending, bool checkUpdates, CancellationToken ct) =>
        ResolveAsync(Snapshot, pending, checkUpdates ? UpdatePolicy.Update : UpdatePolicy.Offline, ct);

    internal Task<ModdingPackage> ResolveLoaderAsync(ModdingRelease? pending, bool checkUpdates, CancellationToken ct) =>
        ResolveAsync(Loader, pending, checkUpdates ? UpdatePolicy.Update : UpdatePolicy.Offline, ct);

    internal async Task<ModdingPackage> ResolveAsync(Feed feed, ModdingRelease? pending, UpdatePolicy policy, CancellationToken ct,
        bool forUpstreamLayer = false)
    {
        ct.ThrowIfCancellationRequested();
        async Task<ModdingPackage> OpenSelectedAsync(ModdingRelease selected, bool download)
        {
            var package = await OpenAsync(feed, selected, download, ct);
            if (forUpstreamLayer) package.RequireUpstreamCompatibility();
            return package;
        }

        if (pending != null)
        {
            log($"Resuming the interrupted {feed.Repository} installation.");
            if (feed.Accepts(pending.Tag)) return await OpenSelectedAsync(pending, policy != UpdatePolicy.Offline);
            if (feed == Official || forUpstreamLayer) throw new InvalidDataException("Invalid pending upstream version.");
            return await OpenAsync(null, pending, policy != UpdatePolicy.Offline, ct);
        }

        var cached = CachedRelease(feed, ct);
        Exception? failure = null;
        if (policy == UpdatePolicy.Update)
        {
            try
            {
                var latest = await LatestAsync(feed, cached, ct);
                if (!feed.IsOlder(latest, cached))
                {
                    var package = await OpenSelectedAsync(latest, true);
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
            try { return await OpenSelectedAsync(cached, false); }
            catch (Exception ex) when (Unavailable(ex, ct))
            {
                failure ??= ex;
                log($"Cached {feed.Project} unavailable: {ex.Message}");
            }
        }

        if (feed == Official)
        {
            if (policy == UpdatePolicy.Offline) throw Missing();
            // Plain Launch only repairs the selected tag. A newer stable tag requires an explicit update.
            var selected = cached ?? Baseline;
            var package = await OpenAsync(feed, selected, true, ct);
            FileOps.WriteJson(FileOps.SafePath(cache, feed.Metadata), selected);
            return package;
        }

        // A legacy Full package cannot supply the version-only upstream layer.
        if (forUpstreamLayer)
        {
            if (policy == UpdatePolicy.Repair)
                return await ResolveAsync(feed, null, UpdatePolicy.Update, ct, forUpstreamLayer: true);
            throw new IOException("Upstream requires an updated SCP:SL compatibility layer from the standalone MelonLoader bundle. " +
                "Connect to the internet or extract a current ModLaunch ZIP.", failure);
        }

        // Either standalone component can fall back to a previous verified Full package.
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
        if (policy == UpdatePolicy.Repair)
            return await ResolveAsync(feed, null, UpdatePolicy.Update, ct);
        throw Missing();

        IOException Missing() => new($"No verified {feed.Repository} package is available. Connect to the internet or extract the complete SCPSL-ModLaunch ZIP.", failure);
    }

    internal ModdingRelease? CachedRelease(Feed feed, CancellationToken ct)
    {
        var release = ReadCached(feed.Metadata, ct);
        return release != null && feed.Accepts(release.Tag) && ValidDigest(feed, release) ? release : null;
    }

    private static bool ValidDigest(Feed? feed, ModdingRelease release) =>
        ArtifactCache.IsHash(release.ArchiveSha256) && (feed != Official || release.Tag != Baseline.Tag ||
            FileOps.HashEquals(release.ArchiveSha256, Baseline.ArchiveSha256));

    internal bool IsCached(Feed feed, ModdingRelease release)
    {
        string digest = release.ArchiveSha256.ToUpperInvariant();
        string directory = FileOps.SafePath(cache, $"tools/{feed.Project}/{digest[..16]}");
        return ArtifactCache.VerifiedInventory(directory, digest) != null ||
            ArtifactCache.Matches(FileOps.SafePath(cache, $"tools/{feed.Project}/{digest}.zip"), digest);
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
        if (!ValidDigest(feed, release))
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
                await artifacts.DownloadAsync(AssetUrl(feed?.Repository ?? Snapshot.Repository, release.Tag!, asset), zip, digest, false, ct);
            // Never put a loadable proxy under .modlaunch, even in a partially extracted cache.
            ArtifactCache.ExtractVerified(zip, directory, digest,
                name => feed == Official && name == GameFileBackup.ProxyPath || ModdingPackage.Include(asset, name),
                name => name == GameFileBackup.ProxyPath ? ModdingPackage.ProxyPayload : name);
            files = ArtifactCache.VerifiedInventory(directory, digest) ??
                throw new InvalidDataException($"Failed to verify the extracted {project} files.");
            if (download) File.Delete(zip);
        }
        var package = new ModdingPackage(directory, release, asset, files);
        log($"Using {feed?.Repository ?? Snapshot.Repository} {release.Tag ?? "legacy"} ({digest[..12]}).");
        return package;
    }

    internal async Task<ModdingRelease> LatestAsync(Feed feed, ModdingRelease? cached, CancellationToken ct, bool probe = false)
    {
        using var response = JsonDocument.Parse(await artifacts.GetTextAsync(feed.Api, ct));
        var release = response.RootElement;
        string tag = release.GetProperty("tag_name").GetString() ?? "";
        if (release.GetProperty("draft").GetBoolean() || !feed.Accepts(tag) ||
            feed == Official && release.GetProperty("prerelease").GetBoolean())
            throw new InvalidDataException($"Unexpected {feed.Repository} release.");
        var assets = release.GetProperty("assets").EnumerateArray().ToArray();
        var asset = assets.Single(a => a.GetProperty("name").GetString() == feed.Asset);
        string digest = probe ? ArtifactCache.ApiDigest(asset) ?? throw new InvalidDataException($"Missing {feed.Asset} release digest.") :
            await artifacts.ReleaseDigestAsync(asset, assets, AssetUrl(feed.Repository, tag, feed.Asset), ct, cached?.ArchiveSha256);
        // A rolling release keeps the same tag and publication date when its assets are replaced.
        DateTimeOffset? published = asset.TryGetProperty("updated_at", out var date) ||
            release.TryGetProperty("published_at", out date) ? date.GetDateTimeOffset() : null;
        var latest = new ModdingRelease(tag, digest, published);
        if (!ValidDigest(feed, latest)) throw new InvalidDataException("The official v0.7.5 digest changed.");
        return latest;
    }

    private static string AssetUrl(string repository, string tag, string name)
    {
        if (string.IsNullOrWhiteSpace(tag) || tag is "." or ".." || tag.Contains('/') || tag.Contains('\\'))
            throw new InvalidDataException("Invalid GitHub release tag.");
        return $"https://github.com/{repository}/releases/download/{Uri.EscapeDataString(tag)}/{name}";
    }

    private static bool Unavailable(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested &&
        ex is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException or JsonException
            or KeyNotFoundException or InvalidOperationException or OperationCanceledException or FormatException or OverflowException or BadImageFormatException;
}
