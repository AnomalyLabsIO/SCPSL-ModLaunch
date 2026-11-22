using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SCPSL.ModLaunch.Core.Provisioning;

public sealed record PatchTools(string Directory, string DefinitionRevision, string Fingerprint);
internal sealed record MelonTools(string? Archive, string? Directory, string Fingerprint, IReadOnlyList<PreparedFile> Files);

/// <summary>Provisions missing tools and checks for opt-in upstream revisions without repairing local edits.</summary>
public sealed class PersistentTools
{
    public const string MelonVersion = "0.7.3";
    public const string MelonSha256 = "5B2B2F3D1CD42B59EC886C5BDC2663EDAE87A0097A4F4A8F58C0965A99DDA416";
    internal const string StockInteropGeneratorSha256 = "84DE44214ABF234A419A991F0B9DC91E2E39FCEB2CC0A4136A79FA369777FF23";
    private const string EngineArchive = "SCPSL.ModPatch.dotnet6.0.zip";
    private const string Bundle = "bundle.json";
    private const string OriginFile = ".modlaunch-origin.json";
    private const string MelonArchive = "MelonLoader-0.7.3.x64.zip";
    private const string Api = "https://api.github.com/repos/" + ModPatchBundle.Repository;
    private readonly string cache;
    private readonly ArtifactCache artifacts;
    private readonly Action<string> log;
    private readonly Func<string, Stream?> embedded;

    public PersistentTools(string cache, HttpClient http, Func<string, Stream?> embedded, Action<string> log)
    {
        this.cache = cache;
        this.embedded = embedded;
        this.log = log;
        artifacts = new ArtifactCache(http, log);
    }

