using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SCPSL.ModLaunch.Core.Provisioning;

public sealed record MelonLoaderBuild(Version Version, long RunId, string ArchiveSha256, string ProxySha256);

internal sealed class MelonLoaderSource(string cache, HttpClient http, Action<string> log)
{
    private const string Api = "https://api.github.com/repos/LavaGang/MelonLoader";
    private const string Feed = Api + "/actions/workflows/5411546/runs?branch=alpha-development&event=push&status=success&page=1&per_page=5";
    private const string ArtifactName = "MelonLoader.Windows.x64.CI.Release";
    private const string CacheDirectory = "tools/MelonLoader";
    private const string MetadataDirectory = CacheDirectory + "/builds";
    private const string RuntimeConfig = "MelonLoader/net6/MelonLoader.runtimeconfig.json";
    internal const string RuntimeAssembly = "MelonLoader/net6/MelonLoader.dll";
    private const int MaximumPeBytes = 64 * 1024 * 1024;
    private const long MaximumConfigBytes = 1024 * 1024;

    internal static readonly MelonLoaderBuild LegacyBundleBuild = new(new Version(0, 7, 4, 2677), 45884226896,
        "BD8848421271E776DD9CAB588F1846ED1C15B329085CDC8C758A4D42E79D17CF",
        "09F02200AAF2C871C3C4B66D134A1D545E68DD68716B20A1CCF61674AA301981");

    internal static readonly MelonLoaderBuild LegacyPreviousBuild = new(new Version(0, 7, 4, 2673), 44177860575,
        "6B9517411A84A2C9DF7277C46A33AE1E10842CBF0F06AD7A51DBB4DE8762F920",
        "CAFCA9BBD0EAF75FD35009524F6E5C9676E4C6A10C7FB1A908B09A55D3592E26");

    private readonly ArtifactCache artifacts = new(http, log);

    internal static bool IsValid(MelonLoaderBuild? build) => build is { Version.Revision: > 0, RunId: >= 0 } &&
        ArtifactCache.IsHash(build.ArchiveSha256) && ArtifactCache.IsHash(build.ProxySha256);

    internal async Task<MelonLoaderBuild?> DownloadLatestAsync(int minBuildExclusive, CancellationToken ct)
    {
        string response = await artifacts.GetTextAsync(Feed, ct);
        var runs = JsonSerializer.Deserialize<WorkflowFeed>(response, JsonDefaults.Options)?.Runs ??
            throw new InvalidDataException("GitHub's MelonLoader alpha response is missing workflow runs.");

        foreach (var run in runs.Take(5).OfType<WorkflowRun>().OrderByDescending(run => run.Number))
        {
            ct.ThrowIfCancellationRequested();
            if (run.Id <= 0 || run.Number <= minBuildExclusive || run.Branch is not (null or "alpha-development") ||
                run.Event is not (null or "push") || run.Conclusion is not (null or "success") || ReadRunVersion(run) is not { } version)
                continue;

            string runId = run.Id.ToString(CultureInfo.InvariantCulture);
            try
            {
                string artifactResponse = await artifacts.GetTextAsync($"{Api}/actions/runs/{runId}/artifacts", ct);
                var matches = JsonSerializer.Deserialize<ArtifactListing>(artifactResponse, JsonDefaults.Options)?.Artifacts ??
                    throw new InvalidDataException($"GitHub's MelonLoader response is missing artifacts for run {runId}.");
                var artifact = matches.OfType<RemoteArtifact>()
                    .FirstOrDefault(item => item.Name == ArtifactName && item.Expired == false);
                if (artifact is null) continue;
                string digest = ReadDigest(artifact.Digest, runId);

                string archive = DownloadPath(version, digest);
                if (File.Exists(archive) && !ArtifactCache.Matches(archive, digest)) PreserveChangedFile(archive);
                await artifacts.DownloadAsync($"https://nightly.link/LavaGang/MelonLoader/actions/runs/{runId}/{ArtifactName}.zip",
                    archive, digest, sha512: false, ct);
                string proxyHash = InspectArchive(archive, version, parkProxy: true);
                var build = new MelonLoaderBuild(version, run.Id, digest, proxyHash);
                await ArtifactCache.WriteJsonAsync(MetadataPath(digest), build, ct);
                return build;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                log($"The MelonLoader artifact for {version} is no longer available.");
            }
        }
        return null;
    }

