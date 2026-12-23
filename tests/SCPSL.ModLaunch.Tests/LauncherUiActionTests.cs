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
    [InlineData("--new-melonloader=false")]
    [InlineData("--fast-resources=true")]
    [InlineData("-noauth")]
    [InlineData("--modlaunch-gui")]
    public void ExplicitGuiRejectsOtherArguments(string other)
    {
        Assert.Throws<ArgumentException>(() => LauncherEntryPoint.ResolveMode(["--modlaunch-gui", other]));
    }

    [Theory]
    [InlineData("true", LoaderMode.Standalone, true)]
    [InlineData("false", LoaderMode.Upstream, false)]
    public void BooleanAliasesAreConsumedOnlyBeforeTheSeparator(string value, LoaderMode loader, bool fast)
    {
        string[] args = [$"--new-melonloader={value}", $"--fast-resources={value}", "-windowed",
            "--", "--new-melonloader=false", "--fast-resources=true"];
        Assert.Equal(LauncherMode.Cli, LauncherEntryPoint.ResolveMode(args));
        var parsed = GameArguments.Parse(args);
        Assert.Equal(loader, parsed.Loader);
        Assert.Equal(fast, parsed.EnableFastResources);
        Assert.Equal(args[2..], parsed.GameArguments);
    }

    [Theory]
    [InlineData("--new-melonloader")]
    [InlineData("--new-melonloader=")]
    [InlineData("--new-melonloader=upstream")]
    [InlineData("--fast-resources")]
    [InlineData("--fast-resources=")]
    [InlineData("--fast-resources=1")]
    public void BooleanAliasesRequireAValue(string arg)
    {
        Assert.Throws<ArgumentException>(() => GameArguments.Parse([arg]));
    }

    [Fact]
    public void AliasesShareExistingConflictAndActionRules()
    {
        var patch = GameArguments.Parse(["--modlaunch-patch", "--new-melonloader=false", "--modlaunch-loader=upstream"]);
        Assert.Equal(LoaderMode.Upstream, patch.Loader);
        Assert.True(GameArguments.Parse(["--modlaunch-fast-resources", "--fast-resources=true"]).EnableFastResources);
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--new-melonloader=true", "--modlaunch-loader=upstream"]));
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--modlaunch-fast-resources", "--fast-resources=false"]));
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--modlaunch-restore", "--new-melonloader=false"]));
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--modlaunch-patch", "--fast-resources=false"]));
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