    public async Task<PatchTools> ResolvePatchAsync(bool checkUpdates, Func<string, bool> confirm, CancellationToken ct)
    {
        string target = FileOps.SafePath(cache, "tools/ModPatch");
        string previous = FileOps.SafePath(cache, "tools/.ModPatch-previous");
        if (!Directory.Exists(target) && Directory.Exists(previous)) Directory.Move(previous, target);

        string? packaged = null;
        string Packaged() => packaged ??= ExtractPackage(EngineArchive);
        try
        {
            string installed = File.Exists(FileOps.SafePath(target, Bundle)) ? target : Packaged();
            var bundle = ModPatchBundle.Read(installed, verifyPackage: false);
            Origin origin = ReadOrigin(installed, bundle);
            bool migrateEmbeddingEngine = bundle.Capabilities.Contains(ModPatchBundle.TypeTreeEmbeddingCapability, StringComparer.Ordinal);
            var replacement = checkUpdates && !migrateEmbeddingEngine
                ? await CheckEngineAsync(origin with { EngineRevision = bundle.SourceRevision }, ct) : null;
            string? definitionRevision = checkUpdates ? await CheckDefinitionAsync(origin.DefinitionRevision, ct) : null;

            string? incoming = null;
            try
            {
                Origin? next = null;
                if (migrateEmbeddingEngine)
                {
                    incoming = Packaged();
                    var candidate = ModPatchBundle.Read(incoming);
                    RequireNonEmbeddingEngine(candidate);
                    next = BuildOrigin(incoming, candidate, null);
                    log("Replacing the previous type-tree embedding engine with the bundled ModPatch.");
                }
                else if (replacement != null)
                {
                    incoming = await TryCheckAsync(async () =>
                    {
                        string zip = await artifacts.DownloadAsync(replacement.Url,
                            FileOps.SafePath(cache, $"downloads/ModPatch-{replacement.Digest}.zip"), replacement.Digest, false, ct,
                            maximumBytes: 128L * 1024 * 1024);
                        string extracted = ExtractVerified(zip);
                        try
                        {
                            var candidate = ModPatchBundle.Read(extracted);
                            RequireNonEmbeddingEngine(candidate);
                            if (!await IsNewerAsync(bundle.SourceRevision, candidate.SourceRevision, ct))
                                throw new InvalidDataException("The ModPatch asset source is not ahead of the selected engine.");
                            return extracted;
                        }
                        catch
                        {
                            Directory.Delete(extracted, recursive: true);
                            throw;
                        }
                    }, ct);
                    if (incoming != null)
                        next = BuildOrigin(incoming, ModPatchBundle.Read(incoming), replacement);
                }

                string definitionPath = FileOps.SafePath(target, ModPatchBundle.Manifest);
                byte[]? definition = definitionRevision == null ? null : await TryCheckAsync(async () =>
                {
                    string content = await artifacts.GetTextAsync(DefinitionUrl(definitionRevision), ct);
                    _ = ModPatchBundle.PinPatternManifest(content, definitionRevision);
                    return Encoding.UTF8.GetBytes(content);
                }, ct);
                if (definition != null && File.Exists(definitionPath) &&
                    FileOps.HashEquals(FileOps.Hash(definitionPath), Hash(definition)))
                {
                    // The working definition already has the upstream bytes.
                    origin = origin with { DefinitionRevision = definitionRevision!, DefinitionHash = Hash(definition) };
                    definition = null;
                }

                var observed = (next != null || definition != null) && Directory.Exists(target) ? Inventory(target).ToArray() : null;
                var conflicts = FindConflicts(observed ?? [], origin, next, definition, definitionRevision);
                if (conflicts.Count != 0 && !confirm(string.Join(Environment.NewLine, conflicts)))
                    throw new IOException("The ModPatch update was declined. Local tools are unchanged.");

                // Existing directories are authoritative. Only copy a genuinely missing file
                // from a matching package, or a file covered by a confirmed upstream update.
                bool missingEngine = !File.Exists(FileOps.SafePath(target, ModPatchBundle.Executable));
                if (next != null || definition != null || installed != target || !File.Exists(FileOps.SafePath(target, OriginFile)) ||
                    missingEngine || !File.Exists(definitionPath))
                {
                    string source = incoming ?? (installed != target ? installed : target);
                    if (incoming == null && (missingEngine || !File.Exists(definitionPath)))
                    {
                        string fallback = Packaged();
                        if (ModPatchBundle.Read(fallback, verifyPackage: false).SourceSha256 == origin.EngineSourceHash)
                            source = fallback;
                        else if (missingEngine && origin.EngineTag != null && origin.EngineDigest != null)
                        {
                            string zip = await artifacts.DownloadAsync(EngineUrl(origin.EngineTag),
                                FileOps.SafePath(cache, $"downloads/ModPatch-{origin.EngineDigest}.zip"), origin.EngineDigest, false, ct,
                                maximumBytes: 128L * 1024 * 1024);
                            incoming = ExtractVerified(zip);
                            if (!FileOps.HashEquals(ModPatchBundle.Read(incoming).SourceSha256, origin.EngineSourceHash))
                                throw new InvalidDataException("The recovered ModPatch package has a different source identity.");
                            source = incoming;
                        }
                    }
                    if (definition == null && !File.Exists(definitionPath) && !HasRecordedDefinition(source, origin) &&
                        !HasRecordedDefinition(installed, origin))
                    {
                        string fallback = Packaged();
                        if (HasRecordedDefinition(fallback, origin))
                            installed = fallback;
                        else
                        {
                            string cachedDefinition = await artifacts.DownloadAsync(DefinitionUrl(origin.DefinitionRevision),
                                FileOps.SafePath(cache, $"downloads/patchinfo-{origin.DefinitionHash}.json"), origin.DefinitionHash,
                                false, ct, maximumBytes: 8L * 1024 * 1024);
                            definition = File.ReadAllBytes(cachedDefinition);
                            definitionRevision = origin.DefinitionRevision;
                        }
                    }
                    Publish(target, previous, source, installed, origin, next, definition, definitionRevision, observed);
                    origin = ReadOrigin(target, ModPatchBundle.Read(target, verifyPackage: false));
                }
                else if (!FileOps.HashEquals(ReadOrigin(target, bundle).DefinitionHash, origin.DefinitionHash))
                    FileOps.WriteJson(FileOps.SafePath(target, OriginFile), origin);

                string executable = FileOps.SafePath(target, ModPatchBundle.Executable);
                if (!File.Exists(executable) || !File.Exists(definitionPath))
                    throw new FileNotFoundException("The installed ModPatch executable or patchinfo.json is missing. Restore the matching package to .modlaunch/tools/ModPatch.");
                var identities = new List<string> { FileOps.Hash(executable), FileOps.Hash(definitionPath) };
                foreach (string name in new[] { "clean_launchers", "unity_schemas" })
                {
                    string directory = FileOps.SafePath(target, name);
                    if (!Directory.Exists(directory)) continue;
                    foreach (var file in Inventory(directory).OrderBy(file => file.RelativePath, StringComparer.Ordinal))
                        identities.Add((name == "clean_launchers" ? "" : name + "/") + file.RelativePath + ":" + file.Sha256);
                }
                return new PatchTools(target, origin.DefinitionRevision, Hash(Encoding.UTF8.GetBytes(string.Join("\n", identities))));
            }
            finally { if (incoming != null && incoming != packaged) Directory.Delete(incoming, recursive: true); }
        }
        finally { if (packaged != null) Directory.Delete(packaged, recursive: true); }
    }