    internal MelonLoaderBuild? FindCached(int minimumBuild)
    {
        foreach (var build in ReadCachedBuilds().Where(build => build.Version.Revision >= minimumBuild)
                     .OrderByDescending(build => build.Version.Revision).ThenByDescending(build => build.RunId))
        {
            try
            {
                if (FindArchive(build) is not { } archive) continue;
                if (FileOps.HashEquals(InspectArchive(archive, build.Version, parkProxy: false), build.ProxySha256)) return build;
                log($"The cached MelonLoader {build.Version} proxy differs from its recorded identity.");
            }
            catch (Exception ex) when (IsCacheFailure(ex))
            {
                log($"Could not verify the cached MelonLoader {build.Version}: {ex.Message}");
            }
        }
        return null;
    }

    internal void Stage(MelonLoaderBuild build, string stage)
    {
        string archive = IsValid(build) && FindArchive(build) is { } path ? path :
            throw new InvalidDataException($"The verified MelonLoader {build.Version} ZIP is missing from the local cache.");
        string proxy = InspectArchive(archive, build.Version, parkProxy: true);
        if (!FileOps.HashEquals(proxy, build.ProxySha256) ||
            !FileOps.HashEquals(ArtifactCache.ExtractMelonRuntime(archive, stage, GameFileBackup.ProxyPath), build.ProxySha256) ||
            TryReadRuntimeVersion(FileOps.SafePath(stage, RuntimeAssembly)) != build.Version)
            throw new InvalidDataException($"The staged MelonLoader {build.Version} differs from its recorded identity.");
    }

    internal string ResolveProxy(string hash)
    {
        if (!ArtifactCache.IsHash(hash)) throw new InvalidDataException("The pending MelonLoader proxy hash is invalid.");
        string path = ProxyPath(hash);
        if (ArtifactCache.Matches(path, hash)) return path;

        foreach (var build in ReadCachedBuilds().Where(build => FileOps.HashEquals(hash, build.ProxySha256)))
        {
            try
            {
                if (FindArchive(build) is not { } archive) continue;
                if (FileOps.HashEquals(InspectArchive(archive, build.Version, parkProxy: true), hash)) return path;
            }
            catch (Exception ex) when (IsCacheFailure(ex))
            {
                log($"Could not recover the MelonLoader {build.Version} proxy from its cached ZIP: {ex.Message}");
            }
        }

        throw new InvalidDataException($"The pending MelonLoader proxy {hash} is unavailable in the local cache. Use Restore to recover the original files.");
    }

    internal static Version? TryReadRuntimeVersion(string path)
    {
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        return ReadRuntimeVersion(stream);
    }

