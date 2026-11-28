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
    public void MigratesPinnedLegacyProxyAndRecoversInterruptedWrites(string phase)
    {
        using var game = PersistentGameTests.NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        WriteLegacyInventory(game, backup, phase);
        game.Write(PersistentInstallation.PendingRuntimePath, [45]);
        string pendingRuntime = Path.Combine(game.Root, PersistentInstallation.PendingRuntimePath);

        Assert.Contains("version.dll", backup.GetOwnedProxyPaths());
        if (phase == "install")
            Assert.False(backup.RecoverInstallationByHash(_ => throw new InvalidOperationException(), deferLegacyMigration: true));
        Assert.True(backup.MigrateLegacyInstallation());
        Assert.True(File.Exists(pendingRuntime));
        Assert.False(backup.MigrateLegacyInstallation());
        Assert.False(File.Exists(Path.Combine(game.Root, "version.dll")));
        Assert.Equal(game.Originals["GameAssembly.dll"], File.ReadAllBytes(Path.Combine(game.Root, "GameAssembly.dll")));

        game.Write("version.dll", [86]);
        Assert.True(backup.Restore(_ => throw new InvalidOperationException("Unexpected legacy proxy ownership.")));
        Assert.False(File.Exists(pendingRuntime));
        Assert.Equal(new byte[] { 86 }, File.ReadAllBytes(Path.Combine(game.Root, "version.dll")));
    }

    [Fact]
    public void RequiresBothPinnedLegacyBytesAndVerifiedGameFilesForAutomaticRestore()
    {
        using var game = PersistentGameTests.NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        string statePath = WriteLegacyInventory(game, backup, "completed");
        string proxy = Path.Combine(game.Root, "version.dll");
        string assembly = Path.Combine(game.Root, "GameAssembly.dll");

        game.Write("GameAssembly.dll", [62]);
        var conflict = Assert.Throws<IOException>(() => backup.MigrateLegacyInstallation());
        Assert.Contains("GameAssembly.dll", conflict.Message);
        Assert.Equal(BundledNativeBootstrap.NativeDllSha256, FileOps.Hash(proxy));
        Assert.Equal(new byte[] { 62 }, File.ReadAllBytes(assembly));

        game.Write("version.dll", [64]);
        var state = JsonNode.Parse(File.ReadAllText(statePath))!;
        state["moddedValues"]!["version.dll"] = FileOps.Hash(proxy);
        File.WriteAllText(statePath, state.ToJsonString());
        Assert.Empty(backup.GetOwnedProxyPaths());
        Assert.Throws<IOException>(() => backup.MigrateLegacyInstallation());
        Assert.Equal(new byte[] { 64 }, File.ReadAllBytes(proxy));
        Assert.Equal(new byte[] { 62 }, File.ReadAllBytes(assembly));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WinHttpInstallResumesItsExactBytesAndStillRestoresTheOriginalAbsence(bool proxyAlreadyWritten)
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
        game.Write(GameFileBackup.ProxyPath, [37]);
        Assert.Empty(backup.GetOwnedProxyPaths());
        Assert.Throws<IOException>(() => backup.RecoverInstallation(() => bootstrap));
        Assert.Equal(new byte[] { 37 }, File.ReadAllBytes(proxy));
        File.Delete(proxy);
        if (proxyAlreadyWritten) game.Write(GameFileBackup.ProxyPath, [19, 24]);
        Assert.Null(backup.GetInstalledProxyHash());

        Assert.True(backup.RecoverInstallationByHash(requested =>
        {
            Assert.False(proxyAlreadyWritten);
            Assert.Equal(hash, requested);
            return bootstrap;
        }));
        Assert.Equal(hash, FileOps.Hash(proxy));
        Assert.Equal(hash, backup.GetInstalledProxyHash());
        Assert.Contains(GameFileBackup.ProxyPath, backup.GetOwnedProxyPaths());
        Assert.True(backup.Restore(_ => throw new InvalidOperationException("Expected a known alpha proxy.")));
        Assert.False(File.Exists(proxy));
    }

    [Fact]
    public async Task ManagedWinHttpUpgradeArchivesThePreviousProxyAndRestoresWithoutTheTarget()
    {
        using var game = PersistentGameTests.NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        await MakePatchReceipt(game, backup);
        game.Write(".modlaunch/first.bin", [41]);
        game.Write(".modlaunch/second.bin", [42]);
        string first = Path.Combine(game.Root, ".modlaunch/first.bin");
        string second = Path.Combine(game.Root, ".modlaunch/second.bin");
        string live = Path.Combine(game.Root, GameFileBackup.ProxyPath);
        string previousHash = FileOps.Hash(first);
        string nextHash = FileOps.Hash(second);
        string history = Path.Combine(game.Root, ".modlaunch/proxy-history", previousHash, GameFileBackup.ProxyPath + ".bak");
        backup.CompleteInstallation(first, previousHash);
        File.Delete(first);
        backup.CompleteInstallation(null, previousHash, null);
        Assert.Equal(previousHash, backup.GetInstalledProxyHash());
        Assert.Throws<InvalidDataException>(() => backup.CompleteInstallation(live, nextHash));
        Assert.Equal(previousHash, FileOps.Hash(history));
        Assert.Equal(previousHash, FileOps.Hash(live));
        Assert.Null(backup.GetInstalledProxyHash());
        Assert.Contains(GameFileBackup.ProxyPath, backup.GetOwnedProxyPaths());

        File.Delete(second);
        game.Write(PersistentInstallation.PendingRuntimePath, [45]);
        Assert.True(backup.Restore(_ => throw new InvalidOperationException("Expected a known managed proxy.")));
        Assert.False(File.Exists(live));
        Assert.False(File.Exists(Path.Combine(game.Root, PersistentInstallation.PendingRuntimePath)));
        Assert.Equal(previousHash, FileOps.Hash(history));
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

        Assert.True(backup.RecoverInstallationByHash(_ => throw new InvalidOperationException("Restore has no proxy source.")));
        Assert.False(File.Exists(Path.Combine(game.Root, PersistentInstallation.PendingRuntimePath)));
        Assert.Null(JsonNode.Parse(File.ReadAllText(path))!["write"]);
    }

    [Theory]
    [InlineData(GameFileBackup.ProxyPath)]
    [InlineData(GameFileBackup.LegacyProxyPath)]
    public async Task ApprovedMelonLoaderProxyIsArchivedBeforeReplacementAndStaysArchivedAfterRestore(string relative)
    {
        using var game = PersistentGameTests.NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        await MakePatchReceipt(game, backup);
        game.Write(".modlaunch/bootstrap.bin", [19, 24]);
        string bootstrap = Path.Combine(game.Root, ".modlaunch/bootstrap.bin");
        string bootstrapHash = FileOps.Hash(bootstrap);
        byte[] externalProxy = [34, 35, 36];
        game.Write(relative, externalProxy);
        string live = Path.Combine(game.Root, relative);
        string proxyHash = FileOps.Hash(live);
        string history = Path.Combine(game.Root, ".modlaunch/proxy-history", proxyHash, relative + ".bak");
        var approved = new Dictionary<string, string> { [relative] = proxyHash };

        Assert.Throws<IOException>(() => backup.CompleteInstallation(bootstrap, bootstrapHash));
        Assert.Equal(externalProxy, File.ReadAllBytes(live));
        Assert.False(File.Exists(history));
        backup.CompleteInstallation(bootstrap, bootstrapHash, approved);

        string winHttp = Path.Combine(game.Root, GameFileBackup.ProxyPath);
        Assert.Equal(bootstrapHash, FileOps.Hash(winHttp));
        Assert.Equal(externalProxy, File.ReadAllBytes(history));
        Assert.False(File.Exists(Path.Combine(game.Root, GameFileBackup.LegacyProxyPath)));
        Assert.False(backup.MigrateLegacyInstallation());
        Assert.True(backup.Restore(_ => throw new InvalidOperationException("Expected known proxy ownership.")));
        Assert.False(File.Exists(winHttp));
        Assert.Equal(externalProxy, File.ReadAllBytes(history));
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
        game.Write(".modlaunch/wrong-bootstrap.bin", [20]);
        string bootstrap = Path.Combine(game.Root, ".modlaunch/bootstrap.bin");
        string wrongBootstrap = Path.Combine(game.Root, ".modlaunch/wrong-bootstrap.bin");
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

        Assert.Throws<InvalidDataException>(() => backup.CompleteInstallation(wrongBootstrap, bootstrapHash, approved));
        Assert.False(backup.MigrateLegacyInstallation());
        Assert.Contains(legacy, backup.GetOwnedProxyPaths());
        Assert.Contains(winHttp, backup.GetOwnedProxyPaths());

        string history = Path.Combine(game.Root, ".modlaunch/proxy-history", approved[legacy], legacy + ".bak");
        File.WriteAllBytes(history, [44]);
        Assert.DoesNotContain(legacy, backup.GetOwnedProxyPaths());
        Assert.Throws<InvalidDataException>(() => backup.RecoverInstallation(() => bootstrap));
        Assert.Throws<InvalidDataException>(() => backup.Restore(_ => true));
        Assert.Equal(legacyBytes, File.ReadAllBytes(Path.Combine(game.Root, legacy)));
        Assert.Equal(winHttpBytes, File.ReadAllBytes(Path.Combine(game.Root, winHttp)));

        File.WriteAllBytes(history, legacyBytes);
        if (restore)
            Assert.True(backup.Restore(_ => throw new InvalidOperationException("The journal already verifies the displaced proxies.")));
        else
        {
            backup.RecoverInstallation(() => bootstrap);
            Assert.Equal(bootstrapHash, FileOps.Hash(Path.Combine(game.Root, winHttp)));
        }
        Assert.False(File.Exists(Path.Combine(game.Root, legacy)));
        Assert.Equal(!restore, File.Exists(Path.Combine(game.Root, winHttp)));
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
        DirectoryInfo? repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo != null && !File.Exists(Path.Combine(repo.FullName, "SCPSL-ModLaunch.sln"))) repo = repo.Parent;
        Assert.NotNull(repo);
        File.Copy(Path.Combine(repo!.FullName, "vendor", "native-bootstrap-pr13", "version.dll"), Path.Combine(game.Root, "version.dll"));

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
        string legacyHash = BundledNativeBootstrap.NativeDllSha256;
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
