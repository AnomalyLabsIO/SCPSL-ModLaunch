using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SCPSL.ModLaunch.Core;
using SCPSL.ModLaunch.Core.Provisioning;
using SCPSL.ModLaunch.ModPatch.Headless;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class PersistentGameTests
{
    private static readonly string Tools = new('a', 64);
    private const string Metadata = SessionTransaction.RuntimeMetadataPath;
    private const string Boot = GameFileContract.BootConfigPath;

    [Fact]
    public void PatchVerificationAllowsOnlyTheProfileSelectedMetadataHeaderChange()
    {
        using var game = new TestGame();
        byte[] original = [0xaf, 0x1b, 0xb1, 0xfa, 23, 0, 0, 0, 17, 18, 19];
        game.Write(".modlaunch/backup/" + Metadata, original);
        string backup = Path.Combine(game.Root, ".modlaunch/backup", Metadata);
        var hashes = new Dictionary<string, string> { [Metadata] = FileOps.Hash(backup) };
        byte[] patched = (byte[])original.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(patched.AsSpan(4), 39);
        game.Write(Metadata, patched);
        using var profile = JsonDocument.Parse("""{"metadataVersion":39}""");
        Assert.True(ForkPatchEngine.VerifyMetadata(game.Root, backup, hashes, profile.RootElement));
        patched[9] = 81;
        game.Write(Metadata, patched);
        Assert.Throws<InvalidDataException>(() => ForkPatchEngine.VerifyMetadata(game.Root, backup, hashes, profile.RootElement));
    }

    [Fact]
    public async Task LauncherPreparationUsesPinnedToolsAndGeneratesInteropOnlyOnce()
    {
        using var game = new TestGame();
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository != null && !File.Exists(Path.Combine(repository.FullName, "SCPSL-ModLaunch.sln")))
            repository = repository.Parent;
        Assert.NotNull(repository);
        string vendor = Path.Combine(repository!.FullName, "vendor");
        const string legacy = ".modlaunch/patching-tools/bundled/SCPSL-ModLaunch.ModPatch.Headless.exe";
        game.Write(legacy, [19]);
        var actions = new List<string>();
        using var http = new HttpClient(new OfflineOnlyHandler());
        using var native = ZipEntry("version.dll", File.ReadAllBytes(Path.Combine(vendor, "native-bootstrap-pr13/version.dll")));
        using var companion = ZipEntry("SCPSL-ModLaunch.ModPatch.Headless.exe", [1, 2, 3]);
        byte[] schemaLoader = [5, 6, 7];
        Stream? Embedded(string resource) => resource switch
        {
            "SCPSL.ModPatch.dotnet6.0.zip" => File.OpenRead(Path.Combine(vendor, "ModPatch", resource)),
            "MelonLoader-0.7.3.x64.zip" => File.OpenRead(Path.Combine(vendor, "MelonLoader", resource)),
            "adapter-bundled.zip" => new MemoryStream(companion.ToArray()),
            "native-bootstrap-pr13.zip" => new MemoryStream(native.ToArray()),
            "MelonLoader-0.7.3.unity-6000.4.11f1.dll" => new MemoryStream(schemaLoader),
            _ => null
        };
        var tools = new PersistentTools(Path.Combine(game.Root, ".modlaunch"), http, Embedded, _ => { });
        string runtime = Path.Combine(game.Root, "fake-dotnet");
        var launch = new PersistentInstallation(game.Root, tools, Embedded, _ => { },
            () => new HostRuntimeInfo(runtime, Path.Combine(runtime, "host/fxr/6.0.36/hostfxr.dll"), new Version(6, 0, 36)),
            async (_, args, target, _, _, _, _) =>
            {
                string[] options = args.ToArray();
                string Value(string name) => options[Array.IndexOf(options, name) + 1];
                Assert.Equal(game.Root, target);
                Assert.Equal(game.Root, Value("--game-dir"));
                actions.Add(options[0]);
                if (options[0] == "patch-live")
                {
                    string receipt = Value("--result");
                    string reportDirectory = Path.Combine(game.Root, ".modlaunch", "patch-reports");
                    Assert.Equal(reportDirectory, Path.GetDirectoryName(receipt));
                    Assert.True(Directory.Exists(reportDirectory));
                    await ApplyPatch(game, receipt);
                }
                else
                {
                    Assert.Equal("generate-interop", options[0]);
                    Assert.Equal("39", Value("--metadata-version"));
                    string stage = Value("--runtime-dir");
                    Assert.False(File.Exists(Path.Combine(stage, "SCPSL.exe")));
                    string output = Path.Combine(stage, "MelonLoader/Il2CppAssemblies/fixture.dll");
                    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                    File.Copy(typeof(PersistentGameTests).Assembly.Location, output);
                }
                return "";
            });

        Assert.False(Directory.Exists(Path.Combine(game.Root, ".modlaunch", "patch-reports")));
        await launch.PrepareAsync(true, true, false, _ => false, default);
        Assert.Equal(new[] { "patch-live" }, actions);
        Assert.False(Directory.Exists(Path.Combine(game.Root, "MelonLoader")));
        Assert.False(Directory.Exists(Path.Combine(game.Root, ".modlaunch/tools/MelonLoader")));
        await launch.PrepareAsync(false, true, false, _ => false, default);
        var paths = GameFileBackup.PatchPaths.Append("version.dll").ToArray();
        foreach (string path in paths)
            File.SetLastWriteTimeUtc(Path.Combine(game.Root, path), new DateTime(2019, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var writes = paths.Select(path => File.GetLastWriteTimeUtc(Path.Combine(game.Root, path))).ToArray();
        await launch.PrepareAsync(false, true, false, _ => false, default);
        Assert.Equal(new[] { "patch-live", "generate-interop" }, actions);
        Assert.Equal(schemaLoader, File.ReadAllBytes(Path.Combine(game.Root, "MelonLoader/net6/MelonLoader.dll")));
        Assert.Equal(writes, paths.Select(path => File.GetLastWriteTimeUtc(Path.Combine(game.Root, path))).ToArray());
        Assert.Empty(Directory.GetFiles(game.Root, "*.lnk"));
        Assert.False(Directory.Exists(Path.Combine(game.Root, ".modlaunch/prepared")));
        Assert.Equal(new byte[] { 19 }, File.ReadAllBytes(Path.Combine(game.Root, legacy)));
        Assert.True(new GameFileBackup(game.Root).Restore(_ => false));
        Assert.True(File.Exists(Path.Combine(game.Root, "MelonLoader/Il2CppAssemblies/fixture.dll")));
    }

    [Fact]
    public async Task FreshPatchLaunchWarmLaunchAndRestoreLeaveOneSetOfOriginals()
    {
        using var game = new TestGame();
        var backup = new GameFileBackup(game.Root);
        byte[] boot = Encoding.UTF8.GetBytes("\uFEFFenable-directstorage=True # keep\r\nother=1\r\n");
        game.Write(Boot, boot);
        game.Write(".modlaunch/test-bootstrap.bin", [1, 4, 5]);
        string bootstrap = Path.Combine(game.Root, ".modlaunch/test-bootstrap.bin");
        string bootstrapHash = FileOps.Hash(bootstrap);

        await Assert.ThrowsAsync<IOException>(() => backup.PatchAsync(false, Tools, _ => throw new InvalidOperationException()));
        var patch = await backup.PatchAsync(true, Tools, path => ApplyPatch(game, path));
        Assert.Equal(39, patch.MetadataVersion);
        Assert.Equal(4, Directory.GetFiles(Path.Combine(game.Root, ".modlaunch/backup"), "*", SearchOption.AllDirectories).Length);
        Assert.False(File.Exists(Path.Combine(game.Root, "version.dll")));
        Assert.True(File.Exists(Path.Combine(game.Root, "SL-AC.dll")));
        Assert.Equal(boot, File.ReadAllBytes(Path.Combine(game.Root, Boot)));
        Assert.Equal(patch, await backup.PatchAsync(true, Tools, _ => throw new InvalidOperationException("Unexpected repatch.")));

        backup.CompleteInstallation(bootstrap, bootstrapHash);
        Assert.Equal(6, Directory.GetFiles(Path.Combine(game.Root, ".modlaunch/backup"), "*", SearchOption.AllDirectories).Length);
        Assert.Equal(bootstrapHash, FileOps.Hash(Path.Combine(game.Root, "version.dll")));
        Assert.False(File.Exists(Path.Combine(game.Root, "SL-AC.dll")));
        Assert.Equal(Encoding.UTF8.GetString(boot).Replace("=True", "=False"), Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(game.Root, Boot))));
        File.SetLastWriteTimeUtc(Path.Combine(game.Root, "version.dll"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        DateTime installed = File.GetLastWriteTimeUtc(Path.Combine(game.Root, "version.dll"));
        Assert.Equal(patch, await backup.PatchAsync(true, Tools, _ => throw new InvalidOperationException("Unexpected warm repatch.")));
        backup.CompleteInstallation(bootstrap, bootstrapHash);
        Assert.Equal(installed, File.GetLastWriteTimeUtc(Path.Combine(game.Root, "version.dll")));

        Assert.True(backup.Restore(_ => throw new InvalidOperationException("Expected known modded hashes.")));
        Assert.False(File.Exists(Path.Combine(game.Root, "version.dll")));
        foreach (var (path, bytes) in game.Originals)
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(game.Root, path)));
        Assert.Equal(boot, File.ReadAllBytes(Path.Combine(game.Root, Boot)));
        Assert.True(backup.IsAvailable());
        Assert.True(File.Exists(Path.Combine(game.Root, "Mods/user.dll")));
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
        using var game = new TestGame();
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

    private static Task ApplyPatch(TestGame game, string receipt)
    {
        foreach (var relative in GameFileBackup.PatchPaths)
            game.Write(relative, Encoding.UTF8.GetBytes("patched " + relative));
        FileOps.WriteJson(receipt, new PatchResult
        {
            GameVersion = "15.0.0",
            UnityVersion = "6000.4.11f1",
            MetadataVersion = 39,
            Patches = [new PatchAttempt("fixture", "applied")],
            Files = GameFileBackup.PatchPaths.Select(path => new PreparedFile(path, FileOps.Hash(Path.Combine(game.Root, path)))).ToList()
        });
        return Task.CompletedTask;
    }

    private static MemoryStream ZipEntry(string path, byte[] contents)
    {
        var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry(path).Open()) entry.Write(contents);
        return buffer;
    }

    private sealed class OfflineOnlyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected HTTP request " + request.RequestUri);
    }
}
