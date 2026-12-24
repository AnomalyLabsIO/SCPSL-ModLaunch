using System.Text;
using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class FastResourcesTests
{
    private const string Enabled = """{"enabled":true,"preloadWind":true}""";

    [Fact]
    public void FastResourcesDefaultsToOnAndRemembersAnOptOutPerCopy()
    {
        using var game = new TestGame();
        using var other = new TestGame();
        game.Write(".modlaunch/settings.json", """{"checkForUpdates":false,"extra":42}"""u8.ToArray());
        var settings = ModLaunchSettings.Load(game.Root);
        Assert.True(FastResources.GetLaunchChange(game.Root, settings.EnableFastResources));
        settings.EnableFastResources = false;
        settings.Save(game.Root);

        var saved = ModLaunchSettings.Load(game.Root);
        Assert.Null(FastResources.GetLaunchChange(game.Root, saved.EnableFastResources));
        Assert.False(saved.CheckForUpdates);
        Assert.Equal(42, saved.OtherSettings!["extra"].GetInt32());
        Assert.True(ModLaunchSettings.Load(other.Root).EnableFastResources);
        Assert.False(Directory.Exists(Path.Combine(other.Root, ".modlaunch")));
    }

    [Theory]
    [InlineData("""{"Enabled":true}""", true, null)]
    [InlineData("""{"Enabled":true}""", false, false)]
    [InlineData("""{"Enabled":false}""", true, null)]
    [InlineData("""{"Enabled":false}""", false, null)]
    [InlineData("invalid", true, null)]
    public void SavedPreferenceRespectsActiveAndUnfinishedReceipts(string receipt, bool preference, bool? change)
    {
        using var game = new TestGame();
        game.Write(FastResources.Receipt, Encoding.UTF8.GetBytes(receipt));
        Assert.Equal(change, FastResources.GetLaunchChange(game.Root, preference));
        Assert.False(FastResources.GetLaunchChange(game.Root, preference, requested: false));
        Assert.Equal(receipt, File.ReadAllText(Path.Combine(game.Root, FastResources.Receipt)));
    }

    [Fact]
    public async Task GuiAndCliShareSettingsAndOverridesOnlyAffectOneInvocation()
    {
        using var game = Installed();
        const string config = """{"loaderMode":"Standalone","enableFastResources":false,"extra":42}""";
        game.Write(".modlaunch/settings.json", Encoding.UTF8.GetBytes(config));
        var actions = new List<string>();
        var resources = new FastResources(game.Root, _ => { }, (_, args, _, _, _, _, _) =>
        {
            string action = args.First();
            actions.Add(action);
            if (action == "apply") game.Write(FastResources.Receipt, """{"Enabled":true}"""u8.ToArray());
            if (action == "restore") File.Delete(Path.Combine(game.Root, FastResources.Receipt));
            return Task.FromResult(Enabled);
        }, () => Host(game));

        Task<bool> Launch(params string[] args)
        {
            var options = GameArguments.Parse(args);
            var settings = ModLaunchSettings.Load(game.Root);
            Assert.Equal(LoaderMode.Standalone, options.ResolveLoader(settings));
            return resources.PrepareLaunchAsync(
                FastResources.GetLaunchChange(game.Root, settings.EnableFastResources, options.EnableFastResources), default);
        }

        Assert.False(await Launch("--modlaunch-cli"));
        Assert.True(await Launch("--fast-resources=true"));
        Assert.False(await Launch(GuiLaunchActions.ArgumentsFor(GuiLaunchAction.UpdateAndLaunch)));
        Assert.True(await Launch("--modlaunch-fast-resources"));
        Assert.False(await Launch(GuiLaunchActions.ArgumentsFor(GuiLaunchAction.Launch)));
        Assert.Equal(new[] { "apply", "refresh", "restore", "apply", "refresh", "restore" }, actions);
        Assert.Equal(config, File.ReadAllText(Path.Combine(game.Root, ".modlaunch/settings.json")));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(Enabled, true)]
    [InlineData("""{"enabled":true,"preloadWind":false}""", false)]
    [InlineData("""{"enabled":false,"preloadWind":true}""", false)]
    [InlineData("""{"enabled":"true","preloadWind":true}""", false)]
    [InlineData("""{"enabled":true}""", false)]
    [InlineData(Enabled + "\n" + Enabled, false)]
    [InlineData("warning\n" + Enabled, false)]
    [InlineData("", false)]
    [InlineData("nonzero", false)]
    [InlineData("timeout", false)]
    public async Task RefreshRequiresOptInAndOneSuccessfulObject(string? output, bool preload)
    {
        using var game = Installed();
        if (output != null) game.Write(FastResources.Receipt, [42]);
        string? inherited = Environment.GetEnvironmentVariable("SCPSL_PRELOAD_WIND");
        var actions = new List<string>();
        var diagnostics = new List<string>();
        var resources = new FastResources(game.Root, diagnostics.Add, (exe, arguments, root, _, log, _, _) =>
        {
            Assert.Equal(game.Root, root);
            Assert.Equal(Path.Combine(root, FastResources.Executable), exe);
            Assert.Equal(new[] { "refresh", root }, arguments);
            actions.Add(arguments.First());
            log("possible diagnostic on stderr");
            return output switch
            {
                "nonzero" => throw new IOException("refresh exited with code 1"),
                "timeout" => throw new TimeoutException(),
                _ => Task.FromResult(output!)
            };
        }, () => Host(game));

        bool result = await resources.PrepareLaunchAsync(null, default);
        Assert.Equal(preload, result);
        Assert.Equal(output == null ? 0 : 1, actions.Count);
        var child = GameArguments.StartInfo(game.Root, game.Stage, ["-windowed"], result);
        if (preload) Assert.Equal("1", child.Environment["SCPSL_PRELOAD_WIND"]);
        else Assert.False(child.Environment.ContainsKey("SCPSL_PRELOAD_WIND"));
        Assert.Equal(inherited, Environment.GetEnvironmentVariable("SCPSL_PRELOAD_WIND"));
        if (output != null) Assert.NotEmpty(diagnostics);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitOptInIsAppliedOnceAndRestoreRespectsConflicts(bool conflict)
    {
        using var game = Installed();
        var actions = new List<string>();
        string receipt = Path.Combine(game.Root, FastResources.Receipt);
        var resources = new FastResources(game.Root, _ => { }, (_, arguments, _, _, _, _, _) =>
        {
            string action = arguments.First();
            actions.Add(action);
            if (action == "apply") game.Write(FastResources.Receipt, Encoding.UTF8.GetBytes("""{"Enabled":true}"""));
            if (action == "restore")
            {
                if (conflict) throw new IOException("asset changed");
                File.Delete(receipt);
            }
            return Task.FromResult(Enabled);
        }, () => Host(game));

        Assert.False(FastResources.IsEnabled(game.Root));
        Assert.True(await resources.PrepareLaunchAsync(true, default));
        Assert.True(FastResources.IsEnabled(game.Root));
        Assert.True(await resources.PrepareLaunchAsync(null, default));
        if (conflict) await Assert.ThrowsAsync<IOException>(() => resources.UninstallAsync(default));
        else Assert.False(await resources.PrepareLaunchAsync(false, default));
        Assert.Equal(conflict, File.Exists(receipt));
        Assert.True(File.Exists(Path.Combine(game.Root, FastResources.Executable)));
        Assert.Equal(new[] { "apply", "refresh", "refresh", "restore" }, actions);
        conflict = false;
        await resources.UninstallAsync(default);
        Assert.False(File.Exists(receipt));
        Assert.False(File.Exists(Path.Combine(game.Root, FastResources.Executable)));
        Assert.DoesNotContain(FastResources.Executable, RuntimeInstallation.ReadOwnership(game.Root).OwnedPaths);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnpatchRemainsAvailableUntilFastResourcesFinishesRestoring(bool disabledBeforeFailure)
    {
        using var game = Installed();
        var backup = new GameFileBackup(game.Root);
        await backup.PatchAsync(true, new string('a', 64), path => PersistentGameTests.ApplyPatch(game, path));
        game.Write(FastResources.Receipt, """{"Enabled":true}"""u8.ToArray());
        string receipt = Path.Combine(game.Root, FastResources.Receipt);
        int attempts = 0;
        var resources = new FastResources(game.Root, _ => { }, (_, args, _, _, _, _, _) =>
        {
            Assert.Equal("restore", args.First());
            if (++attempts == 1)
            {
                if (disabledBeforeFailure) game.Write(FastResources.Receipt, """{"Enabled":false}"""u8.ToArray());
                throw new IOException("asset changed");
            }
            File.Delete(receipt);
            return Task.FromResult("");
        }, () => Host(game));

        Assert.True(backup.Restore(_ => false));
        await Assert.ThrowsAsync<IOException>(() => resources.UninstallAsync(default));
        string hash = FileOps.Hash(receipt);
        var pending = LauncherInspection.InspectInstallation(game.Root);
        Assert.Equal("Audio restore pending", pending.PatchState);
        Assert.False(pending.IsPatched);
        Assert.True(pending.CanUnpatch);
        Assert.Contains(pending.Details, line => line.Contains("Unpatch") && line.Contains("FastResources"));
        Assert.Equal(hash, FileOps.Hash(receipt));
        Assert.True(File.Exists(Path.Combine(game.Root, FastResources.Executable)));

        Assert.True(backup.Restore(_ => throw new InvalidOperationException("Original files should need no confirmation.")));
        await resources.UninstallAsync(default);
        Assert.Equal(2, attempts);
        Assert.False(File.Exists(receipt));
        Assert.False(File.Exists(Path.Combine(game.Root, FastResources.Executable)));
        foreach (var (path, bytes) in game.Originals) Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(game.Root, path)));
        var restored = LauncherInspection.InspectInstallation(game.Root);
        Assert.Equal("Original files", restored.PatchState);
        Assert.False(restored.CanUnpatch);
    }

    [Fact]
    public void ReceiptAloneCannotAuthorizeRestoringGameFiles()
    {
        using var game = PersistentGameTests.NewRecordGame();
        game.Write(FastResources.Receipt, """{"Enabled":false}"""u8.ToArray());
        Assert.False(LauncherInspection.InspectInstallation(game.Root).CanUnpatch);
        new GameFileBackup(game.Root).Create();
        game.Write("SCPSL.exe", [99]);
        Assert.False(LauncherInspection.InspectInstallation(game.Root).CanUnpatch);
        game.Write("SCPSL.exe", game.Originals["SCPSL.exe"]);
        game.Write(".modlaunch/session.json", [99]);
        Assert.False(LauncherInspection.InspectInstallation(game.Root).CanUnpatch);
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("unowned")]
    [InlineData("undo-remains")]
    public async Task UninstallKeepsToolWhenOwnershipOrRestoreIsUncertain(string condition)
    {
        using var game = Installed();
        if (condition == "changed") game.Write(FastResources.Executable, [99]);
        if (condition == "unowned") File.Delete(Path.Combine(game.Root, ".modlaunch/runtime-owner.json"));
        var resources = new FastResources(game.Root, _ => { }, (_, args, _, _, _, _, _) =>
        {
            Assert.Equal("restore", args.First());
            return Task.FromResult("");
        }, () => Host(game));
        if (condition == "undo-remains")
        {
            game.Write(FastResources.Receipt, [42]);
            await Assert.ThrowsAsync<IOException>(() => resources.UninstallAsync(default));
            Assert.True(File.Exists(Path.Combine(game.Root, FastResources.Receipt)));
        }
        else await resources.UninstallAsync(default);
        Assert.True(File.Exists(Path.Combine(game.Root, FastResources.Executable)));
    }

    [Fact]
    public async Task NeverRunsAnUnverifiedToolDuringRestoreOrRefresh()
    {
        using var game = Installed();
        game.Write(FastResources.Receipt, [42]);
        game.Write(FastResources.Executable, [87]);
        var resources = new FastResources(game.Root, _ => { }, (_, _, _, _, _, _, _) =>
            throw new Xunit.Sdk.XunitException("Unexpected process start."), () => Host(game));
        Assert.False(await resources.PrepareLaunchAsync(null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => resources.RestoreAsync(default));
        Assert.True(File.Exists(Path.Combine(game.Root, FastResources.Receipt)));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unowned")]
    [InlineData("changed")]
    [InlineData("conflict")]
    public async Task StandaloneUnpatchRestoresWithOnlyTheVerifiedCachedTool(string condition)
    {
        using var game = Installed();
        using var feed = new ModdingFeed();
        using var http = new HttpClient(feed);
        var tools = new PersistentTools(Path.Combine(game.Root, ".modlaunch"), http, _ => { });
        await ModdingFeed.InstallOffline(game, tools.Modding);
        string oldTool = Path.Combine(game.Root, FastResources.Executable);
        string receipt = Path.Combine(game.Root, FastResources.Receipt);
        if (condition == "missing") File.Delete(oldTool);
        else if (condition == "unowned") File.Delete(Path.Combine(game.Root, ".modlaunch/runtime-owner.json"));
        else game.Write(FastResources.Executable, [87]);
        byte[]? old = File.Exists(oldTool) ? File.ReadAllBytes(oldTool) : null;
        game.Write(FastResources.Receipt, [42]);
        string? staged = null;
        var resources = new FastResources(game.Root, _ => { }, (exe, args, root, _, _, _, _) =>
        {
            Assert.StartsWith(Path.Combine(game.Root, ".modlaunch", "temporary"), exe);
            Assert.Equal("runtime", File.ReadAllText(exe));
            Assert.Equal(new[] { "restore", game.Root }, args);
            Assert.Equal(game.Root, root);
            staged = exe;
            if (condition == "conflict") throw new IOException("asset conflict");
            File.Delete(receipt);
            return Task.FromResult("");
        }, () => Host(game));
        if (condition == "conflict") await Assert.ThrowsAsync<IOException>(() => resources.UninstallAsync(default, tools));
        else await resources.UninstallAsync(default, tools);
        Assert.NotNull(staged);
        Assert.False(Directory.Exists(Path.GetDirectoryName(staged)));
        Assert.Empty(feed.Requests);
        Assert.Equal(condition == "conflict", File.Exists(receipt));
        Assert.Equal(old, File.Exists(oldTool) ? File.ReadAllBytes(oldTool) : null);
    }

    [Fact]
    public async Task StandaloneUnpatchWithoutLocalToolsFetchesOnlyMinimalWhenRepairIsAllowed()
    {
        using var game = Installed();
        using var feed = new ModdingFeed();
        using var http = new HttpClient(feed);
        var tools = new PersistentTools(Path.Combine(game.Root, ".modlaunch"), http, _ => { });
        string receipt = Path.Combine(game.Root, FastResources.Receipt);
        game.Write(FastResources.Receipt, [42]);
        File.Delete(Path.Combine(game.Root, FastResources.Executable));
        feed.Publish("player", "loader");
        var resources = new FastResources(game.Root, _ => { }, (exe, _, _, _, _, _, _) =>
        {
            Assert.Equal("runtime", File.ReadAllText(exe));
            File.Delete(receipt);
            return Task.FromResult("");
        }, () => Host(game));
        await Assert.ThrowsAsync<IOException>(() => resources.UninstallAsync(default, tools, UpdatePolicy.Offline));
        Assert.True(File.Exists(receipt));
        Assert.Empty(feed.Requests);
        new ModLaunchSettings { CheckForUpdates = false }.Save(game.Root);
        await resources.UninstallAsync(default, tools);
        Assert.False(File.Exists(receipt));
        Assert.EndsWith("/" + ModdingSource.Minimal, Assert.Single(feed.Requests.Where(url => url.EndsWith(".zip"))));
        Assert.All(feed.Requests, url => Assert.Contains("/SCPSL.Modding/", url));
    }

    [Fact]
    public void FlagsAreExplicitAndOnlyApplyToLaunch()
    {
        Assert.Null(GameArguments.Parse([]).EnableFastResources);
        Assert.True(GameArguments.Parse(["--modlaunch-fast-resources"]).EnableFastResources);
        Assert.False(GameArguments.Parse(["--modlaunch-no-fast-resources"]).EnableFastResources);
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--modlaunch-fast-resources", "--modlaunch-no-fast-resources"]));
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--modlaunch-patch", "--modlaunch-fast-resources"]));
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--modlaunch-restore", "--modlaunch-no-fast-resources"]));
    }

    private static HostRuntimeInfo Host(TestGame game) => new(game.Stage, "hostfxr", new Version(6, 0));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GameCopyReplacesAudioWithoutNeedingTheOldToolOrUndoReceipt(bool damagedReceipt)
    {
        using var game = new TestGame();
        using var source = new TestGame();
        const string audio = "SCPSL_Data/resources.assets";
        source.Write(audio, [12, 34]);
        source.Write("new.file", [90]);
        game.Write(audio, [56, 78]);
        if (!damagedReceipt) game.Write(FastResources.Executable, [23]);
        byte[] receipt = damagedReceipt ? [77] : """{"Enabled":true}"""u8.ToArray();
        game.Write(FastResources.Receipt, receipt);
        string original = Path.Combine(game.Root, FastResources.Receipt);
        string history = Path.Combine(game.Root, ".modlaunch/runtime-history", FileOps.Hash(original), FastResources.Receipt + ".bak");
        Task<int> Copy(long available) => GameInstallCopy.RefreshAsync(Path.Combine(source.Root, "SCPSL.exe"), game.Root,
            new Progress<GameCopyProgress>(), default, _ => available);
        await Assert.ThrowsAsync<IOException>(() => Copy(2));
        Assert.Equal(receipt, File.ReadAllBytes(original));
        Assert.False(File.Exists(history));
        Assert.Equal(new byte[] { 56, 78 }, File.ReadAllBytes(Path.Combine(game.Root, audio)));
        Assert.Equal(2, await Copy(3));
        Assert.Equal(new byte[] { 12, 34 }, File.ReadAllBytes(Path.Combine(game.Root, audio)));
        Assert.True(File.Exists(Path.Combine(game.Root, "new.file")));
        Assert.False(File.Exists(original));
        Assert.True(FastResources.GetLaunchChange(game.Root, preference: true));
        Assert.Equal(receipt, File.ReadAllBytes(history));
        if (!damagedReceipt) Assert.Equal(new byte[] { 23 }, File.ReadAllBytes(Path.Combine(game.Root, FastResources.Executable)));
        Assert.Equal(0, await Copy(0));
    }

    private static TestGame Installed()
    {
        var game = new TestGame();
        game.Write(FastResources.Executable, [24]);
        FileOps.WriteJson(Path.Combine(game.Root, ".modlaunch/runtime-owner.json"), new RuntimeOwnership
        {
            SchemaVersion = 4, OwnedPaths = [FastResources.Executable],
            Files = [new PreparedFile(FastResources.Executable, PersistentTools.Hash([24]))]
        });
        return game;
    }
}