    private string InspectArchive(string archivePath, Version version, bool parkProxy)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var entries = ArtifactCache.ValidateArchive(archive, cache)
            .ToDictionary(entry => entry.Relative, entry => entry.Entry, StringComparer.OrdinalIgnoreCase);
        foreach (string path in entries.Keys.Where(path => path.StartsWith("MelonLoader/", StringComparison.OrdinalIgnoreCase)))
        {
            if (!path.StartsWith("MelonLoader/", StringComparison.Ordinal))
                throw new InvalidDataException("The MelonLoader alpha ZIP has an unexpected runtime directory name.");
            if (ArtifactCache.IsMelonProxyName(path))
                throw new InvalidDataException("The MelonLoader archive contains an unexpected nested loader proxy.");
            if (RuntimeInstallation.IsMutable(path) || RuntimeInstallation.IsGeneratedAssembly(path))
                throw new InvalidDataException($"The MelonLoader alpha ZIP contains a generated or user-controlled file: {path}.");
        }
        foreach (string path in RuntimeInstallation.RequiredAlphaRuntimePaths)
        {
            if (path == RuntimeInstallation.BootstrapPluginPath) continue;
            if (!entries.TryGetValue(path, out var entry) || entry.Length == 0)
                throw new InvalidDataException($"The MelonLoader alpha ZIP is missing {path}.");
        }
        if (!entries.TryGetValue(GameFileBackup.ProxyPath, out var proxyEntry))
            throw new InvalidDataException("The MelonLoader alpha ZIP is missing its Windows x64 winhttp.dll.");

        using (var runtime = ReadEntry(entries[RuntimeAssembly], MaximumPeBytes))
            if (ReadRuntimeVersion(runtime) != version)
                throw new InvalidDataException($"The MelonLoader alpha ZIP does not contain MelonLoader {version}.");

