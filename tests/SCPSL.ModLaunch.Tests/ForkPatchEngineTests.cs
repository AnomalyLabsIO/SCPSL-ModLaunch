using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;
using SCPSL.ModLaunch.ModPatch.Headless;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class ForkPatchEngineTests
{
    private const string Manifest = """
        {"versionRanges":[{"versionRange":"14.1.0 - Current","versionFrom":"14.1.0","versionTo":"Current",
        "cleanLauncherPath":"./clean_launchers/6000.0.43f1/SCPSL.exe","metadataVersion":31,
        "methods":{"patchMethods":[{"name":"Fixture$$Run","patchPattern":"48 83 EC ??","patchData":"[RET]"}]}}]}
        """;

    private const string LegacyManifest = """
        {"versionRanges":[{"versionRange":"14.1.0 - Current","versionFrom":"14.1.0","versionTo":"Current",
        "cleanLauncherPath":"./clean_launchers/6000.0.43f1/SCPSL.exe","metadataVersion":31,
        "methods":{"patchMethods":[{"name":"Fixture$$Legacy","patchOffset":0,"patchData":"[RET]"}]}}]}
        """;

    private const string MixedManifest = """
        {"versionRanges":[
        {"backend":"mono","version":"Open-Beta 2.0","methods":{"patchMethods":[]}},
        {"backend":"mono","versionFrom":"5.0.0","versionTo":"8.0.1",
        "methods":{"patchMethods":[{"name":"System.Void Fixture::Start()",
        "ilPattern":[{"op":"ldc.i4.1"}],"ilEdit":{"operation":"replace","instructions":[{"op":"ldc.i4.0"}]}}]}},
        {"versionRange":"14.1.0 - Current","versionFrom":"14.1.0","versionTo":"Current",
        "cleanLauncherPath":"./clean_launchers/6000.0.43f1/SCPSL.exe","metadataVersion":31,
        "methods":{"patchMethods":[{"name":"Fixture$$Run","patchPattern":"48 83 EC ??","patchData":"[RET]"},
        {"name":"Fixture$$Legacy","patchOffset":4,"patchData":"[RET]","patchSize":2}]}},
        {"version":"13.6.9","cleanLauncherPath":"./clean_launchers/2021.3.17f1/SCPSL.exe","metadataVersion":29,
        "methods":{"patchMethods":[{"name":"Fixture$$Exact","patchOffset":0,"patchData":"[RET]"}]}},
        {"gameAssemblySha256":"CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC",
        "cleanLauncherPath":"./clean_launchers/2019.4.16f1/SCPSL.exe","metadataVersion":24,
        "methods":{"patchMethods":[{"name":"Fixture$$Hash","patchPattern":"40 55 56 57","patchData":"[RET]"}]}}]}
        """;

    [Fact]
    public void PatternManifestPinsCleanLaunchersToTheForkRevision()
    {
        var document = ModPatchBundle.PinPatternManifest(Manifest, new string('a', 40));
        Assert.Equal($"https://raw.githubusercontent.com/AnomalyLabsIO/SCPSL-ModPatch/{new string('a', 40)}/Shared_Files/clean_launchers/6000.0.43f1/SCPSL.exe",
            document["versionRanges"]![0]!["cleanLauncherUrl"]!.GetValue<string>());
    }

    [Fact]
    public void StandardManifestPreservesMixedPatchesAndOptionalTargetsWhenPinningLaunchers()
    {
        string revision = new('a', 40);
        var expected = JsonNode.Parse(MixedManifest)!;
        foreach (var profile in expected["versionRanges"]!.AsArray())
            if (profile!["backend"]?.GetValue<string>() != "mono")
                profile["cleanLauncherUrl"] = $"https://raw.githubusercontent.com/{ModPatchBundle.Repository}/{revision}/Shared_Files/{ModPatchBundle.LauncherPath(profile["cleanLauncherPath"]!.GetValue<string>())}";
        var document = ModPatchBundle.PinPatternManifest(MixedManifest, revision);
        Assert.Equal(expected.ToJsonString(), document.ToJsonString());
    }

    [Theory]
    [InlineData("../SCPSL.exe")]
    [InlineData("clean_launchers/../SCPSL.exe")]
    [InlineData("https://example.com/SCPSL.exe")]
    public void PatternManifestRejectsLauncherPathsOutsideTheVersionedResource(string path)
    {
        var document = JsonNode.Parse(Manifest)!;
        document["versionRanges"]![0]!["cleanLauncherPath"] = path;
        Assert.Throws<InvalidDataException>(() => ModPatchBundle.PinPatternManifest(document.ToJsonString(), new string('a', 40)));
    }

    [Fact]
    public void LegacyOffsetManifestCannotSilentlyReplacePatternResources()
    {
        Assert.Throws<InvalidDataException>(() => ModPatchBundle.PinPatternManifest(LegacyManifest, new string('a', 40)));
    }

    [Theory]
    [InlineData("SCPSL ModPatch.exe")]
    [InlineData("patchinfo.json")]
    public void CorruptBundledCodeOrManifestAreRejected(string relative)
    {
        using var game = new TestGame();
        string root = CreateBundle(game.Root);
        _ = ModPatchBundle.Read(root);
        File.AppendAllText(Path.Combine(root, relative), "corrupt");
        Assert.Throws<InvalidDataException>(() => ModPatchBundle.Read(root));
    }

    [Fact]
    public void RecordOnlyBundleCanBeInspectedButCannotPatchLive()
    {
        using var game = new TestGame();
        string root = CreateBundle(game.Root);
        string path = Path.Combine(root, "bundle.json");
        var bundle = FileOps.ReadJson<ModPatchBundle>(path);
        bundle.Capabilities = [ModPatchBundle.PatchRecordCapability];
        FileOps.WriteJson(path, bundle);
        var installed = ModPatchBundle.Read(root);
        Assert.True(installed.SupportsPatchRecord);
        Assert.False(installed.SupportsLivePatch);
        bundle.Capabilities.Add(ModPatchBundle.BundleVersionCapability);
        FileOps.WriteJson(path, bundle);
        Assert.True(ModPatchBundle.Read(root).SupportsLivePatch);
    }

    [Theory]
    [InlineData("legacy-schema")]
    [InlineData("standalone-framework")]
    [InlineData("x86")]
    [InlineData("legacy-entrypoint")]
    [InlineData("self-contained")]
    [InlineData("missing-self-contained")]
    [InlineData("multiple-files")]
    [InlineData("missing-capabilities")]
    public void BundleRejectsPackagesOtherThanTheUnifiedNetSixBuild(string condition)
    {
        using var game = new TestGame();
        string root = CreateBundle(game.Root);
        string path = Path.Combine(root, "bundle.json");
        var bundle = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        switch (condition)
        {
            case "legacy-schema": bundle["schemaVersion"] = 1; break;
            case "standalone-framework": bundle["targetFramework"] = "net10.0-windows"; break;
            case "x86": bundle["runtimeIdentifier"] = "win-x86"; break;
            case "legacy-entrypoint": bundle["entryPoint"] = "SCPSL.ModPatch.Cli.exe"; break;
            case "self-contained": bundle["selfContained"] = true; break;
            case "missing-self-contained": bundle.Remove("selfContained"); break;
            case "multiple-files": bundle["singleFile"] = false; break;
            case "missing-capabilities": bundle.Remove("capabilities"); break;
        }
        File.WriteAllText(path, bundle.ToJsonString());
        Assert.Throws<InvalidDataException>(() => ModPatchBundle.Read(root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResourceUpdatesCacheTheStandardManifestAtAnImmutableForkRevision(bool mixed)
    {
        using var game = new TestGame();
        string manifest = mixed ? MixedManifest : Manifest;
        var requests = new List<string>();
        using var http = new HttpClient(new Handler(uri =>
        {
            requests.Add(uri.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(uri.Host == "api.github.com"
                ? JsonSerializer.Serialize(new { sha = new string('a', 40) }) : manifest) };
        }));
        var service = new PreparationService(_ => { }, http);
        var resources = await service.ResolvePatchResourcesAsync(Path.Combine(game.Root, ".modlaunch"), Path.Combine(game.Root, "adapter.exe"), default);
        Assert.Equal(new string('a', 40), resources.Revision);
        Assert.False(resources.UnavailableOnline);
        Assert.Contains($"https://raw.githubusercontent.com/AnomalyLabsIO/SCPSL-ModPatch/{new string('a', 40)}/Shared_Files/patchinfo.json", requests);
        Assert.DoesNotContain(requests, value => value.Contains("hopperlopip", StringComparison.Ordinal));
        Assert.Equal("patchinfo.json", Path.GetFileName(resources.Path));
        Assert.Equal(FileOps.Hash(resources.Path), resources.Sha256);
        Assert.Equal(ModPatchBundle.PinPatternManifest(manifest, resources.Revision).ToJsonString(),
            JsonNode.Parse(File.ReadAllText(resources.Path))!.ToJsonString());
    }

    [Fact]
    public async Task DisabledDefinitionChecksDoNotContactTheReleaseService()
    {
        using var game = new TestGame();
        CreateBundle(game.Root, MixedManifest);
        using var http = new HttpClient(new Handler(_ => throw new InvalidOperationException("Unexpected HTTP request.")));
        var service = new PreparationService(_ => { }, http);
        var resources = await service.ResolvePatchResourcesAsync(Path.Combine(game.Root, ".modlaunch"),
            Path.Combine(game.Root, "adapter.exe"), default, checkForUpdates: false);
        Assert.StartsWith("bundled-", resources.Revision);
        Assert.Equal(resources.Sha256, FileOps.Hash(resources.Path));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    public async Task UnpublishedOrOfflineForkUsesTheVerifiedBundledStandardManifest(HttpStatusCode status, bool mixed)
    {
        using var game = new TestGame();
        string manifest = mixed ? MixedManifest : Manifest;
        CreateBundle(game.Root, manifest);
        using var http = new HttpClient(new Handler(_ => new HttpResponseMessage(status)));
        var service = new PreparationService(_ => { }, http);
        var resources = await service.ResolvePatchResourcesAsync(Path.Combine(game.Root, ".modlaunch"), Path.Combine(game.Root, "adapter.exe"), default);
        Assert.StartsWith("bundled-", resources.Revision);
        Assert.True(resources.UnavailableOnline);
        Assert.Equal("patchinfo.json", Path.GetFileName(resources.Path));
        Assert.Equal(FileOps.Hash(resources.Path), resources.Sha256);
        Assert.Equal(ModPatchBundle.PinPatternManifest(manifest, new string('a', 40)).ToJsonString(),
            JsonNode.Parse(File.ReadAllText(resources.Path))!.ToJsonString());
    }

    [Fact]
    public async Task OfflineResourcesRejectAChangedBundledStandardManifest()
    {
        using var game = new TestGame();
        string root = CreateBundle(game.Root);
        File.AppendAllText(Path.Combine(root, "patchinfo.json"), "corrupt");
        using var http = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var service = new PreparationService(_ => { }, http);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ResolvePatchResourcesAsync(
            Path.Combine(game.Root, ".modlaunch"), Path.Combine(game.Root, "adapter.exe"), default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommentedPatchManifestWorksForPublishedAndBundledResources(bool offline)
    {
        using var game = new TestGame();
        string manifest = "// Comments are valid in this JSON file\n" +
            MixedManifest.Replace("\"versionRanges\":", "/* patch targets */ \"versionRanges\":");
        CreateBundle(game.Root, manifest);
        using var http = new HttpClient(new Handler(uri => offline
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(uri.Host == "api.github.com"
                    ? JsonSerializer.Serialize(new { sha = new string('a', 40) }) : manifest)
            }));
        var service = new PreparationService(_ => { }, http);
        var resources = await service.ResolvePatchResourcesAsync(Path.Combine(game.Root, ".modlaunch"),
            Path.Combine(game.Root, "adapter.exe"), default);

        Assert.Equal(offline, resources.UnavailableOnline);
        Assert.Equal(ModPatchBundle.PinPatternManifest(MixedManifest, new string('a', 40)).ToJsonString(),
            JsonNode.Parse(File.ReadAllText(resources.Path))!.ToJsonString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedLegacyOffsetFeedUsesTheVerifiedBundledPatternManifest(bool mixed)
    {
        using var game = new TestGame();
        string manifest = mixed ? MixedManifest : Manifest;
        CreateBundle(game.Root, manifest);
        var requests = new List<string>();
        using var http = new HttpClient(new Handler(uri =>
        {
            requests.Add(uri.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(uri.Host == "api.github.com"
                    ? JsonSerializer.Serialize(new { sha = new string('c', 40) }) : LegacyManifest)
            };
        }));
        var service = new PreparationService(_ => { }, http);
        var resources = await service.ResolvePatchResourcesAsync(Path.Combine(game.Root, ".modlaunch"), Path.Combine(game.Root, "adapter.exe"), default);
        Assert.Equal("bundled-" + new string('b', 64), resources.Revision);
        Assert.True(resources.UnavailableOnline);
        Assert.Contains($"https://raw.githubusercontent.com/AnomalyLabsIO/SCPSL-ModPatch/{new string('c', 40)}/Shared_Files/patchinfo.json", requests);
        Assert.Equal("patchinfo.json", Path.GetFileName(resources.Path));
        Assert.Equal(FileOps.Hash(resources.Path), resources.Sha256);
        Assert.Equal(ModPatchBundle.PinPatternManifest(manifest, new string('a', 40)).ToJsonString(),
            JsonNode.Parse(File.ReadAllText(resources.Path))!.ToJsonString());
    }

    [Theory]
    [InlineData("SCPSL ModPatch.exe")]
    [InlineData("patchinfo.json")]
    public async Task PublishedLegacyOffsetFeedRejectsChangedBundledResources(string relative)
    {
        using var game = new TestGame();
        string root = CreateBundle(game.Root);
        File.AppendAllText(Path.Combine(root, relative), "corrupt");
        using var http = new HttpClient(new Handler(uri => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(uri.Host == "api.github.com"
                ? JsonSerializer.Serialize(new { sha = new string('c', 40) }) : LegacyManifest)
        }));
        var service = new PreparationService(_ => { }, http);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ResolvePatchResourcesAsync(
            Path.Combine(game.Root, ".modlaunch"), Path.Combine(game.Root, "adapter.exe"), default));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("launcher")]
    [InlineData("patches")]
    [InlineData("null-entry")]
    [InlineData("empty-entry")]
    [InlineData("numeric-pattern")]
    [InlineData("empty-pattern")]
    public async Task InvalidOnlineManifestDoesNotSilentlyFallBackToTheBundle(string condition)
    {
        using var game = new TestGame();
        CreateBundle(game.Root);
        var manifest = JsonNode.Parse(LegacyManifest)!;
        switch (condition)
        {
            case "empty": manifest["versionRanges"] = new JsonArray(); break;
            case "launcher": manifest["versionRanges"]![0]!["cleanLauncherPath"] = "../SCPSL.exe"; break;
            case "patches": manifest["versionRanges"]![0]!["methods"]!["patchMethods"] = new JsonArray(); break;
            case "null-entry": manifest["versionRanges"]![0]!["methods"]!["patchMethods"]![0] = null; break;
            case "empty-entry": manifest["versionRanges"]![0]!["methods"]!["patchMethods"]![0] = new JsonObject(); break;
            case "numeric-pattern": manifest["versionRanges"]![0]!["methods"]!["patchMethods"]![0]!["patchPattern"] = 42; break;
            case "empty-pattern": manifest["versionRanges"]![0]!["methods"]!["patchMethods"]![0]!["patchPattern"] = ""; break;
        }
        using var http = new HttpClient(new Handler(uri => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(uri.Host == "api.github.com"
                ? JsonSerializer.Serialize(new { sha = new string('a', 40) })
                : manifest.ToJsonString())
        }));
        var service = new PreparationService(_ => { }, http);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ResolvePatchResourcesAsync(
            Path.Combine(game.Root, ".modlaunch"), Path.Combine(game.Root, "adapter.exe"), default));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("legacy-pattern")]
    [InlineData("unified-without-correction")]
    public async Task PublishedAdapterWithoutModPatchCorrectionUsesThePackagedForkEngine(string contents)
    {
        using var game = new TestGame();
        string cache = Path.Combine(game.Root, ".modlaunch");
        string bundled = Path.Combine(cache, "patching-tools/bundled");
        CreateBundle(bundled);
        string executable = Path.Combine(bundled, "SCPSL-ModLaunch.ModPatch.Headless.exe");
        File.WriteAllText(executable, "bundled helper; never executed");
        string published = CreateBundle(Path.Combine(game.Root, "published"));
        string publishedIdentityPath = Path.Combine(published, "bundle.json");
        var publishedIdentity = FileOps.ReadJson<ModPatchBundle>(publishedIdentityPath);
        publishedIdentity.Capabilities.Clear();
        FileOps.WriteJson(publishedIdentityPath, publishedIdentity);
        byte[] archive;
        using (var stream = new MemoryStream())
        {
            using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, true))
            {
                using (var writer = new StreamWriter(zip.CreateEntry("SCPSL-ModLaunch.ModPatch.Headless.exe").Open()))
                    writer.Write("legacy helper; never executed");
                if (contents == "legacy-pattern")
                    foreach (string relative in new[] { "ModPatch/bundle.json", "ModPatch/SCPSL.ModPatch.Cli.exe", "ModPatch/patchinfo.patterns.json" })
                        using (var writer = new StreamWriter(zip.CreateEntry(relative).Open()))
                            writer.Write("legacy pattern bundle; never executed");
                else if (contents == "unified-without-correction")
                    foreach (string fileName in new[] { "bundle.json", ModPatchBundle.Executable, ModPatchBundle.Manifest })
                    {
                        using var entryStream = zip.CreateEntry("ModPatch/" + fileName).Open();
                        entryStream.Write(File.ReadAllBytes(Path.Combine(published, fileName)));
                    }
            }
            archive = stream.ToArray();
        }
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(archive));
        string name = "SCPSL-ModLaunch.ModPatch.Headless-win-x64.zip";
        using var http = new HttpClient(new Handler(uri => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = uri.Host == "api.github.com" ? new StringContent(JsonSerializer.Serialize(new
            {
                draft = false, prerelease = false,
                assets = new[] { new { name, digest = "sha256:" + digest,
                    browser_download_url = "https://github.com/AnomalyLabsIO/SCPSL-ModLaunch/releases/download/v0.1.0/" + name } }
            })) : new ByteArrayContent(archive)
        }));
        var service = new PreparationService(_ => { }, http);
        Assert.Equal(Path.GetFullPath(executable), await service.ResolveAdapterAsync(cache, "AnomalyLabsIO/SCPSL-ModLaunch", default));
    }

    [Fact]
    public void CompleteForkReportVerifiesAllThreeOutputsAndPreservesOtherInputs()
    {
        using var fixture = new ReportFixture();
        var result = fixture.Validate();
        Assert.Equal(new Version(14, 2, 8), result.GameVersion);
        Assert.Equal("applied", Assert.Single(result.Patches.Where(patch => patch.Method == "Fixture$$Run")).Status);
        Assert.Equal("applied", Assert.Single(result.Patches.Where(patch => patch.Method == GameFileContract.BundleVersionPatchName)).Status);
        Assert.True(result.BundleVersion!.Matches("14.2.8", FileOps.Hash(Path.Combine(fixture.Game.Root, GameFileContract.BundleVersionPath))));
        Assert.True(result.MetadataNormalizedForParser);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("matching-build-type")]
    [InlineData("baseline")]
    [InlineData("engine")]
    [InlineData("definition")]
    [InlineData("profile")]
    [InlineData("game-version")]
    [InlineData("unity")]
    [InlineData("metadata-version")]
    [InlineData("missing-configured")]
    [InlineData("missing-byte-range")]
    [InlineData("wrong-configured-index")]
    [InlineData("wrong-configured-method")]
    [InlineData("unexpected-build-type")]
    [InlineData("wrong-build-type-byte")]
    public void PatchRecordMustDescribeTheVerifiedPatchInputsAndOutcomes(string condition)
    {
        using var fixture = new ReportFixture();
        fixture.Report["profile"] = "14.1.0 - Current";
        const string engine = "3.0.0+selected";
        string definitionHash = new('b', 64);
        string baselineHash = fixture.Originals["GameAssembly.dll"];
        var payload = PatchRecordFixture.Record(baselineHash, engine, definitionHash, "14.2.8");
        payload["profile"] = "14.1.0 - Current";
        payload["unityVersion"] = "6000.0.43f1";
        payload["metadataVersion"] = 31;
        var manifestObject = JsonNode.Parse(Manifest)!;
        var patches = payload["patches"]!.AsArray();
        if (condition != "missing-byte-range")
        {
            var write = patches[0]!["writes"]![0]!;
            write["fileOffset"] = 33;
            write["beforeHex"] = "01";
            write["afterHex"] = "00";
        }
        switch (condition)
        {
            case "baseline": payload["baseDllSha256"] = new string('a', 64); break;
            case "engine": payload["modPatchVersion"] = "3.0.0+different"; break;
            case "definition": payload["patchInfoSha256"] = new string('c', 64); break;
            case "profile": payload["profile"] = "Some other profile"; break;
            case "game-version": payload["gameVersion"] = "14.2.9"; break;
            case "unity": payload["unityVersion"] = "6000.4.11f1"; break;
            case "metadata-version": payload["metadataVersion"] = 39; break;
            case "missing-configured": patches.Clear(); break;
            case "wrong-configured-index": patches[0]!["writes"]![0]!["patchMethodIndex"] = 1; break;
            case "wrong-configured-method": patches[0]!["method"] = "Fixture$$Other"; break;
            case "matching-build-type":
            case "wrong-build-type-byte":
                var profile = manifestObject["versionRanges"]![0]!;
                profile["buildTypeOverride"] = condition == "matching-build-type" ? 0 : 1;
                profile["methods"]!["gameVersionMethod"] = new JsonObject { ["name"] = "Fixture$$Version" };
                goto case "unexpected-build-type";
            case "unexpected-build-type":
                patches.Add(JsonNode.Parse("""
                    {"method":"Fixture$$Version","writes":[{"source":"buildTypeOverride","fileOffset":32,
                    "beforeHex":"01","afterHex":"00"}]}
                    """));
                break;
        }
        byte[] image = PatchRecordFixture.Create(payload.ToJsonString());
        image[32] = 0;
        fixture.Game.Write("GameAssembly.dll", image);
        var record = GameAssemblyPatchRecord.Read(Path.Combine(fixture.Game.Root, "GameAssembly.dll"))!;
        using var report = JsonDocument.Parse(fixture.Report.ToJsonString());
        using var manifest = JsonDocument.Parse(manifestObject.ToJsonString());
        void Validate() => ForkPatchEngine.ValidatePatchRecord(record, report.RootElement, manifest.RootElement,
            engine, definitionHash, baselineHash);

        if (condition is "valid" or "matching-build-type") Validate();
        else Assert.Throws<InvalidDataException>(Validate);
    }

    [Theory]
    [InlineData("corrected")]
    [InlineData("already-correct")]
    [InlineData("metadata-write")]
    [InlineData("bundle-preserve")]
    [InlineData("missing-correction")]
    [InlineData("metadata-change")]
    [InlineData("bundle-change")]
    [InlineData("player-change")]
    [InlineData("same-player")]
    [InlineData("player-omitted")]
    [InlineData("same-player-changed")]
    [InlineData("profile-mismatch")]
    public void StandaloneCorrectsBundleVersionAndPreservesMetadataWithItsOwnPlayer(string scenario)
    {
        using var fixture = new ReportFixture(alreadyCorrect: scenario == "already-correct");
        if (scenario == "metadata-write") fixture.Report["metadataMode"] = "write";
        if (scenario == "bundle-preserve") fixture.Report["bundleVersionMode"] = "preserve";
        if (scenario == "missing-correction") fixture.Report["bundleVersion"] = null;
        if (scenario == "metadata-change") fixture.Game.Write(SessionTransaction.RuntimeMetadataPath, [41]);
        if (scenario == "bundle-change") fixture.Game.Write(GameFileContract.BundleVersionPath, [42]);
        if (scenario == "player-change") fixture.Game.Write("SCPSL.exe", [43]);
        if (scenario is "same-player" or "player-omitted" or "same-player-changed")
        {
            fixture.Report["modifiedFiles"]!.AsArray().RemoveAt(0);
            if (scenario != "player-omitted") fixture.Originals["SCPSL.exe"] = fixture.LauncherHash;
            if (scenario == "same-player-changed") fixture.Game.Write("SCPSL.exe", [46]);
        }
        if (scenario == "profile-mismatch") fixture.Report["metadataVersion"] = 32;
        // The manifest's old stock launcher version must not gate the staged player.
        using var manifest = JsonDocument.Parse(Manifest.Replace("6000.0.43f1", "6000.0.99f1"));
        using var report = JsonDocument.Parse(fixture.Report.ToJsonString());
        ForkPatchEngine.Prepared Validate() => ForkPatchEngine.ValidateResult(report.RootElement, manifest.RootElement,
            fixture.Game.Root, "6000.0.43f1", fixture.LauncherHash, fixture.Originals, requireCleanPlayer: false);
        if (scenario is not ("corrected" or "already-correct" or "same-player"))
        {
            Assert.Throws<InvalidDataException>(() => Validate());
            return;
        }
        var result = Validate();
        string status = scenario == "already-correct" ? "already-correct" : "applied";
        Assert.Equal(status, result.BundleVersion.Status);
        Assert.True(result.MetadataNormalizedForParser);
        Assert.Equal(status, Assert.Single(result.Patches.Where(patch => patch.Method == GameFileContract.BundleVersionPatchName)).Status);
        Assert.All(GameFileBackup.PatchPaths, path =>
            Assert.Equal(FileOps.Hash(Path.Combine(fixture.Game.Root, path)), result.VerifiedFiles[path]));
    }

    [Fact]
    public void AlreadyCorrectBundleVersionRequiresNoReportedChangeAndKeepsItsOutputIdentity()
    {
        using var fixture = new ReportFixture(alreadyCorrect: true);
        var result = fixture.Validate();
        Assert.Equal("already-correct", result.BundleVersion!.Status);
        Assert.Equal(fixture.Originals[GameFileContract.BundleVersionPath], result.BundleVersion.Sha256);
        Assert.Equal("already-correct", Assert.Single(result.Patches.Where(patch => patch.Method == GameFileContract.BundleVersionPatchName)).Status);
    }

    [Fact]
    public void TypeTreeOnlyRewriteIsRejected()
    {
        using var fixture = new ReportFixture(alreadyCorrect: true);
        string relative = GameFileContract.BundleVersionPath;
        string asset = Path.Combine(fixture.Game.Root, relative);
        File.AppendAllText(asset, "embedded types");
        fixture.Report["bundleVersion"]!["typeTreesAdded"] = true;
        fixture.Report["modifiedFiles"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
        {
            path = asset, beforeSha256 = fixture.Originals[relative], afterSha256 = FileOps.Hash(asset)
        }));
        Assert.Throws<InvalidDataException>(() => fixture.Validate());
    }

    [Fact]
    public void ManifestBuildTypeOverrideRequiresItsAdditionalAppliedOutcome()
    {
        using var fixture = new ReportFixture();
        var manifest = JsonNode.Parse(Manifest)!;
        manifest["versionRanges"]![0]!["buildTypeOverride"] = 0;
        manifest["versionRanges"]![0]!["methods"]!["gameVersionMethod"] = new JsonObject { ["name"] = "GameCore.Version$$.cctor" };
        fixture.Report["patches"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
        {
            name = "GameCore.Version$$.cctor (build type override)", status = "applied", message = "Build type set to Release (0)."
        }));
        var result = fixture.Validate(manifest.ToJsonString());
        Assert.Equal("applied", Assert.Single(result.Patches.Where(patch => patch.Method.EndsWith(" (build type override)"))).Status);
    }

    [Theory]
    [InlineData("missing-outcome")]
    [InlineData("unexpected-outcome")]
    [InlineData("wrong-name")]
    [InlineData("not-applied")]
    [InlineData("duplicate")]
    [InlineData("missing-method")]
    [InlineData("invalid-byte")]
    public void InvalidBuildTypeOverrideOutcomesCannotBeActivated(string condition)
    {
        using var fixture = new ReportFixture();
        var manifest = JsonNode.Parse(Manifest)!;
        var target = manifest["versionRanges"]![0]!;
        target["buildTypeOverride"] = 0;
        target["methods"]!["gameVersionMethod"] = new JsonObject { ["name"] = "GameCore.Version$$.cctor" };
        var outcome = JsonSerializer.SerializeToNode(new
        {
            name = "GameCore.Version$$.cctor (build type override)", status = "applied", message = "Build type set to Release (0)."
        })!;
        var outcomes = fixture.Report["patches"]!.AsArray();
        outcomes.Add(outcome);
        switch (condition)
        {
            case "missing-outcome": outcomes.RemoveAt(1); break;
            case "unexpected-outcome": target.AsObject().Remove("buildTypeOverride"); break;
            case "wrong-name": outcome["name"] = "Other$$Method (build type override)"; break;
            case "not-applied": outcome["status"] = "skipped-optional"; break;
            case "duplicate": outcomes.Add(JsonNode.Parse(outcome.ToJsonString())); break;
            case "missing-method": target["methods"]!.AsObject().Remove("gameVersionMethod"); break;
            case "invalid-byte": target["buildTypeOverride"] = 256; break;
        }
        Assert.Throws<InvalidDataException>(() => fixture.Validate(manifest.ToJsonString()));
    }

    [Fact]
    public void ForkReportUsesIndicesFromTheCompleteManifestIncludingMonoProfiles()
    {
        using var fixture = new ReportFixture();
        var manifest = JsonNode.Parse(Manifest)!;
        manifest["versionRanges"]!.AsArray().Insert(0, JsonNode.Parse(
            """{"backend":"mono","version":"Open-Beta 2.0","methods":{"patchMethods":[]}}"""));
        fixture.Report["profileIndex"] = 1;
        Assert.Equal(new Version(14, 2, 8), fixture.Validate(manifest.ToJsonString()).GameVersion);
        fixture.Report["profileIndex"] = 0;
        Assert.Throws<InvalidDataException>(() => fixture.Validate(manifest.ToJsonString()));
    }

    [Theory]
    [InlineData("success")]
    [InlineData("metadata-mode")]
    [InlineData("profile")]
    [InlineData("unity")]
    [InlineData("warning")]
    [InlineData("prepared")]
    [InlineData("missing")]
    [InlineData("optional")]
    [InlineData("omitted-output")]
    [InlineData("wrong-hash")]
    [InlineData("metadata-write")]
    [InlineData("outside-path")]
    [InlineData("bundle-mode")]
    [InlineData("bundle-missing-mode")]
    [InlineData("bundle-missing-result")]
    [InlineData("bundle-relative-path")]
    [InlineData("bundle-outside-path")]
    [InlineData("bundle-invalid-before")]
    [InlineData("bundle-component-overflow")]
    [InlineData("bundle-overlong-field")]
    [InlineData("bundle-wrong-after")]
    [InlineData("bundle-wrong-status")]
    [InlineData("bundle-invalid-type-tree-outcome")]
    [InlineData("bundle-unreported-change")]
    [InlineData("bundle-wrong-before-hash")]
    [InlineData("bundle-wrong-after-hash")]
    [InlineData("bundle-unchanged-applied")]
    public void InvalidOrPartialForkResultsCannotBeActivated(string condition)
    {
        using var fixture = new ReportFixture();
        var report = fixture.Report;
        switch (condition)
        {
            case "success": report["success"] = false; break;
            case "metadata-mode": report["metadataMode"] = "write"; break;
            case "profile": report["profileIndex"] = 8; break;
            case "unity": report["unityVersion"] = "different"; break;
            case "warning": report["warnings"]!.AsArray().Add("unverified file"); break;
            case "prepared": report["patches"]![0]!["status"] = "prepared"; break;
            case "missing": report["patches"]![0]!["status"] = "skipped-missing"; break;
            case "optional": report["patches"]![0]!["status"] = "skipped-optional"; break;
            case "omitted-output": report["modifiedFiles"]!.AsArray().RemoveAt(0); break;
            case "wrong-hash": report["modifiedFiles"]![0]!["afterSha256"] = new string('f', 64); break;
            case "metadata-write": File.AppendAllText(Path.Combine(fixture.Game.Root, SessionTransaction.RuntimeMetadataPath), "changed"); break;
            case "outside-path": report["modifiedFiles"]![0]!["path"] = Path.Combine(fixture.Game.Root, "..", "other.exe"); break;
            case "bundle-mode": report["bundleVersionMode"] = "preserve"; break;
            case "bundle-missing-mode": report.Remove("bundleVersionMode"); break;
            case "bundle-missing-result": report.Remove("bundleVersion"); break;
            case "bundle-relative-path": report["bundleVersion"]!["path"] = GameFileContract.BundleVersionPath; break;
            case "bundle-outside-path": report["bundleVersion"]!["path"] = Path.Combine(fixture.Game.Root, "outside"); break;
            case "bundle-invalid-before": report["bundleVersion"]!["before"] = "unknown"; break;
            case "bundle-component-overflow": report["bundleVersion"]!["before"] = "14.256.0"; break;
            case "bundle-overlong-field": report["bundleVersion"]!["before"] = "14.0000.0"; break;
            case "bundle-wrong-after": report["bundleVersion"]!["after"] = "14.1.0"; break;
            case "bundle-wrong-status": report["bundleVersion"]!["status"] = "already-correct"; break;
            case "bundle-invalid-type-tree-outcome": report["bundleVersion"]!["typeTreesAdded"] = "true"; break;
            case "bundle-unreported-change": report["modifiedFiles"]!.AsArray().RemoveAt(2); break;
            case "bundle-wrong-before-hash": report["modifiedFiles"]![2]!["beforeSha256"] = new string('F', 64); break;
            case "bundle-wrong-after-hash": report["modifiedFiles"]![2]!["afterSha256"] = new string('F', 64); break;
            case "bundle-unchanged-applied": fixture.Game.Write(GameFileContract.BundleVersionPath, fixture.Game.Originals[GameFileContract.BundleVersionPath]); break;
        }
        Assert.Throws<InvalidDataException>(() => fixture.Validate());
    }

    private static string CreateBundle(string parent, string manifest = Manifest)
    {
        string root = Path.Combine(parent, "ModPatch");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, ModPatchBundle.Executable), "mock .NET 6 identity; never executed");
        File.WriteAllText(Path.Combine(root, ModPatchBundle.Manifest), manifest);
        FileOps.WriteJson(Path.Combine(root, "bundle.json"), new ModPatchBundle
        {
            SchemaVersion = 2, SourceRepository = ModPatchBundle.Repository,
            SourceRevision = new string('a', 40), SourceSha256 = new string('b', 64),
            TargetFramework = "net6.0-windows", RuntimeIdentifier = "win-x64", EntryPoint = ModPatchBundle.Executable,
            SingleFile = true, SelfContained = false,
            Capabilities = [ModPatchBundle.BundleVersionCapability],
            Files = [new PreparedFile(ModPatchBundle.Executable, FileOps.Hash(Path.Combine(root, ModPatchBundle.Executable))),
                new PreparedFile(ModPatchBundle.Manifest, FileOps.Hash(Path.Combine(root, ModPatchBundle.Manifest)))]
        });
        return root;
    }

    private sealed class Handler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request.RequestUri!));
    }

    [Theory]
    [InlineData("corrected")]
    [InlineData("already-correct")]
    [InlineData("unreported")]
    [InlineData("other-byte")]
    [InlineData("wrong-mode")]
    [InlineData("wrong-clean-player")]
    public void UpstreamVerifiesEachMetadataWriteAgainstOriginalAndReport(string scenario)
    {
        using var fixture = new ReportFixture();
        const string metadata = SessionTransaction.RuntimeMetadataPath;
        string path = FileOps.SafePath(fixture.Game.Root, metadata);
        string original = FileOps.SafePath(fixture.Game.Root, "original.dat");
        byte[] bytes = File.ReadAllBytes(path);
        if (scenario == "already-correct") System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), 31);
        File.WriteAllBytes(original, bytes);
        fixture.Originals[metadata] = FileOps.Hash(original);
        fixture.Report["metadataMode"] = scenario == "wrong-mode" ? "preserve" : "write";
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), 31);
        if (scenario == "other-byte") bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        if (scenario is not ("already-correct" or "unreported"))
            fixture.Report["modifiedFiles"]!.AsArray().Add(new JsonObject
            {
                ["path"] = path, ["beforeSha256"] = fixture.Originals[metadata], ["afterSha256"] = FileOps.Hash(path)
            });
        using var report = JsonDocument.Parse(fixture.Report.ToJsonString());
        using var manifest = JsonDocument.Parse(scenario == "wrong-clean-player" ? Manifest.Replace("6000.0.43f1", "6000.0.99f1") : Manifest);
        ForkPatchEngine.Prepared Validate() => ForkPatchEngine.ValidateResult(report.RootElement, manifest.RootElement,
            fixture.Game.Root, "6000.0.43f1", fixture.LauncherHash, fixture.Originals, originalMetadata: original);
        if (scenario is "corrected" or "already-correct") Assert.Equal(31, Validate().MetadataVersion);
        else Assert.Throws<InvalidDataException>(Validate);
    }

    private sealed class ReportFixture : IDisposable
    {
        internal TestGame Game { get; } = new();
        internal Dictionary<string, string> Originals { get; }
        internal string LauncherHash { get; }
        internal JsonObject Report { get; }
        internal ReportFixture(bool alreadyCorrect = false)
        {
            if (alreadyCorrect) Game.Write(GameFileContract.BundleVersionPath, TestGame.BundleBytes("14.2.8"));
            Originals = Game.Originals.Keys.ToDictionary(name => name, name => FileOps.Hash(Path.Combine(Game.Root, name)));
            foreach (string name in new[] { "SCPSL.exe", "GameAssembly.dll" }) File.AppendAllText(Path.Combine(Game.Root, name), "prepared");
            if (!alreadyCorrect) Game.Write(GameFileContract.BundleVersionPath, TestGame.BundleBytes("14.2.8"));
            LauncherHash = FileOps.Hash(Path.Combine(Game.Root, "SCPSL.exe"));
            Report = JsonSerializer.SerializeToNode(new
            {
                schemaVersion = 1, success = true, exitCode = 0, command = "patch", stage = "complete", error = (object?)null,
                metadataMode = "preserve", metadataVersion = 31, metadataNormalizedForParser = true,
                bundleVersionMode = "correct", bundleVersion = new
                {
                    path = Path.Combine(Game.Root, GameFileContract.BundleVersionPath), before = alreadyCorrect ? "14.2.8" : "14.1.0",
                    after = "14.2.8", status = alreadyCorrect ? "already-correct" : "applied"
                },
                unityVersion = "6000.0.43f1", gameVersion = "14.2.8", profileIndex = 0, warnings = Array.Empty<string>(),
                patches = new[] { new { name = "Fixture$$Run", status = "applied", message = "prepared" } },
                modifiedFiles = (alreadyCorrect ? new[] { "SCPSL.exe", "GameAssembly.dll" } : new[] { "SCPSL.exe", "GameAssembly.dll", GameFileContract.BundleVersionPath }).Select(name => new
                { path = Path.Combine(Game.Root, name), beforeSha256 = Originals[name], afterSha256 = FileOps.Hash(Path.Combine(Game.Root, name)) })
            })!.AsObject();
        }
        internal ForkPatchEngine.Prepared Validate(string manifestText = Manifest)
        {
            using var report = JsonDocument.Parse(Report.ToJsonString());
            using var manifest = JsonDocument.Parse(manifestText);
            return ForkPatchEngine.ValidateResult(report.RootElement, manifest.RootElement, Game.Root, "6000.0.43f1", LauncherHash, Originals);
        }
        public void Dispose() => Game.Dispose();
    }
}
