using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SCPSL.ModLaunch.Core.Provisioning;

public sealed record PatchTools(string Directory, string DefinitionRevision, string Fingerprint, string ModPatchVersion, string PatchInfoSha256,
    string? PlayerSha256 = null, LoaderMode Mode = LoaderMode.Standalone)
{
    internal PatchTools WithPlayer(string sha256, LoaderMode mode = LoaderMode.Standalone) => this with
    {
        Mode = mode,
        PlayerSha256 = sha256,
        Fingerprint = PersistentTools.Hash(Encoding.UTF8.GetBytes(mode == LoaderMode.Upstream
            ? $"modpatch-player\n{Fingerprint}\n{sha256}\nmetadata=write\nbundle-version=correct"
            : $"modding-player\n{Fingerprint}\n{sha256}\nmetadata=preserve\nbundle-version=correct"))
    };

    // Only the previous policy for these exact tools, definition and player can resume.
    internal bool MatchesPreviousStandalone(string playerHash, string pinned) =>
        FileOps.HashEquals(pinned, PersistentTools.Hash(Encoding.UTF8.GetBytes(
            $"modding-player\n{Fingerprint}\n{playerHash}\nmetadata=preserve\nbundle-version=preserve")));
}

/// <summary>Selects a verified patch engine and manages independent definition updates.</summary>
public sealed class PersistentTools
{
    internal ModdingSource Modding { get; }
    internal const string EngineArchive = "SCPSL.ModPatch.dotnet6.0.zip";
    private const string Bundle = "bundle.json";
    private const string OriginFile = ".modlaunch-origin.json";
    private const string Api = "https://api.github.com/repos/" + ModPatchBundle.Repository;
    private readonly string cache;
    private readonly ArtifactCache artifacts;
    private readonly Action<string> log;
    private readonly Func<string, Stream?>? localPackage;
    private readonly Func<string, string?> readProductVersion;

    public PersistentTools(string cache, HttpClient http, Action<string> log)
        : this(cache, http, null, log)
    {
    }

    internal PersistentTools(string cache, HttpClient http, Func<string, Stream?>? localPackage, Action<string> log)
        : this(cache, http, localPackage, log, executable => FileVersionInfo.GetVersionInfo(executable).ProductVersion)
    {
    }

    internal PersistentTools(string cache, HttpClient http, Func<string, Stream?>? localPackage, Action<string> log,
        Func<string, string?> readProductVersion)
    {
        this.cache = cache;
        this.localPackage = localPackage;
        this.log = log;
        this.readProductVersion = readProductVersion;
        artifacts = new ArtifactCache(http, log);
        Modding = new ModdingSource(cache, artifacts, log);
    }

    internal string UnityVersion(string root) => ModPatchBundle.UnityVersion(readProductVersion(FileOps.SafePath(root, "UnityPlayer.dll")));

    public Task<PatchTools> ResolvePatchAsync(bool checkUpdates, Func<string, bool> confirm, CancellationToken ct, bool updateDefinition = true) =>
        ResolvePatchAsync(checkUpdates ? UpdatePolicy.Update : UpdatePolicy.Offline, confirm, ct, updateDefinition: updateDefinition);