        using (var stream = ReadEntry(entries[RuntimeConfig], MaximumConfigBytes))
        using (var json = JsonDocument.Parse(stream))
        {
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("runtimeOptions", out var options) ||
                options.ValueKind != JsonValueKind.Object ||
                !options.TryGetProperty("tfm", out var tfm) || tfm.ValueKind != JsonValueKind.String || tfm.GetString() != "net6.0")
                throw new InvalidDataException("The MelonLoader alpha ZIP does not target .NET 6.");
        }

        using var proxy = ReadEntry(proxyEntry, MaximumPeBytes);
        try
        {
            using var pe = new PEReader(proxy, PEStreamOptions.LeaveOpen);
            if (pe.PEHeaders.PEHeader is not { Magic: PEMagic.PE32Plus } ||
                pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 || !pe.PEHeaders.IsDll || pe.HasMetadata)
                throw new InvalidDataException("The MelonLoader alpha ZIP has an invalid Windows x64 proxy.");
        }
        catch (BadImageFormatException ex)
        {
            throw new InvalidDataException("The MelonLoader alpha ZIP has an invalid Windows x64 proxy.", ex);
        }
        proxy.Position = 0;
        string hash = FileOps.Hash(proxy);
        if (!parkProxy) return hash;

        string proxyPath = ProxyPath(hash);
        if (!ArtifactCache.Matches(proxyPath, hash))
        {
            if (File.Exists(proxyPath)) PreserveChangedFile(proxyPath);
            FileOps.WriteBytes(proxyPath, proxy.ToArray());
        }
        return hash;
    }

    private static MemoryStream ReadEntry(ZipArchiveEntry entry, long maximumBytes)
    {
        if (entry.Length == 0 || entry.Length > maximumBytes)
            throw new InvalidDataException($"Invalid file size in the MelonLoader ZIP: {entry.FullName}.");
        var contents = new MemoryStream((int)entry.Length);
        try
        {
            using var source = entry.Open();
            byte[] buffer = new byte[65536];
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (contents.Length + read > entry.Length) throw new InvalidDataException($"Incorrect file size in the MelonLoader ZIP: {entry.FullName}.");
                contents.Write(buffer, 0, read);
            }
            if (contents.Length != entry.Length) throw new InvalidDataException($"Incomplete file in the MelonLoader ZIP: {entry.FullName}.");
            contents.Position = 0;
            return contents;
        }
        catch
        {
            contents.Dispose();
            throw;
        }
    }

    private static Version? ReadRuntimeVersion(Stream stream)
    {
        try
        {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            if (!pe.HasMetadata) return null;
            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly) return null;
            var assembly = metadata.GetAssemblyDefinition();
            return metadata.GetString(assembly.Name) == "MelonLoader" ? assembly.Version : null;
        }
        catch (BadImageFormatException) { return null; }
    }

    private IEnumerable<MelonLoaderBuild> ReadCachedBuilds()
    {
        string directory = FileOps.SafePath(cache, MetadataDirectory);
        if (Directory.Exists(directory))
        {
            foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
            {
                MelonLoaderBuild? build = null;
                try
                {
                    FileOps.RejectLink(path);
                    build = FileOps.ReadJson<MelonLoaderBuild>(path);
                }
                catch (Exception ex) when (IsCacheFailure(ex)) { log($"Could not read the cached MelonLoader build: {ex.Message}"); }
                if (IsValid(build) && FileOps.HashEquals(Path.GetFileNameWithoutExtension(path), build!.ArchiveSha256)) yield return build;
            }
        }
        yield return LegacyBundleBuild;
        yield return LegacyPreviousBuild;
    }

    private string? FindArchive(MelonLoaderBuild build)
    {
        string path = DownloadPath(build.Version, build.ArchiveSha256);
        if (ArtifactCache.Matches(path, build.ArchiveSha256)) return path;
        if (build != LegacyBundleBuild && build != LegacyPreviousBuild) return null;
        string legacy = FileOps.SafePath(cache, $"{CacheDirectory}/{ArchiveName(build.Version)}");
        return ArtifactCache.Matches(legacy, build.ArchiveSha256) ? legacy : null;
    }

    private void PreserveChangedFile(string path)
    {
        string preserved = path + $".invalid-{Guid.NewGuid():N}";
        File.Move(path, preserved);
        log($"Preserved the changed MelonLoader cache file at {preserved}.");
    }

    private static Version? ReadRunVersion(WorkflowRun run)
    {
        string label = (run.DisplayTitle ?? "").Split(' ', 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (label.StartsWith("v", StringComparison.OrdinalIgnoreCase)) label = label[1..];
        const string marker = "-ci.";
        int suffix = label.IndexOf(marker, StringComparison.Ordinal);
        if (suffix < 0 || !Version.TryParse(label[..suffix], out var release) || release.Build < 0 || release.Revision >= 0 ||
            !int.TryParse(label[(suffix + marker.Length)..], NumberStyles.None, CultureInfo.InvariantCulture, out int build) || build != run.Number || build <= 0)
            return null;
        return new Version(release.Major, release.Minor, release.Build, build);
    }

    private static string ReadDigest(string? digest, string runId)
    {
        const string prefix = "sha256:";
        if (digest is null || !digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !ArtifactCache.IsHash(digest[prefix.Length..]))
            throw new InvalidDataException($"The MelonLoader artifact for run {runId} has no valid GitHub SHA-256 digest.");
        return digest[prefix.Length..].ToUpperInvariant();
    }

    private static bool IsCacheFailure(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or BadImageFormatException;

    private static string ArchiveName(Version version) => $"MelonLoader-{version}.x64.zip";
    private string DownloadPath(Version version, string digest) =>
        FileOps.SafePath(cache, $"{CacheDirectory}/archives/{digest.ToUpperInvariant()}/{ArchiveName(version)}");
    private string MetadataPath(string digest) => FileOps.SafePath(cache, $"{MetadataDirectory}/{digest}.json");
    private string ProxyPath(string hash) => FileOps.SafePath(cache, $"bootstrap/{hash.ToUpperInvariant()}/winhttp.bin");

    private sealed record WorkflowFeed([property: JsonPropertyName("workflow_runs")] WorkflowRun?[]? Runs);
    private sealed record WorkflowRun(long Id, [property: JsonPropertyName("run_number")] int Number,
        [property: JsonPropertyName("display_title")] string? DisplayTitle,
        [property: JsonPropertyName("head_branch")] string? Branch, string? Event, string? Conclusion);
    private sealed record ArtifactListing(RemoteArtifact?[]? Artifacts);
    private sealed record RemoteArtifact(string? Name, bool? Expired, string? Digest);
}
