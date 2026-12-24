using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class GameInstallCopyTests : IDisposable
{
    private readonly TestGame game = new();
    private readonly string destination = Path.Combine(Path.GetTempPath(), "modlaunch-tests", Guid.NewGuid().ToString("N"));
    private string Launcher => Path.Combine(destination, LauncherInstallation.ExecutableName);
    private string Source => Path.Combine(game.Root, "SCPSL.exe");

    public GameInstallCopyTests()
    {
        Directory.CreateDirectory(destination);
        File.WriteAllText(Launcher, "running launcher");
    }

    [Theory]
    [InlineData(@"D:\Steam\steamapps\common\SCP Secret Laboratory\SCPSL-ModLaunch.exe", true)]
    [InlineData(@"E:\SteamApps\COMMON\scp secret laboratory\.modlaunch\SCPSL-ModLaunch.exe", true)]
    [InlineData("C:/Steam/steamapps/common/SCP Secret Laboratory/Mods/nested/SCPSL-ModLaunch.exe", true)]
    [InlineData(@"D:\steamapps\common\SCP Secret Laboratory - Copy\SCPSL-ModLaunch.exe", false)]
    [InlineData(@"D:\my-steamapps\common\SCP Secret Laboratory\SCPSL-ModLaunch.exe", false)]
    [InlineData(@"D:\games\SCP Secret Laboratory\SCPSL-ModLaunch.exe", false)]
    public void SteamCheckMatchesOnlyTheCompleteDirectory(string path, bool expected) =>
        Assert.Equal(expected, LauncherInstallation.IsLiveGamePath(path));

    [Fact]
    public void ExistingGameCopyOpensDirectlyAndUnrelatedFilesGetPlacementInstructions()
    {
        Assert.False(LauncherInstallation.HasGameOrRecovery(destination));
        Assert.True(LauncherInstallation.IsLauncherOnly(destination));
        File.WriteAllText(Path.Combine(destination, "notes.txt"), "keep");
        Assert.False(LauncherInstallation.HasGameOrRecovery(destination));
        Assert.False(LauncherInstallation.IsLauncherOnly(destination));
        var error = Assert.Throws<InvalidDataException>(() => LauncherInstallation.ResolveGameDirectory(Launcher));
        Assert.Contains("beside SCPSL.exe", error.Message);
        Assert.Contains("empty directory", error.Message);
        Assert.False(Directory.Exists(Path.Combine(destination, ".modlaunch")));

        File.Copy(Source, Path.Combine(destination, "SCPSL.exe"));
        Assert.True(LauncherInstallation.HasGameOrRecovery(destination));
        Assert.False(LauncherInstallation.IsLiveGamePath(Launcher));
        Assert.False(LauncherInstallation.IsLauncherOnly(destination));
        Assert.Equal(destination, LauncherInstallation.ResolveGameDirectory(Launcher));
    }

    [Fact]
    public void OnlyVerifiedRestoredFilesCanBeCopiedWithARetainedPortableJournal()
    {
        game.Write("GameAssembly.dll", PatchRecordFixture.Standalone().Original);
        var backup = new GameFileBackup(game.Root);
        backup.Create();
        game.Write(".modpatch/state.json", "{}"u8.ToArray());
        game.Write(".modpatch/originals/fixture", [1]);
        game.Write(".modpatch-interrupted.tmp", [2]);
        game.Write("SCPSL.exe", [3]);
        Assert.Throws<IOException>(() => GameInstallCopy.Copy(Source, destination, new Capture(), default));
        Assert.True(backup.Restore(_ => true));

        GameInstallCopy.Copy(Source, destination, new Capture(), default);
        Assert.Equal(game.Originals["SCPSL.exe"], File.ReadAllBytes(Path.Combine(destination, "SCPSL.exe")));
        Assert.False(Directory.Exists(Path.Combine(destination, ".modpatch")));
        Assert.False(File.Exists(Path.Combine(destination, ".modpatch-interrupted.tmp")));
    }

    [Theory]
    [InlineData(".modlaunch/session.json")]
    [InlineData(PersistentInstallation.PendingRuntimePath)]
    [InlineData(PersistentInstallation.LegacyPendingRuntimePath)]
    [InlineData(".modpatch/state.json")]
    [InlineData(".modpatch.lock")]
    [InlineData(FastResources.Receipt)]
    public void PendingSourceMarkersBlockCopyEvenWithoutARecordedPatch(string path)
    {
        game.Write(path, """{"Enabled":false}"""u8.ToArray());
        Assert.Throws<IOException>(() => GameInstallCopy.Copy(Source, destination, new Capture(), default));
        Assert.Equal(Launcher, Assert.Single(Directory.GetFileSystemEntries(destination)));
    }

    [Theory]
    [InlineData("Runtime fallback")]
    [InlineData("Recovery required")]
    [InlineData("Game files changed")]
    public async Task CopyAndRefreshRejectUnsafeSourcesEvenWithoutFastResources(string state)
    {
        using var source = PersistentGameTests.NewRecordGame();
        var backup = new GameFileBackup(source.Root);
        if (state == "Runtime fallback") await InstallFallback(source, backup);
        else if (state == "Game files changed")
        {
            backup.Create();
            source.Write("SCPSL.exe", [3]);
        }
        else await Assert.ThrowsAsync<IOException>(() => backup.PatchAsync(true, new string('a', 64),
            _ => throw new IOException("Interrupted patch.")));
        Assert.Equal(state, backup.InspectPatch().PatchState);
        Assert.False(File.Exists(Path.Combine(source.Root, FastResources.Receipt)));
        string journal = Path.Combine(source.Root, ".modlaunch/backup-state.json");
        string original = FileOps.Hash(journal);
        string player = Path.Combine(source.Root, "SCPSL.exe");
        var progress = new Capture(_ => Assert.Fail("The unsafe source should be rejected before copying."));
        Assert.Throws<IOException>(() => GameInstallCopy.Copy(player, destination, progress, default));
        Assert.Equal(Launcher, Assert.Single(Directory.GetFileSystemEntries(destination)));

        GameInstallCopy.Copy(Source, destination, new Capture(), default);
        await Assert.ThrowsAsync<IOException>(() => GameInstallCopy.RefreshAsync(player, destination, progress, default));
        foreach (var (path, bytes) in game.Originals) Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(destination, path)));
        Assert.Equal(original, FileOps.Hash(journal));
    }

    [Fact]
    public async Task CleanRefreshRepairsFallbackDestinationAndRetainsTheLocalPlayerAndOriginals()
    {
        using var local = PersistentGameTests.NewRecordGame();
        var backup = new GameFileBackup(local.Root);
        await InstallFallback(local, backup);
        string PathOf(string path) => Path.Combine(local.Root, path);
        game.Write("GameAssembly.dll", local.Originals["GameAssembly.dll"]);
        game.Write(GameFileContract.BootConfigPath, local.Originals[GameFileContract.BootConfigPath]);
        game.Write("Mods/user.dll", "foreign"u8.ToArray());
        Assert.False(File.Exists(PathOf("SL-AC.dll")));

        await GameInstallCopy.RefreshAsync(Source, local.Root, new Capture(), default);
        Assert.Equal("Unpatched", backup.InspectPatch().PatchState);
        Assert.Equal(ModdingFeed.Player("local"), File.ReadAllBytes(PathOf("SCPSL.exe")));
        Assert.Equal("user owned Mods/user.dll", File.ReadAllText(PathOf("Mods/user.dll")));
        Assert.False(File.Exists(PathOf(FastResources.Receipt)));
        foreach (var (path, bytes) in local.Originals)
            if (path != "SCPSL.exe") Assert.Equal(bytes, File.ReadAllBytes(PathOf(path)));
        Assert.Throws<IOException>(() => GameInstallCopy.Copy(PathOf("SCPSL.exe"), destination, new Capture(), default));
        Assert.True(backup.Restore(_ => false));
        foreach (var (path, bytes) in local.Originals) Assert.Equal(bytes, File.ReadAllBytes(PathOf(path)));
        GameInstallCopy.Copy(PathOf("SCPSL.exe"), destination, new Capture(), default);
        Assert.Equal(local.Originals["SCPSL.exe"], File.ReadAllBytes(Path.Combine(destination, "SCPSL.exe")));
    }

    private static async Task InstallFallback(TestGame copy, GameFileBackup backup)
    {
        const string boot = GameFileContract.BootConfigPath;
        copy.Originals[boot] = "enable-directstorage=True"u8.ToArray();
        copy.Write(boot, copy.Originals[boot]);
        byte[] player = ModdingFeed.Player("local");
        const string staged = ".modlaunch/temporary/SCPSL.exe";
        copy.Write(staged, player);
        copy.Write(RuntimeInstallation.CompatibilityLayer, [1]);
        copy.Write(RuntimeInstallation.Bootstrap, [2]);
        var fallback = await backup.PrepareLaunchAsync(null, Path.Combine(copy.Root, staged), PersistentTools.Hash(player),
            LoaderMode.Standalone, (_, _) => throw new InvalidOperationException("No worker available."), _ => { }, default);
        Assert.NotNull(fallback);
        backup.CompleteInstallation(fallback);
        backup.VerifyLaunch(_ => { }, fallback: fallback);
    }

    [Fact]
    public void ExtractedLauncherAcceptsAFirstCopyWithoutReplacingItsOfflineComponents()
    {
        string cache = Path.Combine(destination, ".modlaunch");
        string tools = Path.Combine(cache, "tools");
        string player = Path.Combine(tools, "SCPSL.Modding/fixture/SCPSL.exe");
        FileOps.WriteJson(Path.Combine(cache, LauncherDistribution.FileName), new LauncherDistribution(true));
        FileOps.WriteJson(Path.Combine(tools, "ModPatch/bundle.json"), new { });
        FileOps.WriteJson(Path.Combine(tools, "SCPSL.Modding/snapshot-latest.json"), new { });
        FileOps.WriteJson(Path.Combine(tools, "MelonLoader/standalone-latest.json"), new { });
        FileOps.WriteBytes(player, [48]);
        Directory.CreateDirectory(Path.Combine(destination, "third-party-licenses"));
        Directory.CreateDirectory(Path.Combine(destination, "docs"));
        foreach (string name in new[] { "LICENSE", "README.md", "THIRD_PARTY_NOTICES.md", LauncherInstallation.ExecutableName + ".sha256" })
            File.WriteAllText(Path.Combine(destination, name), "distribution file");
        Assert.True(LauncherInstallation.IsLauncherOnly(destination));
        Assert.False(LauncherInstallation.HasGameOrRecovery(destination));
        Assert.False(ModLaunchSettings.Load(destination).CheckForUpdates);
        string journal = Path.Combine(cache, "session.json");
        File.WriteAllText(journal, "pending");
        Assert.False(LauncherInstallation.IsLauncherOnly(destination));
        File.Delete(journal);
        string other = Path.Combine(destination, "unrelated.txt");
        File.WriteAllText(other, "keep");
        Assert.Throws<IOException>(() => GameInstallCopy.Copy(Source, destination, new Capture(), default));
        File.Delete(other);
        GameInstallCopy.Copy(Source, destination, new Capture(), default);
        Assert.Equal(game.Originals["SCPSL.exe"], File.ReadAllBytes(Path.Combine(destination, "SCPSL.exe")));
        Assert.Equal(new byte[] { 48 }, File.ReadAllBytes(player));
        Assert.False(LauncherInstallation.IsLauncherOnly(destination));
        Assert.True(LauncherInstallation.HasGameOrRecovery(destination));
        new ModLaunchSettings { CheckForUpdates = true }.Save(destination);
        Assert.True(ModLaunchSettings.Load(destination).CheckForUpdates);
    }

    [Fact]
    public void CopyIncludesNestedAndEmptyDirectoriesAndPreservesBothLaunchers()
    {
        game.Write(LauncherInstallation.ExecutableName, "old launcher"u8.ToArray());
        game.Write("music/empty.txt", []);
        Directory.CreateDirectory(Path.Combine(game.Root, "empty folder"));
        var files = Directory.GetFiles(game.Root, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path) != LauncherInstallation.ExecutableName).ToArray();
        long size = files.Sum(path => new FileInfo(path).Length);
        var updates = new List<GameCopyProgress>();
        Assert.True(LauncherInstallation.IsLauncherOnly(destination));
        GameInstallCopy.Copy(Source, destination, new Capture(updates.Add), default, path =>
        {
            Assert.Equal(destination, path);
            Assert.Equal(Launcher, Assert.Single(Directory.GetFileSystemEntries(path)));
            return size;
        });

        Assert.False(LauncherInstallation.IsLauncherOnly(destination));
        Assert.Equal(0, updates[0].Copied);
        Assert.Equal(size, updates[^1].Copied);
        Assert.All(updates, update => Assert.Equal(size, update.Total));
        Assert.True(Directory.Exists(Path.Combine(destination, "empty folder")));
        foreach (var file in files)
            Assert.Equal(FileOps.Hash(file), FileOps.Hash(Path.Combine(destination, Path.GetRelativePath(game.Root, file))));
        Assert.Equal("old launcher", File.ReadAllText(Path.Combine(game.Root, LauncherInstallation.ExecutableName)));
        Assert.Equal("running launcher", File.ReadAllText(Launcher));
        Assert.Equal(destination, LauncherInstallation.ResolveGameDirectory(Launcher));
    }

    [Fact]
    public void InsufficientSpaceIncludesNestedFilesAndWritesNothing()
    {
        long topLevelBytes = Directory.GetFiles(game.Root).Sum(path => new FileInfo(path).Length);
        var error = Assert.Throws<IOException>(() => GameInstallCopy.Copy(Source, destination,
            new Capture(_ => Assert.Fail("Started copying without enough space.")), default, _ => topLevelBytes));
        Assert.Contains("free space", error.Message);
        Assert.Equal(Launcher, Assert.Single(Directory.GetFileSystemEntries(destination)));
    }

    [Fact]
    public void CancellationRemovesOnlyTheUnfinishedCopy()
    {
        using var cancel = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => GameInstallCopy.Copy(Source, destination,
            new Capture(p => { if (p.Copied > 0) cancel.Cancel(); }), cancel.Token));
        Assert.Equal(Launcher, Assert.Single(Directory.GetFileSystemEntries(destination)));
        Assert.True(File.Exists(Source));
    }

    [Fact]
    public void SourceChangingAfterPreflightLeavesNoPartialInstall()
    {
        Assert.Throws<IOException>(() => GameInstallCopy.Copy(Source, destination,
            new Capture(p => { if (p.Copied == 0) File.AppendAllText(Source, "updated"); }), default));
        Assert.Equal(Launcher, Assert.Single(Directory.GetFileSystemEntries(destination)));
        Assert.EndsWith("updated", File.ReadAllText(Source));
    }

    [Fact]
    public void LinkedDirectoryCannotBringOutsideFilesIntoTheCopy()
    {
        string link = Path.Combine(game.Root, "external");
        try { Directory.CreateSymbolicLink(link, destination); }
        catch (UnauthorizedAccessException) { return; }
        catch (IOException) when (OperatingSystem.IsWindows()) { return; }
        try
        {
            Assert.Throws<InvalidDataException>(() => GameInstallCopy.Copy(Source, destination, new Capture(), default));
            Assert.Equal(Launcher, Assert.Single(Directory.GetFileSystemEntries(destination)));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void ExistingContentsAndRecoveryDirectoriesBlockCopying()
    {
        string other = Path.Combine(destination, "other.txt");
        File.WriteAllText(other, "keep");
        if (OperatingSystem.IsWindows()) File.SetAttributes(other, FileAttributes.Hidden);
        Assert.False(LauncherInstallation.IsLauncherOnly(destination));
        Assert.Throws<IOException>(() => GameInstallCopy.Copy(Source, destination, new Capture(), default));
        Assert.Equal("keep", File.ReadAllText(other));
        File.Delete(other);
        Directory.CreateDirectory(Path.Combine(destination, ".modlaunch"));
        Assert.False(LauncherInstallation.IsLauncherOnly(destination));
    }

    [Fact]
    public void AFileAppearingDuringCopyIsNeverOverwritten()
    {
        string other = Path.Combine(destination, "SCPSL.exe");
        Assert.Throws<IOException>(() => GameInstallCopy.Copy(Source, destination,
            new Capture(_ => File.WriteAllText(other, "keep")), default));
        Assert.Equal("keep", File.ReadAllText(other));
        Assert.Equal(2, Directory.GetFileSystemEntries(destination).Length);
    }

    [Fact]
    public void RejectsOtherExecutablesAndRecursiveDestinations()
    {
        Assert.Throws<InvalidDataException>(() => GameInstallCopy.Copy(Launcher, destination, new Capture(), default));
        string child = Directory.CreateDirectory(Path.Combine(game.Root, "modded")).FullName;
        File.WriteAllText(Path.Combine(child, LauncherInstallation.ExecutableName), "launcher");
        Assert.Throws<IOException>(() => GameInstallCopy.Copy(Source, child, new Capture(), default));
        Assert.True(LauncherInstallation.IsLauncherOnly(child));
    }

    [Fact]
    public async Task RefreshComparesContentsAndChargesOnlyForDifferentAndNewFiles()
    {
        GameInstallCopy.Copy(Source, destination, new Capture(), default);
        string target = Path.Combine(destination, "SCPSL.exe");
        string unchanged = Path.Combine(destination, "UnityPlayer.dll");
        string changed = Path.Combine(destination, "GameAssembly.dll");
        var earlier = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(unchanged, earlier);
        File.SetLastWriteTimeUtc(target, earlier);
        game.Write("SCPSL.exe", [9]);
        byte[] replacement = File.ReadAllBytes(changed);
        replacement[^1] ^= 1;
        game.Write("GameAssembly.dll", replacement);
        File.SetLastWriteTimeUtc(Path.Combine(game.Root, "GameAssembly.dll"), File.GetLastWriteTimeUtc(changed));
        game.Write("music/new.file", [3, 5]);
        game.Write("music/empty.file", []);
        string privateFile = Path.Combine(destination, "local.txt");
        File.WriteAllText(privateFile, "preserve");
        var progress = new List<GameCopyProgress>();
        long expected = replacement.Length + 2;
        using var locked = File.Open(unchanged, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var player = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read);
        int count = await GameInstallCopy.RefreshAsync(Source, destination, new Capture(progress.Add), default, _ => expected);
        Assert.Equal(3, count);
        Assert.Equal(expected, progress[^1].Total);
        Assert.Equal(replacement, File.ReadAllBytes(changed));
        Assert.Equal(earlier, File.GetLastWriteTimeUtc(unchanged));
        Assert.Equal(earlier, File.GetLastWriteTimeUtc(target));
        Assert.Equal(game.Originals["SCPSL.exe"], File.ReadAllBytes(target));
        Assert.Equal(new byte[] { 3, 5 }, File.ReadAllBytes(Path.Combine(destination, "music/new.file")));
        Assert.Empty(File.ReadAllBytes(Path.Combine(destination, "music/empty.file")));
        Assert.Equal("preserve", File.ReadAllText(privateFile));
        Assert.Equal(0, await GameInstallCopy.RefreshAsync(Source, destination, new Capture(), default,
            _ => throw new InvalidOperationException("Nothing to stage.")));
        Assert.Empty(Directory.GetDirectories(destination, ".modlaunch-copy-*"));
    }

    [Fact]
    public async Task RefreshLeavesLocalLauncherSettingsModsAndLoaderIntact()
    {
        GameInstallCopy.Copy(Source, destination, new Capture(), default);
        var local = new[] { ".modlaunch/settings.json", "Mods/user.dll", "Plugins/plugin.dll", "UserLibs/library.dll",
            "UserData/user.cfg", "MelonLoader/net6/loader.dll", FastResources.Executable, LauncherInstallation.ExecutableName };
        foreach (string name in local)
        {
            game.Write(name, "foreign"u8.ToArray());
            string path = Path.Combine(destination, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "mine");
        }
        Assert.Equal(0, await GameInstallCopy.RefreshAsync(Source, destination, new Capture(), default));
        Assert.All(local, name => Assert.Equal("mine", File.ReadAllText(Path.Combine(destination, name))));
    }

    [Fact]
    public async Task RefreshFailureOrCancellationKeepsPreviousFilesAndNoStaging()
    {
        GameInstallCopy.Copy(Source, destination, new Capture(), default);
        string before = Path.Combine(destination, "UnityPlayer.dll");
        game.Write("UnityPlayer.dll", [4, 5, 6]);
        game.Write("new/music", [1]);
        await Assert.ThrowsAsync<IOException>(() => GameInstallCopy.RefreshAsync(Source, destination,
            new Capture(), default, _ => 3));
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(() => GameInstallCopy.RefreshAsync(Source, destination,
            new Capture(p => { if (p.Copied != 0) cancel.Cancel(); }), cancel.Token));
        Assert.Equal(game.Originals["UnityPlayer.dll"], File.ReadAllBytes(before));
        Assert.False(Directory.Exists(Path.Combine(destination, "new")));
        Assert.Empty(Directory.GetDirectories(destination, ".modlaunch-copy-*"));
    }

    [Fact]
    public async Task RefreshRollsBackReplacementsWhenAnotherFileAppearsDuringCopy()
    {
        GameInstallCopy.Copy(Source, destination, new Capture(), default);
        string[] names = Directory.GetFiles(game.Root).Where(path => path != Source).Select(path => Path.GetFileName(path)).ToArray();
        foreach (string name in names) game.Write(name, [6, 7, 8]);
        string conflict = Path.Combine(destination, names[^1]);
        File.Delete(conflict);
        await Assert.ThrowsAsync<IOException>(() => GameInstallCopy.RefreshAsync(Source, destination, new Capture(p =>
        {
            if (p.Total > 0 && p.Copied == p.Total) File.WriteAllText(conflict, "appeared during copy");
        }), default));
        Assert.Equal("appeared during copy", File.ReadAllText(conflict));
        foreach (string name in names[..^1])
            Assert.Equal(game.Originals[name], File.ReadAllBytes(Path.Combine(destination, name)));
        Assert.Empty(Directory.GetDirectories(destination, ".modlaunch-copy-*"));
    }

    [Fact]
    public async Task RefreshRejectsOverlappingPathsAndInvalidSelectionsBeforeCopying()
    {
        GameInstallCopy.Copy(Source, destination, new Capture(), default);
        string player = Path.Combine(destination, "SCPSL.exe");
        string nested = Directory.CreateDirectory(Path.Combine(destination, "sub")).FullName;
        string child = Path.Combine(nested, "SCPSL.exe");
        File.Copy(Source, child);
        File.WriteAllText(Path.Combine(destination, FastResources.Receipt), "preserve");
        await Assert.ThrowsAsync<InvalidDataException>(() => GameInstallCopy.RefreshAsync(Launcher, destination, new Capture(), default));
        await Assert.ThrowsAsync<IOException>(() => GameInstallCopy.RefreshAsync(player, destination, new Capture(), default));
        await Assert.ThrowsAsync<IOException>(() => GameInstallCopy.RefreshAsync(child, destination, new Capture(), default));
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(destination, FastResources.Receipt)));
    }

    [Fact]
    public void SuccessfulSourceIsPreferredAndPreservesOtherSettings()
    {
        Directory.CreateDirectory(Path.Combine(destination, ".modlaunch"));
        string path = Path.Combine(destination, ".modlaunch/settings.json");
        File.WriteAllText(path, """{"enableFastResources":false,"checkForUpdates":false,"other":42}""");
        GameCopySource.Remember(destination, Source);
        var settings = ModLaunchSettings.Load(destination);
        Assert.Equal(game.Root, GameCopySource.Find(destination));
        Assert.Equal(game.Root, settings.CopySource);
        Assert.False(settings.CheckForUpdates);
        Assert.False(settings.EnableFastResources);
        Assert.Equal(42, settings.OtherSettings!["other"].GetInt32());
        var earlier = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, earlier);
        GameCopySource.Remember(destination, Source);
        Assert.Equal(earlier, File.GetLastWriteTimeUtc(path));
        File.Delete(Source);
        Assert.NotEqual(game.Root, GameCopySource.Find(destination));
    }

    [Fact]
    public void SteamLookupFindsSecondaryLibraryAndSkipsMissingOrOverlappingGames()
    {
        string root = Directory.CreateDirectory(Path.Combine(game.Root, "main/steamapps")).Parent!.FullName;
        string other = Directory.CreateDirectory(Path.Combine(game.Root, "another library")).FullName;
        string path = Directory.CreateDirectory(Path.Combine(other, "steamapps/common/SCP Secret Laboratory")).FullName;
        string vdf = Path.Combine(root, "steamapps/libraryfolders.vdf");
        File.WriteAllLines(vdf, ["malformed", "\"path\"  \"missing\"", $"\"path\"\t\"{other.Replace(@"\", @"\\")}\""]);
        Assert.Null(GameCopySource.FindSteamInstall(destination, [null, root]));
        File.Copy(Source, Path.Combine(path, "SCPSL.exe"));
        Assert.Equal(path, GameCopySource.FindSteamInstall(destination, [root]));
        Assert.Equal(path, GameCopySource.FindSteamInstall(destination, [other]));
        Assert.Null(GameCopySource.FindSteamInstall(path, [root]));
    }

    private sealed class Capture(Action<GameCopyProgress>? callback = null) : IProgress<GameCopyProgress>
    {
        public void Report(GameCopyProgress value) => callback?.Invoke(value);
    }

    public void Dispose()
    {
        game.Dispose();
        Directory.Delete(destination, recursive: true);
    }
}
