using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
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
    private static readonly PatchTools StampedTools = new("tools", "revision", Tools, "3.0.0+fixture", new string('b', 64));
    private const string Assembly = "GameAssembly.dll";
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

    [Theory]
    [InlineData(false, "6000.4.11f1", null, null)]
    [InlineData(true, "6000.4.11f1", null, null)]
    [InlineData(false, "6000.0.43f1", null, null)]
    [InlineData(false, "6000.4.11f1", "winhttp.dll", null)]
    [InlineData(false, "6000.4.11f1", "version.dll", null)]
    [InlineData(true, "6000.4.11f1", "version.dll", null)]
    [InlineData(false, "6000.4.11f1", null, false)]
    [InlineData(false, "6000.4.11f1", null, true)]
    public async Task LauncherPreparationDeploysBootstrapPluginWithStockMelonLoader(bool upgrade, string unityVersion,
        string? externalProxy, bool? interruptedPreviousAlpha)
    {
        using var game = NewRecordGame();
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository != null && !File.Exists(Path.Combine(repository.FullName, "SCPSL-ModLaunch.sln")))
            repository = repository.Parent;
        Assert.NotNull(repository);
        string vendor = Path.Combine(repository!.FullName, "vendor");
        const string legacy = ".modlaunch/patching-tools/bundled/SCPSL-ModLaunch.ModPatch.Headless.exe";
        const string pluginPath = "Plugins/SCPSL.ML.Bootstrap.dll";
        const string loaderPath = "MelonLoader/net6/MelonLoader.dll";
        game.Write(legacy, [19]);
        var actions = new List<string>();
        using var transport = new UpdateProbe();
        using var http = new HttpClient(transport);
        using var companion = ZipEntry("SCPSL-ModLaunch.ModPatch.Headless.exe", [1, 2, 3]);
        byte[] plugin = [5, 6, 7];
        const int firstNightly = 2678;
        transport.Build = firstNightly;
        byte[] alpha = MelonLoaderFixture.Archive(firstNightly);
        string stockLoaderHash;
        using (var archive = new ZipArchive(new MemoryStream(alpha)))
        using (var loader = archive.GetEntry(loaderPath)!.Open())
        using (var hash = SHA256.Create())
            stockLoaderHash = Convert.ToHexString(hash.ComputeHash(loader));
        Stream? Embedded(string resource) => resource switch
        {
            "SCPSL.ModPatch.dotnet6.0.zip" => File.OpenRead(Path.Combine(vendor, "ModPatch", resource)),
            "adapter-bundled.zip" => new MemoryStream(companion.ToArray()),
            PersistentInstallation.BootstrapPluginResource => new MemoryStream(plugin),
            _ => null
        };
        var tools = new PersistentTools(Path.Combine(game.Root, ".modlaunch"), http, Embedded, _ => { }, _ => StampedTools.ModPatchVersion);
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
                Assert.Equal("patch-live", options[0]);
                string receipt = Value("--result");
                string reportDirectory = Path.Combine(game.Root, ".modlaunch", "patch-reports");
                Assert.Equal(reportDirectory, Path.GetDirectoryName(receipt));
                Assert.True(Directory.Exists(reportDirectory));
                Assert.Equal(FileOps.SafePath(game.Root, ".modlaunch/backup/" + Metadata), Value("--original-metadata"));
                await ApplyPatch(game, receipt, unityVersion, StampedTools with
                {
                    ModPatchVersion = Value("--modpatch-version"), PatchInfoSha256 = Value("--patch-info-sha256")
                });
                return "";
            });

        Assert.False(Directory.Exists(Path.Combine(game.Root, ".modlaunch", "patch-reports")));
        bool lifecycle = !upgrade && externalProxy == null && interruptedPreviousAlpha == null && unityVersion == "6000.4.11f1";
        if (lifecycle)
        {
            transport.Build = null;
            await Assert.ThrowsAsync<InvalidDataException>(() => launch.PrepareAsync(false, true, false, _ => false, default));
            Assert.Empty(actions);
            Assert.False(new GameFileBackup(game.Root).IsAvailable());
            Assert.Equal(game.Originals[Assembly], File.ReadAllBytes(Path.Combine(game.Root, Assembly)));
            transport.Build = firstNightly;
            transport.Requests.Clear();
        }
        await launch.PrepareAsync(true, true, false, _ => false, default);
        Assert.Empty(transport.Requests);
        Assert.Equal(new[] { "patch-live" }, actions);
        Assert.False(File.Exists(Path.Combine(game.Root, pluginPath)));
        Assert.False(Directory.Exists(Path.Combine(game.Root, "MelonLoader")));
        Assert.False(Directory.Exists(Path.Combine(game.Root, ".modlaunch/tools/MelonLoader")));
        if (upgrade)
        {
            game.Write("version.dll", File.ReadAllBytes(Path.Combine(vendor, "native-bootstrap-pr13/version.dll")));
            string statePath = Path.Combine(game.Root, ".modlaunch/backup-state.json");
            var prior = JsonNode.Parse(File.ReadAllText(statePath))!;
            prior["hashes"]!["version.dll"] = null;
            prior["moddedValues"]!["version.dll"] = BundledNativeBootstrap.NativeDllSha256;
            File.WriteAllText(statePath, prior.ToJsonString());
            FileOps.WriteJson(Path.Combine(game.Root, ".modlaunch/runtime-owner.json"), new RuntimeOwnership { SchemaVersion = 2 });
            game.Write("UserData/Loader.cfg", Encoding.UTF8.GetBytes("[unityengine]\nforce_offline_generation = true\n"));
        }
        byte[] oldLoader = [11, 12, 13];
        byte[] oldPlugin = [14, 15, 16];
        byte[]? oldProxy = null;
        const string winHttp = GameFileBackup.ProxyPath;
        string previousArchive = Path.Combine(vendor, "MelonLoader", "MelonLoader-0.7.4.2673.x64.zip");
        if (interruptedPreviousAlpha is { } interrupted)
        {
            string previousStage = Path.Combine(game.Root, ".modlaunch/previous-runtime");
            Directory.CreateDirectory(previousStage);
            var previous = MelonLoaderSource.LegacyPreviousBuild;
            Assert.Equal(previous.ProxySha256, ArtifactCache.ExtractMelonRuntime(previousArchive, previousStage, winHttp));
            FileOps.WriteBytes(Path.Combine(previousStage, pluginPath), oldPlugin);
            RuntimeInstallation.InstallPersistentRuntime(game.Root, previousStage, PersistentTools.Inventory(previousStage).ToArray(),
                PersistentInstallation.Fingerprint(previous, PersistentTools.Hash(oldPlugin)));

            oldProxy = MelonArchiveEntry(previousArchive, winHttp);
            string previousBootstrap = $".modlaunch/bootstrap/{previous.ProxySha256}/winhttp.bin";
            game.Write(previousBootstrap, oldProxy);
            new GameFileBackup(game.Root).CompleteInstallation(Path.Combine(game.Root, previousBootstrap), previous.ProxySha256);
            if (interrupted)
            {
                string statePath = Path.Combine(game.Root, ".modlaunch/backup-state.json");
                var state = JsonNode.Parse(File.ReadAllText(statePath))!;
                var before = new JsonObject();
                var after = new JsonObject();
                foreach (string path in new[] { "SL-AC.dll", Boot, winHttp })
                {
                    before[path] = state["hashes"]![path]?.GetValue<string>();
                    after[path] = state["moddedValues"]![path]?.GetValue<string>();
                    state["moddedValues"]!.AsObject().Remove(path);
                }
                state["write"] = new JsonObject { ["kind"] = "install", ["before"] = before, ["after"] = after };
                File.WriteAllText(statePath, state.ToJsonString());
                File.Delete(Path.Combine(game.Root, winHttp));
            }
        }
        else if (externalProxy != null)
        {
            string installedArchive = externalProxy == "version.dll"
                ? Path.Combine(vendor, "MelonLoader", "MelonLoader-0.7.3.x64.zip") : previousArchive;
            oldProxy = MelonArchiveEntry(installedArchive, externalProxy);
            game.Write(externalProxy, oldProxy);
            game.Write(loaderPath, oldLoader);
            game.Write(pluginPath, oldPlugin);
        }
        const string legacyRuntime = ".modlaunch/tools/MelonLoader/MelonLoader/net6/MelonLoader.dll";
        game.Write(legacyRuntime, [37]);
        if (interruptedPreviousAlpha == false)
        {
            transport.Requests.Clear();
            await launch.PrepareAsync(false, true, false, _ => false, default);
            Assert.Empty(transport.Requests);
            Assert.Equal(MelonLoaderSource.LegacyPreviousBuild.ProxySha256, FileOps.Hash(Path.Combine(game.Root, winHttp)));
        }
        await launch.PrepareAsync(false, true, externalProxy != null || interruptedPreviousAlpha != null, _ => false, default);
        Assert.False(Directory.Exists(Path.Combine(game.Root, "MelonLoader/Il2CppAssemblies")));
        Assert.False(File.Exists(Path.Combine(game.Root, "version.dll")));
        Assert.Equal(PersistentTools.Hash(MelonLoaderFixture.Proxy(firstNightly)), FileOps.Hash(Path.Combine(game.Root, "winhttp.dll")));
        Assert.Equal(stockLoaderHash, FileOps.Hash(Path.Combine(game.Root, loaderPath)));
        Assert.Equal(plugin, File.ReadAllBytes(Path.Combine(game.Root, pluginPath)));
        Assert.True(File.Exists(Path.Combine(game.Root, "MelonLoader/net6/Il2CppInterop.Generator.dll")));
        Assert.Contains(transport.Requests, path => path.Contains("/actions/workflows/5411546/runs", StringComparison.Ordinal));
        if (externalProxy != null)
        {
            Assert.Contains(transport.Requests, path => path.EndsWith("/releases/latest", StringComparison.Ordinal));
            Assert.Contains(transport.Requests, path => path.EndsWith("/commits", StringComparison.Ordinal));
            string loaderHash = Convert.ToHexString(SHA256.HashData(oldLoader));
            string pluginHash = Convert.ToHexString(SHA256.HashData(oldPlugin));
            Assert.Equal(oldLoader, File.ReadAllBytes(Path.Combine(game.Root, ".modlaunch/runtime-history", loaderHash, loaderPath + ".bak")));
            Assert.Equal(oldPlugin, File.ReadAllBytes(Path.Combine(game.Root, ".modlaunch/runtime-history", pluginHash, pluginPath + ".bak")));
        }
        if (oldProxy != null)
        {
            string proxyHash = Convert.ToHexString(SHA256.HashData(oldProxy));
            Assert.Equal(oldProxy, File.ReadAllBytes(Path.Combine(game.Root, ".modlaunch/proxy-history", proxyHash, (externalProxy ?? winHttp) + ".bak")));
        }
        if (upgrade) Assert.Contains("force_offline_generation = false", File.ReadAllText(Path.Combine(game.Root, "UserData/Loader.cfg")));
        game.Write("MelonLoader/Il2CppAssemblies/fixture.dll", [42]);
        var paths = GameFileBackup.PatchPaths.Concat(["winhttp.dll", loaderPath, pluginPath]).ToArray();
        foreach (string path in paths)
            File.SetLastWriteTimeUtc(Path.Combine(game.Root, path), new DateTime(2019, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var writes = paths.Select(path => File.GetLastWriteTimeUtc(Path.Combine(game.Root, path))).ToArray();
        if (lifecycle)
        {
            foreach (string zip in Directory.EnumerateFiles(Path.Combine(game.Root, ".modlaunch/tools/MelonLoader"), "*.zip", SearchOption.AllDirectories))
                File.Delete(zip);
        }
        transport.Requests.Clear();
        await launch.PrepareAsync(false, true, false, _ => false, default);
        Assert.Empty(transport.Requests);
        Assert.Equal(upgrade ? new[] { "patch-live", "patch-live" } : new[] { "patch-live" }, actions);
        Assert.Equal(writes, paths.Select(path => File.GetLastWriteTimeUtc(Path.Combine(game.Root, path))).ToArray());
        string ownerMarker = Path.Combine(game.Root, ".modlaunch/runtime-owner.json");
        string fingerprint = FileOps.ReadJson<RuntimeOwnership>(ownerMarker).Fingerprint;
        plugin = [8, 9, 10];
        await launch.PrepareAsync(false, true, false, _ => false, default);
        var owner = FileOps.ReadJson<RuntimeOwnership>(ownerMarker);
        Assert.NotEqual(fingerprint, owner.Fingerprint);
        Assert.Contains(pluginPath, owner.OwnedPaths);
        Assert.Equal(plugin, File.ReadAllBytes(Path.Combine(game.Root, pluginPath)));
        Assert.Equal(stockLoaderHash, FileOps.Hash(Path.Combine(game.Root, loaderPath)));
        Assert.Equal("user owned Plugins/plugin.dll", File.ReadAllText(Path.Combine(game.Root, "Plugins/plugin.dll")));
        Assert.Equal(upgrade ? new[] { "patch-live", "patch-live" } : new[] { "patch-live" }, actions);
        Assert.Empty(Directory.GetFiles(game.Root, "*.lnk"));
        Assert.False(Directory.Exists(Path.Combine(game.Root, ".modlaunch/prepared")));
        Assert.Equal(new byte[] { 19 }, File.ReadAllBytes(Path.Combine(game.Root, legacy)));
        Assert.Equal(new byte[] { 37 }, File.ReadAllBytes(Path.Combine(game.Root, legacyRuntime)));
        if (lifecycle)
        {
            transport.Build = null;
            await launch.PrepareAsync(false, true, true, _ => false, default);
            Assert.Equal(firstNightly, FileOps.ReadJson<RuntimeOwnership>(ownerMarker).MelonLoader!.Version.Revision);
            transport.Build = firstNightly + 1;
            transport.Malformed = true;
            await launch.PrepareAsync(false, true, true, _ => false, default);
            Assert.Equal(firstNightly, FileOps.ReadJson<RuntimeOwnership>(ownerMarker).MelonLoader!.Version.Revision);
            transport.Malformed = false;
            await launch.PrepareAsync(false, true, true, _ => false, default);
            var updated = FileOps.ReadJson<RuntimeOwnership>(ownerMarker).MelonLoader!;
            Assert.Equal(firstNightly + 1, updated.Version.Revision);
            Assert.Equal(updated.ProxySha256, FileOps.Hash(Path.Combine(game.Root, winHttp)));

            string pending = Path.Combine(game.Root, PersistentInstallation.PendingRuntimePath);
            FileOps.WriteJson(pending, new { Build = updated, PluginSha256 = PersistentTools.Hash(plugin) });
            game.Write(loaderPath, [99]);
            transport.Build = firstNightly + 2;
            transport.Requests.Clear();
            await launch.PrepareAsync(false, true, true, _ => false, default);
            Assert.DoesNotContain(transport.Requests, path => path.Contains("/actions/", StringComparison.Ordinal));
            Assert.False(File.Exists(pending));
            Assert.Equal(updated, FileOps.ReadJson<RuntimeOwnership>(ownerMarker).MelonLoader);
            Assert.Equal(updated.Version, MelonLoaderSource.TryReadRuntimeVersion(Path.Combine(game.Root, loaderPath)));

            await launch.PrepareAsync(false, true, true, _ => false, default);
            Assert.Equal(firstNightly + 2, FileOps.ReadJson<RuntimeOwnership>(ownerMarker).MelonLoader!.Version.Revision);
        }
        Assert.True(new GameFileBackup(game.Root).Restore(_ => false));
        Assert.False(File.Exists(Path.Combine(game.Root, "winhttp.dll")));
        Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(game.Root, "MelonLoader/Il2CppAssemblies/fixture.dll")));
    }

    private static byte[] MelonArchiveEntry(string archivePath, string name)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        using var entry = archive.GetEntry(name)!.Open();
        using var buffer = new MemoryStream();
        entry.CopyTo(buffer);
        return buffer.ToArray();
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
        Assert.False(File.Exists(Path.Combine(game.Root, "winhttp.dll")));
        Assert.True(File.Exists(Path.Combine(game.Root, "SL-AC.dll")));
        Assert.Equal(boot, File.ReadAllBytes(Path.Combine(game.Root, Boot)));
        Assert.Equal(patch, await backup.PatchAsync(true, Tools, _ => throw new InvalidOperationException("Unexpected repatch.")));

        backup.CompleteInstallation(bootstrap, bootstrapHash);
        Assert.Equal(6, Directory.GetFiles(Path.Combine(game.Root, ".modlaunch/backup"), "*", SearchOption.AllDirectories).Length);
        Assert.Equal(bootstrapHash, FileOps.Hash(Path.Combine(game.Root, "winhttp.dll")));
        Assert.False(File.Exists(Path.Combine(game.Root, "SL-AC.dll")));
        Assert.Equal(Encoding.UTF8.GetString(boot).Replace("=True", "=False"), Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(game.Root, Boot))));
        File.SetLastWriteTimeUtc(Path.Combine(game.Root, "winhttp.dll"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        DateTime installed = File.GetLastWriteTimeUtc(Path.Combine(game.Root, "winhttp.dll"));
        Assert.Equal(patch, await backup.PatchAsync(true, Tools, _ => throw new InvalidOperationException("Unexpected warm repatch.")));
        backup.CompleteInstallation(bootstrap, bootstrapHash);
        Assert.Equal(installed, File.GetLastWriteTimeUtc(Path.Combine(game.Root, "winhttp.dll")));

        Assert.True(backup.Restore(_ => throw new InvalidOperationException("Expected known modded hashes.")));
        Assert.False(File.Exists(Path.Combine(game.Root, "winhttp.dll")));
        foreach (var (path, bytes) in game.Originals)
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(game.Root, path)));
        Assert.Equal(boot, File.ReadAllBytes(Path.Combine(game.Root, Boot)));
        Assert.True(backup.IsAvailable());
        Assert.True(File.Exists(Path.Combine(game.Root, "Mods/user.dll")));
    }

    [Fact]
    public async Task InstallationOverviewDisplaysGameVersionOnlyForMatchingLivePatch()
    {
        using var game = new TestGame();
        var backup = new GameFileBackup(game.Root);
        var fresh = LauncherInspection.InspectInstallation(game.Root);
        Assert.Equal(game.Root, fresh.GameDirectory);
        Assert.Equal("No recorded patch", fresh.PatchState);
        Assert.Null(fresh.GameVersion);
        Assert.False(fresh.HasBackup);
        Assert.False(Directory.Exists(Path.Combine(game.Root, ".modlaunch")));

        await backup.PatchAsync(true, Tools, receipt => ApplyPatch(game, receipt));
        string statePath = Path.Combine(game.Root, ".modlaunch/backup-state.json");
        string before = FileOps.Hash(statePath);
        var patched = LauncherInspection.InspectInstallation(game.Root);
        Assert.Equal("Patched", patched.PatchState);
        Assert.Equal("15.0.0", patched.GameVersion);
        Assert.True(patched.HasBackup);
        Assert.Equal(before, FileOps.Hash(statePath));

        game.Write("UnityPlayer.dll", [9, 8, 7]);
        var changed = LauncherInspection.InspectInstallation(game.Root);
        Assert.Equal("Game files changed", changed.PatchState);
        Assert.Null(changed.GameVersion);
        Assert.True(backup.Restore(_ => false));

        var restored = LauncherInspection.InspectInstallation(game.Root);
        Assert.Equal("Original files", restored.PatchState);
        Assert.Null(restored.GameVersion);
        Assert.True(restored.HasBackup);
    }

    [Fact]
    public async Task OverviewKeepsVersionlessPatchRecordsReadableWithoutReapplyingThePatch()
    {
        using var game = new TestGame();
        var backup = new GameFileBackup(game.Root);
        await backup.PatchAsync(true, Tools, receipt => ApplyPatch(game, receipt));
        string statePath = Path.Combine(game.Root, ".modlaunch/backup-state.json");
        var state = JsonNode.Parse(File.ReadAllText(statePath))!;
        Assert.True(state["patch"]!.AsObject().Remove("gameVersion"));
        File.WriteAllText(statePath, state.ToJsonString());

        var overview = LauncherInspection.InspectInstallation(game.Root);
        Assert.Equal("Patched", overview.PatchState);
        Assert.Null(overview.GameVersion);
        var reused = await backup.PatchAsync(true, Tools, _ => throw new InvalidOperationException("Unexpected repatch."));
        Assert.Null(reused.GameVersion);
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
        using var game = NewRecordGame();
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

    [Theory]
    [InlineData("version")]
    [InlineData("definition")]
    [InlineData("companion")]
    public async Task StampAndTrackedOutputsMustMatchBeforeSkippingPatch(string change)
    {
        using var game = NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        var applied = await backup.PatchAsync(true, StampedTools, (receipt, _) => ApplyStampedPatch(game, receipt, StampedTools));
        Assert.Equal(applied, await backup.PatchAsync(true, StampedTools, (_, _) => throw new InvalidOperationException("Unexpected repatch.")));

        var selected = change switch
        {
            "version" => StampedTools with { ModPatchVersion = "3.0.0+another-version" },
            "definition" => StampedTools with { PatchInfoSha256 = new string('c', 64) },
            _ => StampedTools
        };
        if (change == "companion") game.Write(Metadata, [6, 8, 0]);

        var repatched = await backup.PatchAsync(true, selected, (receipt, originalMetadata) =>
        {
            foreach (string path in GameFileBackup.PatchPaths)
                Assert.Equal(game.Originals[path], File.ReadAllBytes(Path.Combine(game.Root, path)));
            Assert.Equal(game.Originals[Metadata], File.ReadAllBytes(originalMetadata));
            return ApplyStampedPatch(game, receipt, selected);
        });
        Assert.NotEqual(applied.Attempt, repatched.Attempt);
        Assert.Equal(selected.ModPatchVersion, repatched.ModPatchVersion);
        Assert.Equal(selected.PatchInfoSha256, repatched.PatchInfoSha256);
    }

    [Fact]
    public async Task ExactLegacyOutputIsRestoredInsteadOfReplacingTheVanillaBackup()
    {
        using var game = NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        await backup.PatchAsync(true, Tools, receipt => ApplyPatch(game, receipt));

        await backup.PatchAsync(true, StampedTools, (receipt, _) =>
        {
            Assert.Equal(game.Originals[Assembly], File.ReadAllBytes(Path.Combine(game.Root, Assembly)));
            return ApplyStampedPatch(game, receipt, StampedTools);
        });

        Assert.Equal(game.Originals[Assembly], File.ReadAllBytes(Path.Combine(game.Root, ".modlaunch/backup", Assembly)));
        Assert.False(Directory.Exists(Path.Combine(game.Root, ".modlaunch/backup-history")));
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("unsupported")]
    [InlineData("missing-backup")]
    public async Task UnrecognizedStampNeverBecomesAnOriginal(string problem)
    {
        using var game = NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        if (problem != "missing-backup") backup.Create();
        string originalHash = FileOps.Hash(Path.Combine(game.Root, Assembly));
        var stamp = PatchRecordFixture.Record(problem == "foreign" ? new string('e', 64) : originalHash,
            StampedTools.ModPatchVersion, StampedTools.PatchInfoSha256);
        if (problem == "unsupported") stamp["schemaVersion"] = 2;
        byte[] stamped = PatchRecordFixture.Create(stamp.ToJsonString());
        game.Write(Assembly, stamped);

        await Assert.ThrowsAsync<InvalidDataException>(() => backup.PatchAsync(true, StampedTools,
            (_, _) => throw new InvalidOperationException("Unexpected patch.")));
        Assert.Equal(stamped, File.ReadAllBytes(Path.Combine(game.Root, Assembly)));
        if (problem == "missing-backup") Assert.False(backup.IsAvailable());
        else Assert.Equal(game.Originals[Assembly], File.ReadAllBytes(Path.Combine(game.Root, ".modlaunch/backup", Assembly)));
    }

    [Fact]
    public async Task FailedMixedUpdatePreservesPriorBackupAndSuccessfulRetryPromotesVerifiedCandidates()
    {
        using var game = NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        await backup.PatchAsync(true, StampedTools, (receipt, _) => ApplyStampedPatch(game, receipt, StampedTools));
        byte[] newAssembly = [.. game.Originals[Assembly], 99];
        byte[] newMetadata = [0x13, 0x42, 0x61];
        game.Write(Assembly, newAssembly);
        game.Write(Metadata, newMetadata);
        game.Write("SCPSL.exe", game.Originals["SCPSL.exe"]);
        string retained = Path.Combine(game.Root, ".modlaunch/backup");
        string history = Path.Combine(game.Root, ".modlaunch/backup-history");

        void AssertCandidateInputs(string stagedMetadata)
        {
            Assert.Equal(newAssembly, File.ReadAllBytes(Path.Combine(game.Root, Assembly)));
            Assert.Equal(newMetadata, File.ReadAllBytes(stagedMetadata));
            Assert.Equal(newMetadata, File.ReadAllBytes(Path.Combine(game.Root, Metadata)));
            Assert.Equal(game.Originals[Assembly], File.ReadAllBytes(Path.Combine(retained, Assembly)));
            Assert.Equal(game.Originals[Metadata], File.ReadAllBytes(Path.Combine(retained, Metadata)));
            Assert.Equal(game.Originals[GameFileContract.BundleVersionPath], File.ReadAllBytes(Path.Combine(game.Root, GameFileContract.BundleVersionPath)));
        }

        await Assert.ThrowsAsync<IOException>(() => backup.PatchAsync(true, StampedTools, (receipt, stagedMetadata) =>
        {
            AssertCandidateInputs(stagedMetadata);
            string path = Path.Combine(game.Root, Assembly);
            string before = FileOps.Hash(path);
            game.Write(Assembly, PatchRecordFixture.Create(PatchRecordFixture.Record(before, StampedTools.ModPatchVersion,
                StampedTools.PatchInfoSha256).ToJsonString()));
            FileOps.WriteJson(receipt + ".engine.json", new
            {
                schemaVersion = 1, command = "patch", stage = "save", patches = new[] { new { status = "applied" } },
                modifiedFiles = new[] { new { path, beforeSha256 = before, afterSha256 = FileOps.Hash(path) } }
            });
            throw new IOException("Interrupted fixture.");
        }));
        Assert.Equal(game.Originals[Assembly], File.ReadAllBytes(Path.Combine(retained, Assembly)));
        Assert.False(Directory.Exists(history));

        var patch = await backup.PatchAsync(true, StampedTools, (receipt, stagedMetadata) =>
        {
            AssertCandidateInputs(stagedMetadata);
            return ApplyStampedPatch(game, receipt, StampedTools);
        });
        Assert.Equal(newAssembly, File.ReadAllBytes(Path.Combine(retained, Assembly)));
        Assert.Equal(newMetadata, File.ReadAllBytes(Path.Combine(retained, Metadata)));
        Assert.Equal(game.Originals[Assembly], File.ReadAllBytes(Path.Combine(history, patch.Attempt, Assembly)));
        Assert.Equal(game.Originals[Metadata], File.ReadAllBytes(Path.Combine(history, patch.Attempt, Metadata)));
        Assert.True(backup.Restore(_ => false));
        Assert.Equal(newAssembly, File.ReadAllBytes(Path.Combine(game.Root, Assembly)));
    }

    [Fact]
    public async Task BackupPromotionResumesAfterOneRetainedOriginalWasAlreadyReplaced()
    {
        using var game = NewRecordGame();
        var backup = new GameFileBackup(game.Root);
        backup.Create();
        byte[] newAssembly = [.. game.Originals[Assembly], 92];
        byte[] newMetadata = [12, 34, 56];
        game.Write(Assembly, newAssembly);
        game.Write(Metadata, newMetadata);
        string receiptPath = "";
        await Assert.ThrowsAsync<IOException>(() => backup.PatchAsync(true, StampedTools, async (receipt, _) =>
        {
            receiptPath = receipt;
            await ApplyStampedPatch(game, receipt, StampedTools);
            throw new IOException("Interrupted before promoting the backup.");
        }));

        string inventory = Path.Combine(game.Root, ".modlaunch/backup-state.json");
        var state = JsonNode.Parse(File.ReadAllText(inventory))!;
        var pending = state["pendingPatch"]!;
        string history = $".modlaunch/backup-history/{pending["attempt"]!.GetValue<string>()}/";
        pending["verifiedReceiptSha256"] = FileOps.Hash(receiptPath);
        File.WriteAllText(inventory, state.ToJsonString());
        game.Write(history + Assembly, game.Originals[Assembly]);
        game.Write(".modlaunch/backup/" + Assembly, newAssembly);
        game.Write("SCPSL.exe", game.Originals["SCPSL.exe"]);

        backup.ValidateRecordedOriginals();
        backup.RecoverInstallation(null);

        Assert.Equal(newAssembly, File.ReadAllBytes(Path.Combine(game.Root, ".modlaunch/backup", Assembly)));
        Assert.Equal(newMetadata, File.ReadAllBytes(Path.Combine(game.Root, ".modlaunch/backup", Metadata)));
        Assert.Equal(game.Originals[Metadata], File.ReadAllBytes(Path.Combine(game.Root, history + Metadata)));
        Assert.False(File.Exists(receiptPath));
    }

    internal static TestGame NewRecordGame()
    {
        var game = new TestGame();
        byte[] assembly = PatchRecordFixture.Create(null);
        game.Write(Assembly, assembly);
        game.Originals[Assembly] = assembly;
        return game;
    }

    private static Task ApplyStampedPatch(TestGame game, string receipt, PatchTools tools) =>
        ApplyPatch(game, receipt, selected: tools);

    private static Task ApplyPatch(TestGame game, string receipt, string unityVersion = "6000.4.11f1", PatchTools? selected = null)
    {
        foreach (var relative in GameFileBackup.PatchPaths.Where(path => path != Assembly))
            game.Write(relative, Encoding.UTF8.GetBytes("patched " + relative));
        if (selected != null)
        {
            var record = PatchRecordFixture.Record(FileOps.Hash(Path.Combine(game.Root, Assembly)), selected.ModPatchVersion, selected.PatchInfoSha256);
            record["unityVersion"] = unityVersion;
            game.Write(Assembly, PatchRecordFixture.Create(record.ToJsonString()));
        }
        else game.Write(Assembly, [.. PatchRecordFixture.Create(null), 74]);
        FileOps.WriteJson(receipt, new PatchResult
        {
            GameVersion = "15.0.0",
            UnityVersion = unityVersion,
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

    private sealed class UpdateProbe : HttpMessageHandler
    {
        internal List<string> Requests { get; } = [];
        internal int? Build { get; set; }
        internal bool Malformed { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);
            if (Build is { } build)
            {
                long runId = 45_900_000_000 + build;
                if (path.EndsWith("/actions/workflows/5411546/runs", StringComparison.Ordinal))
                    return Task.FromResult(MelonLoaderFixture.Json(new { workflow_runs = new[] { MelonLoaderFixture.Run(runId, build) } }));
                if (path.Contains($"/actions/runs/{runId}/", StringComparison.Ordinal))
                {
                    byte[] payload = MelonLoaderFixture.Archive(build, Malformed ? "MelonLoader/net6/MelonLoader.dll" : null);
                    return Task.FromResult(path.EndsWith("/artifacts", StringComparison.Ordinal)
                        ? MelonLoaderFixture.Json(new { artifacts = new[] { MelonLoaderFixture.Artifact(payload) } })
                        : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
                }
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }
}
