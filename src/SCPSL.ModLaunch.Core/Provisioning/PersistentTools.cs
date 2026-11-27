using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SCPSL.ModLaunch.Core.Provisioning;

public sealed record PatchTools(string Directory, string DefinitionRevision, string Fingerprint, string ModPatchVersion, string PatchInfoSha256);

/// <summary>Selects a verified patch engine and manages independent definition updates.</summary>
public sealed class PersistentTools
{
    public const string MelonVersion = "0.7.4";
    public const string MelonSha256 = "BD8848421271E776DD9CAB588F1846ED1C15B329085CDC8C758A4D42E79D17CF";
    internal const string MelonArchive = "MelonLoader-0.7.4.2677.x64.zip";
    internal const string BootstrapSha256 = "09F02200AAF2C871C3C4B66D134A1D545E68DD68716B20A1CCF61674AA301981";
    internal const string PreviousBootstrapSha256 = "CAFCA9BBD0EAF75FD35009524F6E5C9676E4C6A10C7FB1A908B09A55D3592E26";
    private const string EngineArchive = "SCPSL.ModPatch.dotnet6.0.zip";
    private static readonly string[] SupersededBundledSourceHashes =
    [
        "EF82117A8FE1676E0FBB243A8096409F67253E0A617EE9E0EB58A1FF1A98EA1D",
        "81747790F553087E07071EDC4345734805E96DD0A07C679486C9ACF7F0CCF53B"
    ];
    private const string Bundle = "bundle.json";
    private const string OriginFile = ".modlaunch-origin.json";
    private const string Api = "https://api.github.com/repos/" + ModPatchBundle.Repository;
    private readonly string cache;
    private readonly ArtifactCache artifacts;
    private readonly Action<string> log;
    private readonly Func<string, Stream?> embedded;
    private readonly Func<string, string?> readProductVersion;

    public PersistentTools(string cache, HttpClient http, Func<string, Stream?> embedded, Action<string> log)
        : this(cache, http, embedded, log, executable => FileVersionInfo.GetVersionInfo(executable).ProductVersion)
    {
    }

    internal PersistentTools(string cache, HttpClient http, Func<string, Stream?> embedded, Action<string> log,
        Func<string, string?> readProductVersion)
    {
        this.cache = cache;
        this.embedded = embedded;
        this.log = log;
        this.readProductVersion = readProductVersion;
        artifacts = new ArtifactCache(http, log);
    }

