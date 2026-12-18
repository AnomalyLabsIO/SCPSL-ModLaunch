using System.Text;
using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class FastResourcesTests
{
    private const string Enabled = """{"enabled":true,"preloadWind":true}""";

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