    private static void RequireNonEmbeddingEngine(ModPatchBundle bundle)
    {
        if (bundle.Capabilities.Contains(ModPatchBundle.TypeTreeEmbeddingCapability, StringComparer.Ordinal))
            throw new InvalidDataException("This ModPatch engine embeds Unity type trees. Use the current ModLaunch package.");
    }

    public async Task<string> ResolveMelonArchiveAsync(CancellationToken ct)
    {
        string archive = FileOps.SafePath(cache, "tools/MelonLoader/" + MelonArchive);
        if (File.Exists(archive))
        {
            if (!FileOps.HashEquals(FileOps.Hash(archive), MelonSha256))
                throw new InvalidDataException($"The local {MelonArchive} differs from the pinned 0.7.3 distribution. It was preserved. Supply the pinned archive at {archive}.");
            return archive;
        }

        using var resource = embedded(MelonArchive);
        if (resource == null)
            return await artifacts.DownloadAsync("https://github.com/LavaGang/MelonLoader/releases/download/v0.7.3/MelonLoader.x64.zip",
                archive, MelonSha256, false, ct);
        WriteResource(archive, resource, MelonSha256);
        return archive;
    }

    internal async Task<MelonTools> ResolveMelonRuntimeAsync(CancellationToken ct)
    {
        string directory = FileOps.SafePath(cache, "tools/MelonLoader");
        string tree = FileOps.SafePath(directory, "MelonLoader");
        if (!Directory.Exists(tree)) return new MelonTools(await ResolveMelonArchiveAsync(ct), null, MelonSha256, []);
        string assembly = FileOps.SafePath(tree, "net6/MelonLoader.dll");
        if (File.Exists(assembly) &&
            System.Reflection.AssemblyName.GetAssemblyName(assembly).Version != new Version(0, 7, 3, 0))
            throw new InvalidDataException("The local MelonLoader tree must contain runtime version 0.7.3. Its files were preserved.");

        var local = Inventory(tree).Select(file => file with { RelativePath = "MelonLoader/" + file.RelativePath })
            .OrderBy(file => file.RelativePath, StringComparer.Ordinal).ToArray();
        string hash = Hash(Encoding.UTF8.GetBytes(string.Join("\n", local.Select(file => file.RelativePath + ":" + file.Sha256))));
        // Use the pinned archive to supply any missing files in the installation work area.
        // The developer's unpacked distribution is never written by provisioning.
        return new MelonTools(await ResolveMelonArchiveAsync(ct), directory, hash, local);
    }

