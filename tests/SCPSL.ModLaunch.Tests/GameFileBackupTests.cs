using System.Text.Json;
using System.Text.Json.Nodes;
using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class GameFileBackupTests
{
    [Fact]
    public void BackupMirrorsTheFourOriginalsAndKeepsTheFirstIdentities()
    {
        using var game = PersistentGameTests.NewRecordGame();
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
        using var game = PersistentGameTests.NewRecordGame();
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
        using var game = PersistentGameTests.NewRecordGame();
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
        using var game = PersistentGameTests.NewRecordGame();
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
        using var game = PersistentGameTests.NewRecordGame();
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
        using var game = PersistentGameTests.NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        game.Write(".modlaunch/session.json", [1]);
        Assert.Throws<IOException>(backup.Create);
        Assert.Throws<IOException>(() => backup.Restore(_ => true));
        File.Delete(Path.Combine(game.Root, ".modlaunch", "session.json"));
        File.Delete(Path.Combine(game.Root, GameFileContract.BundleVersionPath));
        Assert.Throws<FileNotFoundException>(backup.Create);
        Assert.False(File.Exists(Path.Combine(game.Root, ".modlaunch", "backup-state.json")));
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("install")]
    [InlineData("restore")]
    public void MigratesRecordedLegacyProxyAndRecoversInterruptedWrites(string phase)
    {
        using var game = PersistentGameTests.NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        WriteLegacyInventory(game, backup, phase);
        game.Write(PersistentInstallation.PendingRuntimePath, [45]);
        string pendingRuntime = Path.Combine(game.Root, PersistentInstallation.PendingRuntimePath);

        backup.RecoverInstallation();
        Assert.True(File.Exists(pendingRuntime));
        Assert.False(File.Exists(Path.Combine(game.Root, "version.dll")));
        Assert.Single(Directory.GetFiles(Path.Combine(game.Root, ".modlaunch/proxy-history"), "*.bak", SearchOption.AllDirectories));
        backup.RecoverInstallation();
        game.Write("version.dll", [86]);
        Assert.True(backup.Restore(_ => throw new InvalidOperationException("Unexpected legacy proxy ownership.")));
        Assert.False(File.Exists(pendingRuntime));
        Assert.Equal(new byte[] { 86 }, File.ReadAllBytes(Path.Combine(game.Root, "version.dll")));
        Assert.Equal(game.Originals["GameAssembly.dll"], File.ReadAllBytes(Path.Combine(game.Root, "GameAssembly.dll")));
    }

    [Fact]
    public void ChangedVersionProxyIsNeverRetiredByFilename()
    {
        using var game = PersistentGameTests.NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        WriteLegacyInventory(game, backup, "completed");
        game.Write("version.dll", [64]);
        backup.RecoverInstallation();
        Assert.Throws<InvalidDataException>(() => RuntimeInstallation.PreflightDistribution(game.Root, _ => { }));
        Assert.Equal(new byte[] { 64 }, File.ReadAllBytes(Path.Combine(game.Root, "version.dll")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WinHttpInstallRecoversIndependentGameWritesWithoutReinstallingTheProxy(bool proxyAlreadyWritten)
    {
        using var game = PersistentGameTests.NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        backup.Create();
        game.Write(".modlaunch/bootstrap.bin", [19, 24]);
        string bootstrap = Path.Combine(game.Root, ".modlaunch/bootstrap.bin");
        string hash = FileOps.Hash(bootstrap);
        const string companionFile = "SL-AC.dll";
        string companionHash = FileOps.Hash(Path.Combine(game.Root, companionFile));
        game.Write(".modlaunch/backup/" + companionFile, game.Originals[companionFile]);
        string statePath = Path.Combine(game.Root, ".modlaunch/backup-state.json");
        var state = JsonNode.Parse(File.ReadAllText(statePath))!;
        state["schema"] = 3;
        state["hashes"]![companionFile] = companionHash;
        state["hashes"]![GameFileContract.BootConfigPath] = null;
        state["hashes"]![GameFileBackup.ProxyPath] = null;
        state["write"] = new JsonObject
        {
            ["kind"] = "install",
            ["before"] = new JsonObject { [GameFileBackup.ProxyPath] = null, [companionFile] = companionHash, [GameFileContract.BootConfigPath] = null },
            ["after"] = new JsonObject { [GameFileBackup.ProxyPath] = hash, [companionFile] = null, [GameFileContract.BootConfigPath] = null }
        };
        File.WriteAllText(statePath, state.ToJsonString());

        string proxy = Path.Combine(game.Root, GameFileBackup.ProxyPath);
        if (proxyAlreadyWritten) game.Write(GameFileBackup.ProxyPath, [19, 24]);
        backup.RecoverInstallation();
        Assert.False(File.Exists(proxy));
        Assert.False(File.Exists(Path.Combine(game.Root, companionFile)));
        Assert.True(backup.Restore(_ => throw new InvalidOperationException("Unexpected conflict.")));
        Assert.False(File.Exists(proxy));
        Assert.Equal(game.Originals[companionFile], File.ReadAllBytes(Path.Combine(game.Root, companionFile)));
    }

    [Fact]
    public void UnknownWinHttpIsArchivedAndAnInvalidHistoryNeverDestroysTheOriginal()
    {
        using var game = new TestGame();
        var backup = new GameFileBackup(game.Root);
        byte[] proxy = [42, 43];
        game.Write("winhttp.dll", proxy);
        string hash = PersistentTools.Hash(proxy);
        string history = $".modlaunch/proxy-history/{hash}/winhttp.dll.bak";
        game.Write(history, [44]);
        Assert.Throws<InvalidDataException>(() => backup.RecoverInstallation());
        Assert.Equal(proxy, File.ReadAllBytes(Path.Combine(game.Root, "winhttp.dll")));
        game.Write(history, proxy);
        backup.RecoverInstallation();
        Assert.False(File.Exists(Path.Combine(game.Root, "winhttp.dll")));
        Assert.Equal(proxy, File.ReadAllBytes(Path.Combine(game.Root, history)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResumedExplicitRestoreFinalizesPendingRuntimeCleanup(bool alreadyCleared)
    {
        using var game = PersistentGameTests.NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        backup.Create();
        if (!alreadyCleared) game.Write(PersistentInstallation.PendingRuntimePath, [45]);
        string path = Path.Combine(game.Root, ".modlaunch", "backup-state.json");
        var state = JsonNode.Parse(File.ReadAllText(path))!;
        state["write"] = new JsonObject
        {
            ["kind"] = "restore",
            ["before"] = new JsonObject(),
            ["after"] = new JsonObject(),
            ["clearPendingMelonLoader"] = true
        };
        File.WriteAllText(path, state.ToJsonString());

        var pending = LauncherInspection.InspectInstallation(game.Root);
        Assert.Equal("Recovery required", pending.PatchState);
        Assert.True(pending.CanUnpatch);
        backup.RecoverInstallation();
        Assert.False(LauncherInspection.InspectInstallation(game.Root).CanUnpatch);
        Assert.False(File.Exists(Path.Combine(game.Root, PersistentInstallation.PendingRuntimePath)));
        Assert.Null(JsonNode.Parse(File.ReadAllText(path))!["write"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedProxyMigrationRequiresVerifiedArchivesBeforeRecoveringOrRestoring(bool restore)
    {
        using var game = PersistentGameTests.NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        await MakePatchReceipt(game, backup);
        game.Write(".modlaunch/bootstrap.bin", [19, 24]);
        string bootstrap = Path.Combine(game.Root, ".modlaunch/bootstrap.bin");
        string bootstrapHash = FileOps.Hash(bootstrap);
        const string winHttp = GameFileBackup.ProxyPath;
        const string legacy = GameFileBackup.LegacyProxyPath;
        byte[] legacyBytes = [42];
        byte[] winHttpBytes = [43];
        game.Write(legacy, legacyBytes);
        game.Write(winHttp, winHttpBytes);
        var approved = new Dictionary<string, string>
        {
            [legacy] = FileOps.Hash(Path.Combine(game.Root, legacy)),
            [winHttp] = FileOps.Hash(Path.Combine(game.Root, winHttp))
        };

        backup.CompleteInstallation();
        string statePath = Path.Combine(game.Root, ".modlaunch/backup-state.json");
        var state = JsonNode.Parse(File.ReadAllText(statePath))!;
        state["hashes"]![legacy] = state["hashes"]![winHttp] = null;
        var before = new JsonObject { [legacy] = approved[legacy], [winHttp] = approved[winHttp] };
        var after = new JsonObject { [legacy] = null, [winHttp] = bootstrapHash };
        foreach (string name in new[] { "SL-AC.dll", GameFileContract.BootConfigPath })
        {
            before[name] = state["hashes"]![name]?.GetValue<string>();
            after[name] = state["moddedValues"]![name]?.GetValue<string>();
        }
        state["write"] = new JsonObject { ["kind"] = "install", ["before"] = before, ["after"] = after,
            ["displacedProxies"] = JsonSerializer.SerializeToNode(approved) };
        File.WriteAllText(statePath, state.ToJsonString());
        foreach (var (name, hash) in approved)
            game.Write($".modlaunch/proxy-history/{hash}/{name}.bak", File.ReadAllBytes(Path.Combine(game.Root, name)));
        string history = Path.Combine(game.Root, ".modlaunch/proxy-history", approved[legacy], legacy + ".bak");
        File.WriteAllBytes(history, [44]);
        Assert.Throws<InvalidDataException>(() => backup.RecoverInstallation());
        Assert.Throws<InvalidDataException>(() => backup.Restore(_ => true));
        Assert.Equal(legacyBytes, File.ReadAllBytes(Path.Combine(game.Root, legacy)));
        Assert.Equal(winHttpBytes, File.ReadAllBytes(Path.Combine(game.Root, winHttp)));

        File.WriteAllBytes(history, legacyBytes);
        if (restore)
            Assert.True(backup.Restore(_ => throw new InvalidOperationException("The journal already verifies the displaced proxies.")));
        else backup.RecoverInstallation();
        Assert.False(File.Exists(Path.Combine(game.Root, legacy)));
        Assert.False(File.Exists(Path.Combine(game.Root, winHttp)));
        Assert.Equal(legacyBytes, File.ReadAllBytes(history));
    }

    private static Task<GameFileBackup.PatchIdentity> MakePatchReceipt(TestGame game, GameFileBackup backup) =>
        backup.PatchAsync(true, new string('a', 64), receipt =>
        {
            foreach (string path in GameFileBackup.PatchPaths) game.Write(path, [17]);
            FileOps.WriteJson(receipt, new PatchResult
            {
                GameVersion = "15.0.0",
                MetadataVersion = 39,
                UnityVersion = "6000.4.11f1",
                Patches = [new PatchAttempt("fixture", "applied")],
                Files = GameFileBackup.PatchPaths.Select(path => new PreparedFile(path, FileOps.Hash(Path.Combine(game.Root, path)))).ToList()
            });
            return Task.CompletedTask;
        });

    private static string WriteLegacyInventory(TestGame game, GameFileBackup backup, string phase)
    {
        backup.Create();
        game.Write("version.dll", [45, 46]);
        game.Write("GameAssembly.dll", [25]);
        string statePath = Path.Combine(game.Root, ".modlaunch", "backup-state.json");
        var state = JsonNode.Parse(File.ReadAllText(statePath))!;
        var hashes = state["hashes"]!;
        const string assembly = "GameAssembly.dll";
        const string legacyProxy = "version.dll";
        const string companionFile = "SL-AC.dll";
        string companionHash = FileOps.Hash(Path.Combine(game.Root, companionFile));
        game.Write(".modlaunch/backup/" + companionFile, game.Originals[companionFile]);
        hashes[companionFile] = companionHash;
        hashes[GameFileContract.BootConfigPath] = null;
        hashes[legacyProxy] = null;
        string legacyHash = FileOps.Hash(Path.Combine(game.Root, legacyProxy));
        var modded = new JsonObject { [assembly] = FileOps.Hash(Path.Combine(game.Root, assembly)) };
        state["moddedValues"] = modded;

        switch (phase)
        {
            case "completed":
                modded[legacyProxy] = legacyHash;
                break;
            case "install":
                state["write"] = new JsonObject
                {
                    ["kind"] = "install",
                    ["before"] = new JsonObject { [legacyProxy] = null, [companionFile] = companionHash, [GameFileContract.BootConfigPath] = null },
                    ["after"] = new JsonObject { [legacyProxy] = legacyHash, [companionFile] = null, [GameFileContract.BootConfigPath] = null }
                };
                break;
            case "restore":
                state["write"] = new JsonObject
                {
                    ["kind"] = "restore",
                    ["before"] = new JsonObject { [legacyProxy] = legacyHash, [assembly] = modded[assembly]!.GetValue<string>() },
                    ["after"] = new JsonObject { [legacyProxy] = null, [assembly] = hashes[assembly]!.GetValue<string>() }
                };
                game.Write(assembly, game.Originals[assembly]);
                break;
        }
        File.WriteAllText(statePath, state.ToJsonString());
        return statePath;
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
