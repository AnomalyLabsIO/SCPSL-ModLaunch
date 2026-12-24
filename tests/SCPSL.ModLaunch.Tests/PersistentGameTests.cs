using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class PersistentGameTests
{
    private static readonly string Tools = new('a', 64);
    private static readonly PatchTools StampedTools = new("tools", "revision", Tools, "3.0.0+fixture", new string('b', 64));
    private const string Assembly = "GameAssembly.dll";
    private const string Metadata = SessionTransaction.RuntimeMetadataPath;
    private const string Bundle = GameFileContract.BundleVersionPath;
    private const string Boot = GameFileContract.BootConfigPath;

    [Fact]
    public async Task PatchLaunchOfflineReuseUpdatesAndRestoreUseOnePlayerAndOneBootstrap()
    {
        using var game = NewRecordGame();
        using var feed = new ModdingFeed();
        using var http = new HttpClient(feed);
        const string loader = "MelonLoader/net6/MelonLoader.dll";
        const string interop = "MelonLoader/Il2CppAssemblies/cached.dll";
        const string winHttp = "winhttp.dll";
        string PathOf(string name) => Path.Combine(game.Root, name);
        var tools = new PersistentTools(PathOf(".modlaunch"), http,
            name => File.OpenRead(ModdingFeed.Vendor("ModPatch", name)), _ => { }, _ => StampedTools.ModPatchVersion);
        await ModdingFeed.InstallOffline(game, tools.Modding);
        int patches = 0;
        bool interrupt = false;
        string launcher = PathOf(LauncherInstallation.ExecutableName);
        var installer = new PersistentInstallation(game.Root, tools, launcher, message =>
            {
                if (interrupt && message.StartsWith("Installing runtime files")) throw new IOException("Test interruption");
            },
            () => new HostRuntimeInfo(game.Root, PathOf("host/fxr/6/hostfxr.dll"), new Version(6, 0)),
            async (worker, args, target, _, _, _, _) =>
            {
                string[] options = args.ToArray();
                string Value(string name) => options[Array.IndexOf(options, name) + 1];
                Assert.Equal(launcher, worker);
                Assert.Equal(PersistentInstallation.WorkerArgument, options[0]);
                Assert.Equal(game.Root, target);
                Assert.Equal(game.Root, Value("--game-dir"));
                Assert.Equal(FileOps.SafePath(game.Root, ".modlaunch/backup/" + Metadata), Value("--original-metadata"));
                string player = Value("--clean-launcher");
                Assert.StartsWith(PathOf(".modlaunch"), player);
                Assert.Equal(Value("--clean-launcher-sha256"), FileOps.Hash(player));
                Assert.Equal(game.Originals["SCPSL.exe"], File.ReadAllBytes(PathOf("SCPSL.exe")));
                Assert.Equal(game.Originals["SCPSL.exe"], File.ReadAllBytes(PathOf(".modlaunch/backup/SCPSL.exe")));
                Assert.False(File.Exists(PathOf(winHttp)));
                patches++;
                await ApplyPatch(game, Value("--result"), selected: StampedTools with
                {
                    ModPatchVersion = Value("--modpatch-version"), PatchInfoSha256 = Value("--patch-info-sha256")
                }, player: File.ReadAllBytes(player));
                return "";
            });
        Task Prepare(bool patch = false, bool updates = false) => installer.PrepareAsync(patch, true, LoaderMode.Standalone,
            updates ? UpdatePolicy.Update : UpdatePolicy.Offline, _ => false, default);
        var backup = new GameFileBackup(game.Root);
        game.Write(winHttp, [99]);
        await Prepare(patch: true);
        Assert.False(File.Exists(PathOf(winHttp)));
        Assert.Equal(ModdingFeed.Player("player"), File.ReadAllBytes(PathOf("SCPSL.exe")));
        Assert.False(Directory.Exists(PathOf("MelonLoader")));
        Assert.False(File.Exists(PathOf(FastResources.Executable)));
        Assert.Equal(1, patches);
        game.Write(interop, [12]);
        game.Write(RuntimeInstallation.GeneratorConfig, [13]);
        // An alpha upgrade journal may describe the new plugin while the old one is still installed.
        const string plugin = RuntimeInstallation.BootstrapPluginPath;
        game.Write(plugin, [65]);
        string oldPlugin = FileOps.Hash(PathOf(plugin));
        game.Write($".modlaunch/bootstrap/{oldPlugin}/SCPSL.ML.Bootstrap.dll", [65]);
        FileOps.WriteJson(PathOf(".modlaunch/runtime-owner.json"), new RuntimeOwnership
        {
            SchemaVersion = 3, OwnedPaths = [plugin], InstalledPaths = [plugin],
            Files = [new PreparedFile(plugin, PersistentTools.Hash([66]))]
        });
        FileOps.WriteJson(PathOf(PersistentInstallation.LegacyPendingRuntimePath), new { pluginSha256 = PersistentTools.Hash([66]) });
        await Prepare();
        Assert.False(File.Exists(PathOf(PersistentInstallation.LegacyPendingRuntimePath)));
        backup.VerifyLaunch(_ => { });
        game.Write(plugin, [55]);
        Assert.Throws<IOException>(() => backup.VerifyLaunch(_ => { }));
        Assert.Equal(new byte[] { 55 }, File.ReadAllBytes(PathOf(plugin)));
        File.Delete(PathOf(plugin));
        Assert.True(File.Exists(PathOf(RuntimeInstallation.Bootstrap)));
        Assert.True(File.Exists(PathOf(FastResources.Executable)));
        Assert.False(File.Exists(PathOf(RuntimeInstallation.BootstrapPluginPath)));
        Assert.False(File.Exists(PathOf(winHttp)));
        Assert.Equal("loader", File.ReadAllText(PathOf(loader)));
        Assert.Empty(feed.Requests);
        var writeTime = File.GetLastWriteTimeUtc(PathOf(loader));
        game.Write(RuntimeInstallation.Bootstrap, [45]); // a separately updated bootstrap is allowed
        game.Write(winHttp, [35]);
        await Prepare();
        Assert.False(File.Exists(PathOf(winHttp)));
        Assert.Equal(writeTime, File.GetLastWriteTimeUtc(PathOf(loader)));
        Assert.Equal(new byte[] { 45 }, File.ReadAllBytes(PathOf(RuntimeInstallation.Bootstrap)));
        File.Delete(PathOf(RuntimeInstallation.Bootstrap));
        Assert.Throws<FileNotFoundException>(() => backup.VerifyLaunch(_ => { }));
        await Prepare();
        Assert.True(File.Exists(PathOf(RuntimeInstallation.Bootstrap)));
        Assert.Equal(1, patches);

        feed.Publish("player", "new loader");
        await Prepare(patch: true, updates: true);
        Assert.DoesNotContain(feed.Requests, path => path.Contains("/MelonLoader/"));
        Assert.Equal("loader", File.ReadAllText(PathOf(loader)));
        await Prepare(updates: true);
        Assert.Equal(1, patches);
        Assert.Equal("new loader", File.ReadAllText(PathOf(loader)));
        var modding = FileOps.ReadJson<ModdingRelease>(PathOf(".modlaunch/tools/SCPSL.Modding/snapshot-latest.json"));
        Assert.Equal(modding.ArchiveSha256, RuntimeInstallation.ReadOwnership(game.Root).ModdingArchiveSha256);
        Assert.Equal(PersistentTools.Hash(feed.LoaderPayload!), RuntimeInstallation.ReadOwnership(game.Root).Fingerprint);

        // Both the release tags and publication timestamps stay fixed across these updates.
        feed.Requests.Clear();
        var playerTime = File.GetLastWriteTimeUtc(PathOf("SCPSL.exe"));
        var toolTime = File.GetLastWriteTimeUtc(PathOf(FastResources.Executable));
        feed.Publish(loader: "loader hotfix");
        await Prepare(updates: true);
        Assert.EndsWith("/MelonLoader.win-x64.zip", Assert.Single(feed.Requests.Where(url => url.EndsWith(".zip"))));
        Assert.Equal("loader hotfix", File.ReadAllText(PathOf(loader)));
        Assert.Equal(playerTime, File.GetLastWriteTimeUtc(PathOf("SCPSL.exe")));
        Assert.Equal(toolTime, File.GetLastWriteTimeUtc(PathOf(FastResources.Executable)));
        Assert.Equal(1, patches);

        feed.Requests.Clear();
        writeTime = File.GetLastWriteTimeUtc(PathOf(loader));
        game.Write(RuntimeInstallation.Bootstrap, [84]);
        feed.Publish(player: "player", tool: "tool update");
        await Prepare(updates: true);
        Assert.EndsWith("/SCPSL.Modding.Minimal.win-x64.zip", Assert.Single(feed.Requests.Where(url => url.EndsWith(".zip"))));
        Assert.Equal("tool update", File.ReadAllText(PathOf(FastResources.Executable)));
        Assert.Equal(writeTime, File.GetLastWriteTimeUtc(PathOf(loader)));
        Assert.Equal(new byte[] { 84 }, File.ReadAllBytes(PathOf(RuntimeInstallation.Bootstrap)));
        Assert.Equal(1, patches);

        // Interrupt a repair after the ownership marker is written. Both releases must stay pinned.
        game.Write(loader, [77]);
        interrupt = true;
        await Assert.ThrowsAsync<IOException>(() => Prepare());
        var pending = RuntimeRelease.ReadPending(PathOf(PersistentInstallation.PendingRuntimePath));
        Assert.Equal(PersistentTools.Hash(feed.Payload!), pending.Modding!.ArchiveSha256);
        Assert.Equal(PersistentTools.Hash(feed.LoaderPayload!), pending.MelonLoader.ArchiveSha256);
        feed.Publish("other player", "future loader");
        feed.Requests.Clear();
        // An explicit update cannot advance either release while recovery is still failing.
        await Assert.ThrowsAsync<IOException>(() => Prepare(updates: true));
        Assert.Empty(feed.Requests);
        Assert.Equal(pending, RuntimeRelease.ReadPending(PathOf(PersistentInstallation.PendingRuntimePath)));
        Assert.Equal("tool update", File.ReadAllText(PathOf(FastResources.Executable)));
        Assert.Equal(1, patches);

        interrupt = false;
        await Prepare(updates: true);
        Assert.False(File.Exists(PathOf(PersistentInstallation.PendingRuntimePath)));
        Assert.Contains(ModdingSource.Snapshot.Api, feed.Requests);
        Assert.Contains(ModdingSource.Loader.Api, feed.Requests);
        Assert.Equal(ModdingFeed.Player("other player"), File.ReadAllBytes(PathOf("SCPSL.exe")));
        Assert.Equal("future loader", File.ReadAllText(PathOf(loader)));
        Assert.Equal(2, patches);
        await Prepare();
        Assert.Equal(2, patches);
        Assert.Equal(game.Originals[Metadata], File.ReadAllBytes(PathOf(Metadata)));
        Assert.Equal(TestGame.BundleBytes("15.0.0"), File.ReadAllBytes(PathOf(Bundle)));
        Assert.Equal(game.Originals[Bundle], File.ReadAllBytes(PathOf(".modlaunch/backup/" + Bundle)));
        game.Write(winHttp, [62]);
        backup.VerifyLaunch(_ => { });
        Assert.False(File.Exists(PathOf(winHttp)));
        Assert.True(backup.Restore(_ => false));
        await new FastResources(game.Root, _ => { }).UninstallAsync(default);
        Assert.Equal(new RuntimeStatus(true, false), RuntimeInstallation.CheckPersistentRuntime(game.Root,
            PersistentTools.Hash(feed.LoaderPayload!), PersistentTools.Hash(feed.Payload!)));
        foreach (var (path, bytes) in game.Originals) Assert.Equal(bytes, File.ReadAllBytes(PathOf(path)));
        Assert.Equal(new byte[] { 12 }, File.ReadAllBytes(PathOf(interop)));
        Assert.Equal(new byte[] { 13 }, File.ReadAllBytes(PathOf(RuntimeInstallation.GeneratorConfig)));
        Assert.Equal("user owned Plugins/plugin.dll", File.ReadAllText(PathOf("Plugins/plugin.dll")));
    }

    [Theory]
    [InlineData("SCPSL.exe")]
    [InlineData(Metadata)]
    [InlineData(Bundle)]
    [InlineData("missing-correction")]
    [InlineData("wrong-version")]
    [InlineData("false-already-correct")]
    public async Task StandaloneRejectsWrongPlayerMetadataOrCorrectionEvenWhenReceiptFileHashesMatch(string wrong)
    {
        using var game = NewRecordGame(correctBundle: wrong == "missing-correction");
        var backup = new GameFileBackup(game.Root);
        byte[] player = [33, 45];
        var selected = StampedTools.WithPlayer(PersistentTools.Hash(player));
        await Assert.ThrowsAsync<InvalidDataException>(() => backup.PatchAsync(true, selected, async (receipt, _) =>
        {
            await ApplyPatch(game, receipt, selected: selected, player: player);
            var result = FileOps.ReadJson<PatchResult>(receipt);
            var correction = result.BundleVersion!;
            switch (wrong)
            {
                case "missing-correction":
                    result.BundleVersion = null;
                    result.Patches.RemoveAll(patch => patch.Method == GameFileContract.BundleVersionPatchName);
                    break;
                case "wrong-version": result.BundleVersion = correction with { After = "15.0.1" }; break;
                case "false-already-correct":
                    result.BundleVersion = correction with { Before = correction.After, Status = "already-correct" };
                    result.Patches[^1] = result.Patches[^1] with { Status = "already-correct" };
                    break;
                default:
                    game.Write(wrong, [67]);
                    int index = result.Files.FindIndex(file => file.RelativePath == wrong);
                    result.Files[index] = new PreparedFile(wrong, FileOps.Hash(Path.Combine(game.Root, wrong)));
                    break;
            }
            FileOps.WriteJson(receipt, result);
        }));
        Assert.Throws<InvalidDataException>(() => backup.RecoverInstallation());
        Assert.True(backup.Restore(_ => true));
        foreach (string path in GameFileBackup.PatchPaths)
            Assert.Equal(game.Originals[path], File.ReadAllBytes(Path.Combine(game.Root, path)));
    }

    [Fact]
    public async Task OldStandaloneReceiptCanFinishButCannotBeReusedWhenToolsAreMissing()
    {
        using var game = NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        string PathOf(string file) => Path.Combine(game.Root, file);
        var player = ModdingFeed.Player("player");
        var selected = StampedTools.WithPlayer(PersistentTools.Hash(player));
        string statePath = PathOf(".modlaunch/backup-state.json");
        // Simulate the old worker finishing just before its parent exits.
        await Assert.ThrowsAsync<IOException>(() => backup.PatchAsync(true, selected, async (receipt, _) =>
        {
            await ApplyPatch(game, receipt, selected: selected, player: player);
            game.Write(Bundle, game.Originals[Bundle]);
            var result = FileOps.ReadJson<PatchResult>(receipt);
            result.BundleVersion = null;
            result.Patches.RemoveAll(p => p.Method == GameFileContract.BundleVersionPatchName);
            result.Files = result.Files.Select(file => file.RelativePath == Bundle
                ? file with { Sha256 = FileOps.Hash(PathOf(Bundle)) } : file).ToList();
            FileOps.WriteJson(receipt, result);
            var state = JsonNode.Parse(File.ReadAllText(statePath))!;
            state["pendingPatch"]!.AsObject().Remove("correctBundleVersion");
            FileOps.WriteJson(statePath, state);
            throw new IOException("Interrupted");
        }));

        backup.RecoverInstallation();
        Assert.False(backup.HasPlayer(LoaderMode.Standalone));
        Assert.Throws<IOException>(() => backup.VerifyLaunch(_ => { }));
        game.Write("staged.exe", player);
        Assert.NotNull(await backup.PrepareLaunchAsync(null, PathOf("staged.exe"), selected.PlayerSha256!,
            LoaderMode.Standalone, (_, _) => throw new InvalidOperationException(), _ => { }, default));
        Assert.Equal(game.Originals[Bundle], File.ReadAllBytes(PathOf(Bundle)));
        await backup.PatchAsync(false, selected, (receipt, _) => ApplyPatch(game, receipt, selected: selected, player: player));
        Assert.True(backup.HasPlayer(LoaderMode.Standalone));
        Assert.Equal(TestGame.BundleBytes("15.0.0"), File.ReadAllBytes(PathOf(Bundle)));
        Assert.True(backup.Restore(_ => false));
        Assert.Equal(game.Originals[Bundle], File.ReadAllBytes(PathOf(Bundle)));
    }

    [Fact]
    public async Task StandaloneReusesAnAlreadyCorrectBundleAndRestoresOriginals()
    {
        using var game = NewRecordGame(correctBundle: true);
        var backup = new GameFileBackup(game.Root);
        byte[] player = [33, 45];
        var selected = StampedTools.WithPlayer(PersistentTools.Hash(player));
        var first = await backup.PatchAsync(true, selected, (receipt, _) =>
            ApplyPatch(game, receipt, selected: selected, player: player));
        var reused = await backup.PatchAsync(false, selected, (_, _) => throw new InvalidOperationException("Unexpected repatch."));
        Assert.Equal(first.Attempt, reused.Attempt);
        Assert.Equal(game.Originals[Bundle], File.ReadAllBytes(Path.Combine(game.Root, Bundle)));
        Assert.Equal(game.Originals[Metadata], File.ReadAllBytes(Path.Combine(game.Root, Metadata)));
        Assert.True(backup.Restore(_ => false));
        foreach (string path in GameFileBackup.PatchPaths)
            Assert.Equal(game.Originals[path], File.ReadAllBytes(Path.Combine(game.Root, path)));
    }

    [Fact]
    public async Task FreshPatchLaunchWarmLaunchAndRestoreLeaveOneSetOfOriginals()
    {
        using var game = new TestGame();
        var backup = new GameFileBackup(game.Root);
        byte[] boot = Encoding.UTF8.GetBytes("\uFEFFenable-directstorage=True # keep\r\nother=1\r\n");
        game.Write(Boot, boot);
        await Assert.ThrowsAsync<IOException>(() => backup.PatchAsync(false, Tools, _ => throw new InvalidOperationException()));
        var patch = await backup.PatchAsync(true, Tools, path => ApplyPatch(game, path));
        Assert.Equal(39, patch.MetadataVersion);
        Assert.Equal(4, Directory.GetFiles(Path.Combine(game.Root, ".modlaunch/backup"), "*", SearchOption.AllDirectories).Length);
        Assert.False(File.Exists(Path.Combine(game.Root, "winhttp.dll")));
        Assert.True(File.Exists(Path.Combine(game.Root, "SL-AC.dll")));
        Assert.Equal(boot, File.ReadAllBytes(Path.Combine(game.Root, Boot)));
        Assert.Equal(patch, await backup.PatchAsync(true, Tools, _ => throw new InvalidOperationException("Unexpected repatch.")));

        backup.CompleteInstallation();
        Assert.Equal(6, Directory.GetFiles(Path.Combine(game.Root, ".modlaunch/backup"), "*", SearchOption.AllDirectories).Length);
        Assert.False(File.Exists(Path.Combine(game.Root, "winhttp.dll")));
        Assert.False(File.Exists(Path.Combine(game.Root, "SL-AC.dll")));
        Assert.Equal(Encoding.UTF8.GetString(boot).Replace("=True", "=False"), Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(game.Root, Boot))));
        File.SetLastWriteTimeUtc(Path.Combine(game.Root, Boot), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        DateTime installed = File.GetLastWriteTimeUtc(Path.Combine(game.Root, Boot));
        Assert.Equal(patch, await backup.PatchAsync(true, Tools, _ => throw new InvalidOperationException("Unexpected warm repatch.")));
        backup.CompleteInstallation();
        Assert.Equal(installed, File.GetLastWriteTimeUtc(Path.Combine(game.Root, Boot)));

        Assert.True(backup.Restore(_ => throw new InvalidOperationException("Expected known modded hashes.")));
        Assert.False(File.Exists(Path.Combine(game.Root, "winhttp.dll")));
        foreach (var (path, bytes) in game.Originals)
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(game.Root, path)));
        Assert.Equal(boot, File.ReadAllBytes(Path.Combine(game.Root, Boot)));
        Assert.True(backup.IsAvailable());
        Assert.True(File.Exists(Path.Combine(game.Root, "Mods/user.dll")));
    }

    [Fact]
    public async Task InstallationOverviewDisplaysGameVersionOnlyForMatchingLivePatch()
    {
        using var game = new TestGame();
        var backup = new GameFileBackup(game.Root);
        var fresh = LauncherInspection.InspectInstallation(game.Root);
        Assert.Equal(game.Root, fresh.GameDirectory);
        Assert.Equal("No recorded patch", fresh.PatchState);
        Assert.False(fresh.IsPatched);
        Assert.Null(fresh.GameVersion);
        Assert.False(fresh.HasBackup);
        Assert.False(Directory.Exists(Path.Combine(game.Root, ".modlaunch")));

        await backup.PatchAsync(true, Tools, receipt => ApplyPatch(game, receipt));
        string statePath = Path.Combine(game.Root, ".modlaunch/backup-state.json");
        string before = FileOps.Hash(statePath);
        var patched = LauncherInspection.InspectInstallation(game.Root);
        Assert.Equal("Patched", patched.PatchState);
        Assert.True(patched.IsPatched);
        Assert.Equal("15.0.0", patched.GameVersion);
        Assert.True(patched.HasBackup);
        Assert.Equal(before, FileOps.Hash(statePath));

        game.Write("UnityPlayer.dll", [9, 8, 7]);
        var changed = LauncherInspection.InspectInstallation(game.Root);
        Assert.Equal("Game files changed", changed.PatchState);
        Assert.False(changed.IsPatched);
        Assert.Null(changed.GameVersion);
        Assert.True(backup.Restore(_ => false));

        var restored = LauncherInspection.InspectInstallation(game.Root);
        Assert.Equal("Original files", restored.PatchState);
        Assert.False(restored.IsPatched);
        Assert.Null(restored.GameVersion);
        Assert.True(restored.HasBackup);
    }

    [Fact]
    public async Task RefreshReplacesThePatchedFilesDirectlyAndDoesNotPromoteTheRetainedPlayerOnRelaunch()
    {
        using var game = new TestGame();
        using var source = new TestGame();
        var backup = new GameFileBackup(game.Root);
        await backup.PatchAsync(true, Tools, path => ApplyPatch(game, path));
        backup.CompleteInstallation();
        string player = Path.Combine(game.Root, "SCPSL.exe");
        string custom = FileOps.Hash(player);
        string original = FileOps.Hash(Path.Combine(game.Root, ".modlaunch/backup/SCPSL.exe"));
        source.Write("SCPSL.exe", [1, 2, 3]);
        source.Write(Assembly, [12, 34, 56]);
        using (File.Open(player, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            int count = await GameInstallCopy.RefreshAsync(Path.Combine(source.Root, "SCPSL.exe"), game.Root,
                new Progress<GameCopyProgress>(), default);
            // The copy itself restores the assembly, metadata, bundle and missing SL-AC.
            Assert.Equal(4, count);
            Assert.Equal(custom, FileOps.Hash(player));
            Assert.Equal(original, FileOps.Hash(Path.Combine(game.Root, ".modlaunch/backup/SCPSL.exe")));
        }
        var refreshed = LauncherInspection.InspectInstallation(game.Root);
        Assert.False(refreshed.IsPatched);
        Assert.True(refreshed.HasBackup);
        Assert.Equal("Unpatched", refreshed.PatchState);
        Assert.True(File.Exists(Path.Combine(game.Root, "SL-AC.dll")));
        await backup.PatchAsync(true, Tools, async path =>
        {
            Assert.Equal(original, FileOps.Hash(player));
            Assert.Equal(new byte[] { 12, 34, 56 }, File.ReadAllBytes(Path.Combine(game.Root, Assembly)));
            await ApplyPatch(game, path);
        });
        Assert.True(LauncherInspection.InspectInstallation(game.Root).IsPatched);
        Assert.True(backup.Restore(_ => false));
        Assert.Equal(original, FileOps.Hash(player));
        Assert.Equal(new byte[] { 12, 34, 56 }, File.ReadAllBytes(Path.Combine(game.Root, Assembly)));
    }

    [Theory]
    [InlineData(FastResources.Receipt)]
    [InlineData(".modlaunch/backup-state.json")]
    public async Task CopyRollsBackIfTheReceiptOrPatchStateCannotBeRetired(string locked)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var game = new TestGame();
        using var source = new TestGame();
        var backup = new GameFileBackup(game.Root);
        await backup.PatchAsync(true, Tools, path => ApplyPatch(game, path));
        const string audio = "SCPSL_Data/resources.assets";
        game.Write(audio, [11]);
        source.Write(audio, [22]);
        game.Write(FastResources.Receipt, [33]);
        string before = FileOps.Hash(Path.Combine(game.Root, Assembly));
        using (File.Open(Path.Combine(game.Root, locked), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = await Record.ExceptionAsync(() => GameInstallCopy.RefreshAsync(Path.Combine(source.Root, "SCPSL.exe"),
                game.Root, new Progress<GameCopyProgress>(), default));
            Assert.True(error is IOException or UnauthorizedAccessException);
        }
        Assert.Equal(before, FileOps.Hash(Path.Combine(game.Root, Assembly)));
        Assert.Equal(new byte[] { 11 }, File.ReadAllBytes(Path.Combine(game.Root, audio)));
        Assert.Equal(new byte[] { 33 }, File.ReadAllBytes(Path.Combine(game.Root, FastResources.Receipt)));
        Assert.True(LauncherInspection.InspectInstallation(game.Root).IsPatched);
        Assert.Empty(Directory.GetDirectories(game.Root, ".modlaunch-copy-*"));
    }

    [Fact]
    public async Task BadOrPatchedSourceDoesNotUnpatchTheDestination()
    {
        using var game = new TestGame();
        using var source = new TestGame();
        var backup = new GameFileBackup(game.Root);
        await backup.PatchAsync(true, Tools, path => ApplyPatch(game, path));
        await new GameFileBackup(source.Root).PatchAsync(true, Tools, path => ApplyPatch(source, path));
        foreach (string root in new[] { game.Root, source.Root })
            await Assert.ThrowsAsync<IOException>(() => GameInstallCopy.RefreshAsync(
                Path.Combine(root, "SCPSL.exe"), game.Root, new Progress<GameCopyProgress>(), default));
        Assert.True(LauncherInspection.InspectInstallation(game.Root).IsPatched);
    }

    [Fact]
    public async Task OverviewKeepsVersionlessPatchRecordsReadableWithoutReapplyingThePatch()
    {
        using var game = new TestGame();
        var backup = new GameFileBackup(game.Root);
        await backup.PatchAsync(true, Tools, receipt => ApplyPatch(game, receipt));
        string statePath = Path.Combine(game.Root, ".modlaunch/backup-state.json");
        var state = JsonNode.Parse(File.ReadAllText(statePath))!;
        Assert.True(state["patch"]!.AsObject().Remove("gameVersion"));
        File.WriteAllText(statePath, state.ToJsonString());

        var overview = LauncherInspection.InspectInstallation(game.Root);
        Assert.Equal("Patched", overview.PatchState);
        Assert.Null(overview.GameVersion);
        var reused = await backup.PatchAsync(true, Tools, _ => throw new InvalidOperationException("Unexpected repatch."));
        Assert.Null(reused.GameVersion);
    }

    [Fact]
    public async Task MixedUpdateRefreshesOnlyNewOriginalsBeforeRepatching()
    {
        using var game = new TestGame();
        var backup = new GameFileBackup(game.Root);
        await backup.PatchAsync(true, Tools, path => ApplyPatch(game, path));

        byte[] updatedAssembly = [7, 8, 9];
        game.Write("GameAssembly.dll", updatedAssembly);
        game.Write("SCPSL.exe", game.Originals["SCPSL.exe"]);
        await backup.PatchAsync(true, Tools, async path =>
        {
            Assert.Equal(updatedAssembly, File.ReadAllBytes(Path.Combine(game.Root, "GameAssembly.dll")));
            foreach (string relative in new[] { "SCPSL.exe", Metadata, GameFileContract.BundleVersionPath })
                Assert.Equal(game.Originals[relative], File.ReadAllBytes(Path.Combine(game.Root, relative)));
            await ApplyPatch(game, path);
        });

        backup.Restore(_ => false);
        Assert.Equal(updatedAssembly, File.ReadAllBytes(Path.Combine(game.Root, "GameAssembly.dll")));
        Assert.Equal(game.Originals[Metadata], File.ReadAllBytes(Path.Combine(game.Root, Metadata)));
    }

    [Fact]
    public async Task InterruptedPatchRecoversEngineReportedWritesAndProtectsUnknownChanges()
    {
        using var game = new TestGame();
        var backup = new GameFileBackup(game.Root);
        string assembly = Path.Combine(game.Root, "GameAssembly.dll");
        string before = FileOps.Hash(assembly);
        await Assert.ThrowsAsync<IOException>(() => backup.PatchAsync(true, Tools, path =>
        {
            game.Write("GameAssembly.dll", [18]);
            FileOps.WriteJson(path + ".engine.json", new
            {
                schemaVersion = 1, command = "patch", stage = "save", patches = new[] { new { status = "applied" } },
                modifiedFiles = new[] { new { path = assembly, beforeSha256 = before, afterSha256 = FileOps.Hash(assembly) } }
            });
            throw new IOException("Interrupted fixture.");
        }));
        byte[] unexpected = [36];
        game.Write("GameAssembly.dll", unexpected);
        await Assert.ThrowsAsync<IOException>(() => backup.PatchAsync(true, Tools, _ => throw new InvalidOperationException()));
        Assert.Equal(unexpected, File.ReadAllBytes(assembly));

        game.Write("GameAssembly.dll", [18]);
        await backup.PatchAsync(true, Tools, async path =>
        {
            Assert.Equal(game.Originals["GameAssembly.dll"], File.ReadAllBytes(assembly));
            await ApplyPatch(game, path);
        });
    }

    [Fact]
    public async Task JournaledBackupRefreshResumesWithoutAdoptingDifferentBytes()
    {
        using var game = NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        backup.Create();
        string statePath = Path.Combine(game.Root, ".modlaunch/backup-state.json");
        var state = JsonNode.Parse(File.ReadAllText(statePath))!;
        game.Write("GameAssembly.dll", [29]);
        var hash = FileOps.Hash(Path.Combine(game.Root, "GameAssembly.dll"));
        state["refresh"] = new JsonObject { ["GameAssembly.dll"] = hash };
        File.WriteAllText(statePath, state.ToJsonString());
        game.Write(".modlaunch/backup/GameAssembly.dll", [29]);
        game.Write("GameAssembly.dll", [51]);
        await Assert.ThrowsAsync<InvalidDataException>(() => backup.PatchAsync(true, Tools, _ => throw new InvalidOperationException()));
        Assert.Equal(new byte[] { 29 }, File.ReadAllBytes(Path.Combine(game.Root, ".modlaunch/backup/GameAssembly.dll")));
        game.Write("GameAssembly.dll", [29]);
        await backup.PatchAsync(true, Tools, path => ApplyPatch(game, path));
        Assert.Equal(new byte[] { 29 }, File.ReadAllBytes(Path.Combine(game.Root, ".modlaunch/backup/GameAssembly.dll")));
    }

    [Theory]
    [InlineData("version")]
    [InlineData("definition")]
    [InlineData("companion")]
    public async Task StampAndTrackedOutputsMustMatchBeforeSkippingPatch(string change)
    {
        using var game = NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        var applied = await backup.PatchAsync(true, StampedTools, (receipt, _) => ApplyStampedPatch(game, receipt, StampedTools));
        Assert.Equal(applied, await backup.PatchAsync(true, StampedTools, (_, _) => throw new InvalidOperationException("Unexpected repatch.")));

        var selected = change switch
        {
            "version" => StampedTools with { ModPatchVersion = "3.0.0+another-version" },
            "definition" => StampedTools with { PatchInfoSha256 = new string('c', 64) },
            _ => StampedTools
        };
        if (change == "companion") game.Write(Metadata, [6, 8, 0]);

        var repatched = await backup.PatchAsync(true, selected, (receipt, originalMetadata) =>
        {
            foreach (string path in GameFileBackup.PatchPaths)
                Assert.Equal(game.Originals[path], File.ReadAllBytes(Path.Combine(game.Root, path)));
            Assert.Equal(game.Originals[Metadata], File.ReadAllBytes(originalMetadata));
            return ApplyStampedPatch(game, receipt, selected);
        });
        Assert.NotEqual(applied.Attempt, repatched.Attempt);
        Assert.Equal(selected.ModPatchVersion, repatched.ModPatchVersion);
        Assert.Equal(selected.PatchInfoSha256, repatched.PatchInfoSha256);
    }

    [Fact]
    public async Task ExactLegacyOutputIsRestoredInsteadOfReplacingTheVanillaBackup()
    {
        using var game = NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        await backup.PatchAsync(true, Tools, receipt => ApplyPatch(game, receipt));

        await backup.PatchAsync(true, StampedTools, (receipt, _) =>
        {
            Assert.Equal(game.Originals[Assembly], File.ReadAllBytes(Path.Combine(game.Root, Assembly)));
            return ApplyStampedPatch(game, receipt, StampedTools);
        });

        Assert.Equal(game.Originals[Assembly], File.ReadAllBytes(Path.Combine(game.Root, ".modlaunch/backup", Assembly)));
        Assert.False(Directory.Exists(Path.Combine(game.Root, ".modlaunch/backup-history")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaunchUsesTheVerifiedStandaloneBaseAndRetainsAnOlderBackup(bool earlierBackup)
    {
        using var game = NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        if (earlierBackup) backup.Create();
        var (original, patched) = PatchRecordFixture.Standalone();
        game.Write(Assembly, patched);
        var applied = await backup.PatchAsync(true, StampedTools, (receipt, _) =>
        {
            Assert.Equal(original, File.ReadAllBytes(Path.Combine(game.Root, Assembly)));
            return ApplyStampedPatch(game, receipt, StampedTools);
        });
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(game.Root, ".modlaunch", "backup", Assembly)));
        if (earlierBackup)
            Assert.Equal(game.Originals[Assembly], File.ReadAllBytes(Path.Combine(game.Root, ".modlaunch",
                "backup-history", applied.Attempt, Assembly)));
        Assert.True(backup.Restore(_ => false));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(game.Root, Assembly)));
    }

    [Fact]
    public async Task LaunchKeepsAnIdenticalPlayerWhenNoOtherOriginalWasRetained()
    {
        using var game = NewRecordGame();
        using var source = NewRecordGame();
        byte[] player = ModdingFeed.Player("previous");
        game.Write("SCPSL.exe", player);
        string executable = Path.Combine(source.Root, "SCPSL.exe");
        await GameInstallCopy.RefreshAsync(executable, game.Root, new Progress<GameCopyProgress>(), default);
        GameCopySource.Remember(game.Root, executable);
        Assert.Equal(player, File.ReadAllBytes(Path.Combine(game.Root, "SCPSL.exe")));
        var backup = new GameFileBackup(game.Root);
        var selected = StampedTools.WithPlayer(PersistentTools.Hash(player));
        await backup.PatchAsync(true, selected, (receipt, _) =>
        {
            Assert.Equal(player, File.ReadAllBytes(Path.Combine(game.Root, "SCPSL.exe")));
            return ApplyPatch(game, receipt, selected: selected, player: player);
        });
        Assert.Equal(player, File.ReadAllBytes(Path.Combine(game.Root, "SCPSL.exe")));
        Assert.True(backup.Restore(_ => false));
        Assert.Equal(player, File.ReadAllBytes(Path.Combine(game.Root, "SCPSL.exe")));
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("unsupported")]
    [InlineData("missing-backup")]
    public async Task UnrecognizedStampNeverBecomesAnOriginal(string problem)
    {
        using var game = NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        if (problem != "missing-backup") backup.Create();
        string originalHash = FileOps.Hash(Path.Combine(game.Root, Assembly));
        var stamp = PatchRecordFixture.Record(problem == "foreign" ? new string('e', 64) : originalHash,
            StampedTools.ModPatchVersion, StampedTools.PatchInfoSha256);
        if (problem == "unsupported") stamp["schemaVersion"] = 2;
        byte[] stamped = PatchRecordFixture.Create(stamp.ToJsonString());
        game.Write(Assembly, stamped);

        await Assert.ThrowsAsync<InvalidDataException>(() => backup.PatchAsync(true, StampedTools,
            (_, _) => throw new InvalidOperationException("Unexpected patch.")));
        Assert.Equal(stamped, File.ReadAllBytes(Path.Combine(game.Root, Assembly)));
        if (problem == "missing-backup") Assert.False(backup.IsAvailable());
        else Assert.Equal(game.Originals[Assembly], File.ReadAllBytes(Path.Combine(game.Root, ".modlaunch/backup", Assembly)));
    }

    [Fact]
    public async Task FailedMixedUpdatePreservesPriorBackupAndSuccessfulRetryPromotesVerifiedCandidates()
    {
        using var game = NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        await backup.PatchAsync(true, StampedTools, (receipt, _) => ApplyStampedPatch(game, receipt, StampedTools));
        byte[] newAssembly = [.. game.Originals[Assembly], 99];
        byte[] newMetadata = [0x13, 0x42, 0x61];
        game.Write(Assembly, newAssembly);
        game.Write(Metadata, newMetadata);
        game.Write("SCPSL.exe", game.Originals["SCPSL.exe"]);
        string retained = Path.Combine(game.Root, ".modlaunch/backup");
        string history = Path.Combine(game.Root, ".modlaunch/backup-history");

        void AssertCandidateInputs(string stagedMetadata)
        {
            Assert.Equal(newAssembly, File.ReadAllBytes(Path.Combine(game.Root, Assembly)));
            Assert.Equal(newMetadata, File.ReadAllBytes(stagedMetadata));
            Assert.Equal(newMetadata, File.ReadAllBytes(Path.Combine(game.Root, Metadata)));
            Assert.Equal(game.Originals[Assembly], File.ReadAllBytes(Path.Combine(retained, Assembly)));
            Assert.Equal(game.Originals[Metadata], File.ReadAllBytes(Path.Combine(retained, Metadata)));
            Assert.Equal(game.Originals[GameFileContract.BundleVersionPath], File.ReadAllBytes(Path.Combine(game.Root, GameFileContract.BundleVersionPath)));
        }

        await Assert.ThrowsAsync<IOException>(() => backup.PatchAsync(true, StampedTools, (receipt, stagedMetadata) =>
        {
            AssertCandidateInputs(stagedMetadata);
            string path = Path.Combine(game.Root, Assembly);
            string before = FileOps.Hash(path);
            game.Write(Assembly, PatchRecordFixture.Create(PatchRecordFixture.Record(before, StampedTools.ModPatchVersion,
                StampedTools.PatchInfoSha256).ToJsonString()));
            FileOps.WriteJson(receipt + ".engine.json", new
            {
                schemaVersion = 1, command = "patch", stage = "save", patches = new[] { new { status = "applied" } },
                modifiedFiles = new[] { new { path, beforeSha256 = before, afterSha256 = FileOps.Hash(path) } }
            });
            throw new IOException("Interrupted fixture.");
        }));
        Assert.Equal(game.Originals[Assembly], File.ReadAllBytes(Path.Combine(retained, Assembly)));
        Assert.False(Directory.Exists(history));

        var patch = await backup.PatchAsync(true, StampedTools, (receipt, stagedMetadata) =>
        {
            AssertCandidateInputs(stagedMetadata);
            return ApplyStampedPatch(game, receipt, StampedTools);
        });
        Assert.Equal(newAssembly, File.ReadAllBytes(Path.Combine(retained, Assembly)));
        Assert.Equal(newMetadata, File.ReadAllBytes(Path.Combine(retained, Metadata)));
        Assert.Equal(game.Originals[Assembly], File.ReadAllBytes(Path.Combine(history, patch.Attempt, Assembly)));
        Assert.Equal(game.Originals[Metadata], File.ReadAllBytes(Path.Combine(history, patch.Attempt, Metadata)));
        Assert.True(backup.Restore(_ => false));
        Assert.Equal(newAssembly, File.ReadAllBytes(Path.Combine(game.Root, Assembly)));
    }

    [Fact]
    public async Task BackupPromotionResumesAfterOneRetainedOriginalWasAlreadyReplaced()
    {
        using var game = NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        backup.Create();
        byte[] newAssembly = [.. game.Originals[Assembly], 92];
        byte[] newMetadata = [12, 34, 56];
        game.Write(Assembly, newAssembly);
        game.Write(Metadata, newMetadata);
        string receiptPath = "";
        await Assert.ThrowsAsync<IOException>(() => backup.PatchAsync(true, StampedTools, async (receipt, _) =>
        {
            receiptPath = receipt;
            await ApplyStampedPatch(game, receipt, StampedTools);
            throw new IOException("Interrupted before promoting the backup.");
        }));

        string inventory = Path.Combine(game.Root, ".modlaunch/backup-state.json");
        var state = JsonNode.Parse(File.ReadAllText(inventory))!;
        var pending = state["pendingPatch"]!;
        string history = $".modlaunch/backup-history/{pending["attempt"]!.GetValue<string>()}/";
        pending["verifiedReceiptSha256"] = FileOps.Hash(receiptPath);
        File.WriteAllText(inventory, state.ToJsonString());
        game.Write(history + Assembly, game.Originals[Assembly]);
        game.Write(".modlaunch/backup/" + Assembly, newAssembly);
        game.Write("SCPSL.exe", game.Originals["SCPSL.exe"]);

        backup.ValidateRecordedOriginals();
        backup.RecoverInstallation(null);

        Assert.Equal(newAssembly, File.ReadAllBytes(Path.Combine(game.Root, ".modlaunch/backup", Assembly)));
        Assert.Equal(newMetadata, File.ReadAllBytes(Path.Combine(game.Root, ".modlaunch/backup", Metadata)));
        Assert.Equal(game.Originals[Metadata], File.ReadAllBytes(Path.Combine(game.Root, history + Metadata)));
        Assert.False(File.Exists(receiptPath));
    }

    [Fact]
    public void RuntimeArgumentsMatchTheBootstrapAndOnlyChangeTheFallbackChild()
    {
        using var game = NewRecordGame();
        var inherited = Environment.GetEnvironmentVariable("MELONLOADER_LOADED");
        var normal = GameArguments.StartInfo(game.Root, game.Root, ["-NO-MODS=false"]);
        normal.Environment.TryGetValue("MELONLOADER_LOADED", out var normalMarker);
        Assert.Equal(inherited, normalMarker);
        foreach (string flag in new[] { "-no-mods", "--No-Mods", "--NO-MODS=false", "-No-MoDs=", "--no-mods=1" })
            Assert.Throws<PatchFallbackUnavailableException>(() =>
                GameArguments.StartInfo(game.Root, game.Root, ["--", flag], skipPatch: true));
        string[] nearMiss = ["--no-mods-disabled", "---no-mods", "no-mods", "--option=--no-mods"];
        var runtime = GameArguments.StartInfo(game.Root, game.Root, nearMiss, skipPatch: true);
        Assert.Equal(nearMiss, runtime.ArgumentList.Skip(1));
        Assert.False(runtime.Environment.ContainsKey("MELONLOADER_LOADED"));
        Assert.Equal(inherited, Environment.GetEnvironmentVariable("MELONLOADER_LOADED"));
    }

    [Fact]
    public void RuntimeStartupChecksOnlyTheFirstEffectiveLoaderDirectory()
    {
        using var game = NewRecordGame();
        using var alternate = new TestGame();
        void Check(params string[] args) => GameArguments.StartInfo(game.Root, game.Root, args, skipPatch: true);
        Assert.Throws<PatchFallbackUnavailableException>(() => Check("--melonloader.basedir", "Mods"));
        Assert.Throws<PatchFallbackUnavailableException>(() => Check("-MELONLOADER.BASEDIR=" + alternate.Root));
        alternate.Write(RuntimeInstallation.CompatibilityLayer, [1, 2, 3]);
        Check("--melonloader.basedir", alternate.Root, "--melonloader.basedir=Mods");
        Check("--melonloader.basedir=nonexistent", "--melonloader.basedir=Mods");
        Check("--melonloader.basedir", "--other");
        game.Write("Mods/" + RuntimeInstallation.CompatibilityLayer, [3, 2, 1]);
        Check("-melonloader.basedir=Mods");
    }

    [Fact]
    public void OnlyTheLaunchDecisionCanForwardSkipPatch()
    {
        var args = GameArguments.Parse(["--skip-patch", "--modlaunch-no-check-updates", "--", "--skip-patch", "-foo"]);
        Assert.Equal(UpdatePolicy.Offline, args.Updates);
        Assert.Equal(new[] { "--", "-foo" }, args.GameArguments);
        using var game = new TestGame();
        var normal = GameArguments.StartInfo(game.Root, game.Root, ["--skip-patch", "--no-mods"]);
        Assert.Equal(new[] { "--no-mods" }, normal.ArgumentList);
        var runtime = GameArguments.StartInfo(game.Root, game.Root, args.GameArguments, preloadWind: true, skipPatch: true);
        Assert.Equal(new[] { "--skip-patch", "--", "-foo" }, runtime.ArgumentList);
        Assert.Equal("1", runtime.Environment["SCPSL_PRELOAD_WIND"]);
        Assert.Throws<PatchFallbackUnavailableException>(() =>
            GameArguments.StartInfo(game.Root, game.Root, ["--no-mods"], skipPatch: true));
#if DEBUG
        var debug = GameArguments.Parse(["--modlaunch-dev-patch-fail", "--modlaunch-dev-no-layer"]);
        Assert.True(debug.SimulatePatchFailure && debug.SimulateMissingLayer);
        Assert.Empty(debug.GameArguments);
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--modlaunch-dev-patch-fail", "--modlaunch-patch"]));
#else
        string[] flags = ["--modlaunch-dev-patch-fail", "--modlaunch-dev-no-layer"];
        Assert.Equal(flags, GameArguments.Parse(flags).GameArguments);
#endif
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedLaunchPatchInstallsPlayerWithoutMarkingSuccessAndCanRetryOrRestore(bool workerAvailable)
    {
        using var game = NewRecordGame();
        using var feed = new ModdingFeed();
        using var http = new HttpClient(feed);
        string PathOf(string path) => Path.Combine(game.Root, path);
        var messages = new List<string>();
        var tools = new PersistentTools(PathOf(".modlaunch"), http,
            workerAvailable ? name => File.OpenRead(ModdingFeed.Vendor("ModPatch", name)) : null,
            messages.Add, _ => StampedTools.ModPatchVersion);
        await ModdingFeed.InstallOffline(game, tools.Modding);
        int attempts = 0;
        var installer = new PersistentInstallation(game.Root, tools, "launcher", messages.Add,
            () => new HostRuntimeInfo(game.Root, PathOf("host/fxr/6/hostfxr.dll"), new Version(6, 0)),
            async (_, arguments, _, _, _, _, _) =>
            {
                Assert.Equal(game.Originals[Assembly], File.ReadAllBytes(PathOf(Assembly)));
                Assert.Equal(game.Originals["SCPSL.exe"], File.ReadAllBytes(PathOf("SCPSL.exe")));
                if (++attempts == 1) throw new IOException("Failed to locate required pattern.");
                var options = arguments.ToArray();
                string Value(string name) => options[Array.IndexOf(options, name) + 1];
                await ApplyPatch(game, Value("--result"), selected: StampedTools with
                {
                    ModPatchVersion = Value("--modpatch-version"), PatchInfoSha256 = Value("--patch-info-sha256")
                }, player: File.ReadAllBytes(Value("--clean-launcher")));
                return "";
            });
        Task<GameFileBackup.RuntimeFallback?> Prepare() =>
            installer.PrepareAsync(false, true, LoaderMode.Standalone, UpdatePolicy.Offline, _ => false, default);
        var backup = new GameFileBackup(game.Root);
        var fallback = Assert.IsType<GameFileBackup.RuntimeFallback>(await Prepare());
        Assert.Contains(messages, m => m.Contains("ERROR:") &&
            m.Contains(workerAvailable ? "Failed to locate required pattern" : "No verified ModPatch package"));
        Assert.Contains(messages, m => m.Contains("--skip-patch"));
        Assert.Empty(feed.Requests);
        Assert.False(File.Exists(PathOf(PersistentInstallation.PendingRuntimePath)));
        Assert.Equal(game.Originals[Assembly], File.ReadAllBytes(PathOf(Assembly)));
        Assert.Equal(ModdingFeed.Player("player"), File.ReadAllBytes(PathOf("SCPSL.exe")));
        Assert.False(LauncherInspection.InspectInstallation(game.Root).IsPatched);
        Assert.True(LauncherInspection.InspectInstallation(game.Root).CanUnpatch);
        Assert.Throws<IOException>(() => backup.VerifyLaunch(messages.Add));
        game.Write(RuntimeInstallation.CompatibilityLayer, [1, 2, 3]);
        backup.VerifyLaunch(messages.Add, fallback: fallback);
        File.Delete(PathOf(RuntimeInstallation.CompatibilityLayer));
        var error = Assert.Throws<PatchFallbackUnavailableException>(() => backup.VerifyLaunch(messages.Add, fallback: fallback));
        Assert.Contains("Reinstall the full SCPSL-ModLaunch package", error.Message);
        if (workerAvailable)
        {
            Assert.Null(await Prepare());
            Assert.Null(await Prepare());
            Assert.Equal(2, attempts);
            backup.VerifyLaunch(messages.Add);
            Assert.Throws<IOException>(() => backup.VerifyLaunch(messages.Add, fallback: fallback));
            Assert.True(LauncherInspection.InspectInstallation(game.Root).IsPatched);
        }
        Assert.True(backup.Restore(_ => false));
        foreach (var original in game.Originals)
            Assert.Equal(original.Value, File.ReadAllBytes(PathOf(original.Key)));
    }

    [Theory]
    [InlineData("unverified")]
    [InlineData("cancel")]
    [InlineData("receipt")]
    [InlineData("upstream")]
    [InlineData("maintenance")]
    public async Task RuntimeFallbackRejectsUnsafeOrIneligibleFailures(string cause)
    {
        using var game = NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        Task Fail(string receipt, string _)
        {
            if (cause == "cancel") throw new OperationCanceledException();
            if (cause == "unverified") game.Write(Metadata, [0]);
            if (cause == "receipt") FileOps.WriteJson(receipt, new PatchResult());
            throw new IOException("Injected worker failure.");
        }
        var mode = cause == "upstream" ? LoaderMode.Upstream : LoaderMode.Standalone;
        var tools = StampedTools.WithPlayer(Tools, mode);
        Task Prepare() => cause == "maintenance" ? backup.PatchAsync(true, tools, Fail) :
            backup.PrepareLaunchAsync(tools, "unused", Tools, mode, Fail, _ => { }, default);
        switch (cause)
        {
            case "unverified": Assert.Contains("unverified changes", (await Assert.ThrowsAsync<IOException>(Prepare)).Message); break;
            case "cancel": await Assert.ThrowsAsync<OperationCanceledException>(Prepare); break;
            case "receipt": await Assert.ThrowsAsync<InvalidDataException>(Prepare); break;
            case "upstream": await Assert.ThrowsAsync<PatchFallbackUnavailableException>(Prepare); break;
            case "maintenance": Assert.Equal("Injected worker failure.", (await Assert.ThrowsAsync<IOException>(Prepare)).Message); break;
        }
        Assert.Equal(game.Originals["SCPSL.exe"], File.ReadAllBytes(Path.Combine(game.Root, "SCPSL.exe")));
    }

    [Fact]
    public async Task FallbackRollsBackOnlyProvenEngineWritesAndKeepsBothGenerationsOfGameFiles()
    {
        using var game = NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        string PathOf(string relative) => Path.Combine(game.Root, relative);
        var player = ModdingFeed.Player("player");
        var tools = StampedTools.WithPlayer(PersistentTools.Hash(player));
        await backup.PatchAsync(true, tools, (receipt, _) => ApplyPatch(game, receipt, selected: tools, player: player));
        var updated = new Dictionary<string, byte[]>
        {
            [Assembly] = [.. game.Originals[Assembly], 42],
            [Metadata] = [1, 2, 3, 4],
            ["SCPSL.exe"] = [.. game.Originals["SCPSL.exe"], 13]
        };
        foreach (var file in updated) game.Write(file.Key, file.Value);
        game.Write("staged.exe", player);
        game.Write(RuntimeInstallation.CompatibilityLayer, [1]);
        game.Write(RuntimeInstallation.Bootstrap, [2]);
        var fallback = await backup.PrepareLaunchAsync(tools, PathOf("staged.exe"), tools.PlayerSha256!,
            LoaderMode.Standalone, (receipt, _) =>
            {
                string[] modified = [PathOf(Assembly), PathOf(Bundle)];
                var before = modified.ToDictionary(path => path, path => FileOps.Hash(path));
                game.Write(Assembly, [4, 3, 2, 1]);
                game.Write(Bundle, TestGame.BundleBytes("15.0.0"));
                FileOps.WriteJson(receipt + ".engine.json", new
                {
                    schemaVersion = 1, command = "patch", stage = "save", patches = new[] { new { status = "applied" } },
                    modifiedFiles = modified.Select(path => new { path, beforeSha256 = before[path], afterSha256 = FileOps.Hash(path) })
                });
                throw new IOException("Worker stopped during save.");
            }, _ => { }, default);
        Assert.NotNull(fallback);
        Assert.Equal(game.Originals[Bundle], File.ReadAllBytes(PathOf(Bundle)));
        backup.CompleteInstallation(fallback);
        backup.VerifyLaunch(_ => { }, fallback: fallback);
        foreach (var file in updated)
        {
            Assert.Equal(game.Originals[file.Key], File.ReadAllBytes(PathOf(".modlaunch/backup/" + file.Key)));
            string current = file.Key == "SCPSL.exe"
                ? Assert.Single(Directory.GetFiles(PathOf(".modlaunch/backup-history"), "SCPSL.exe", SearchOption.AllDirectories))
                : PathOf(file.Key);
            Assert.Equal(file.Value, File.ReadAllBytes(current));
        }
        game.Write(Metadata, [99]);
        Assert.Throws<IOException>(() => backup.VerifyLaunch(_ => { }, fallback: fallback));

        game.Write(Metadata, updated[Metadata]);
        backup = new GameFileBackup(game.Root);
        Assert.Null(await backup.PrepareLaunchAsync(tools, PathOf("staged.exe"), tools.PlayerSha256!,
            LoaderMode.Standalone, (receipt, _) =>
            {
                foreach (var file in updated) Assert.Equal(file.Value, File.ReadAllBytes(PathOf(file.Key)));
                return ApplyPatch(game, receipt, selected: tools, player: player);
            }, _ => { }, default));
        Assert.True(backup.Restore(_ => false));
        foreach (var file in updated)
        {
            Assert.Equal(file.Value, File.ReadAllBytes(PathOf(file.Key)));
            Assert.Equal(file.Value, File.ReadAllBytes(PathOf(".modlaunch/backup/" + file.Key)));
        }
        Assert.Contains(Directory.GetFiles(PathOf(".modlaunch/backup-history"), "SCPSL.exe", SearchOption.AllDirectories),
            path => File.ReadAllBytes(path).SequenceEqual(game.Originals["SCPSL.exe"]));
    }

    [Theory]
    [InlineData("repeat")]
    [InlineData("missing-player")]
    [InlineData("interrupted")]
    [InlineData("tamper")]
    [InlineData("new-player")]
    [InlineData("new-assembly")]
    [InlineData("new-unity")]
    [InlineData("restore")]
    public async Task RetryUsesOnlyTheVerifiedFallbackExecutableForTheSameUpdate(string scenario)
    {
        using var game = NewRecordGame();
        string PathOf(string path) => Path.Combine(game.Root, path);
        const string exe = "SCPSL.exe";
        var player = ModdingFeed.Player("player");
        var tools = StampedTools.WithPlayer(PersistentTools.Hash(player));
        var backup = new GameFileBackup(game.Root);
        backup.Create();
        game.Write("staged.exe", player);
        byte[] updated = [.. game.Originals[exe], 42];
        game.Write(exe, updated);
        game.Write(Assembly, [.. game.Originals[Assembly], 42]);
        Task<GameFileBackup.RuntimeFallback?> Fallback() => new GameFileBackup(game.Root).PrepareLaunchAsync(
            null, PathOf("staged.exe"), tools.PlayerSha256!, LoaderMode.Standalone,
            (_, _) => throw new InvalidOperationException("No worker available."), _ => { }, default);
        Assert.NotNull(await Fallback());
        string Archive() => Assert.Single(Directory.GetFiles(PathOf(".modlaunch/backup-history"), exe, SearchOption.AllDirectories));
        byte[] expected = updated;
        switch (scenario)
        {
            case "repeat":
                Assert.NotNull(await Fallback());
                Assert.Equal(updated, File.ReadAllBytes(Archive()));
                break;
            case "missing-player":
                File.Delete(PathOf(exe));
                break;
            case "interrupted":
                await Assert.ThrowsAsync<OperationCanceledException>(() => backup.PatchAsync(true, tools, (_, _) =>
                {
                    Assert.Equal(updated, File.ReadAllBytes(PathOf(exe)));
                    throw new OperationCanceledException();
                }));
                break;
            case "tamper":
                File.WriteAllBytes(Archive(), [0]);
                await Assert.ThrowsAsync<InvalidDataException>(Fallback);
                Assert.Equal(player, File.ReadAllBytes(PathOf(exe)));
                Assert.Equal(game.Originals[exe], File.ReadAllBytes(PathOf(".modlaunch/backup/" + exe)));
                File.WriteAllBytes(Archive(), updated);
                break;
            case "new-player":
                expected = [.. updated, 55];
                game.Write(exe, expected);
                break;
            case "new-assembly":
                game.Write(Assembly, [.. game.Originals[Assembly], 55]);
                expected = game.Originals[exe];
                break;
            case "new-unity":
                game.Write("UnityPlayer.dll", [55]);
                expected = game.Originals[exe];
                break;
            case "restore":
                Assert.True(backup.Restore(_ => true));
                expected = game.Originals[exe];
                break;
        }
        backup = new GameFileBackup(game.Root);
        await backup.PatchAsync(true, tools, (receipt, _) =>
        {
            Assert.Equal(expected, File.ReadAllBytes(PathOf(exe)));
            Assert.Equal(game.Originals[exe], File.ReadAllBytes(PathOf(".modlaunch/backup/" + exe)));
            return ApplyPatch(game, receipt, selected: tools, player: player);
        });
        Assert.True(backup.Restore(_ => false));
        Assert.Equal(expected, File.ReadAllBytes(PathOf(exe)));
    }

    internal static TestGame NewRecordGame(bool correctBundle = false)
    {
        var game = new TestGame();
        byte[] assembly = PatchRecordFixture.Create(null);
        game.Write(Assembly, assembly);
        game.Originals[Assembly] = assembly;
        if (correctBundle)
        {
            game.Originals[Bundle] = TestGame.BundleBytes("15.0.0");
            game.Write(Bundle, game.Originals[Bundle]);
        }
        return game;
    }

    private static Task ApplyStampedPatch(TestGame game, string receipt, PatchTools tools) =>
        ApplyPatch(game, receipt, selected: tools);

    internal static Task ApplyPatch(TestGame game, string receipt, string unityVersion = "6000.4.11f1", PatchTools? selected = null,
        byte[]? player = null)
    {
        if (player != null) game.Write("SCPSL.exe", player);
        else
            foreach (var relative in GameFileBackup.PatchPaths.Where(path => path != Assembly))
                game.Write(relative, Encoding.UTF8.GetBytes("patched " + relative));
        if (selected != null)
        {
            var record = PatchRecordFixture.Record(FileOps.Hash(Path.Combine(game.Root, Assembly)), selected.ModPatchVersion, selected.PatchInfoSha256);
            record["unityVersion"] = unityVersion;
            game.Write(Assembly, PatchRecordFixture.Create(record.ToJsonString()));
        }
        else game.Write(Assembly, [.. PatchRecordFixture.Create(null), 74]);
        BundleVersionCorrection? correction = null;
        if (selected?.Mode == LoaderMode.Upstream)
        {
            var metadata = File.ReadAllBytes(Path.Combine(game.Root, Metadata));
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(metadata.AsSpan(4), 39);
            game.Write(Metadata, metadata);
        }
        if (player != null)
        {
            byte[] bundle = TestGame.BundleBytes("15.0.0");
            bool correct = File.ReadAllBytes(Path.Combine(game.Root, Bundle)).SequenceEqual(bundle);
            if (!correct) game.Write(Bundle, bundle);
            correction = new(correct ? "15.0.0" : "14.1.0", "15.0.0", correct ? "already-correct" : "applied", PersistentTools.Hash(bundle));
        }
        var result = new PatchResult
        {
            GameVersion = "15.0.0",
            UnityVersion = unityVersion,
            MetadataVersion = 39,
            BundleVersion = correction,
            Patches = [new PatchAttempt("fixture", "applied")],
            Files = GameFileBackup.PatchPaths.Select(path => new PreparedFile(path, FileOps.Hash(Path.Combine(game.Root, path)))).ToList()
        };
        if (correction != null) result.Patches.Add(new PatchAttempt(GameFileContract.BundleVersionPatchName, correction.Status));
        FileOps.WriteJson(receipt, result);
        return Task.CompletedTask;
    }
}