    internal async Task<PatchTools> ResolvePatchAsync(UpdatePolicy policy, Func<string, bool> confirm, CancellationToken ct,
        string? upstreamUnity = null, bool updateDefinition = true)
    {
        bool checkUpdates = policy == UpdatePolicy.Update;
        bool allowDownload = policy != UpdatePolicy.Offline;
        string target = FileOps.SafePath(cache, "tools/ModPatch");
        string previous = FileOps.SafePath(cache, "tools/.ModPatch-previous");
        if (!Directory.Exists(target) && Directory.Exists(previous)) FileOps.MoveDirectory(previous, target);
        string executable = FileOps.SafePath(target, ModPatchBundle.Executable);
        string definitionPath = FileOps.SafePath(target, ModPatchBundle.Manifest);
        string originPath = FileOps.SafePath(target, OriginFile);

        string? packaged = null;
        string Packaged() => packaged ??= localPackage == null ? throw new MissingPackageException() : ExtractPackage(EngineArchive);
        try
        {
            var bundle = ModPatchBundle.ReadInstalled(target);
            RemoteEngine? initial = null;
            if (bundle == null && localPackage == null)
            {
                initial = allowDownload ? await TryCheckAsync(() => CheckEngineAsync(null, ct), ct, optional: false) : null;
                if (initial != null)
                    packaged = await TryCheckAsync(() => ResolveEnginePackageAsync(initial.Tag, initial.Digest, true,
                        _ => Task.CompletedTask, ct), ct, optional: false);
                if (packaged == null)
                {
                    if (File.Exists(FileOps.SafePath(target, Bundle)))
                        throw new InvalidDataException("The installed ModPatch bundle inventory is invalid.");
                    throw new MissingPackageException();
                }
            }
            string installed = bundle != null ? target : Packaged();
            bundle ??= ModPatchBundle.Read(installed, verifyPackage: false);
            Origin origin = File.Exists(originPath) ? ReadOrigin(target, bundle) : BuildOrigin(installed, bundle, initial);
            var player = upstreamUnity == null ? null : bundle.Files.SingleOrDefault(file =>
                file.RelativePath == $"clean_launchers/{upstreamUnity}/SCPSL.exe");
            string? playerPath = player == null ? null : FileOps.SafePath(target, player.RelativePath);
            bool missingEngine = !File.Exists(executable) || playerPath != null && !File.Exists(playerPath);
            bool invalidEngine = installed == target && File.Exists(executable) && (!ArtifactCache.Matches(executable, bundle.ExecutableSha256) ||
                string.IsNullOrWhiteSpace(readProductVersion(executable)));
            bool replaceEngine = invalidEngine || !bundle.SupportsLivePatch ||
                upstreamUnity != null && (player == null || File.Exists(playerPath) && !ArtifactCache.Matches(playerPath, player.Sha256)) ||
                (installed != target && Directory.Exists(target));
            bool repair = allowDownload && localPackage == null && (replaceEngine || missingEngine && origin.EngineDigest == null);
            var replacement = initial == null && (checkUpdates || repair)
                ? await TryCheckAsync(() => CheckEngineAsync(replaceEngine || repair ? null : origin with { EngineRevision = bundle.SourceRevision }, ct),
                    ct, optional: !repair) : null;
            string? definitionRevision = checkUpdates && updateDefinition
                ? await TryCheckAsync(() => CheckDefinitionAsync(origin.DefinitionRevision, ct), ct) : null;

            string? incoming = initial == null ? null : packaged;
            try
            {
                Origin? next = initial == null ? null : BuildOrigin(installed, bundle, initial);
                if (replacement != null)
                {
                    incoming = await TryCheckAsync(() => ResolveEnginePackageAsync(replacement.Tag, replacement.Digest, true, async candidate =>
                        {
                            if (!replaceEngine && !repair && !await IsNewerAsync(bundle.SourceRevision, candidate.SourceRevision, ct))
                                throw new InvalidDataException("The ModPatch asset source is not ahead of the selected engine.");
                        }, ct), ct, optional: !repair);
                    if (incoming != null)
                        next = BuildOrigin(incoming, ModPatchBundle.Read(incoming), replacement);
                }
                bool onlineEngine = next != null;

                if (incoming == null && !replaceEngine && !missingEngine && origin.EngineTag == null &&
                    installed == target && FileOps.HashEquals(origin.EngineSourceHash, bundle.SourceSha256) &&
                    HasDifferentLocalExport(bundle))
                {
                    // The corrected local export shares the previous export's version and Git revision.
                    string fallback = Packaged();
                    var candidate = ModPatchBundle.Read(fallback, verifyPackage: false);
                    if (!FileOps.HashEquals(candidate.SourceSha256, bundle.SourceSha256) &&
                        string.Equals(candidate.SourceRevision, bundle.SourceRevision, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(readProductVersion(FileOps.SafePath(fallback, ModPatchBundle.Executable)),
                            readProductVersion(executable), StringComparison.Ordinal))
                    {
                        incoming = fallback;
                        next = BuildOrigin(fallback, candidate, null);
                        log("Refreshing the previous local ModPatch export.");
                    }
                }

                if (incoming == null && installed == target && missingEngine && !replaceEngine)
                {
                    if (localPackage != null && FileOps.HashEquals(ModPatchBundle.Read(Packaged(), verifyPackage: false).SourceSha256, origin.EngineSourceHash))
                        incoming = Packaged();
                    else if (origin.EngineTag != null && origin.EngineDigest != null)
                    {
                        incoming = await TryCheckAsync(() => ResolveEnginePackageAsync(origin.EngineTag, origin.EngineDigest, allowDownload, candidate =>
                        {
                            if (!FileOps.HashEquals(candidate.SourceSha256, origin.EngineSourceHash))
                                throw new InvalidDataException("The recovered ModPatch package has a different source identity.");
                            return Task.CompletedTask;
                        }, ct), ct, optional: localPackage != null);
                        if (incoming == null && localPackage == null && File.Exists(EngineCachePath(origin.EngineDigest)))
                            throw new InvalidDataException("The cached ModPatch package does not match its recorded digest.");
                    }
                    replaceEngine = incoming == null;
                }
                if (incoming == null && replaceEngine)
                {
                    if (invalidEngine && localPackage == null)
                        throw new InvalidDataException("The installed ModPatch executable failed verification.");
                    incoming = Packaged();
                    next = BuildOrigin(incoming, ModPatchBundle.Read(incoming), null);
                    log("Replacing the installed engine with the verified local ModPatch.");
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
                        if (localPackage != null && HasRecordedDefinition(Packaged(), origin))
                            installed = Packaged();
                        else
                        {
                            string cached = FileOps.SafePath(cache, $"downloads/patchinfo-{origin.DefinitionHash}.json");
                            string? recovered = ArtifactCache.Matches(cached, origin.DefinitionHash) ? cached : null;
                            if (recovered == null && allowDownload)
                                recovered = await TryCheckAsync(() => artifacts.DownloadAsync(DefinitionUrl(origin.DefinitionRevision),
                                    cached, origin.DefinitionHash, false, ct, maximumBytes: 8L * 1024 * 1024), ct, optional: false);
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
                            else if (File.Exists(cached))
                                throw new InvalidDataException("The cached ModPatch definition does not match its recorded digest.");
                            else throw new MissingPackageException("Could not recover the recorded ModPatch definition.");
                        }
                    }
                    await PublishAsync(target, previous, source, installed, origin, next, definition, definitionRevision, observed, ct);
                    bundle = ModPatchBundle.Read(target, verifyPackage: false);
                    origin = ReadOrigin(target, bundle);
                }
                else if (!FileOps.HashEquals(ReadOrigin(target, bundle).DefinitionHash, origin.DefinitionHash))
                    FileOps.WriteJson(originPath, origin);

                var (version, engineHash) = VerifiedEngine(target, bundle);
                string definitionHash = FileOps.Hash(definitionPath);
                return new PatchTools(target, origin.DefinitionRevision, Hash(Encoding.UTF8.GetBytes($"{engineHash}\n{definitionHash}")),
                    version, definitionHash);
            }
            finally { if (incoming != null && incoming != packaged) Directory.Delete(incoming, recursive: true); }
        }
        finally { if (packaged != null) Directory.Delete(packaged, recursive: true); }
    }

