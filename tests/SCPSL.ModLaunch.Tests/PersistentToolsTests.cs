using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class PersistentToolsTests
{
    private static readonly string Old = new('a', 40);
    private static readonly string New = new('b', 40);
    private const string Archive = "SCPSL.ModPatch.dotnet6.0.zip";
    private const string ProductVersion = "3.1.0+5dcd2f8845a9a0010c228d341fc7272dd376542d";
    private const string SupersededSource = "EF82117A8FE1676E0FBB243A8096409F67253E0A617EE9E0EB58A1FF1A98EA1D";

    [Fact]
    public async Task StandaloneLauncherDownloadsTheCompatibilityPackageOnceAndCanRepairItOffline()
    {
        using var game = new TestGame();
        byte[] remote = EnginePackage(New, "public engine", Definition("release"));
        string digest = PersistentTools.Hash(remote);
        using var transport = new Transport(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/releases/latest")) return Json(Release("v4.0.0", digest));
            if (uri.AbsolutePath.EndsWith("/commits")) return Json(new[] { new { sha = New } });
            if (uri.AbsolutePath.EndsWith("/releases/download/v4.0.0/" + Archive))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(remote) };
            throw new InvalidOperationException(uri.ToString());
        });
        using var http = new HttpClient(transport);
        var tools = new PersistentTools(Path.Combine(game.Root, ".modlaunch"), http, null, _ => { }, _ => ProductVersion);
        var error = await Assert.ThrowsAsync<PersistentTools.MissingPackageException>(() => tools.ResolvePatchAsync(false, _ => false, default));
        Assert.Contains("SCPSL-ModLaunch ZIP", error.Message);
        Assert.Empty(transport.Requests);
        var selected = await tools.ResolvePatchAsync(true, _ => false, default);
        Assert.Single(transport.Requests.Where(uri => uri.AbsolutePath.EndsWith(Archive)));
        Assert.Single(transport.Requests.Where(uri => uri.AbsolutePath.EndsWith("/releases/latest")));
        Assert.Equal(New, selected.DefinitionRevision);
        Assert.Equal(Definition("release"), File.ReadAllText(Path.Combine(selected.Directory, ModPatchBundle.Manifest)));
        string executable = Path.Combine(selected.Directory, ModPatchBundle.Executable);
        Assert.Equal("public engine", File.ReadAllText(executable));
        transport.Requests.Clear();
        File.Delete(executable);
        Assert.Equal(selected, await tools.ResolvePatchAsync(false, _ => false, default));
        Assert.Equal("public engine", File.ReadAllText(executable));
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData("invalid-digest")]
    [InlineData("wrong-sidecar")]
    [InlineData("invalid-inventory")]
    public async Task InvalidFirstDownloadNeverPublishesAnEngine(string defect)
    {
        using var game = new TestGame();
        byte[] remote = EnginePackage(New, "engine", Definition("release"), validInventory: defect != "invalid-inventory");
        string digest = defect == "invalid-digest" ? new string('a', 64) : PersistentTools.Hash(remote);
        using var transport = new Transport(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/releases/latest")) return Json(new
            {
                tag_name = "v4.0.0", prerelease = false, draft = false,
                assets = new object[] { new { name = Archive, digest = "sha256:" + digest }, new { name = Archive + ".sha256" } }
            });
            if (uri.AbsolutePath.EndsWith(".sha256"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                    (defect == "wrong-sidecar" ? new string('b', 64) : digest) + "  " + Archive) };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(remote) };
        });
        using var http = new HttpClient(transport);
        var tools = new PersistentTools(Path.Combine(game.Root, ".modlaunch"), http, null, _ => { }, _ => ProductVersion);
        await Assert.ThrowsAsync<InvalidDataException>(() => tools.ResolvePatchAsync(true, _ => false, default));
        Assert.False(Directory.Exists(Path.Combine(game.Root, ".modlaunch/tools/ModPatch")));
    }

    [Theory]
    [InlineData(UpdatePolicy.Offline, true)]
    [InlineData(UpdatePolicy.Repair, true)]
    [InlineData(UpdatePolicy.Repair, false)]
    [InlineData(UpdatePolicy.Update, false)]
    public async Task MissingDefinitionOrUnavailableInitialDownloadAllowsStandaloneLaunchOnly(UpdatePolicy policy, bool missingDefinition)
    {
        using var game = PersistentGameTests.NewRecordGame();
        string PathOf(string path) => Path.Combine(game.Root, path);
        using var transport = new Transport(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/releases/latest")) return Json(Release("v4.0.0", new string('a', 64)));
            if (uri.AbsolutePath.EndsWith(Archive) && policy == UpdatePolicy.Update) throw new TaskCanceledException("Request timed out.");
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        using var http = new HttpClient(transport);
        var messages = new List<string>();
        var tools = new PersistentTools(PathOf(".modlaunch"), http, null, messages.Add, _ => ProductVersion);
        await ModdingFeed.InstallOffline(game, tools.Modding);
        if (missingDefinition)
        {
            InstallTools(game, EnginePackage(Old, "engine", Definition("local")));
            var installed = await tools.ResolvePatchAsync(false, _ => false, default);
            File.Delete(Path.Combine(installed.Directory, ModPatchBundle.Manifest));
        }
        var installer = new PersistentInstallation(game.Root, tools, "launcher", messages.Add,
            () => new HostRuntimeInfo(game.Root, PathOf("host/fxr/6/hostfxr.dll"), new Version(6, 0)),
            (_, _, _, _, _, _, _) => throw new InvalidOperationException("No patch worker should run."));
        Task<GameFileBackup.RuntimeFallback?> Prepare(bool patchOnly) =>
            installer.PrepareAsync(patchOnly, true, LoaderMode.Standalone, policy, _ => false, default);

        await Assert.ThrowsAsync<PersistentTools.MissingPackageException>(() => Prepare(true));
        Assert.Equal(game.Originals["SCPSL.exe"], File.ReadAllBytes(PathOf("SCPSL.exe")));
        var fallback = Assert.IsType<GameFileBackup.RuntimeFallback>(await Prepare(false));
        new GameFileBackup(game.Root).VerifyLaunch(messages.Add, fallback: fallback);
        Assert.Contains(messages, message => message.Contains("ERROR:") &&
            message.Contains(missingDefinition ? "recorded ModPatch definition" : "No verified ModPatch package"));
        if (policy == UpdatePolicy.Offline) Assert.Empty(transport.Requests);
        else Assert.Contains(transport.Requests, uri => uri.AbsolutePath.EndsWith(missingDefinition ? ModPatchBundle.Manifest : Archive));
        Assert.Equal(game.Originals["GameAssembly.dll"], File.ReadAllBytes(PathOf("GameAssembly.dll")));
        Assert.False(File.Exists(PathOf(PersistentInstallation.PendingRuntimePath)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorruptRecordedDefinitionIsNotAnAvailabilityFailure(bool cached)
    {
        using var game = new TestGame();
        InstallTools(game, EnginePackage(Old, "engine", Definition("recorded")));
        using var transport = new Transport(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("invalid") });
        using var http = new HttpClient(transport);
        var tools = new PersistentTools(Path.Combine(game.Root, ".modlaunch"), http, null, _ => { }, _ => ProductVersion);
        var installed = await tools.ResolvePatchAsync(false, _ => false, default);
        File.Delete(Path.Combine(installed.Directory, ModPatchBundle.Manifest));
        if (cached) game.Write($".modlaunch/downloads/patchinfo-{installed.PatchInfoSha256}.json", [1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => tools.ResolvePatchAsync(
            cached ? UpdatePolicy.Offline : UpdatePolicy.Repair, _ => false, default));
    }

    [Theory]
    [InlineData("inventory")]
    [InlineData("executable")]
    [InlineData("version")]
    [InlineData("cache")]
    [InlineData("recovery")]
    public async Task FailedEngineIntegrityIsNotMissingPackage(string defect)
    {
        using var game = new TestGame();
        byte[] remote = EnginePackage(New, "engine", Definition("release"));
        string digest = PersistentTools.Hash(remote);
        bool installed = false;
        using var transport = new Transport(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/releases/latest")) return Json(Release("v4.0.0", digest));
            Assert.EndsWith(Archive, uri.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(installed ? [1] : remote) };
        });
        using var http = new HttpClient(transport);
        string cache = Path.Combine(game.Root, ".modlaunch");
        var tools = new PersistentTools(cache, http, null, _ => { }, _ => installed && defect == "version" ? null : ProductVersion);
        var selected = await tools.ResolvePatchAsync(UpdatePolicy.Repair, _ => false, default);
        installed = true;
        string exe = Path.Combine(selected.Directory, ModPatchBundle.Executable);
        string archive = Path.Combine(cache, "downloads", $"ModPatch-{digest}.zip");
        switch (defect)
        {
            case "inventory": File.WriteAllText(Path.Combine(selected.Directory, "bundle.json"), "{"); break;
            case "executable": File.WriteAllText(exe, "changed"); break;
            case "cache": File.Delete(exe); File.WriteAllBytes(archive, [1]); break;
            case "recovery": File.Delete(exe); File.Delete(archive); break;
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => tools.ResolvePatchAsync(
            defect == "recovery" ? UpdatePolicy.Repair : UpdatePolicy.Offline, _ => false, default));
    }

    [Fact]
    public async Task CancellingTheInitialPackageDownloadDoesNotSelectFallback()
    {
        using var game = new TestGame();
        using var cancellation = new CancellationTokenSource();
        using var transport = new Transport(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/releases/latest")) return Json(Release("v4.0.0", new string('a', 64)));
            Assert.EndsWith(Archive, uri.AbsolutePath);
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });
        using var http = new HttpClient(transport);
        var tools = new PersistentTools(Path.Combine(game.Root, ".modlaunch"), http, _ => { });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.ResolvePatchAsync(UpdatePolicy.Repair, _ => false, cancellation.Token));
    }

#if DEBUG
    [Fact]
    public async Task SimulatedRefusalPinsTheRealPatchIdentityAndOrdinaryRetryFinishesInstallation()
    {
        using var game = PersistentGameTests.NewRecordGame();
        using var feed = new ModdingFeed();
        using var http = new HttpClient(feed);
        string PathOf(string path) => Path.Combine(game.Root, path);
        InstallTools(game, EnginePackage(Old, "engine", Definition("local")));
        var tools = new PersistentTools(PathOf(".modlaunch"), http, null, _ => { }, _ => ProductVersion);
        await ModdingFeed.InstallOffline(game, tools.Modding);
        var player = ModdingFeed.Player("player");
        var selected = (await tools.ResolvePatchAsync(false, _ => false, default)).WithPlayer(PersistentTools.Hash(player));
        int attempts = 0;
        Task<GameFileBackup.RuntimeFallback?> Prepare(bool simulate) =>
            new PersistentInstallation(game.Root, tools, "launcher", _ => { },
                () => new HostRuntimeInfo(game.Root, PathOf("host/fxr/6/hostfxr.dll"), new Version(6, 0)),
                async (_, arguments, _, _, _, _, _) =>
                {
                    attempts++;
                    var receipt = arguments.SkipWhile(arg => arg != "--result").Skip(1).First();
                    await PersistentGameTests.ApplyPatch(game, receipt, selected: selected, player: player);
                    return "";
                })
            {
                SimulatePatchFailure = simulate, SimulateMissingLayer = simulate
            }.PrepareAsync(false, true, LoaderMode.Standalone, UpdatePolicy.Offline, _ => false, default);

        string pending = PathOf(PersistentInstallation.PendingRuntimePath);
        await Assert.ThrowsAsync<PatchFallbackUnavailableException>(() => Prepare(true));
        Assert.Equal(selected.Fingerprint, RuntimeRelease.ReadPending(pending).PatchFingerprint);
        Assert.Null(await Prepare(false));
        Assert.Equal(1, attempts);
        Assert.False(File.Exists(pending));
        new GameFileBackup(game.Root).VerifyLaunch(_ => { });
        await Assert.ThrowsAsync<PatchFallbackUnavailableException>(() => Prepare(true));
    }
#endif

    [Fact]
    public async Task UpdatesOffKeepsTheVerifiedEngineAndHashesTheExactLocalDefinitionBytes()
    {
        using var game = new TestGame();
        using var transport = new Transport(_ => throw new InvalidOperationException("Unexpected network request."));
        byte[] package = EnginePackage(Old, "packaged engine", Definition("bundled"));
        var resolver = Resolver(game, transport, package);
        var installed = await resolver.ResolvePatchAsync(false, _ => false, default);
        string engine = Path.Combine(installed.Directory, ModPatchBundle.Executable);
        string definition = Path.Combine(installed.Directory, ModPatchBundle.Manifest);
        string localDefinition = Definition("locally tuned") + "\r\n";
        File.WriteAllText(definition, localDefinition);
        var edited = await resolver.ResolvePatchAsync(false, _ => false, default);

        Assert.NotEqual(installed.Fingerprint, edited.Fingerprint);
        Assert.Equal(ProductVersion, edited.ModPatchVersion);
        Assert.Equal(PersistentTools.Hash(Encoding.UTF8.GetBytes(localDefinition)), edited.PatchInfoSha256);
        Assert.Equal("packaged engine", File.ReadAllText(engine));
        File.Delete(engine);
        Assert.Equal(edited, await resolver.ResolvePatchAsync(false, _ => false, default));
        Assert.Equal("packaged engine", File.ReadAllText(engine));
        Assert.Equal(localDefinition, File.ReadAllText(definition));
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData(SupersededSource)]
    [InlineData("81747790F553087E07071EDC4345734805E96DD0A07C679486C9ACF7F0CCF53B")]
    public async Task SupersededBundledEngineRefreshesOnceWithTheSameVersionAndRevision(string sourceHash)
    {
        using var game = new TestGame();
        using var transport = new Transport(_ => throw new InvalidOperationException("Unexpected network request."));
        var prior = Resolver(game, transport, EnginePackage(Old, "prior bundled engine", Definition("old feed"),
            sourceHash: sourceHash));
        var installed = await prior.ResolvePatchAsync(false, _ => false, default);
        string localDefinition = Definition("tuned feed") + "\r\n";
        string definition = Path.Combine(installed.Directory, ModPatchBundle.Manifest);
        File.WriteAllText(definition, localDefinition);
        byte[] replacement = EnginePackage(Old, "corrected bundled engine", Definition("new feed"));
        int opens = 0;
        var resolver = new PersistentTools(Path.Combine(game.Root, ".modlaunch"), new HttpClient(transport, disposeHandler: false),
            _ => { opens++; return new MemoryStream(replacement); }, _ => { }, _ => ProductVersion);

        var refreshed = await resolver.ResolvePatchAsync(false, _ => throw new InvalidOperationException(), default);
        var unchanged = await resolver.ResolvePatchAsync(false, _ => throw new InvalidOperationException(), default);

        Assert.Equal("corrected bundled engine", File.ReadAllText(Path.Combine(installed.Directory, ModPatchBundle.Executable)));
        Assert.Equal(localDefinition, File.ReadAllText(definition));
        Assert.Equal(installed.ModPatchVersion, refreshed.ModPatchVersion);
        Assert.Equal(installed.DefinitionRevision, refreshed.DefinitionRevision);
        Assert.NotEqual(installed.Fingerprint, refreshed.Fingerprint);
        Assert.Equal(refreshed, unchanged);
        Assert.Equal(3, opens); // Read both manifests, extract the replacement only once.
        Assert.Equal("prior bundled engine", File.ReadAllText(Path.Combine(game.Root, ".modlaunch/tools/.ModPatch-previous", ModPatchBundle.Executable)));
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlineEnginesSkipBundleInspectionAndUnrelatedExportsAreNotReplaced(bool fromRelease)
    {
        using var game = new TestGame();
        using var transport = new Transport(_ => throw new InvalidOperationException("Unexpected network request."));
        var prior = Resolver(game, transport, EnginePackage(Old, "installed engine", Definition("installed feed"),
            sourceHash: fromRelease ? SupersededSource : null));
        var installed = await prior.ResolvePatchAsync(false, _ => false, default);
        if (fromRelease)
        {
            string originPath = Path.Combine(installed.Directory, ".modlaunch-origin.json");
            var origin = JsonNode.Parse(File.ReadAllText(originPath))!.AsObject();
            origin["engineTag"] = "v3.1.0";
            origin["engineDigest"] = new string('e', 64);
            FileOps.WriteJson(originPath, origin);
        }
        var resolver = new PersistentTools(Path.Combine(game.Root, ".modlaunch"), new HttpClient(transport, disposeHandler: false),
            _ => fromRelease ? throw new InvalidOperationException("Unexpected archive extraction.") :
                new MemoryStream(EnginePackage(New, "unrelated", Definition("unrelated"))), _ => { }, _ => ProductVersion);

        Assert.Equal(installed, await resolver.ResolvePatchAsync(false, _ => throw new InvalidOperationException(), default));
        Assert.False(Directory.Exists(Path.Combine(game.Root, ".modlaunch/tools/.ModPatch-previous")));
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData("matching")]
    [InlineData("older-version")]
    [InlineData("different-revision")]
    public async Task BundledRefreshKeepsTheInstalledEngineWhenTheCandidateDoesNotMatchTheRefresh(string candidateType)
    {
        using var game = new TestGame();
        using var transport = new Transport(_ => throw new InvalidOperationException("Unexpected network request."));
        byte[] priorArchive = EnginePackage(Old, "installed engine", Definition("installed feed"), sourceHash: SupersededSource);
        var prior = Resolver(game, transport, priorArchive);
        var installed = await prior.ResolvePatchAsync(false, _ => false, default);
        byte[] candidate = candidateType == "matching" ? priorArchive :
            EnginePackage(candidateType == "different-revision" ? New : Old, "candidate engine", Definition("new feed"));
        string ReadVersion(string path) => candidateType == "older-version" && File.ReadAllText(path) == "candidate engine"
            ? "3.0.0" : ProductVersion;
        var resolver = new PersistentTools(Path.Combine(game.Root, ".modlaunch"), new HttpClient(transport, disposeHandler: false),
            _ => new MemoryStream(candidate), _ => { }, ReadVersion);

        Assert.Equal(installed, await resolver.ResolvePatchAsync(false, _ => throw new InvalidOperationException(), default));
        Assert.Equal("installed engine", File.ReadAllText(Path.Combine(installed.Directory, ModPatchBundle.Executable)));
        Assert.False(Directory.Exists(Path.Combine(game.Root, ".modlaunch/tools/.ModPatch-previous")));
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData("no-record")]
    [InlineData("no-correction")]
    [InlineData("changed-executable")]
    public async Task OfflineMigrationReplacesAnUnusableEngineAndRetainsItInHistory(string problem)
    {
        using var game = new TestGame();
        string localDefinition = Definition("local definition");
        InstallTools(game, EnginePackage(Old, "installed engine", localDefinition, stampCapability: problem != "no-record"));
        if (problem == "no-correction")
        {
            string path = Path.Combine(game.Root, ".modlaunch/tools/ModPatch/bundle.json");
            var bundle = FileOps.ReadJson<ModPatchBundle>(path);
            bundle.Capabilities.Remove(ModPatchBundle.BundleVersionCapability);
            FileOps.WriteJson(path, bundle);
        }
        string activeEngine = Path.Combine(game.Root, ".modlaunch/tools/ModPatch", ModPatchBundle.Executable);
        string priorEngine = problem == "changed-executable" ? "local executable override" : "installed engine";
        File.WriteAllText(activeEngine, priorEngine);
        using var transport = new Transport(_ => throw new InvalidOperationException("Unexpected network request."));
        var resolver = Resolver(game, transport, EnginePackage(New, "bundled capable engine", Definition("bundled definition")));
        Assert.Null(resolver.InspectPatchTools(null));

        var selected = await resolver.ResolvePatchAsync(false, _ => throw new InvalidOperationException(), default);

        Assert.Equal("bundled capable engine", File.ReadAllText(activeEngine));
        Assert.Equal(localDefinition, File.ReadAllText(Path.Combine(selected.Directory, ModPatchBundle.Manifest)));
        Assert.Equal(Old, selected.DefinitionRevision);
        Assert.Equal(priorEngine, File.ReadAllText(Path.Combine(game.Root, ".modlaunch/tools/.ModPatch-previous", ModPatchBundle.Executable)));
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData(false, true, "bundled engine")]
    [InlineData(true, false, "bundled engine")]
    [InlineData(true, true, "online engine")]
    public async Task OnlineMigrationPrefersTheCapableVerifiedRelease(bool stampCapability, bool validInventory, string expected)
    {
        using var game = new TestGame();
        string localDefinition = Definition("legacy definition");
        InstallTools(game, EnginePackage(Old, "legacy engine", localDefinition, stampCapability: false));
        byte[] remote = EnginePackage(New, "online engine", Definition("online definition"), stampCapability, validInventory);
        using var transport = new Transport(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/releases/latest")) return Json(Release("v4.0.0", PersistentTools.Hash(remote)));
            if (uri.AbsolutePath.EndsWith("/commits")) return Json(new[] { new { sha = Old } });
            if (uri.AbsolutePath.EndsWith(Archive)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(remote) };
            throw new InvalidOperationException(uri.ToString());
        });
        var resolver = Resolver(game, transport, EnginePackage(New, "bundled engine", Definition("bundled definition")));

        var selected = await resolver.ResolvePatchAsync(true, _ => throw new InvalidOperationException(), default);

        Assert.Equal(expected, File.ReadAllText(Path.Combine(selected.Directory, ModPatchBundle.Executable)));
        Assert.Equal(localDefinition, File.ReadAllText(Path.Combine(selected.Directory, ModPatchBundle.Manifest)));
        Assert.Equal(Old, selected.DefinitionRevision);
        Assert.Contains(transport.Requests, uri => uri.Host == "github.com");
    }

    [Fact]
    public async Task OfflineMigrationUsesTheBundledDefinitionWhenTheLegacyDefinitionIsMissing()
    {
        using var game = new TestGame();
        InstallTools(game, EnginePackage(Old, "legacy engine", Definition("missing legacy definition"), stampCapability: false));
        File.Delete(Path.Combine(game.Root, ".modlaunch/tools/ModPatch", ModPatchBundle.Manifest));
        string bundledDefinition = Definition("bundled definition");
        using var transport = new Transport(_ => throw new InvalidOperationException("Unexpected network request."));
        var resolver = Resolver(game, transport, EnginePackage(New, "bundled engine", bundledDefinition));

        var selected = await resolver.ResolvePatchAsync(false, _ => throw new InvalidOperationException(), default);

        Assert.Equal(bundledDefinition, File.ReadAllText(Path.Combine(selected.Directory, ModPatchBundle.Manifest)));
        Assert.Equal(New, selected.DefinitionRevision);
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("{", true)]
    [InlineData("{\"schemaVersion\":1}", true)]
    public async Task UnusableBundleReinstallsTheEngineAndRetainsTheDefinition(string? bundleContents, bool hasOrigin)
    {
        using var game = new TestGame();
        using var transport = new Transport(_ => throw new InvalidOperationException("Unexpected network request."));
        var previous = Resolver(game, transport, EnginePackage(Old, "prior engine", Definition("older definition")));
        var installed = await previous.ResolvePatchAsync(false, _ => false, default);
        string localDefinition = Definition("local definition");
        File.WriteAllText(Path.Combine(installed.Directory, ModPatchBundle.Manifest), localDefinition);
        string bundlePath = Path.Combine(installed.Directory, "bundle.json");
        if (bundleContents == null) File.Delete(bundlePath);
        else File.WriteAllText(bundlePath, bundleContents);
        if (!hasOrigin) File.Delete(Path.Combine(installed.Directory, ".modlaunch-origin.json"));
        var resolver = Resolver(game, transport, EnginePackage(New, "bundled engine", Definition("bundled definition")));

        var selected = await resolver.ResolvePatchAsync(false, _ => throw new InvalidOperationException(), default);

        Assert.Equal("bundled engine", File.ReadAllText(Path.Combine(selected.Directory, ModPatchBundle.Executable)));
        Assert.Equal(localDefinition, File.ReadAllText(Path.Combine(selected.Directory, ModPatchBundle.Manifest)));
        Assert.Equal(hasOrigin ? Old : New, selected.DefinitionRevision);
        Assert.Equal("prior engine", File.ReadAllText(Path.Combine(game.Root, ".modlaunch/tools/.ModPatch-previous", ModPatchBundle.Executable)));
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData(false, "bundled engine")]
    [InlineData(true, "online engine")]
    public async Task OfflineRepairUsesOnlyTheBundledOrTheExactCachedEngine(bool archiveCached, string expected)
    {
        using var game = new TestGame();
        byte[] remote = EnginePackage(New, "online engine", Definition("online definition"));
        string digest = PersistentTools.Hash(remote);
        using var transport = new Transport(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/releases/latest")) return Json(Release("v4.0.0", digest));
            if (uri.AbsolutePath.EndsWith("/commits")) return Json(new[] { new { sha = Old } });
            if (uri.AbsolutePath.Contains("/compare/")) return Json(new { status = "ahead" });
            if (uri.AbsolutePath.EndsWith(Archive)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(remote) };
            throw new InvalidOperationException(uri.ToString());
        });
        var resolver = Resolver(game, transport, EnginePackage(Old, "bundled engine", Definition("bundled definition")));
        var selected = await resolver.ResolvePatchAsync(true, _ => throw new InvalidOperationException(), default);
        string executable = Path.Combine(selected.Directory, ModPatchBundle.Executable);
        Assert.Equal("online engine", File.ReadAllText(executable));
        File.Delete(executable);
        if (!archiveCached) File.Delete(Path.Combine(game.Root, ".modlaunch/downloads", $"ModPatch-{digest}.zip"));
        transport.Requests.Clear();

        var repaired = await resolver.ResolvePatchAsync(false, _ => throw new InvalidOperationException(), default);

        Assert.Equal(expected, File.ReadAllText(executable));
        Assert.Equal(selected.PatchInfoSha256, repaired.PatchInfoSha256);
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task OlderUpstreamEngineAndDefinitionOnlyUseGitHubMetadata()
    {
        using var game = new TestGame();
        using var transport = new Transport(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/releases/latest")) return Json(Release("v9.0.0", new string('3', 64)));
            if (uri.AbsolutePath.EndsWith("/commits")) return Json(new[] { new { sha = New } });
            if (uri.AbsolutePath.Contains("/compare/")) return Json(new { status = "behind" });
            throw new InvalidOperationException(uri.ToString());
        });
        var resolver = Resolver(game, transport, EnginePackage(Old, "local development engine", Definition("bundled")));
        var baseline = await resolver.ResolvePatchAsync(false, _ => false, default);
        var checkedTools = await resolver.ResolvePatchAsync(true, _ => throw new InvalidOperationException(), default);
        Assert.Equal(baseline, checkedTools);
        Assert.Equal(4, transport.Requests.Count);
        Assert.All(transport.Requests, uri => Assert.Equal("api.github.com", uri.Host));
    }

    [Fact]
    public async Task DefinitionUpdatePromptsForALocalEditAndLeavesTheEngineAlone()
    {
        using var game = new TestGame();
        string remoteDefinition = "\uFEFF/* Upstream accepts comments and trailing commas. */\r\n" +
            Definition("new upstream definition")[..^1] + ",}\r\n";
        using var transport = new Transport(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/releases/latest")) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (uri.AbsolutePath.EndsWith("/commits")) return Json(new[] { new { sha = New } });
            if (uri.AbsolutePath.Contains("/compare/")) return Json(new { status = "ahead" });
            if (uri.AbsolutePath.EndsWith("/patchinfo.json")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(remoteDefinition) };
            throw new InvalidOperationException(uri.ToString());
        });
        var resolver = Resolver(game, transport, EnginePackage(Old, "packaged engine", Definition("bundled")));
        var installed = await resolver.ResolvePatchAsync(false, _ => false, default);
        string engine = Path.Combine(installed.Directory, ModPatchBundle.Executable);
        string definition = Path.Combine(installed.Directory, ModPatchBundle.Manifest);
        File.WriteAllText(definition, Definition("local edit"));

        await Assert.ThrowsAsync<IOException>(() => resolver.ResolvePatchAsync(true, message =>
        {
            Assert.Contains("patchinfo.json", message);
            Assert.Contains(FileOps.Hash(definition), message);
            Assert.Contains(New, message);
            return false;
        }, default));
        Assert.Equal(Definition("local edit"), File.ReadAllText(definition));
        var updated = await resolver.ResolvePatchAsync(true, _ => true, default);
        Assert.Equal(New, updated.DefinitionRevision);
        Assert.Equal(Encoding.UTF8.GetBytes(remoteDefinition), File.ReadAllBytes(definition));
        Assert.Equal(PersistentTools.Hash(Encoding.UTF8.GetBytes(remoteDefinition)), updated.PatchInfoSha256);
        Assert.Equal("packaged engine", File.ReadAllText(engine));
        transport.Requests.Clear();
        await resolver.ResolvePatchAsync(true, _ => throw new InvalidOperationException(), default);
        Assert.DoesNotContain(transport.Requests, uri => uri.Host == "raw.githubusercontent.com");
    }

    [Fact]
    public async Task EngineUpdateRequiresConsentAndDoesNotReplaceTheInstalledDefinition()
    {
        using var game = new TestGame();
        byte[] remote = EnginePackage(New, "new upstream engine", Definition("definition shipped with engine"));
        using var transport = new Transport(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/releases/latest")) return Json(Release("v4.0.0", PersistentTools.Hash(remote)));
            if (uri.AbsolutePath.EndsWith("/commits")) return Json(new[] { new { sha = Old } });
            if (uri.AbsolutePath.Contains("/compare/")) return Json(new { status = "ahead" });
            if (uri.AbsolutePath.EndsWith(Archive)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(remote) };
            throw new InvalidOperationException(uri.ToString());
        });
        var resolver = Resolver(game, transport, EnginePackage(Old, "packaged engine", Definition("bundled")));
        var installed = await resolver.ResolvePatchAsync(false, _ => false, default);
        string engine = Path.Combine(installed.Directory, ModPatchBundle.Executable);
        string definition = Path.Combine(installed.Directory, ModPatchBundle.Manifest);
        File.WriteAllText(engine, "locally rebuilt");
        File.WriteAllText(definition, Definition("local edit"));

        await Assert.ThrowsAsync<IOException>(() => resolver.ResolvePatchAsync(true, message =>
        {
            Assert.Contains(FileOps.Hash(engine), message);
            Assert.Contains("4.0.0", message);
            return false;
        }, default));
        Assert.Equal("locally rebuilt", File.ReadAllText(engine));
        var updated = await resolver.ResolvePatchAsync(true, _ => true, default);
        Assert.Equal(Old, updated.DefinitionRevision);
        Assert.Equal("new upstream engine", File.ReadAllText(engine));
        Assert.Equal(Definition("local edit"), File.ReadAllText(definition));
        transport.Requests.Clear();
        await resolver.ResolvePatchAsync(true, _ => throw new InvalidOperationException(), default);
        Assert.DoesNotContain(transport.Requests, uri => uri.Host == "github.com");
    }

    private static PersistentTools Resolver(TestGame game, Transport transport, byte[] package) =>
        new(Path.Combine(game.Root, ".modlaunch"), new HttpClient(transport, disposeHandler: false),
            name => name == Archive ? new MemoryStream(package) : null, _ => { }, _ => ProductVersion);

    private static void InstallTools(TestGame game, byte[] package)
    {
        using var zip = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
        zip.ExtractToDirectory(Path.Combine(game.Root, ".modlaunch/tools/ModPatch"));
    }

    private static string Definition(string name) => JsonSerializer.Serialize(new
    {
        versionRanges = new[]
        {
            new { cleanLauncherPath = "clean_launchers/6000.4.11f1/SCPSL.exe", methods = new
                { patchMethods = new[] { new { name, patchData = "90", patchPattern = "90" } } } }
        }
    });

    private static byte[] EnginePackage(string revision, string executable, string definition, bool stampCapability = true,
        bool validInventory = true, string? sourceHash = null)
    {
        var files = new Dictionary<string, byte[]>
        {
            [ModPatchBundle.Executable] = Encoding.UTF8.GetBytes(executable),
            [ModPatchBundle.Manifest] = Encoding.UTF8.GetBytes(definition)
        };
        var identity = new ModPatchBundle
        {
            SchemaVersion = 2, SourceRepository = ModPatchBundle.Repository, SourceRevision = revision,
            SourceSha256 = sourceHash ?? PersistentTools.Hash(files[ModPatchBundle.Executable]), TargetFramework = "net6.0-windows",
            RuntimeIdentifier = "win-x64", EntryPoint = ModPatchBundle.Executable, SelfContained = false,
            SingleFile = true, Capabilities = stampCapability
                ? [ModPatchBundle.BundleVersionCapability, ModPatchBundle.PatchRecordCapability]
                : [ModPatchBundle.BundleVersionCapability],
            Files = files.Select(item => new PreparedFile(item.Key, PersistentTools.Hash(item.Value))).ToList()
        };
        if (!validInventory) files[ModPatchBundle.Executable] = Encoding.UTF8.GetBytes("mismatched executable");
        files.Add("bundle.json", JsonSerializer.SerializeToUtf8Bytes(identity, JsonDefaults.Options));
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, contents) in files)
                using (var stream = zip.CreateEntry(path).Open()) stream.Write(contents);
        return output.ToArray();
    }

    private static object Release(string tag, string hash) => new
    { tag_name = tag, prerelease = false, draft = false, assets = new[] { new { name = Archive, digest = "sha256:" + hash } } };

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    { Content = new StringContent(JsonSerializer.Serialize(value)) };

    private sealed class Transport(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request.RequestUri!));
        }
    }
}
