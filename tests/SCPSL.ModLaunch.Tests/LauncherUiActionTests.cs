using SCPSL.ModLaunch.Core;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class LauncherUiActionTests
{
    [Fact]
    public void EmptyInvocationAndExplicitGuiSelectTheWindow()
    {
        Assert.Equal(LauncherMode.Gui, LauncherEntryPoint.ResolveMode([]));
        Assert.Equal(LauncherMode.Gui, LauncherEntryPoint.ResolveMode(["--modlaunch-gui"]));
        Assert.Equal(LauncherMode.Cli, LauncherEntryPoint.ResolveMode(["--modlaunch-cli"]));
        Assert.Equal(LauncherMode.Cli, LauncherEntryPoint.ResolveMode(["-noauth", "one argument"]));
    }

    [Theory]
    [InlineData("--modlaunch-cli")]
    [InlineData("--modlaunch-patch")]
    [InlineData("-noauth")]
    [InlineData("--modlaunch-gui")]
    public void ExplicitGuiRejectsOtherArguments(string other)
    {
        Assert.Throws<ArgumentException>(() => LauncherEntryPoint.ResolveMode(["--modlaunch-gui", other]));
    }

    [Theory]
    [InlineData("--modlaunch-no-restore")]
    [InlineData("--modlaunch-no-start")]
    [InlineData("--modlaunch-no-melonloader")]
    [InlineData("--modlaunch-launch")]
    [InlineData("--modlaunch-repair")]
    [InlineData("--modlaunch-recover-only")]
    public void RetiredArgumentsFailUnlessExplicitlyForwarded(string option)
    {
        var error = Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--modlaunch-cli", option]));
        Assert.Contains("retired staged launcher", error.Message);
        Assert.Equal(new[] { "--", option }, GameArguments.Parse(["--modlaunch-cli", "--", option]).GameArguments);
    }

    [Fact]
    public void GuiActionsRouteToThePersistentOperations()
    {
        Assert.Equal(new[] { "--modlaunch-cli" }, GuiLaunchActions.ArgumentsFor(GuiLaunchAction.Launch));
        Assert.Equal(new[] { "--modlaunch-backup", "--modlaunch-patch" }, GuiLaunchActions.ArgumentsFor(GuiLaunchAction.Patch));
        var patch = GameArguments.Parse(GuiLaunchActions.ArgumentsFor(GuiLaunchAction.Patch));
        Assert.True(patch.Patch);
        Assert.True(patch.ManualBackup);
        Assert.False(patch.ManualRestore);
        Assert.True(GameArguments.Parse(GuiLaunchActions.ArgumentsFor(GuiLaunchAction.Restore)).ManualRestore);
        Assert.Throws<ArgumentOutOfRangeException>(() => GuiLaunchActions.ArgumentsFor((GuiLaunchAction)int.MaxValue));
    }

    [Fact]
    public void ManualActionsRejectAmbiguousArguments()
    {
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--modlaunch-patch", "-noauth"]));
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--modlaunch-patch", "--modlaunch-restore"]));
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--modlaunch-restore", "--modlaunch-no-check-updates"]));
    }
}