    internal sealed class MissingPackageException(string message =
        "No verified ModPatch package is available. Connect to the internet or extract the complete SCPSL-ModLaunch ZIP.")
        : IOException(message);

    private (string Version, string Hash) VerifiedEngine(string directory, ModPatchBundle bundle)
    {
        if (!bundle.SupportsLivePatch)
            throw new InvalidDataException("ModPatch must support the GameAssembly.dll patch record and bundle version correction without rewriting Unity type trees.");
        string executable = FileOps.SafePath(directory, ModPatchBundle.Executable);
        string hash = FileOps.Hash(executable);
        if (!FileOps.HashEquals(hash, bundle.ExecutableSha256))
            throw new InvalidDataException("The ModPatch executable does not match its bundle inventory.");
        string? version = readProductVersion(executable);
        if (string.IsNullOrWhiteSpace(version))
            throw new InvalidDataException("The ModPatch executable has no product version.");
        return (version, hash);
    }

    private string EngineCachePath(string digest) => FileOps.SafePath(cache, $"downloads/ModPatch-{digest}.zip");

    private async Task<string?> ResolveEnginePackageAsync(string tag, string digest, bool allowDownload,
        Func<ModPatchBundle, Task> validate, CancellationToken ct)
    {
        string zip = EngineCachePath(digest);
        if (!ArtifactCache.Matches(zip, digest))
        {
            if (!allowDownload) return null;
            zip = await artifacts.DownloadAsync(EngineUrl(tag), zip, digest, false, ct, maximumBytes: 128L * 1024 * 1024);
        }
        string directory = ExtractVerified(zip, digest);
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

    internal Origin? InspectPatchTools(string? unity)
    {
        string directory = FileOps.SafePath(cache, "tools/ModPatch");
        var bundle = ModPatchBundle.ReadInstalled(directory);
        if (bundle == null || !File.Exists(FileOps.SafePath(directory, ModPatchBundle.Manifest))) return null;
        try
        {
            VerifiedEngine(directory, bundle);
            if (unity != null)
            {
                var player = bundle.CleanPlayer(directory, unity);
                if (!ArtifactCache.Matches(FileOps.SafePath(directory, player.RelativePath), player.Sha256)) return null;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException) { return null; }
        return ReadOrigin(directory, bundle) with { EngineRevision = bundle.SourceRevision };
    }

    internal async Task<RemoteEngine?> CheckEngineAsync(Origin? origin, CancellationToken ct, bool probe = false)
    {
        using var release = JsonDocument.Parse(await artifacts.GetTextAsync(Api + "/releases/latest", ct));
        var json = release.RootElement;
        string tag = json.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v'), out Version? version) || version.Build < 0 ||
            json.GetProperty("prerelease").GetBoolean() || json.GetProperty("draft").GetBoolean())
            throw new InvalidDataException("Unexpected ModPatch release.");
        if (origin != null && ((Version.TryParse(origin.EngineVersion, out Version? local) && version <= local) ||
            !await IsNewerAsync(origin.EngineRevision, tag, ct))) return null;
        var assets = json.GetProperty("assets").EnumerateArray().ToArray();
        var asset = assets.Single(item => item.GetProperty("name").GetString() == EngineArchive);
        string digest = probe ? ArtifactCache.ApiDigest(asset) ?? throw new InvalidDataException("Missing ModPatch digest.") :
            await artifacts.ReleaseDigestAsync(asset, assets, EngineUrl(tag), ct);
        return new RemoteEngine(version.ToString(), tag, digest);
    }

    internal async Task<string?> CheckDefinitionAsync(string baseline, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await artifacts.GetTextAsync(Api + "/commits?sha=master&path=Shared_Files%2Fpatchinfo.json&per_page=1", ct));
        string? sha = document.RootElement.EnumerateArray().FirstOrDefault().GetProperty("sha").GetString();
        if (!ArtifactCache.IsHash(sha, 40)) throw new InvalidDataException("Invalid ModPatch definition revision.");
        return await IsNewerAsync(baseline, sha!, ct) ? sha : null;
    }