    private async Task<RemoteEngine?> CheckEngineAsync(Origin origin, CancellationToken ct) =>
        await TryCheckAsync(async () =>
        {
            using var release = JsonDocument.Parse(await artifacts.GetTextAsync(Api + "/releases/latest", ct));
            var json = release.RootElement;
            string tag = json.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v'), out Version? version) || version.Build < 0 ||
                json.GetProperty("prerelease").GetBoolean() || json.GetProperty("draft").GetBoolean() ||
                (Version.TryParse(origin.EngineVersion, out Version? local) && version <= local) ||
                !await IsNewerAsync(origin.EngineRevision, tag, ct)) return null;
            foreach (var asset in json.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() != EngineArchive) continue;
                string? digest = asset.TryGetProperty("digest", out var value) ? value.GetString() : null;
                if (digest?.StartsWith("sha256:", StringComparison.Ordinal) == true && ArtifactCache.IsHash(digest[7..]))
                    return new RemoteEngine(version.ToString(), tag, digest[7..], EngineUrl(tag));
            }
            return null;
        }, ct);

    private async Task<string?> CheckDefinitionAsync(string baseline, CancellationToken ct) =>
        await TryCheckAsync(async () =>
        {
            using var document = JsonDocument.Parse(await artifacts.GetTextAsync(Api + "/commits?sha=master&path=Shared_Files%2Fpatchinfo.json&per_page=1", ct));
            string? sha = document.RootElement.EnumerateArray().FirstOrDefault().GetProperty("sha").GetString();
            return ArtifactCache.IsHash(sha, 40) && await IsNewerAsync(baseline, sha!, ct) ? sha : null;
        }, ct);

    private async Task<bool> IsNewerAsync(string baseline, string candidate, CancellationToken ct)
    {
        if (string.Equals(baseline, candidate, StringComparison.OrdinalIgnoreCase)) return false;
        using var comparison = JsonDocument.Parse(await artifacts.GetTextAsync(
            $"{Api}/compare/{Uri.EscapeDataString(baseline)}...{Uri.EscapeDataString(candidate)}?per_page=1", ct));
        return comparison.RootElement.GetProperty("status").GetString() == "ahead";
    }

    private async Task<T?> TryCheckAsync<T>(Func<Task<T?>> check, CancellationToken ct) where T : class
    {
        try { return await check(); }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or IOException or UnauthorizedAccessException or JsonException or InvalidDataException or
            InvalidOperationException or KeyNotFoundException or OperationCanceledException)
        {
            log($"ModPatch update check unavailable, using local tools: {ex.Message}");
            return null;
        }
    }

    private static List<string> FindConflicts(IEnumerable<PreparedFile> observed, Origin origin, Origin? next, byte[]? definition, string? revision)
    {
        var conflicts = new List<string>();
        var actual = observed.ToDictionary(file => file.RelativePath, file => file.Sha256, StringComparer.OrdinalIgnoreCase);
        if (next != null)
            foreach (var item in next.EngineFiles)
            {
                if (!actual.TryGetValue(item.RelativePath, out string? hash)) continue;
                var baseline = origin.EngineFiles.FirstOrDefault(file => file.RelativePath.Equals(item.RelativePath, StringComparison.OrdinalIgnoreCase));
                if (!FileOps.HashEquals(hash, baseline?.Sha256) && !FileOps.HashEquals(hash, item.Sha256))
                    conflicts.Add($"{item.RelativePath}: local SHA-256 {hash}; ModPatch {next.EngineVersion} ({next.EngineRevision}), SHA-256 {item.Sha256}");
            }
        if (definition != null && actual.TryGetValue(ModPatchBundle.Manifest, out string? definitionHash))
        {
            if (!FileOps.HashEquals(definitionHash, origin.DefinitionHash) && !FileOps.HashEquals(definitionHash, Hash(definition)))
                conflicts.Add($"patchinfo.json: local SHA-256 {definitionHash}; upstream revision {revision}, SHA-256 {Hash(definition)}");
        }
        return conflicts;
    }

    private void Publish(string target, string previous, string source, string currentSource, Origin origin, Origin? next,
        byte[]? definition, string? definitionRevision, PreparedFile[]? observed)
    {
        string stage = Scratch("modpatch-install");
        Directory.CreateDirectory(stage);
        try
        {
            if (Directory.Exists(target))
                foreach (var file in observed ?? Inventory(target).ToArray())
                    FileOps.CopyVerified(FileOps.SafePath(target, file.RelativePath), FileOps.SafePath(stage, file.RelativePath), file.Sha256);

            var incoming = next ?? origin;
            foreach (var file in incoming.EngineFiles)
            {
                string destination = FileOps.SafePath(stage, file.RelativePath);
                if (next == null && File.Exists(destination)) continue;
                string candidate = FileOps.SafePath(source, file.RelativePath);
                if (File.Exists(candidate)) FileOps.CopyVerified(candidate, destination, file.Sha256);
            }
            if (next != null)
            {
                var currentPaths = next.EngineFiles.Select(file => file.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var file in origin.EngineFiles.Where(file => !currentPaths.Contains(file.RelativePath)))
                {
                    string retired = FileOps.SafePath(stage, file.RelativePath);
                    if (File.Exists(retired) && FileOps.HashEquals(FileOps.Hash(retired), file.Sha256)) File.Delete(retired);
                }
            }
            string manifest = FileOps.SafePath(stage, ModPatchBundle.Manifest);
            if (definition != null)
            {
                FileOps.WriteBytes(manifest, definition);
                origin = origin with { DefinitionHash = Hash(definition), DefinitionRevision = definitionRevision! };
            }
            else if (!File.Exists(manifest))
            {
                string candidate = FileOps.SafePath(source, ModPatchBundle.Manifest);
                if ((!File.Exists(candidate) || !FileOps.HashEquals(FileOps.Hash(candidate), origin.DefinitionHash)) && currentSource != target)
                    candidate = FileOps.SafePath(currentSource, ModPatchBundle.Manifest);
                if (File.Exists(candidate) && FileOps.HashEquals(FileOps.Hash(candidate), origin.DefinitionHash))
                    FileOps.CopyVerified(candidate, manifest, origin.DefinitionHash);
            }
            _ = ModPatchBundle.Read(stage, verifyPackage: false);
            if (!File.Exists(manifest) || !File.Exists(FileOps.SafePath(stage, ModPatchBundle.Executable)))
                throw new FileNotFoundException("A required ModPatch tool is missing. Restore it from its matching source package.");
            incoming = incoming with { DefinitionHash = origin.DefinitionHash, DefinitionRevision = origin.DefinitionRevision };
            FileOps.WriteJson(FileOps.SafePath(stage, OriginFile), incoming);

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (observed != null && !observed.SequenceEqual(Inventory(target)))
                throw new IOException("The local ModPatch tools changed during the update. Review the current files and retry.");
            if (Directory.Exists(previous))
            {
                string history = FileOps.SafePath(cache, $"tool-history/ModPatch-{Guid.NewGuid():N}");
                Directory.CreateDirectory(Path.GetDirectoryName(history)!);
                Directory.Move(previous, history);
            }
            if (Directory.Exists(target)) Directory.Move(target, previous);
            try { Directory.Move(stage, target); }
            catch
            {
                if (!Directory.Exists(target) && Directory.Exists(previous)) Directory.Move(previous, target);
                throw;
            }
            log("Installed the selected ModPatch engine and definition.");
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
    }

    private static Origin ReadOrigin(string directory, ModPatchBundle bundle)
    {
        string path = FileOps.SafePath(directory, OriginFile);
        if (!File.Exists(path))
            return BuildOrigin(directory, bundle, null);
        var data = FileOps.ReadJson<Origin>(path);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!ArtifactCache.IsHash(data.EngineRevision, 40) || !ArtifactCache.IsHash(data.DefinitionRevision, 40) ||
            !ArtifactCache.IsHash(data.EngineSourceHash) || !ArtifactCache.IsHash(data.DefinitionHash) ||
            (data.EngineTag != null && (!Version.TryParse(data.EngineTag.TrimStart('v'), out var tag) || tag.Build < 0)) ||
            (data.EngineDigest != null && !ArtifactCache.IsHash(data.EngineDigest)) ||
            data.EngineFiles == null || data.EngineFiles.Any(file => file.RelativePath == ModPatchBundle.Manifest ||
                file.RelativePath == OriginFile || !seen.Add(file.RelativePath) || !ArtifactCache.IsHash(file.Sha256)) ||
            !seen.Contains(Bundle) || !seen.Contains(ModPatchBundle.Executable))
            throw new InvalidDataException("Invalid ModPatch installation identity.");
        return data;
    }

    private static Origin BuildOrigin(string directory, ModPatchBundle bundle, RemoteEngine? release) =>
        new(bundle.SourceRevision, bundle.SourceSha256, release?.Version, bundle.SourceRevision,
            bundle.Files.Single(file => file.RelativePath == ModPatchBundle.Manifest).Sha256,
            [.. bundle.Files.Where(file => file.RelativePath != ModPatchBundle.Manifest),
                new PreparedFile(Bundle, FileOps.Hash(FileOps.SafePath(directory, Bundle)))], release?.Tag, release?.Digest);

    private static bool HasRecordedDefinition(string directory, Origin origin) =>
        ArtifactCache.Matches(FileOps.SafePath(directory, ModPatchBundle.Manifest), origin.DefinitionHash);
    private static string EngineUrl(string tag) =>
        $"https://github.com/{ModPatchBundle.Repository}/releases/download/{Uri.EscapeDataString(tag)}/{EngineArchive}";
    private static string DefinitionUrl(string revision) =>
        $"https://raw.githubusercontent.com/{ModPatchBundle.Repository}/{revision}/Shared_Files/{ModPatchBundle.Manifest}";

    private string ExtractPackage(string name)
    {
        using var resource = embedded(name) ?? throw new InvalidDataException($"This launcher is missing its embedded {name}.");
        string zip = Scratch("embedded-modpatch") + ".zip";
        WriteResource(zip, resource, null);
        try
        {
            string directory = ExtractVerified(zip);
            try { _ = ModPatchBundle.Read(directory); }
            catch
            {
                Directory.Delete(directory, recursive: true);
                throw;
            }
            return directory;
        }
        finally { File.Delete(zip); }
    }

    private string ExtractVerified(string zip)
    {
        string directory = ArtifactCache.ExtractVerified(zip, Scratch("modpatch-package"));
        File.Delete(FileOps.SafePath(directory, ".extracted.json"));
        return directory;
    }

    internal static void WriteResource(string destination, Stream resource, string? hash)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                resource.CopyTo(output);
                output.Flush(true);
            }
            if (hash != null && !FileOps.HashEquals(FileOps.Hash(temporary), hash))
                throw new InvalidDataException("The bundled dependency did not match its pinned SHA-256.");
            File.Move(temporary, destination);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static IEnumerable<PreparedFile> Inventory(string root)
    {
        foreach (string path in Directory.EnumerateFileSystemEntries(root))
        {
            FileOps.RejectLink(path);
            if (Directory.Exists(path))
                foreach (var file in Inventory(path))
                    yield return file with { RelativePath = Path.GetFileName(path) + "/" + file.RelativePath };
            else yield return new PreparedFile(Path.GetFileName(path), FileOps.Hash(path));
        }
    }

    private string Scratch(string name) => FileOps.SafePath(cache, $"temporary/{name}-{Guid.NewGuid():N}");
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private sealed record Origin(string EngineRevision, string EngineSourceHash, string? EngineVersion,
        string DefinitionRevision, string DefinitionHash, List<PreparedFile> EngineFiles,
        string? EngineTag = null, string? EngineDigest = null);
    private sealed record RemoteEngine(string Version, string Tag, string Digest, string Url);
}
