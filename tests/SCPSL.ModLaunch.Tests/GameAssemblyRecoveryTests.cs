using SCPSL.ModLaunch.Core;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class GameAssemblyRecoveryTests
{
    private const string Assembly = "GameAssembly.dll";

    [Theory]
    [InlineData("complete")]
    [InlineData("pending")]
    [InlineData("changed")]
    public void PortableRecoveryVerifiesBothSidesBeforeImport(string scenario)
    {
        using var game = new TestGame();
        var (original, patched) = PatchRecordFixture.Standalone();
        game.Originals[Assembly] = original;
        var files = GameFileBackup.PatchPaths.Select(path =>
        {
            var bytes = game.Originals[path];
            string beforeSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            game.Write(".modpatch/originals/" + beforeSha256, bytes);
            game.Write(path, path == Assembly ? patched : "updated"u8.ToArray());
            return new { path, beforeSha256, afterSha256 = FileOps.Hash(Path.Combine(game.Root, path)) };
        }).ToArray();
        FileOps.WriteJson(Path.Combine(game.Root, ".modpatch", "state.json"),
            new { schemaVersion = 1, phase = scenario == "pending" ? "pending" : "applied", files });
        var backup = new GameFileBackup(game.Root);
        if (scenario == "complete")
        {
            Assert.True(backup.Restore(_ => false));
            foreach (var file in files) Assert.Equal(game.Originals[file.path], File.ReadAllBytes(Path.Combine(game.Root, file.path)));
            return;
        }
        if (scenario == "changed") game.Write("SCPSL.exe", "local edit"u8.ToArray());
        Assert.ThrowsAny<Exception>(() => backup.Create());
        Assert.False(backup.IsAvailable());
        Assert.Equal(patched, File.ReadAllBytes(Path.Combine(game.Root, Assembly)));
    }

    [Theory]
    [InlineData("standalone")]
    [InlineData("relocations")]
    [InlineData("backup")]
    [InlineData("missing")]
    [InlineData("clean")]
    public void RestoreAcceptsOnlyTheOriginalImageAndRemovesTheResource(string scenario)
    {
        using var game = new TestGame();
        using var source = new TestGame();
        var (original, patched) = PatchRecordFixture.Standalone(ranges: scenario != "clean", relocations: scenario == "relocations");
        game.Write(Assembly, patched);
        string path = Path.Combine(game.Root, Assembly);
        string retained = Path.Combine(game.Root, ".modlaunch", "backup", Assembly);
        var backup = new GameFileBackup(game.Root);
        var overview = LauncherInspection.InspectInstallation(game.Root);
        Assert.True(overview.IsPatched);
        Assert.False(overview.HasBackup);
        Assert.Equal("14.2.7", overview.GameVersion);
        Assert.False(Directory.Exists(Path.Combine(game.Root, ".modlaunch")));

        if (scenario == "clean")
        {
            source.Write(Assembly, original);
            GameCopySource.Remember(game.Root, Path.Combine(source.Root, "SCPSL.exe"));
        }
        if (scenario is "backup" or "missing")
        {
            backup.Create();
            Assert.True(LauncherInspection.InspectInstallation(game.Root).IsPatched);
            Assert.Equal(patched, File.ReadAllBytes(path));
            Assert.Equal(original, File.ReadAllBytes(retained));
            if (scenario == "missing") File.Delete(retained);
        }
        Assert.True(backup.Restore(_ => throw new InvalidOperationException("Unexpected prompt.")));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(original, File.ReadAllBytes(retained));
        Assert.Null(GameAssemblyPatchRecord.Read(path));
        Assert.False(LauncherInspection.InspectInstallation(game.Root).IsPatched);
    }

    [Theory]
    [InlineData("after")]
    [InlineData("hash")]
    [InlineData("incomplete")]
    public void CannotUseAnUnverifiedReconstructionAsABackup(string problem)
    {
        using var game = new TestGame();
        using var wrongBuild = new TestGame();
        var (_, patched) = PatchRecordFixture.Standalone(ranges: problem != "incomplete");
        if (problem == "after") patched[40] ^= 1;
        if (problem == "hash") patched[43] ^= 1;
        game.Write(Assembly, patched);
        GameCopySource.Remember(game.Root, Path.Combine(wrongBuild.Root, "SCPSL.exe"));
        var backup = new GameFileBackup(game.Root);
        Assert.Throws<InvalidDataException>(() => backup.Restore(_ => true));
        Assert.Equal(patched, File.ReadAllBytes(Path.Combine(game.Root, Assembly)));
        Assert.False(File.Exists(Path.Combine(game.Root, ".modlaunch", "backup-state.json")));
        Assert.False(File.Exists(Path.Combine(game.Root, ".modlaunch", "backup", Assembly)));
    }
}
