using SCPSL.ModLaunch.Core;
using System.Security.Cryptography;
using Tomlet;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class RuntimeInstallationTests
{
    private const string Bootstrap = RuntimeInstallation.Bootstrap;

    [Fact]
    public void RepairPreservesMutableConfigurationGeneratedExtrasAndUserFiles()
    {
        using var game = new TestGame();
        var files = Stage(game);
        RuntimeInstallation.InstallFromStage(game.Root, game.Stage, files, "first");
        const string custom = "# keep these exact bytes\n[Il2CppAssemblyGenerator]\nGameAssemblyHash = 'first'\nCustom = 123\n";
        game.Write(RuntimeInstallation.GeneratorConfig, System.Text.Encoding.UTF8.GetBytes(custom));
        game.Write("MelonLoader/Il2CppAssemblies/user-generated.dll", [10, 20, 30]);
        game.Write("MelonLoader/net6/MelonLoader.dll", [99]);
        Assert.False(RuntimeInstallation.ValidateInstalled(game.Root, files, "first"));
        RuntimeInstallation.InstallFromStage(game.Root, game.Stage, files, "first");
        Assert.True(RuntimeInstallation.ValidateInstalled(game.Root, files, "first"));
        Assert.Equal(custom, File.ReadAllText(Path.Combine(game.Root, RuntimeInstallation.GeneratorConfig)));
        Assert.Equal(new byte[] { 10, 20, 30 }, File.ReadAllBytes(Path.Combine(game.Root, "MelonLoader/Il2CppAssemblies/user-generated.dll")));
        Assert.False(File.Exists(Path.Combine(game.Root, "version.dll")));
        Assert.Equal("user owned Mods/user.dll", File.ReadAllText(Path.Combine(game.Root, "Mods/user.dll")));
    }

    [Fact]
    public void UpgradeRetiresOnlyHashVerifiedOwnedFilesAndMergesGeneratorIdentity()
    {
        using var game = new TestGame();
        var files = Stage(game);
        files.Add(StageFile(game, "MelonLoader/net6/retired.dll", "old"));
        files.Add(StageFile(game, "MelonLoader/net6/changed-retired.dll", "old"));
        RuntimeInstallation.InstallFromStage(game.Root, game.Stage, files, "first");
        game.Write("MelonLoader/net6/changed-retired.dll", [66]);
        game.Write(RuntimeInstallation.GeneratorConfig, System.Text.Encoding.UTF8.GetBytes("[Il2CppAssemblyGenerator]\nGameAssemblyHash='old'\nUserSetting=42\n[other]\nkeep=true\n"));
        var updated = Stage(game, "second");
        RuntimeInstallation.InstallFromStage(game.Root, game.Stage, updated, "second");
        Assert.False(File.Exists(Path.Combine(game.Root, "MelonLoader/net6/retired.dll")));
        Assert.Equal(new byte[] { 66 }, File.ReadAllBytes(Path.Combine(game.Root, "MelonLoader/net6/changed-retired.dll")));
        var cfg = TomlParser.ParseFile(Path.Combine(game.Root, RuntimeInstallation.GeneratorConfig));
        Assert.Equal("second", cfg.GetSubTable("Il2CppAssemblyGenerator").GetString("GameAssemblyHash"));
        Assert.Equal(42, cfg.GetSubTable("Il2CppAssemblyGenerator").GetInteger("UserSetting"));
        Assert.True(cfg.GetSubTable("other").GetBoolean("keep"));
        Assert.True(RuntimeInstallation.ValidateInstalled(game.Root, updated, "second"));
        Assert.False(RuntimeInstallation.ValidateInstalled(game.Root, files, "first"));
    }

    [Theory]
    [InlineData("version.dll")]
    [InlineData("winhttp.dll")]
    [InlineData("doorstop_config.ini")]
    public void ExistingProxyIsRefusedAndLeftIntact(string path)
    {
        using var game = new TestGame();
        game.Write(path, [42]);
        Assert.Throws<InvalidDataException>(() => RuntimeInstallation.Preflight(game.Root));
        Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(game.Root, path)));
    }

    [Fact]
    public void DistributionPreflightRequiresACleanRoot()
    {
        using var game = new TestGame();
        game.Write("winhttp.dll", [42]);
        Assert.Throws<InvalidDataException>(() => RuntimeInstallation.PreflightDistribution(game.Root, _ => { }));
        new GameFileBackup(game.Root).RecoverInstallation();
        RuntimeInstallation.PreflightDistribution(game.Root, _ => { });
        game.Write("version.dll", [43]);
        Assert.Throws<InvalidDataException>(() => RuntimeInstallation.PreflightDistribution(game.Root, _ => { }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlwaysArchivesTheActualLegacyBootstrapAndLeavesOtherPluginsAlone(bool staleOwner)
    {
        using var game = new TestGame();
        const string plugin = RuntimeInstallation.BootstrapPluginPath;
        game.Write("Plugins/Anomaly.Bootstrap.dll", [17]);
        if (staleOwner)
            FileOps.WriteJson(Path.Combine(game.Root, ".modlaunch/runtime-owner.json"), new RuntimeOwnership
            {
                SchemaVersion = 3, OwnedPaths = [plugin], Files = [new PreparedFile(plugin, new string('a', 64))]
            });
        for (int i = 0; i < 2; i++)
        {
            game.Write(plugin, [74]);
            RuntimeInstallation.PreflightDistribution(game.Root, _ => { });
            Assert.False(File.Exists(Path.Combine(game.Root, plugin)));
            Assert.Equal(new byte[] { 74 }, File.ReadAllBytes(Preserved(game, plugin, [74])));
            Assert.Equal(new byte[] { 17 }, File.ReadAllBytes(Path.Combine(game.Root, "Plugins/Anomaly.Bootstrap.dll")));
        }
    }

    [Theory]
    [InlineData("SCPSL.Modding.Core.dll")]
    [InlineData("SCPSL.Modding.Patch.dll")]
    [InlineData(".modding/core/SCPSL.Modding.Core.dll")]
    [InlineData(".modding/patch/SCPSL.Modding.Patch.dll")]
    public void RetireOnlyVerifiedLegacyComponents(string relative)
    {
        using var game = new TestGame();
        string path = Path.Combine(game.Root, relative);
        game.Write(relative, [35]);
        FileOps.WriteJson(Path.Combine(game.Root, ".modlaunch/runtime-owner.json"), new RuntimeOwnership
        {
            SchemaVersion = 3, OwnedPaths = [relative], Files = [new PreparedFile(relative, FileOps.Hash(path))]
        });
        game.Write(relative, [74]);
        RuntimeInstallation.PreflightDistribution(game.Root, _ => { });
        Assert.Equal(new byte[] { 74 }, File.ReadAllBytes(path));
        game.Write(relative, [35]);
        RuntimeInstallation.PreflightDistribution(game.Root, _ => { });
        Assert.False(File.Exists(path));
        Assert.Equal(new byte[] { 35 }, File.ReadAllBytes(Preserved(game, relative, [35])));
    }

    [Fact]
    public void DistributionPreflightRefusesADirectoryAtTheProxyPath()
    {
        using var game = new TestGame();
        string directory = Path.Combine(game.Root, "winhttp.dll");
        Directory.CreateDirectory(directory);
        Assert.Throws<InvalidDataException>(() => RuntimeInstallation.PreflightDistribution(game.Root, _ => { }));
        Assert.True(Directory.Exists(directory));
    }

    [Fact]
    public void DistributionUpgradePreservesTheLoaderManagedGeneratorCache()
    {
        using var game = new TestGame();
        const string legacyOutput = "MelonLoader/Il2CppAssemblies/legacy.dll";
        const string legacyUnity = "MelonLoader/Dependencies/Il2CppAssemblyGenerator/UnityDependencies/UnityEngine.dll";
        var previous = Stage(game);
        previous.Add(StageFile(game, legacyOutput, "Old interop"));
        previous.Add(StageFile(game, legacyUnity, "Old Unity library"));
        RuntimeInstallation.InstallFromStage(game.Root, game.Stage, previous, "legacy");
        game.Write(RuntimeInstallation.GeneratorConfig, System.Text.Encoding.UTF8.GetBytes(
            "[Il2CppAssemblyGenerator]\nGameAssemblyHash='legacy'\nUnityVersion='6000.4.11'\nOldFiles=['legacy.dll']\nUserSetting=42\n[other]\nkeep=true\n"));
        var files = DistributionStage(game);

        RuntimeInstallation.PreflightDistribution(game.Root, _ => { });
        RuntimeInstallation.InstallPersistentRuntime(game.Root, game.Stage, files, "modding");

        Assert.True(File.Exists(Path.Combine(game.Root, legacyOutput)));
        Assert.True(File.Exists(Path.Combine(game.Root, legacyUnity)));
        var cfg = TomlParser.ParseFile(Path.Combine(game.Root, RuntimeInstallation.GeneratorConfig));
        var generator = cfg.GetSubTable("Il2CppAssemblyGenerator");
        Assert.Equal("legacy", generator.GetString("GameAssemblyHash"));
        Assert.Equal("6000.4.11", generator.GetString("UnityVersion"));
        Assert.Single(generator.GetArray("OldFiles").ArrayValues);
        Assert.Equal(42, generator.GetInteger("UserSetting"));
        Assert.True(cfg.GetSubTable("other").GetBoolean("keep"));
        Assert.True(RuntimeInstallation.ReadOwnership(game.Root).SchemaVersion == 4);
        Assert.True(RuntimeInstallation.ValidatePersistentRuntime(game.Root, "modding"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DistributionAdoptionLeavesChangedOrUnownedLegacyOutputsInPlace(bool previouslyOwned)
    {
        using var game = new TestGame();
        const string output = "MelonLoader/Il2CppAssemblies/existing.dll";
        var previous = Stage(game);
        if (previouslyOwned) previous.Add(StageFile(game, output, "Old verified bytes"));
        RuntimeInstallation.InstallFromStage(game.Root, game.Stage, previous, "legacy");
        game.Write(output, [42]);
        string marker = Path.Combine(game.Root, ".modlaunch", "runtime-owner.json");
        byte[] originalMarker = File.ReadAllBytes(marker);
        var files = DistributionStage(game);

        RuntimeInstallation.PreflightDistribution(game.Root, _ => { });
        Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(game.Root, output)));
        Assert.Equal(originalMarker, File.ReadAllBytes(marker));

        RuntimeInstallation.InstallPersistentRuntime(game.Root, game.Stage, files, "modding");

        Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(game.Root, output)));
        Assert.True(RuntimeInstallation.ValidatePersistentRuntime(game.Root, "modding"));
    }

    [Fact]
    public void DistributionUpgradeNeverFollowsLegacyOldFilesPaths()
    {
        using var game = new TestGame();
        const string output = "MelonLoader/Il2CppAssemblies/valid.dll";
        const string unrelated = "MelonLoader/net6/keep.dll";
        var previous = Stage(game);
        previous.Add(StageFile(game, output, "Valid interop assembly"));
        RuntimeInstallation.InstallFromStage(game.Root, game.Stage, previous, "legacy");
        WriteGeneratedConfig(game, "['valid.dll', '../net6/keep.dll']");
        game.Write(unrelated, [71]);
        string cfg = Path.Combine(game.Root, RuntimeInstallation.GeneratorConfig);
        byte[] before = File.ReadAllBytes(cfg);
        var files = DistributionStage(game);

        RuntimeInstallation.PreflightDistribution(game.Root, _ => { });
        Assert.Equal(before, File.ReadAllBytes(cfg));
        Assert.Equal("Valid interop assembly", File.ReadAllText(Path.Combine(game.Root, output)));

        RuntimeInstallation.InstallPersistentRuntime(game.Root, game.Stage, files, "modding");

        Assert.Equal(before, File.ReadAllBytes(cfg));
        Assert.Equal(new byte[] { 71 }, File.ReadAllBytes(Path.Combine(game.Root, unrelated)));
        Assert.Equal("Valid interop assembly", File.ReadAllText(Path.Combine(game.Root, output)));
        Assert.True(RuntimeInstallation.ValidatePersistentRuntime(game.Root, "modding"));
    }

    [Fact]
    public void DistributionUpgradePreservesGeneratorConfigurationEditedDuringInstallation()
    {
        using var game = new TestGame();
        RuntimeInstallation.InstallFromStage(game.Root, game.Stage, Stage(game), "legacy");
        string config = Path.Combine(game.Root, RuntimeInstallation.GeneratorConfig);
        const string edited = "[Il2CppAssemblyGenerator]\nGameAssemblyHash='legacy'\nUserSetting=42\n";
        var files = DistributionStage(game);

        RuntimeInstallation.InstallPersistentRuntime(game.Root, game.Stage, files, "modding",
            _ => File.WriteAllText(config, edited));
        Assert.Equal(edited, File.ReadAllText(config));
        Assert.True(RuntimeInstallation.ValidatePersistentRuntime(game.Root, "modding"));
    }

    [Fact]
    public void DistributionRepairsStockFilesWithoutClaimingOrChangingGeneratorData()
    {
        using var game = new TestGame();
        var files = DistributionStage(game);
        RuntimeInstallation.InstallPersistentRuntime(game.Root, game.Stage, files, "initial");
        const string assembly = "MelonLoader/Il2CppAssemblies/runtime-output.dll";
        const string package = "MelonLoader/Dependencies/Il2CppAssemblyGenerator/Cpp2IL/Cpp2IL.exe";
        game.Write(assembly, [11]);
        game.Write(package, [22]);
        WriteGeneratedConfig(game, "['runtime-output.dll']");
        string cfg = Path.Combine(game.Root, RuntimeInstallation.GeneratorConfig);
        byte[] originalConfig = File.ReadAllBytes(cfg);
        Assert.True(RuntimeInstallation.ValidatePersistentRuntime(game.Root, "initial"));
        game.Write(MelonGeneratorStartup.RelativePath, [33]);
        Assert.False(RuntimeInstallation.ValidatePersistentRuntime(game.Root, "initial"));

        RuntimeInstallation.PreflightDistribution(game.Root, _ => { });
        RuntimeInstallation.InstallPersistentRuntime(game.Root, game.Stage, files, "repaired");

        Assert.True(RuntimeInstallation.ValidatePersistentRuntime(game.Root, "repaired"));
        Assert.Equal(new byte[] { 11 }, File.ReadAllBytes(Path.Combine(game.Root, assembly)));
        Assert.Equal(new byte[] { 22 }, File.ReadAllBytes(Path.Combine(game.Root, package)));
        Assert.Equal(originalConfig, File.ReadAllBytes(cfg));
        var owner = FileOps.ReadJson<RuntimeOwnership>(Path.Combine(game.Root, ".modlaunch/runtime-owner.json"));
        Assert.DoesNotContain(assembly, owner.OwnedPaths);
        Assert.DoesNotContain(package, owner.OwnedPaths);
        Assert.DoesNotContain(RuntimeInstallation.GeneratorConfig, owner.OwnedPaths);
    }

    [Fact]
    public void DistributionAdoptsAnExistingLoaderAndBootstrapAndPreservesForeignBytesOnRepair()
    {
        using var game = new TestGame();
        var files = DistributionStage(game);
        string installed = Path.Combine(game.Root, Bootstrap);
        byte[] existingPlugin = [42];
        const string loader = "MelonLoader/net6/MelonLoader.dll";
        const string untouchedRuntime = "MelonLoader/net6/third-party-addon.dll";
        const string byteIdentical = "MelonLoader/net6/MelonLoader.runtimeconfig.json";
        byte[] existingLoader = [72];
        game.Write(Bootstrap, existingPlugin);
        game.Write(loader, existingLoader);
        game.Write(untouchedRuntime, [56]);
        game.Write(byteIdentical, "{}"u8.ToArray());
        string matchingPath = Path.Combine(game.Root, byteIdentical);
        File.SetLastWriteTimeUtc(matchingPath, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        DateTime originalWriteTime = File.GetLastWriteTimeUtc(matchingPath);

        RuntimeInstallation.PreflightDistribution(game.Root, _ => { });
        Assert.Equal(existingPlugin, File.ReadAllBytes(installed));
        Assert.False(RuntimeInstallation.ReadOwnership(game.Root).SchemaVersion == 4);

        RuntimeInstallation.InstallPersistentRuntime(game.Root, game.Stage, files, "modding");
        Assert.True(RuntimeInstallation.ValidatePersistentRuntime(game.Root, "modding"));
        Assert.Equal(existingPlugin, File.ReadAllBytes(Preserved(game, Bootstrap, existingPlugin)));
        Assert.Equal(existingLoader, File.ReadAllBytes(Preserved(game, loader, existingLoader)));
        Assert.Equal("new loader", File.ReadAllText(Path.Combine(game.Root, loader)));
        Assert.Equal(originalWriteTime, File.GetLastWriteTimeUtc(matchingPath));
        Assert.False(File.Exists(Preserved(game, byteIdentical, "{}"u8.ToArray())));
        byte[] modifiedPlugin = [18, 88];
        game.Write(Bootstrap, modifiedPlugin);
        Assert.True(RuntimeInstallation.ValidatePersistentRuntime(game.Root, "modding"));

        RuntimeInstallation.InstallPersistentRuntime(game.Root, game.Stage, files, "modding");
        Assert.True(RuntimeInstallation.ValidatePersistentRuntime(game.Root, "modding"));
        Assert.Equal("new bootstrap", File.ReadAllText(installed));
        Assert.Equal(modifiedPlugin, File.ReadAllBytes(Preserved(game, Bootstrap, modifiedPlugin)));
        Assert.Equal(new byte[] { 56 }, File.ReadAllBytes(Path.Combine(game.Root, untouchedRuntime)));
        Assert.Equal("user owned Plugins/plugin.dll", File.ReadAllText(Path.Combine(game.Root, "Plugins/plugin.dll")));
    }

    [Fact]
    public void CorruptStageLeavesUnownedRuntimeAndHistoryUntouched()
    {
        using var game = new TestGame();
        const string loader = "MelonLoader/net6/MelonLoader.dll";
        game.Write(loader, [42]);
        var files = DistributionStage(game);
        File.WriteAllBytes(Path.Combine(game.Stage, Bootstrap), [99]);

        Assert.Throws<InvalidDataException>(() => RuntimeInstallation.InstallPersistentRuntime(game.Root, game.Stage, files, "modding"));

        Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(game.Root, loader)));
        Assert.False(Directory.Exists(Path.Combine(game.Root, ".modlaunch/runtime-history")));
        Assert.False(File.Exists(Path.Combine(game.Root, ".modlaunch/runtime-owner.json")));
    }

    [Fact]
    public void LegacyStagedInstallerStillRefusesUnownedRuntime()
    {
        using var game = new TestGame();
        game.Write("MelonLoader/net6/MelonLoader.dll", [42]);
        Assert.Throws<InvalidDataException>(() => RuntimeInstallation.Preflight(game.Root));
        Assert.Throws<InvalidDataException>(() => RuntimeInstallation.InstallFromStage(game.Root, game.Stage, Stage(game), "first"));
        Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(game.Root, "MelonLoader/net6/MelonLoader.dll")));
    }

    [Fact]
    public void SkippingMelonLoaderLeavesAnUnownedDormantRuntimeUntouched()
    {
        using var game = new TestGame();
        game.Write("MelonLoader/net6/MelonLoader.dll", [42]);

        RuntimeInstallation.Preflight(game.Root, skipMelonLoader: true);

        Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(game.Root, "MelonLoader/net6/MelonLoader.dll")));
        Assert.False(File.Exists(Path.Combine(game.Root, ".modlaunch/runtime-owner.json")));
    }

    [Theory]
    [InlineData("version.dll")]
    [InlineData("winhttp.dll")]
    public void SkippingMelonLoaderStillRejectsExistingLoaderEntryPoints(string path)
    {
        using var game = new TestGame();
        game.Write(path, [42]);

        Assert.Throws<InvalidDataException>(() => RuntimeInstallation.Preflight(game.Root, skipMelonLoader: true));

        Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(game.Root, path)));
    }

    [Fact]
    public void OwnershipMarkerCannotClaimUserFiles()
    {
        using var game = new TestGame();
        FileOps.WriteJson(Path.Combine(game.Root, ".modlaunch", "runtime-owner.json"), new RuntimeOwnership { OwnedPaths = ["Mods/user.dll"] });
        Assert.Throws<InvalidDataException>(() => RuntimeInstallation.InstallFromStage(game.Root, game.Stage, Stage(game), "first"));
        Assert.Equal("user owned Mods/user.dll", File.ReadAllText(Path.Combine(game.Root, "Mods/user.dll")));
    }

    [Fact]
    public void LegacyOwnershipUsesPreparedHashesToRetireOldGenerationScratch()
    {
        using var game = new TestGame();
        const string stale = "MelonLoader/Dependencies/Il2CppAssemblyGenerator/Cpp2IL/cpp2il_out/old.dll";
        game.Write(stale, [55]);
        var prior = new PreparedFile(stale, FileOps.Hash(Path.Combine(game.Root, stale)));
        FileOps.WriteJson(Path.Combine(game.Root, ".modlaunch/runtime-owner.json"), new RuntimeOwnership { OwnedPaths = [stale] });
        FileOps.WriteJson(Path.Combine(game.Root, ".modlaunch/prepared/legacy/prepared.json"), new { session = new PreparedSession { Files = [prior] } });
        var files = Stage(game);
        RuntimeInstallation.InstallFromStage(game.Root, game.Stage, files, "new");
        Assert.False(File.Exists(Path.Combine(game.Root, stale)));
        Assert.True(RuntimeInstallation.ValidateInstalled(game.Root, files, "new"));
    }

    [Fact]
    public void OrdinaryGenerationIsCapturedForLaterOwnedUpgradeAndRetirement()
    {
        using var game = new TestGame();
        var files = Stage(game).Where(file => file.RelativePath != RuntimeInstallation.GeneratorConfig).ToList();
        RuntimeInstallation.InstallFromStage(game.Root, game.Stage, files, "first");
        game.Write("MelonLoader/Il2CppAssemblies/Assembly-CSharp.dll", [1, 2, 3]);
        game.Write("MelonLoader/Il2CppAssemblies/retired.dll", [4, 5, 6]);
        game.Write("MelonLoader/Il2CppAssemblies/user-file.dll", [7, 8, 9]);
        WriteGeneratedConfig(game, "['Assembly-CSharp.dll', 'retired.dll']");
        Assert.True(RuntimeInstallation.CaptureGeneratedFiles(game.Root));
        RuntimeOwnership owner = FileOps.ReadJson<RuntimeOwnership>(Path.Combine(game.Root, ".modlaunch/runtime-owner.json"));
        Assert.Contains(RuntimeInstallation.GeneratorConfig, owner.OwnedPaths);
        Assert.Contains("MelonLoader/Il2CppAssemblies/Assembly-CSharp.dll", owner.OwnedPaths);
        Assert.DoesNotContain("MelonLoader/Il2CppAssemblies/user-file.dll", owner.OwnedPaths);
        var updated = Stage(game, "second");
        updated.Add(StageFile(game, "MelonLoader/Il2CppAssemblies/Assembly-CSharp.dll", "new generated assembly"));
        RuntimeInstallation.InstallFromStage(game.Root, game.Stage, updated, "second");
        Assert.Equal("new generated assembly", File.ReadAllText(Path.Combine(game.Root, "MelonLoader/Il2CppAssemblies/Assembly-CSharp.dll")));
        Assert.False(File.Exists(Path.Combine(game.Root, "MelonLoader/Il2CppAssemblies/retired.dll")));
        Assert.Equal(new byte[] { 7, 8, 9 }, File.ReadAllBytes(Path.Combine(game.Root, "MelonLoader/Il2CppAssemblies/user-file.dll")));
    }

    [Theory]
    [InlineData("['../user.dll']")]
    [InlineData("['C:/user.dll']")]
    [InlineData("['nested/user.dll']")]
    [InlineData("['valid.dll', 'missing.dll']")]
    [InlineData("['valid.dll', 'VALID.DLL']")]
    [InlineData("[123]")]
    [InlineData("[]")]
    public void IncompleteOrUnsafeGeneratorManifestDoesNotPartiallyClaimFiles(string entries)
    {
        using var game = new TestGame();
        RuntimeInstallation.InstallFromStage(game.Root, game.Stage, Stage(game), "first");
        game.Write("MelonLoader/Il2CppAssemblies/valid.dll", [1, 2, 3]);
        WriteGeneratedConfig(game, entries);
        string marker = Path.Combine(game.Root, ".modlaunch/runtime-owner.json");
        byte[] before = File.ReadAllBytes(marker);
        Assert.False(RuntimeInstallation.CaptureGeneratedFiles(game.Root));
        Assert.Equal(before, File.ReadAllBytes(marker));
    }

    [Fact]
    public void CaptureRefusesUnfinishedJournalAndUnownedLoader()
    {
        using var game = new TestGame();
        game.Write("MelonLoader/Il2CppAssemblies/valid.dll", [1, 2, 3]);
        WriteGeneratedConfig(game, "['valid.dll']");
        Assert.False(RuntimeInstallation.CaptureGeneratedFiles(game.Root));
        // Remove the deliberately unowned config before installing the known fixture.
        File.Delete(Path.Combine(game.Root, RuntimeInstallation.GeneratorConfig));
        RuntimeInstallation.InstallFromStage(game.Root, game.Stage, Stage(game), "first");
        WriteGeneratedConfig(game, "['valid.dll']");
        game.Write(".modlaunch/session.json", [42]);
        Assert.False(RuntimeInstallation.CaptureGeneratedFiles(game.Root));
        Assert.DoesNotContain("MelonLoader/Il2CppAssemblies/valid.dll", FileOps.ReadJson<RuntimeOwnership>(Path.Combine(game.Root, ".modlaunch/runtime-owner.json")).OwnedPaths);
    }

    [Fact]
    public void CaptureDoesNotRefreshHashOfPreviouslyOwnedChangedAssembly()
    {
        using var game = new TestGame();
        var files = Stage(game);
        files.Add(StageFile(game, "MelonLoader/Il2CppAssemblies/changed.dll", "original"));
        RuntimeInstallation.InstallFromStage(game.Root, game.Stage, files, "first");
        game.Write("MelonLoader/Il2CppAssemblies/changed.dll", [99]);
        WriteGeneratedConfig(game, "['changed.dll']");
        Assert.True(RuntimeInstallation.CaptureGeneratedFiles(game.Root));
        RuntimeInstallation.InstallFromStage(game.Root, game.Stage, Stage(game, "second"), "second");
        Assert.Equal(new byte[] { 99 }, File.ReadAllBytes(Path.Combine(game.Root, "MelonLoader/Il2CppAssemblies/changed.dll")));
    }

    private static void WriteGeneratedConfig(TestGame game, string entries) =>
        game.Write(RuntimeInstallation.GeneratorConfig, System.Text.Encoding.UTF8.GetBytes($"[Il2CppAssemblyGenerator]\nGameAssemblyHash='first'\nOldFiles={entries}\n"));

    private static string Preserved(TestGame game, string relative, byte[] bytes) =>
        Path.Combine(game.Root, ".modlaunch/runtime-history", Convert.ToHexString(SHA256.HashData(bytes)), relative + ".bak");

    private static List<PreparedFile> Stage(TestGame game, string identity = "first") =>
    [
        StageFile(game, "MelonLoader/net6/MelonLoader.dll", "loader"),
        StageFile(game, "MelonLoader/net6/Il2CppInterop.Runtime.dll", "interop"),
        StageFile(game, "MelonLoader/net6/MelonLoader.runtimeconfig.json", "{}"),
        StageFile(game, "MelonLoader/net6/MelonLoader.deps.json", "{}"),
        StageFile(game, RuntimeInstallation.GeneratorConfig, $"[Il2CppAssemblyGenerator]\nGameAssemblyHash='{identity}'\nOldFiles=[]\n")
    ];

    private static List<PreparedFile> DistributionStage(TestGame game) =>
        RuntimeInstallation.RequiredDistributionPaths.Select(path => StageFile(game, path, path switch
        {
            "MelonLoader/net6/MelonLoader.dll" => "new loader",
            "MelonLoader/net6/MelonLoader.runtimeconfig.json" => "{}",
            Bootstrap => "new bootstrap",
            _ => "runtime"
        })).ToList();

    private static PreparedFile StageFile(TestGame game, string relative, string content)
    {
        string path = Path.Combine(game.Stage, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return new PreparedFile(relative, FileOps.Hash(path));
    }
}