    private async Task<bool> IsNewerAsync(string baseline, string candidate, CancellationToken ct)
    {
        if (string.Equals(baseline, candidate, StringComparison.OrdinalIgnoreCase)) return false;
        using var comparison = JsonDocument.Parse(await artifacts.GetTextAsync(
            $"{Api}/compare/{Uri.EscapeDataString(baseline)}...{Uri.EscapeDataString(candidate)}?per_page=1", ct));
        return comparison.RootElement.GetProperty("status").GetString() == "ahead";
    }

    // Required downloads may be unavailable, but verification and filesystem errors must surface.
    private async Task<T?> TryCheckAsync<T>(Func<Task<T>> check, CancellationToken ct, bool optional = true) where T : class?
    {
        try { return await check(); }
        catch (Exception ex) when (!ct.IsCancellationRequested && (
            ex is HttpRequestException or OperationCanceledException or TimeoutException or IOException { InnerException: System.Net.Sockets.SocketException } ||
            optional && ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or
                InvalidOperationException or KeyNotFoundException))
        {
            log($"ModPatch update check unavailable: {ex.Message}");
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

    private async Task PublishAsync(string target, string previous, string source, string currentSource, Origin origin, Origin? next,
        byte[]? definition, string? definitionRevision, PreparedFile[]? observed, CancellationToken ct)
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
            var bundle = ModPatchBundle.Read(stage, verifyPackage: false);
            _ = VerifiedEngine(stage, bundle);
            if (!File.Exists(manifest)) throw new FileNotFoundException("The ModPatch definition is missing.", manifest);
            if (bundle.Capabilities.Contains("validate"))
            {
                string report = FileOps.SafePath(stage, $"validate-{Guid.NewGuid():N}.json");
                await ToolRunner.RunAsync(FileOps.SafePath(stage, ModPatchBundle.Executable),
                    ["validate", "--patch-info", manifest, "--result", report], stage, HostRuntime.Resolve().DotnetRoot,
                    log, TimeSpan.FromMinutes(1), ct);
                using var validation = JsonDocument.Parse(File.ReadAllBytes(report));
                var result = validation.RootElement;
                if (result.GetProperty("schemaVersion").GetInt32() != 1 || !result.GetProperty("success").GetBoolean() ||
                    result.GetProperty("command").GetString() != "validate" ||
                    !FileOps.HashEquals(result.GetProperty("patchInfoSha256").GetString(), FileOps.Hash(manifest)))
                    throw new InvalidDataException("The staged ModPatch definition was not validated by its engine.");
                File.Delete(report);
            }
            incoming = incoming with { DefinitionHash = origin.DefinitionHash, DefinitionRevision = origin.DefinitionRevision };
            FileOps.WriteJson(FileOps.SafePath(stage, OriginFile), incoming);

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (observed != null && !observed.SequenceEqual(Inventory(target)))
                throw new IOException("The local ModPatch tools changed during the update. Review the current files and retry.");
            if (Directory.Exists(previous))
            {
                string history = FileOps.SafePath(cache, $"tool-history/ModPatch-{Guid.NewGuid():N}");
                Directory.CreateDirectory(Path.GetDirectoryName(history)!);
                FileOps.MoveDirectory(previous, history);
            }
            if (Directory.Exists(target)) FileOps.MoveDirectory(target, previous);
            try { FileOps.MoveDirectory(stage, target); }
            catch
            {
                if (!Directory.Exists(target) && Directory.Exists(previous)) FileOps.MoveDirectory(previous, target);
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

    private bool HasDifferentLocalExport(ModPatchBundle installed)
    {
        using var resource = localPackage?.Invoke(EngineArchive);
        if (resource == null) return false;
        using var zip = new ZipArchive(resource, ZipArchiveMode.Read);
        using var entry = zip.GetEntry(Bundle)?.Open();
        if (entry == null) return false;
        var bundled = JsonSerializer.Deserialize<ModPatchBundle>(entry, JsonDefaults.Options);
        return bundled != null && FileOps.HashEquals(installed.SourceRevision, bundled.SourceRevision) &&
            !FileOps.HashEquals(installed.SourceSha256, bundled.SourceSha256);
    }

    private string ExtractPackage(string name)
    {
        using var resource = localPackage?.Invoke(name) ?? throw new MissingPackageException();
        string zip = Scratch("local-modpatch") + ".zip";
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

    private string ExtractVerified(string zip, string? digest = null)
    {
        string directory = ArtifactCache.ExtractVerified(zip, Scratch("modpatch-package"), digest);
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
    internal sealed record Origin(string EngineRevision, string EngineSourceHash, string? EngineVersion,
        string DefinitionRevision, string DefinitionHash, List<PreparedFile> EngineFiles,
        string? EngineTag = null, string? EngineDigest = null);
    internal sealed record RemoteEngine(string Version, string Tag, string Digest);
}
