using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class LoaderCutoverTests
{
    private const string Proxy = GameFileBackup.ProxyPath;
    private const string Bootstrap = RuntimeInstallation.Bootstrap;
    private const string Layer = RuntimeInstallation.CompatibilityLayer;
    private const string Metadata = SessionTransaction.RuntimeMetadataPath;
    private const string Bundle = GameFileContract.BundleVersionPath;
    private const LoaderMode Standalone = LoaderMode.Standalone;
    private const LoaderMode Upstream = LoaderMode.Upstream;

    [Fact]
    public void SavedUpstreamAllowsDormantAudioPreferenceButRejectsExplicitEnable()
    {
        using var game = new TestGame();
        game.Write(".modlaunch/settings.json", """{"loaderMode":"Upstream","enableFastResources":true}"""u8.ToArray());
        var settings = ModLaunchSettings.Load(game.Root);
        Assert.Equal(Upstream, GameArguments.Parse(["--modlaunch-cli"]).ResolveLoader(settings));
        Assert.Equal(Upstream, GameArguments.Parse(GuiLaunchActions.ArgumentsFor(GuiLaunchAction.Launch)).ResolveLoader(settings));
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--fast-resources=true"]).ResolveLoader(settings));
        Assert.Equal(Standalone, GameArguments.Parse(["--new-melonloader=true"]).ResolveLoader(settings));
        Assert.Equal(Upstream, settings.LoaderMode);
        Assert.True(settings.EnableFastResources);
        Assert.Equal(Upstream, GameArguments.Parse(["--new-melonloader=false", "--fast-resources=false"])
            .ResolveLoader(new ModLaunchSettings()));
    }

    [Fact]
    public void ActionsKeepRepairsUpdatesAndOfflineUseSeparate()
    {
        Assert.Equal(UpdatePolicy.Repair, GameArguments.Parse(GuiLaunchActions.ArgumentsFor(GuiLaunchAction.Launch)).Updates);
        Assert.Equal(UpdatePolicy.Update, GameArguments.Parse(GuiLaunchActions.ArgumentsFor(GuiLaunchAction.UpdateAndLaunch)).Updates);
        var options = GameArguments.Parse(["--modlaunch-no-check-updates", "--modlaunch-loader=upstream", "--", "--modlaunch-loader=standalone"]);
        Assert.Equal(UpdatePolicy.Offline, options.Updates);
        Assert.Equal(Upstream, options.Loader);
        Assert.Equal(new[] { "--", "--modlaunch-loader=standalone" }, options.GameArguments);
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--modlaunch-loader=nightly"]));
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--modlaunch-loader=upstream", "--modlaunch-loader=standalone"]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LegacyUpdatePreferenceCannotChangeLaunchOrDiscardOtherSettings(bool oldChecks)
    {
        using var game = new TestGame();
        string path = FileOps.SafePath(game.Root, ".modlaunch/settings.json");
        FileOps.WriteJson(path, new { checkForUpdates = oldChecks, enableFastResources = true, futureSetting = 42 });
        var settings = ModLaunchSettings.Load(game.Root);
        Assert.Equal(Standalone, settings.LoaderMode);
        settings.LoaderMode = Upstream;
        settings.Save(game.Root);
        settings = ModLaunchSettings.Load(game.Root);
        Assert.Equal(Upstream, settings.LoaderMode);
        Assert.True(settings.EnableFastResources);
        Assert.Equal(42, settings.OtherSettings!["futureSetting"].GetInt32());
        Assert.Equal(UpdatePolicy.Repair, GameArguments.Parse(["--modlaunch-cli"]).Updates);
    }

    [Fact]
    public async Task OldStandaloneRuntimePinAllowsOnlyTheSameInputsToMigrate()
    {
        using var f = new Fixture();
        await f.Seed();
        f.Interrupt = true;
        await Assert.ThrowsAsync<IOException>(() => f.Prepare(Standalone, UpdatePolicy.Offline));
        f.Interrupt = false;
        string journal = f.PathOf(PersistentInstallation.PendingRuntimePath);
        var pending = RuntimeRelease.ReadPending(journal);
        var tools = await f.Tools.ResolvePatchAsync(false, _ => false, default);
        string player = FileOps.Hash(f.PathOf("SCPSL.exe"));
        string old = PersistentTools.Hash(Encoding.UTF8.GetBytes(
            $"modding-player\n{tools.Fingerprint}\n{player}\nmetadata=preserve\nbundle-version=preserve"));
        Assert.NotEqual(old, pending.PatchFingerprint);
        FileOps.WriteJson(journal, pending with { PatchFingerprint = new string('a', 64) });
        await Assert.ThrowsAsync<IOException>(() => f.Prepare(Standalone, UpdatePolicy.Offline));
        FileOps.WriteJson(journal, pending with { PatchFingerprint = old });
        await f.Prepare(Standalone, UpdatePolicy.Offline);
        Assert.False(File.Exists(journal));
        f.AssertMode(Standalone);
    }

    [Fact]
    public async Task SwitchingBothWaysRecoversFromInterruptionAndRetainsOriginalsAndUserFiles()
    {
        using var f = new Fixture();
        await f.Seed();
        await f.Prepare(Standalone);
        f.AssertMode(Standalone);
        Assert.Empty(f.Feed.Requests);
        f.Game.Write(RuntimeInstallation.GeneratorConfig, Encoding.UTF8.GetBytes("[Il2CppAssemblyGenerator]\nGameAssemblyHash = \"old\"\nOther = true\n"));
        f.Game.Write(Layer, [11, 22]);
        f.Game.Write(Bootstrap, [33, 44]);
        f.Interrupt = true;
        await Assert.ThrowsAsync<IOException>(() => f.Prepare(Upstream, UpdatePolicy.Update));
        var pending = RuntimeRelease.ReadPending(f.PathOf(PersistentInstallation.PendingRuntimePath));
        Assert.Equal(Upstream, pending.Mode);
        Assert.Null(pending.Modding);
        Assert.Equal(PersistentTools.Hash(f.Feed.Loader), pending.Compatibility!.ArchiveSha256);
        Assert.Equal("v0.7.6", pending.MelonLoader.Tag);
        Assert.False(f.Exists(Proxy));
        Assert.False(f.Exists(Bootstrap));
        Assert.Equal(new byte[] { 11, 22 }, File.ReadAllBytes(f.PathOf(Layer)));
        Assert.Contains(ModdingSource.Loader.Api, f.Feed.Requests);
        Assert.DoesNotContain(f.Feed.Requests, url => url.Contains("SCPSL.Modding"));
        f.Feed.Requests.Clear();
        f.Interrupt = false;
        await f.Prepare(Upstream, UpdatePolicy.Offline);
        Assert.Empty(f.Feed.Requests);
        f.AssertMode(Upstream);
        Assert.False(f.Exists(PersistentInstallation.PendingRuntimePath));
        Assert.Contains("Other = true", File.ReadAllText(f.PathOf(RuntimeInstallation.GeneratorConfig)));
        Assert.DoesNotContain("old", File.ReadAllText(f.PathOf(RuntimeInstallation.GeneratorConfig)));
        Assert.Single(Directory.EnumerateFiles(f.PathOf(".modlaunch/runtime-history"), Path.GetFileName(Bootstrap) + ".bak", SearchOption.AllDirectories));
        Assert.Single(Directory.EnumerateFiles(f.PathOf(".modlaunch/runtime-history"), Path.GetFileName(Layer) + ".bak", SearchOption.AllDirectories));

        File.Delete(f.PathOf(Proxy));
        File.Delete(f.PathOf("SCPSL.exe"));
        await f.Prepare(Upstream);
        f.AssertMode(Upstream);
        var time = File.GetLastWriteTimeUtc(f.PathOf(Proxy));
        await f.Prepare(Upstream);
        Assert.Equal(time, File.GetLastWriteTimeUtc(f.PathOf(Proxy)));
        Assert.Empty(f.Feed.Requests);
        f.Interrupt = true;
        await Assert.ThrowsAsync<IOException>(() => f.Prepare(Standalone));
        Assert.False(f.Exists(Proxy));
        f.Interrupt = false;
        // A different choice on restart must finish the pinned transaction first.
        await f.Prepare(Upstream);
        f.AssertMode(Upstream);
        await f.Prepare(Standalone);
        f.AssertMode(Standalone);
        Assert.Empty(f.Feed.Requests);
        await f.Prepare(Upstream);
        Assert.True(new GameFileBackup(f.Game.Root).Restore(_ => false));
        Assert.False(f.Exists(Proxy));
        foreach (var (path, original) in f.Game.Originals) Assert.Equal(original, File.ReadAllBytes(f.PathOf(path)));
        Assert.Equal("user owned Mods/user.dll", File.ReadAllText(f.PathOf("Mods/user.dll")));
    }

    [Fact]
    public async Task UpstreamDownloadsOnlyTheTwoLoaderBundlesAndUpdatesTheLayerIndependently()
    {
        using var f = new Fixture();
        await f.Prepare(Upstream, UpdatePolicy.Update);
        f.AssertMode(Upstream);
        Assert.DoesNotContain(f.Feed.Requests, url => url.Contains(ModdingSource.Snapshot.Repository));
        Assert.Single(f.Feed.Requests.Where(url => url.EndsWith("/" + ModdingSource.Standalone)));
        Assert.Single(f.Feed.Requests.Where(url => url.EndsWith("/" + ModdingSource.Upstream)));
        var unchanged = new[] { "SCPSL.exe", Proxy, "MelonLoader/net6/MelonLoader.dll", "GameAssembly.dll" }
            .ToDictionary(f.PathOf, path => File.GetLastWriteTimeUtc(f.PathOf(path)));
        f.Feed.PublishLayer();
        f.Feed.Requests.Clear();
        await f.Prepare(Upstream, UpdatePolicy.Update);
        f.AssertMode(Upstream);
        Assert.All(unchanged, item => Assert.Equal(item.Value, File.GetLastWriteTimeUtc(item.Key)));
        Assert.EndsWith("/" + ModdingSource.Standalone, Assert.Single(f.Feed.Requests.Where(url => url.EndsWith(".zip"))));
        f.Feed.Requests.Clear();
        await f.Prepare(Upstream);
        Assert.Empty(f.Feed.Requests);
        Assert.Equal(UpdateState.Current, (await f.Probe(Upstream)).State);
    }

    [Fact]
    public async Task MissingAndLocallyReplacedLayersRepairOfflineWithoutMixingEntrypoints()
    {
        using var f = new Fixture();
        await f.Prepare(Upstream, UpdatePolicy.Update);
        string marker = f.PathOf(".modlaunch/runtime-owner.json");
        var old = RuntimeInstallation.ReadOwnership(f.Game.Root);
        old.CompatibilityArchiveSha256 = null;
        old.InstalledPaths!.Remove(Layer);
        old.OwnedPaths.Remove(Layer);
        old.Files.RemoveAll(file => file.RelativePath == Layer);
        FileOps.WriteJson(marker, old);
        File.Delete(f.PathOf(Layer));
        Assert.Contains("SCP:SL compatibility layer", (await f.Probe(Upstream)).Details);
        f.Feed.Requests.Clear();
        await f.Prepare(Upstream, UpdatePolicy.Offline);
        f.AssertMode(Upstream);
        f.Game.Write(Layer, [9, 5, 2]);
        Assert.Throws<InvalidDataException>(() => new GameFileBackup(f.Game.Root).VerifyLaunch(_ => { }, Upstream));
        await f.Prepare(Upstream, UpdatePolicy.Offline);
        f.AssertMode(Upstream);
        Assert.Empty(f.Feed.Requests);
        string preserved = Assert.Single(Directory.EnumerateFiles(f.PathOf(".modlaunch/runtime-history"),
            Path.GetFileName(Layer) + ".bak", SearchOption.AllDirectories));
        Assert.Equal(new byte[] { 9, 5, 2 }, File.ReadAllBytes(preserved));
    }

    [Fact]
    public async Task OlderStandaloneBundleCannotRunItsStartupHooksUnderTheProxy()
    {
        using var f = new Fixture();
        f.Feed.PublishLayer("legacy");
        await f.Seed();
        await f.Prepare(Standalone);
        var error = await Assert.ThrowsAsync<IOException>(() => f.Prepare(Upstream, UpdatePolicy.Update));
        Assert.Contains("compatibility layer", error.Message);
        f.AssertMode(Standalone);
        Assert.False(f.Exists(PersistentInstallation.PendingRuntimePath));
        f.Feed.Requests.Clear();
        await Assert.ThrowsAsync<IOException>(() => f.Prepare(Upstream, UpdatePolicy.Offline));
        Assert.Empty(f.Feed.Requests);
        f.Feed.PublishLayer();
        await f.Prepare(Upstream);
        f.AssertMode(Upstream);
        Assert.All(f.Feed.Requests, url => Assert.Contains(ModdingSource.Loader.Repository, url));
    }

    [Theory]
    [InlineData(UpdatePolicy.Offline)]
    [InlineData(UpdatePolicy.Repair)]
    [InlineData(UpdatePolicy.Update)]
    public async Task InterruptedLayerRecoveryAdvancesBeyondThePinnedBundleOnlyOnExplicitUpdate(UpdatePolicy policy)
    {
        using var f = new Fixture();
        await f.Prepare(Upstream, UpdatePolicy.Update);
        f.Feed.PublishLayer();
        var pinned = f.Feed.LayerImage;
        string digest = PersistentTools.Hash(f.Feed.Loader);
        f.Interrupt = true;
        await Assert.ThrowsAsync<IOException>(() => f.Prepare(Upstream, UpdatePolicy.Update));
        var pending = RuntimeRelease.ReadPending(f.PathOf(PersistentInstallation.PendingRuntimePath));
        Assert.Equal(digest, pending.Compatibility!.ArchiveSha256);
        f.Interrupt = false;
        f.Feed.PublishLayer();
        await f.Seed();
        f.Feed.Requests.Clear();
        await f.Prepare(Upstream, policy);
        Assert.False(f.Exists(PersistentInstallation.PendingRuntimePath));
        if (policy == UpdatePolicy.Update)
        {
            Assert.Contains(ModdingSource.Official.Api, f.Feed.Requests);
            Assert.Contains(ModdingSource.Loader.Api, f.Feed.Requests);
            Assert.DoesNotContain(ModdingSource.Snapshot.Api, f.Feed.Requests);
            f.AssertMode(Upstream);
            return;
        }
        Assert.Equal(pinned, File.ReadAllBytes(f.PathOf(Layer)));
        Assert.Equal(digest, RuntimeInstallation.ReadOwnership(f.Game.Root).CompatibilityArchiveSha256);
        Assert.Empty(f.Feed.Requests);
        Assert.Equal(UpdateState.Available, (await f.Probe(Upstream)).State);
    }

    [Fact]
    public async Task AnAudioConflictDoesNotCommitTheSwitchOrRemoveTheWorkingLoader()
    {
        using var f = new Fixture();
        await f.Seed();
        await f.Prepare(Standalone);
        f.Game.Write(FastResources.Receipt, """{"Enabled":true}"""u8.ToArray());
        f.AudioConflict = true;
        var error = await Assert.ThrowsAsync<IOException>(() => f.Prepare(Upstream, UpdatePolicy.Update));
        Assert.Contains("audio conflict", error.Message);
        Assert.False(f.Exists(PersistentInstallation.PendingRuntimePath));
        Assert.True(f.Exists(FastResources.Receipt));
        f.AssertMode(Standalone);
        await f.Prepare(Standalone, UpdatePolicy.Offline);
        f.AudioConflict = false;
        await f.Prepare(Upstream, UpdatePolicy.Offline);
        Assert.False(f.Exists(FastResources.Receipt));
        f.AssertMode(Upstream);
    }

    [Fact]
    public async Task PreCutoverStandaloneOwnershipAndPatchRemainReusable()
    {
        using var f = new Fixture();
        await f.Seed();
        await f.Prepare(Standalone);
        string backup = f.PathOf(".modlaunch/backup-state.json");
        string runtime = f.PathOf(".modlaunch/runtime-owner.json");
        var state = JsonNode.Parse(File.ReadAllText(backup))!.AsObject();
        var owner = JsonNode.Parse(File.ReadAllText(runtime))!.AsObject();
        Assert.True(state["patch"]!.AsObject().Remove("mode"));
        Assert.True(owner.Remove("mode"));
        File.WriteAllText(backup, state.ToJsonString());
        File.WriteAllText(runtime, owner.ToJsonString());
        var original = FileOps.Hash(backup);
        var loader = FileOps.Hash(runtime);
        await f.Prepare(Standalone);
        f.AssertMode(Standalone);
        Assert.Equal(original, FileOps.Hash(backup));
        Assert.Equal(loader, FileOps.Hash(runtime));
        Assert.Empty(f.Feed.Requests);
    }

    [Fact]
    public async Task CleanCopyRetiresTheUpstreamProxyAndKeepsTheRetainedPlayerOutOfTheBackup()
    {
        using var f = new Fixture();
        using var source = PersistentGameTests.NewRecordGame();
        source.Write(Proxy, [1, 2, 3]);
        await f.Prepare(Upstream, UpdatePolicy.Update);
        var player = FileOps.Hash(f.PathOf("SCPSL.exe"));
        await GameInstallCopy.RefreshAsync(Path.Combine(source.Root, "SCPSL.exe"), f.Game.Root, new Progress<GameCopyProgress>(), default);
        Assert.False(f.Exists(Proxy));
        Assert.Equal(player, FileOps.Hash(f.PathOf("SCPSL.exe")));
        Assert.Equal("Unpatched", new GameFileBackup(f.Game.Root).InspectPatch().PatchState);
        await f.Prepare(Upstream);
        f.AssertMode(Upstream);
        Assert.Equal(f.Game.Originals["SCPSL.exe"], File.ReadAllBytes(f.PathOf(".modlaunch/backup/SCPSL.exe")));
    }

    [Fact]
    public async Task ProbeOnlyReadsMetadataAndFollowsTheSelectedFeeds()
    {
        using var f = new Fixture();
        await f.Seed();
        await f.Prepare(Standalone);
        var before = f.Snapshot();
        Assert.Equal(UpdateState.Current, (await f.Probe(Standalone)).State);
        Assert.Contains(ModdingSource.Snapshot.Api, f.Feed.Requests);
        Assert.Contains(ModdingSource.Loader.Api, f.Feed.Requests);
        Assert.DoesNotContain(ModdingSource.Official.Api, f.Feed.Requests);
        Assert.Contains(f.Feed.Requests, url => url.Contains(LauncherUpdater.Repository));
        Assert.Contains(f.Feed.Requests, url => url.Contains("patchinfo.json"));
        f.Feed.Changed = "loader";
        Assert.Equal(UpdateState.Available, (await f.Probe(Standalone)).State);
        f.Feed.Changed = "player";
        Assert.Equal(UpdateState.Available, (await f.Probe(Standalone)).State);
        f.Feed.Changed = "launcher";
        Assert.Equal(UpdateState.Available, (await f.Probe(Standalone)).State);
        f.Feed.Changed = "definition";
        Assert.Equal(UpdateState.Available, (await f.Probe(Standalone)).State);
        f.Feed.Changed = "partial";
        var partial = await f.Probe(Standalone);
        Assert.Equal(UpdateState.Available, partial.State);
        Assert.Contains("patch definitions", partial.Details);
        Assert.Contains("Could not check ModPatch", partial.Details);
        f.Feed.Changed = "offline";
        Assert.Equal(UpdateState.Warning, (await f.Probe(Standalone)).State);
        Assert.All(f.Feed.Requests, url => Assert.StartsWith("https://api.github.com/", url));
        Assert.Equal(before, f.Snapshot());
        File.Delete(f.PathOf(Bootstrap));
        Assert.Equal(UpdateState.Available, (await f.Probe(Standalone)).State);
        f.Feed.Requests.Clear();
        f.Feed.Changed = "";
        Assert.Equal(UpdateState.Available, (await f.Probe(Upstream)).State);
        Assert.Contains(ModdingSource.Official.Api, f.Feed.Requests);
        Assert.Contains(ModdingSource.Loader.Api, f.Feed.Requests);
        Assert.DoesNotContain(ModdingSource.Snapshot.Api, f.Feed.Requests);
        await f.Prepare(Upstream, UpdatePolicy.Update);
        f.Feed.Requests.Clear();
        Assert.Equal(UpdateState.Current, (await f.Probe(Upstream)).State);
        f.Feed.Changed = "loader";
        var layer = await f.Probe(Upstream);
        Assert.Equal(UpdateState.Available, layer.State);
        Assert.Contains("SCP:SL compatibility layer", layer.Details);
        f.Feed.Changed = "player";
        Assert.Equal(UpdateState.Current, (await f.Probe(Upstream)).State);
        f.Feed.Changed = "upstream";
        Assert.Equal(UpdateState.Available, (await f.Probe(Upstream)).State);
        Assert.All(f.Feed.Requests, url => Assert.StartsWith("https://api.github.com/", url));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Probe(Upstream, cancelled.Token));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("both")]
    [InlineData("layer")]
    [InlineData("prerelease")]
    [InlineData("retagged")]
    public async Task RejectsUnsafeOrIncompleteOfficialAssets(string defect)
    {
        using var f = new Fixture();
        f.Feed.Changed = defect;
        if (defect is "prerelease" or "retagged")
            await Assert.ThrowsAsync<InvalidDataException>(() => f.Tools.Modding.LatestAsync(ModdingSource.Official, null, default));
        else
        {
            var release = await f.Tools.Modding.LatestAsync(ModdingSource.Official, null, default);
            await Assert.ThrowsAsync<InvalidDataException>(() => f.Tools.Modding.ResolveAsync(
                ModdingSource.Official, release, UpdatePolicy.Repair, default));
        }
        Assert.False(f.Exists(Proxy));
        Assert.False(f.Exists(".modlaunch/" + ModdingSource.Official.Metadata));
    }

    [Fact]
    public async Task UpstreamPatchFailureDoesNotPinADeadEndForTheStandaloneRetry()
    {
        using var f = new Fixture();
        await f.Seed();
        await f.Prepare(Standalone);
        f.FailPatch = true;
        var error = await Assert.ThrowsAsync<PatchFallbackUnavailableException>(() => f.Prepare(Upstream, UpdatePolicy.Update));
        Assert.Contains("standalone", error.Message);
        Assert.False(f.Exists(PersistentInstallation.PendingRuntimePath));
        Assert.False(f.Exists(Proxy));
        f.FailPatch = false;
        await f.Prepare(Standalone, UpdatePolicy.Offline);
        f.AssertMode(Standalone);
    }

    [Fact]
    public async Task MissingLayerAndUnavailableOfflinePackageGiveReinstallGuidance()
    {
        using var f = new Fixture();
        await f.Seed();
        File.Delete(f.PathOf(".modlaunch/" + ModdingSource.Loader.Metadata));
        var error = await Assert.ThrowsAsync<PatchFallbackUnavailableException>(() => f.Prepare(Standalone, UpdatePolicy.Offline));
        Assert.Contains("Reinstall the full SCPSL-ModLaunch package", error.Message);
        Assert.Empty(f.Feed.Requests);
    }

    [Fact]
    public async Task RepairUsesOnlyTheMissingFeedAndHonorsAnOfflineOverride()
    {
        using var f = new Fixture();
        await f.Seed();
        await f.Prepare(Standalone);
        var minimal = f.Tools.Modding.CachedRelease(ModdingSource.Snapshot, default)!;
        File.Delete(f.PathOf(".modlaunch/tools/SCPSL.Modding/" + minimal.ArchiveSha256[..16] + "/SCPSL.exe"));
        await Assert.ThrowsAsync<IOException>(() => f.Prepare(Standalone, UpdatePolicy.Offline));
        Assert.Empty(f.Feed.Requests);
        await f.Prepare(Standalone);
        Assert.All(f.Feed.Requests, url => Assert.Contains("AnomalyLabsIO/SCPSL.Modding/", url));
        Assert.Single(f.Feed.Requests.Where(url => url.EndsWith(".zip")));
        f.AssertMode(Standalone);
    }

    [Fact]
    public void OnlyTheMetadataVersionWordCanChange()
    {
        using var game = new TestGame();
        byte[] original = game.Originals[Metadata];
        string path = FileOps.SafePath(game.Root, "original.dat");
        File.WriteAllBytes(path, original);
        string hash = PersistentTools.Hash(original);
        byte[] live = original.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(live.AsSpan(4), 39);
        game.Write(Metadata, live);
        Assert.True(GameFileContract.VerifyMetadata(game.Root, path, hash, 39));
        live[8] ^= 1;
        game.Write(Metadata, live);
        Assert.Throws<InvalidDataException>(() => GameFileContract.VerifyMetadata(game.Root, path, hash, 39));
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly TestGame Game = PersistentGameTests.NewRecordGame();
        internal readonly Feed Feed = new();
        internal readonly PersistentTools Tools;
        internal bool Interrupt;
        internal bool FailPatch;
        internal bool AudioConflict;
        private readonly HttpClient http;
        private readonly PersistentInstallation installer;

        internal Fixture()
        {
            http = new HttpClient(Feed);
            Tools = new PersistentTools(PathOf(".modlaunch"), http, name => File.OpenRead(ModdingFeed.Vendor("ModPatch", name)),
                _ => { }, path => path.EndsWith("UnityPlayer.dll") ? "6000.4.11f1" : "3.2.0");
            installer = new PersistentInstallation(Game.Root, Tools, PathOf(LauncherInstallation.ExecutableName),
                message =>
                {
                    if (Interrupt && message.StartsWith("Installing runtime files")) throw new IOException("Test interruption");
                }, () => new HostRuntimeInfo(Game.Root, PathOf("host/fxr/6/hostfxr.dll"), new Version(6, 0)),
                async (worker, args, _, _, _, _, _) =>
                {
                    string[] parameters = args.ToArray();
                    if (Path.GetFileName(worker) == FastResources.Executable)
                    {
                        Assert.Equal("restore", parameters[0]);
                        Assert.True(Exists(Bootstrap));
                        if (AudioConflict) throw new IOException("Simulated audio conflict");
                        File.Delete(PathOf(FastResources.Receipt));
                        return "";
                    }
                    string Get(string key) => parameters[Array.IndexOf(parameters, key) + 1];
                    var mode = Enum.Parse<LoaderMode>(Get("--loader-mode"));
                    Assert.False(Exists(Proxy));
                    if (mode == Upstream) Assert.False(Exists(Bootstrap));
                    if (FailPatch) throw new IOException("Injected failure.");
                    var selected = new PatchTools(Get("--tool-dir"), Get("--patch-revision"), "", Get("--modpatch-version"),
                        Get("--patch-info-sha256"), Get("--clean-launcher-sha256"), mode);
                    byte[] player = File.ReadAllBytes(Get("--clean-launcher"));
                    Assert.Equal(selected.PlayerSha256, PersistentTools.Hash(player));
                    await PersistentGameTests.ApplyPatch(Game, Get("--result"), selected: selected, player: player);
                    return "";
                });
        }

        internal async Task Seed()
        {
            foreach (var (feed, payload) in new[] { (ModdingSource.Loader, Feed.Loader), (ModdingSource.Snapshot, Feed.Player) })
            {
                string zip = Path.Combine(Game.Stage, feed.Asset);
                Directory.CreateDirectory(Game.Stage);
                File.WriteAllBytes(zip, payload);
                await Tools.Modding.ImportAsync(zip, PersistentTools.Hash(payload), default);
            }
        }

        internal Task Prepare(LoaderMode mode, UpdatePolicy policy = UpdatePolicy.Repair) =>
            installer.PrepareAsync(false, true, mode, policy, _ => false, default);
        internal Task<UpdateStatus> Probe(LoaderMode mode, CancellationToken ct = default) =>
            UpdateProbe.CheckAsync(Game.Root, mode, new Version(1, 2, 0), http, Tools, ct);
        internal string PathOf(string path) => FileOps.SafePath(Game.Root, path);
        internal bool Exists(string path) => File.Exists(PathOf(path));
        internal string[] Snapshot() => Directory.GetFiles(Game.Root, "*", SearchOption.AllDirectories).OrderBy(s => s)
            .Select(path => $"{path}|{File.GetLastWriteTimeUtc(path).Ticks}|{FileOps.Hash(path)}").ToArray();

        internal void AssertMode(LoaderMode mode)
        {
            bool upstream = mode == Upstream;
            Assert.Equal(upstream, Exists(Proxy));
            Assert.Equal(!upstream, Exists(Bootstrap));
            Assert.Equal(Feed.LayerImage, File.ReadAllBytes(PathOf(Layer)));
            Assert.Equal(!upstream, Exists(FastResources.Executable));
            Assert.DoesNotContain(Directory.EnumerateFiles(PathOf(".modlaunch/tools"), "*", SearchOption.AllDirectories),
                file => Path.GetFileName(file) == Proxy);
            var owner = RuntimeInstallation.ReadOwnership(Game.Root);
            Assert.Equal(mode, owner.Mode);
            Assert.Equal(upstream ? PersistentTools.Hash(Feed.Loader) : null, owner.CompatibilityArchiveSha256);
            new GameFileBackup(Game.Root).VerifyLaunch(_ => { }, mode);
            Assert.Equal(TestGame.BundleBytes("15.0.0"), File.ReadAllBytes(PathOf(Bundle)));
            if (upstream)
            {
                Assert.Equal("proxy", File.ReadAllText(PathOf(Proxy)));
                Assert.Equal("upstream", File.ReadAllText(PathOf("MelonLoader/net6/MelonLoader.dll")));
                Assert.DoesNotContain(owner.InstalledPaths!, path => path.EndsWith("Il2CppAssemblyGenerator.exe"));
                Assert.Equal(FileOps.Hash(PathOf(".modlaunch/tools/ModPatch/clean_launchers/6000.4.11f1/SCPSL.exe")), FileOps.Hash(PathOf("SCPSL.exe")));
                Assert.Equal(39, BitConverter.ToInt32(File.ReadAllBytes(PathOf(Metadata)), 4));
            }
            else
            {
                Assert.Equal(ModdingFeed.Player("player"), File.ReadAllBytes(PathOf("SCPSL.exe")));
                Assert.Equal(Game.Originals[Metadata], File.ReadAllBytes(PathOf(Metadata)));
            }
        }

        public void Dispose()
        {
            http.Dispose();
            Game.Dispose();
        }
    }

    private sealed class Feed : HttpMessageHandler
    {
        internal readonly List<string> Requests = [];
        internal readonly byte[] Player = ModdingFeed.Archive("player", null);
        internal byte[] LayerImage = LauncherOverviewTests.LabelledAssembly("SCPSL.GameVersion", "GameCore.Version");
        private byte[]? loader;
        internal byte[] Loader => loader ??= ModdingFeed.Archive(null, "loader", layer: LayerImage);
        internal void PublishLayer(string marker = "GameCore.Version")
        {
            LayerImage = LauncherOverviewTests.LabelledAssembly("SCPSL.GameVersion", marker);
            loader = null;
        }
        internal string Changed = "";
        private byte[]? official;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string url = request.RequestUri!.AbsoluteUri;
            Requests.Add(url);
            if (Changed == "offline") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            if (url.Contains(ModPatchBundle.Repository))
            {
                if (url.Contains("/commits?")) return Json(new[] { new { sha = new string('b', 40) } });
                if (url.Contains("/compare/")) return Json(new { status = (Changed is "definition" or "partial") && !url.Contains("...v") ? "ahead" : "identical" });
                if (Changed == "partial") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                return Json(new { tag_name = "v3.2.0", draft = false, prerelease = false });
            }
            if (url.Contains(LauncherUpdater.Repository))
            {
                const string name = LauncherInstallation.ExecutableName;
                string tag = Changed == "launcher" ? "v1.3.0" : "v1.2.0";
                string asset = $"https://github.com/{LauncherUpdater.Repository}/releases/download/{tag}/{name}";
                return Json(new { tag_name = tag, draft = false, prerelease = false,
                    assets = new[] { new { name, size = 100, browser_download_url = asset, digest = "sha256:" + new string('c', 64) } } });
            }
            bool upstream = url.Contains(ModdingSource.Official.Repository);
            var feed = upstream ? ModdingSource.Official : url.Contains(ModdingSource.Loader.Repository)
                ? ModdingSource.Loader : ModdingSource.Snapshot;
            string tagName = feed.Tag ?? (Changed == "retagged" ? "v0.7.5" : "v0.7.6");
            string component = upstream ? "upstream" : feed == ModdingSource.Loader ? "loader" : "player";
            byte[] bytes = upstream ? official ??= OfficialZip() : feed == ModdingSource.Loader ? Loader : Player;
            string sha = Changed == component ? new string('d', 64) : PersistentTools.Hash(bytes);
            if (url == feed.Api)
                return Json(new { tag_name = tagName, draft = false, prerelease = Changed == "prerelease",
                    assets = new object[] { new { name = feed.Asset, digest = "sha256:" + sha }, new { name = feed.Asset + ".sha256" } } });
            if (url.EndsWith("/" + feed.Asset)) return Ok(new ByteArrayContent(bytes));
            if (url.EndsWith("/" + feed.Asset + ".sha256")) return Ok(new StringContent(sha + "  " + feed.Asset));
            throw new InvalidOperationException("Unexpected request " + url);

            static Task<HttpResponseMessage> Json(object value) => Ok(new StringContent(JsonSerializer.Serialize(value)));
            static Task<HttpResponseMessage> Ok(HttpContent content) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }

        private byte[] OfficialZip()
        {
            var files = RuntimeInstallation.UpstreamLoaderPaths.Select(path => (path, "upstream")).ToList();
            if (Changed != "missing") files.Add((Proxy, "proxy"));
            if (Changed == "both") files.Add((Bootstrap, "bootstrap"));
            if (Changed == "layer") files.Add((Layer, "layer"));
            return ModdingFeed.Zip(files);
        }
    }
}