    public async Task<PatchTools> ResolvePatchAsync(bool checkUpdates, Func<string, bool> confirm, CancellationToken ct)
    {
        string target = FileOps.SafePath(cache, "tools/ModPatch");
        string previous = FileOps.SafePath(cache, "tools/.ModPatch-previous");
        if (!Directory.Exists(target) && Directory.Exists(previous)) Directory.Move(previous, target);
        string executable = FileOps.SafePath(target, ModPatchBundle.Executable);
        string definitionPath = FileOps.SafePath(target, ModPatchBundle.Manifest);
        string originPath = FileOps.SafePath(target, OriginFile);

        string? packaged = null;
        string Packaged() => packaged ??= ExtractPackage(EngineArchive);
        try
        {
            var bundle = ModPatchBundle.ReadInstalled(target);
            string installed = bundle != null ? target : Packaged();
            bundle ??= ModPatchBundle.Read(installed, verifyPackage: false);
            Origin origin = ReadOrigin(File.Exists(originPath) ? target : installed, bundle);
            bool missingEngine = !File.Exists(executable);
            bool replaceEngine = !bundle.SupportsPatchRecord ||
                (installed != target && Directory.Exists(target)) ||
                (!missingEngine && (!ArtifactCache.Matches(executable, bundle.ExecutableSha256) ||
                    string.IsNullOrWhiteSpace(readProductVersion(executable))));
            var replacement = checkUpdates
                ? await CheckEngineAsync(replaceEngine ? null : origin with { EngineRevision = bundle.SourceRevision }, ct) : null;
            string? definitionRevision = checkUpdates ? await CheckDefinitionAsync(origin.DefinitionRevision, ct) : null;

            string? incoming = null;
            try
            {
                Origin? next = null;
                if (replacement != null)
                {
                    incoming = await TryCheckAsync(() => ResolveEnginePackageAsync(replacement.Tag, replacement.Digest, true, async candidate =>
                        {
                            if (!replaceEngine && !await IsNewerAsync(bundle.SourceRevision, candidate.SourceRevision, ct))
                                throw new InvalidDataException("The ModPatch asset source is not ahead of the selected engine.");
                        }, ct), ct);
                    if (incoming != null)
                        next = BuildOrigin(incoming, ModPatchBundle.Read(incoming), replacement);
                }
                bool onlineEngine = next != null;

                if (incoming == null && !replaceEngine && !missingEngine && origin.EngineTag == null &&
                    SupersededBundledSourceHashes.Any(hash => FileOps.HashEquals(bundle.SourceSha256, hash)) &&
                    FileOps.HashEquals(origin.EngineSourceHash, bundle.SourceSha256))
                {
                    // The corrected bundled export shares the previous export's version and Git revision.
                    string fallback = Packaged();
                    var candidate = ModPatchBundle.Read(fallback, verifyPackage: false);
                    if (!FileOps.HashEquals(candidate.SourceSha256, bundle.SourceSha256) &&
                        string.Equals(candidate.SourceRevision, bundle.SourceRevision, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(readProductVersion(FileOps.SafePath(fallback, ModPatchBundle.Executable)),
                            readProductVersion(executable), StringComparison.Ordinal))
                    {
                        incoming = fallback;
                        next = BuildOrigin(fallback, candidate, null);
                        log("Refreshing the previous bundled ModPatch export.");
                    }
                }

                if (incoming == null && installed == target && missingEngine && !replaceEngine)
                {
                    string fallback = Packaged();
                    if (FileOps.HashEquals(ModPatchBundle.Read(fallback, verifyPackage: false).SourceSha256, origin.EngineSourceHash))
                        incoming = fallback;
                    else if (origin.EngineTag != null && origin.EngineDigest != null)
                    {
                        incoming = await TryCheckAsync(() => ResolveEnginePackageAsync(origin.EngineTag, origin.EngineDigest, checkUpdates, candidate =>
                        {
                            if (!FileOps.HashEquals(candidate.SourceSha256, origin.EngineSourceHash))
                                throw new InvalidDataException("The recovered ModPatch package has a different source identity.");
                            return Task.CompletedTask;
                        }, ct), ct);
                    }
                    replaceEngine = incoming == null;
                }
                if (incoming == null && replaceEngine)
                {
                    incoming = Packaged();
                    next = BuildOrigin(incoming, ModPatchBundle.Read(incoming), null);
                    log("Replacing the installed engine with the verified bundled ModPatch.");
                }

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
                var conflicts = FindConflicts(observed ?? [], origin, onlineEngine ? next : null, definition, definitionRevision);
                if (conflicts.Count != 0 && !confirm(string.Join(Environment.NewLine, conflicts)))
                    throw new IOException("The ModPatch update was declined. Local tools are unchanged.");

                if (next != null || definition != null || installed != target || !File.Exists(originPath) ||
                    missingEngine || !File.Exists(definitionPath))
                {
                    string source = incoming ?? (installed != target ? installed : target);
                    if (definition == null && !File.Exists(definitionPath) && !HasRecordedDefinition(source, origin) &&
                        !HasRecordedDefinition(installed, origin))
                    {
                        string fallback = Packaged();
                        if (HasRecordedDefinition(fallback, origin))
                            installed = fallback;
                        else
                        {
                            string cached = FileOps.SafePath(cache, $"downloads/patchinfo-{origin.DefinitionHash}.json");
                            string? recovered = ArtifactCache.Matches(cached, origin.DefinitionHash) ? cached : null;
                            if (recovered == null && (next == null || checkUpdates))
                                recovered = await TryCheckAsync(() => artifacts.DownloadAsync(DefinitionUrl(origin.DefinitionRevision),
                                    cached, origin.DefinitionHash, false, ct, maximumBytes: 8L * 1024 * 1024), ct);
                            if (recovered != null)
                            {
                                definition = File.ReadAllBytes(recovered);
                                definitionRevision = origin.DefinitionRevision;
                            }
                            else if (next != null)
                            {
                                definition = File.ReadAllBytes(FileOps.SafePath(source, ModPatchBundle.Manifest));
                                definitionRevision = next.DefinitionRevision;
                            }
                            else throw new IOException("Could not recover the recorded ModPatch definition.");
                        }
                    }
                    Publish(target, previous, source, installed, origin, next, definition, definitionRevision, observed);
                    bundle = ModPatchBundle.Read(target, verifyPackage: false);
                    origin = ReadOrigin(target, bundle);
                }
                else if (!FileOps.HashEquals(ReadOrigin(target, bundle).DefinitionHash, origin.DefinitionHash))
                    FileOps.WriteJson(originPath, origin);

                var (version, engineHash) = VerifiedEngine(target, bundle);
                string definitionHash = FileOps.Hash(definitionPath);
                var identities = new List<string> { "preserve-typetree-layout-v1", engineHash, definitionHash };
                foreach (string name in new[] { "clean_launchers", "unity_schemas" })
                {
                    string directory = FileOps.SafePath(target, name);
                    if (!Directory.Exists(directory)) continue;
                    foreach (var file in Inventory(directory).OrderBy(file => file.RelativePath, StringComparer.Ordinal))
                        identities.Add((name == "clean_launchers" ? "" : name + "/") + file.RelativePath + ":" + file.Sha256);
                }
                return new PatchTools(target, origin.DefinitionRevision, Hash(Encoding.UTF8.GetBytes(string.Join("\n", identities))),
                    version, definitionHash);
            }
            finally { if (incoming != null && incoming != packaged) Directory.Delete(incoming, recursive: true); }
        }
        finally { if (packaged != null) Directory.Delete(packaged, recursive: true); }
    }

    private (string Version, string Hash) VerifiedEngine(string directory, ModPatchBundle bundle)
    {
        if (!bundle.SupportsPatchRecord)
            throw new InvalidDataException("The ModPatch bundle must support the GameAssembly.dll patch record and preserve Unity type trees.");
        string executable = FileOps.SafePath(directory, ModPatchBundle.Executable);
        string hash = FileOps.Hash(executable);
        if (!FileOps.HashEquals(hash, bundle.ExecutableSha256))
            throw new InvalidDataException("The ModPatch executable does not match its bundle inventory.");
        string? version = readProductVersion(executable);
        if (string.IsNullOrWhiteSpace(version))
            throw new InvalidDataException("The ModPatch executable has no product version.");
        return (version, hash);
    }

    internal string ResolveMelonArchive()
    {
        string archive = FileOps.SafePath(cache, "tools/MelonLoader/" + MelonArchive);
        if (File.Exists(archive))
        {
            if (!FileOps.HashEquals(FileOps.Hash(archive), MelonSha256))
                throw new InvalidDataException($"The local {MelonArchive} differs from the pinned alpha build. It was preserved. Supply the pinned archive at {archive}.");
            return archive;
        }

        using var resource = embedded(MelonArchive) ??
            throw new InvalidDataException($"The packaged launcher is missing {MelonArchive}.");
        WriteResource(archive, resource, MelonSha256);
        return archive;
    }

    internal string ResolveMelonBootstrap(string archive)
    {
        string path = CachedMelonBootstrapPath(BootstrapSha256);
        if (File.Exists(path))
        {
            if (!FileOps.HashEquals(FileOps.Hash(path), BootstrapSha256))
                throw new InvalidDataException($"The cached MelonLoader bootstrap was modified and has been preserved: {path}");
            return path;
        }
        using var zip = ZipFile.OpenRead(archive);
        var bootstrap = zip.GetEntry(GameFileBackup.ProxyPath) ?? throw new InvalidDataException("The MelonLoader archive is missing winhttp.dll.");
        using var entry = bootstrap.Open();
        WriteResource(path, entry, BootstrapSha256);
        return path;
    }

    internal string ResolvePendingMelonBootstrap(string hash, string currentBootstrap) =>
        FileOps.HashEquals(hash, PreviousBootstrapSha256) ? CachedMelonBootstrapPath(PreviousBootstrapSha256) : currentBootstrap;

    private string CachedMelonBootstrapPath(string hash) => FileOps.SafePath(cache, $"bootstrap/{hash}/winhttp.bin");

    private async Task<string?> ResolveEnginePackageAsync(string tag, string digest, bool allowDownload,
        Func<ModPatchBundle, Task> validate, CancellationToken ct)
    {
        string zip = FileOps.SafePath(cache, $"downloads/ModPatch-{digest}.zip");
        if (!ArtifactCache.Matches(zip, digest))
        {
            if (!allowDownload) return null;
            zip = await artifacts.DownloadAsync(EngineUrl(tag), zip, digest, false, ct, maximumBytes: 128L * 1024 * 1024);
        }
        string directory = ExtractVerified(zip);
        try
        {
            var bundle = ModPatchBundle.Read(directory);
            _ = VerifiedEngine(directory, bundle);
            await validate(bundle);
            return directory;
        }
        catch
        {
            Directory.Delete(directory, recursive: true);
            throw;
        }
    }

    private async Task<RemoteEngine?> CheckEngineAsync(Origin? origin, CancellationToken ct) =>
        await TryCheckAsync(async () =>
        {
            using var release = JsonDocument.Parse(await artifacts.GetTextAsync(Api + "/releases/latest", ct));
            var json = release.RootElement;
            string tag = json.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v'), out Version? version) || version.Build < 0 ||
                json.GetProperty("prerelease").GetBoolean() || json.GetProperty("draft").GetBoolean()) return null;
            if (origin != null && ((Version.TryParse(origin.EngineVersion, out Version? local) && version <= local) ||
                !await IsNewerAsync(origin.EngineRevision, tag, ct))) return null;
            foreach (var asset in json.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() != EngineArchive) continue;
                string? digest = asset.TryGetProperty("digest", out var value) ? value.GetString() : null;
                if (digest?.StartsWith("sha256:", StringComparison.Ordinal) == true && ArtifactCache.IsHash(digest[7..]))
                    return new RemoteEngine(version.ToString(), tag, digest[7..]);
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

    private async Task<T?> TryCheckAsync<T>(Func<Task<T>> check, CancellationToken ct) where T : class?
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
            _ = VerifiedEngine(stage, ModPatchBundle.Read(stage, verifyPackage: false));
            if (!File.Exists(manifest)) throw new FileNotFoundException("The ModPatch definition is missing.", manifest);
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
            try { _ = VerifiedEngine(directory, ModPatchBundle.Read(directory)); }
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
    private sealed record RemoteEngine(string Version, string Tag, string Digest);
}
