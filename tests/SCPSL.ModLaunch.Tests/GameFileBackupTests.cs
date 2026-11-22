using System.Text.Json.Nodes;
using SCPSL.ModLaunch.Core;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class GameFileBackupTests
{
    [Fact]
    public void BackupMirrorsTheFourOriginalsAndKeepsTheFirstIdentities()
    {
        using var game = new TestGame();
        var backup = new GameFileBackup(game.Root);
        Assert.False(backup.IsAvailable());
        backup.Create();
        Assert.True(backup.IsAvailable());
        string folder = Path.Combine(game.Root, ".modlaunch", "backup");
        var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories);
        Assert.Equal(4, files.Length);
        foreach (var path in files)
        {
            string relative = Path.GetRelativePath(folder, path).Replace('\\', '/');
            Assert.Equal(game.Originals[relative], File.ReadAllBytes(path));
        }
        game.Write("GameAssembly.dll", [4, 5]);
        File.Delete(Path.Combine(game.Root, "SCPSL.exe"));
        backup.Create();
        Assert.Equal(game.Root, LauncherInstallation.ResolveGameDirectory(Path.Combine(game.Root, LauncherInstallation.ExecutableName)));
        string[] expected = ["GameAssembly.dll", "SCPSL.exe"];
        backup.Restore(paths => { Assert.Equal(expected, paths.ToArray()); return true; });
        Assert.True(backup.IsAvailable());
        foreach (var (name, bytes) in game.Originals) Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(game.Root, name)));
        backup.Restore(_ => throw new InvalidOperationException("Expected a no-op restore."));
    }

    [Fact]
    public void DeclineOrCorruptBackupWritesNoLiveFile()
    {
        using var game = new TestGame();
        var backup = new GameFileBackup(game.Root);
        backup.Create();
        game.Write("GameAssembly.dll", [11]);
        Assert.False(backup.Restore(_ => false));
        game.Write(".modlaunch/backup/SCPSL.exe", [22]);
        Assert.Throws<InvalidDataException>(() => backup.Restore(_ => throw new InvalidOperationException("Prompt before integrity check.")));
        Assert.Equal(new byte[] { 11 }, File.ReadAllBytes(Path.Combine(game.Root, "GameAssembly.dll")));
    }

    [Fact]
    public void LockedLaterDestinationIsReportedBeforeWritingTheFirstFile()
    {
        using var game = new TestGame();
        var backup = new GameFileBackup(game.Root);
        backup.Create();
        game.Write("GameAssembly.dll", [11]);
        game.Write("SCPSL.exe", [22]);
        using var held = File.Open(Path.Combine(game.Root, "SCPSL.exe"), FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Throws<IOException>(() => backup.Restore(_ => throw new InvalidOperationException("Locked file passed preflight.")));
        Assert.Equal(new byte[] { 11 }, File.ReadAllBytes(Path.Combine(game.Root, "GameAssembly.dll")));
    }

    [Fact]
    public void RejectsAChangedDestinationAfterConfirmationBeforeFirstWrite()
    {
        using var game = new TestGame();
        var backup = new GameFileBackup(game.Root);
        backup.Create();
        game.Write("GameAssembly.dll", [11]);
        Assert.Throws<IOException>(() => backup.Restore(_ =>
        {
            game.Write("SCPSL.exe", [22]);
            return true;
        }));
        Assert.Equal(new byte[] { 11 }, File.ReadAllBytes(Path.Combine(game.Root, "GameAssembly.dll")));
    }

    [Fact]
    public void InterruptedBackupResumesOnlyFromTheRecordedOriginals()
    {
        using var game = new TestGame();
        var backup = new GameFileBackup(game.Root);
        backup.Create();
        string statePath = Path.Combine(game.Root, ".modlaunch", "backup-state.json");
        var state = JsonNode.Parse(File.ReadAllText(statePath))!;
        state["complete"] = false;
        File.WriteAllText(statePath, state.ToJsonString());
        string missing = Path.Combine(game.Root, ".modlaunch", "backup", "SCPSL.exe");
        File.Delete(missing);
        game.Write("SCPSL.exe", [7]);
        Assert.False(backup.IsAvailable());
        Assert.Throws<InvalidDataException>(backup.Create);
        Assert.False(File.Exists(missing));
        game.Write("SCPSL.exe", game.Originals["SCPSL.exe"]);
        backup.Create();
        Assert.True(backup.IsAvailable());
    }

    [Fact]
    public void LegacyJournalAndMissingInputsPreventBackupPublication()
    {
        using var game = new TestGame();
        var backup = new GameFileBackup(game.Root);
        game.Write(".modlaunch/session.json", [1]);
        Assert.Throws<IOException>(backup.Create);
        Assert.Throws<IOException>(() => backup.Restore(_ => true));
        File.Delete(Path.Combine(game.Root, ".modlaunch", "session.json"));
        File.Delete(Path.Combine(game.Root, GameFileContract.BundleVersionPath));
        Assert.Throws<FileNotFoundException>(backup.Create);
        Assert.False(File.Exists(Path.Combine(game.Root, ".modlaunch", "backup-state.json")));
    }

    [Fact]
    public void PreferencesRoundTripExistingSettingsAndCliOverridesArePerInvocation()
    {
        using var game = new TestGame();
        Assert.True(ModLaunchSettings.Load(game.Root).CheckForUpdates);
        game.Write(".modlaunch/settings.json", System.Text.Encoding.UTF8.GetBytes("{\"extra\":42}"));
        var settings = ModLaunchSettings.Load(game.Root);
        settings.CheckForUpdates = false;
        settings.Save(game.Root);
        var saved = ModLaunchSettings.Load(game.Root);
        Assert.False(saved.CheckForUpdates);
        Assert.Equal(42, saved.OtherSettings!["extra"].GetInt32());
        Assert.True(GameArguments.Parse(["--modlaunch-check-updates"]).CheckForUpdates);
        Assert.False(GameArguments.Parse(["--modlaunch-no-check-updates"]).CheckForUpdates);
        Assert.Null(GameArguments.Parse(["--modlaunch-cli"]).CheckForUpdates);
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--modlaunch-check-updates", "--modlaunch-no-check-updates"]));
        Assert.True(GameArguments.Parse(["--modlaunch-backup"]).ManualBackup);
        Assert.True(GameArguments.Parse(GuiLaunchActions.ArgumentsFor(GuiLaunchAction.Restore)).ManualRestore);
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--modlaunch-backup", "--modlaunch-restore"]));
        Assert.Throws<ArgumentException>(() => GameArguments.Parse(["--modlaunch-restore", "-game-arg"]));
    }
}
