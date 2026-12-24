using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using SCPSL.ModLaunch.Core;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class ModCatalogTests
{
    [Fact]
    public void FindsOnlyTopLevelUserAssembliesAndRetainsDisabledState()
    {
        using var game = new TestGame();
        game.Write("Mods/disabled.DLL.disabled", [1]);
        game.Write("Mods/readme.txt", [2]);
        game.Write("Mods/assets/helper.dll", [3]);
        game.Write("MelonLoader/net6/MelonLoader.dll", [4]);
        game.Write("Plugins/disabled.dll.DISABLED", [5]);
        var entries = ModCatalog.Read(game.Root);
        Assert.Equal(2, entries.Count);
        var disabled = Assert.Single(entries.Where(e => e.Name == "disabled.DLL"));
        Assert.False(disabled.Enabled);
        Assert.Null(disabled.Metadata.MelonName);
        Assert.Null(disabled.Metadata.MelonVersion);
        Assert.Null(disabled.Metadata.SupportedGameVersion);
        Assert.DoesNotContain(entries, e => e.RelativePath.StartsWith("Plugins/") || e.RelativePath.Contains("assets") || e.RelativePath.Contains("MelonLoader"));
    }

    [Theory]
    [InlineData(false, null, "1.2.3+build")]
    [InlineData(true, null, "1.2.3")]
    [InlineData(true, "-preview.1", "1.2.3-preview.1")]
    public void ReadsMelonInfoAndOptionalAnomalyVersionsFromAssemblyMetadata(bool numeric, string? identifier, string expectedVersion)
    {
        using var game = new TestGame();
        game.Write("Mods/fixture.DLL.DISABLED", CreateModAssembly(numeric, identifier, includeAnomaly: !numeric));

        var entry = Assert.Single(ModCatalog.Read(game.Root).Where(e => e.Name == "fixture.DLL"));
        Assert.False(entry.Enabled);
        Assert.Equal("Fixture Mélon", entry.Metadata.MelonName);
        Assert.Equal(expectedVersion, entry.Metadata.MelonVersion);
        Assert.Equal(numeric ? null : "15.0.0, 15.1.0^", entry.Metadata.SupportedGameVersion);
        Assert.Equal(numeric ? (bool?)null : true, entry.Metadata.SupportsGameVersion("15.1.4"));
    }

    [Fact]
    public void ACommaInsideOneAnomalyAttributeDoesNotDeclareMultipleVersions()
    {
        using var game = new TestGame();
        game.Write("Mods/user.dll", CreateModAssembly(numeric: false, identifier: null, includeAnomaly: true,
            extraDeclaration: "16.0.0, 17.0.0"));

        var metadata = Assert.Single(ModCatalog.Read(game.Root)).Metadata;
        Assert.Equal("15.0.0, 15.1.0^, 16.0.0, 17.0.0", metadata.SupportedGameVersion);
        Assert.False(metadata.SupportsGameVersion("17.0.0"));
        Assert.True(metadata.SupportsGameVersion("15.0.0"));
    }

    [Theory]
    [InlineData("14.2.7", "14.2.7", true)]
    [InlineData("14.2.7", "14.2.8", false)]
    [InlineData(" 14.2.7^ ", "14.2.7", true)]
    [InlineData("14.2.7^", "14.2.99", true)]
    [InlineData("14.2.7^", "14.2.6", false)]
    [InlineData("14.2.7^", "14.3.0", false)]
    [InlineData("^14.2.7", "14.2.7", false)]
    [InlineData("14.2.+7^", "14.2.7", false)]
    [InlineData("14.2. 7^", "14.2.7", false)]
    [InlineData("14.2.7-beta", "14.2.7", false)]
    [InlineData("14.2147483647.7^", "14.2147483647.7", false)]
    [InlineData("14.2.2147483647", "14.2.2147483647", false)]
    [InlineData(null, "14.2.7", null)]
    [InlineData("14.2.7", null, null)]
    [InlineData("14.2.7", "unknown", null)]
    [InlineData("14.2.7", "14.2.7.0", null)]
    public void EvaluatesAnomalyVersionExpressions(string? expression, string? current, bool? expected)
    {
        var metadata = new ModAssemblyMetadata { SupportedGameVersion = expression };
        Assert.Equal(expected, metadata.SupportsGameVersion(current));
    }

    [Theory]
    [InlineData("", "", null, true)]
    [InlineData(">=14.2.7", ">=14.2.7", null, false)]
    [InlineData("^14.2.7", ">=14.2.7 <15.0.0", "14.10.0", true)]
    [InlineData("^14.2.7", ">=14.2.7 <15.0.0", "15.0.0", false)]
    [InlineData("~14.2.7", ">=14.2.7 <14.3.0", "14.3.0", false)]
    [InlineData("^0.2.3", ">=0.2.3 <0.3.0", "0.2.9", true)]
    [InlineData("^0.0.3", ">=0.0.3 <0.0.4", "0.0.4", false)]
    [InlineData("14.2.x", ">=14.2.0 <14.3.0", "14.2.9", true)]
    [InlineData("14.*", ">=14.0.0 <15.0.0", "14.0", true)]
    [InlineData("*", ">=0.0.0", "15.0.0-publicbeta.2", false)]
    [InlineData("[14.2.7,15.0)", ">=14.2.7 <15.0.0", "14.2.7", true)]
    [InlineData("(14.2.7, 15]", ">14.2.7 <=15.0.0", "14.2.7", false)]
    [InlineData("(,15.0)", "<15.0.0", "15.0.0", false)]
    [InlineData("[15.0]", "15.0.0", "15.0.0+build.3", true)]
    [InlineData("<=15 >14", ">14.0.0 <=15.0.0", "15.0.0", true)]
    [InlineData("=15+abc", "15.0.0", "15.0.0+xyz", true)]
    [InlineData("15.0.0-publicbeta.2", "15.0.0-publicbeta.2", "15.0.0-PublicBeta.2", false)]
    [InlineData("15.0.0-publicbeta.2", "15.0.0-publicbeta.2", "15.0.0-publicbeta.2", true)]
    [InlineData("^2147483647.0.0", "^2147483647.0.0", "2147483647.0.0", false)]
    [InlineData("[bad", "[bad", "[bad", true)]
    [InlineData("[14,broken)", "[14,broken)", "14.2.9", false)]
    [InlineData(">=15 <14", ">=15 <14", "14.2.9", false)]
    public void StandaloneCalculatesMelonLoaderRanges(string definition, string display, string? current, bool matches)
    {
        var range = new MelonGameVersionRange(definition);
        Assert.Equal(display, range.Display);
        Assert.Equal(matches, range.Matches(current));
    }

    [Fact]
    public void DisabledModRetainsMelonAlternativesAndUsesTheSelectedLoadersComparison()
    {
        using var game = new TestGame();
        game.Write("Mods/user.dll.DISABLED", CreateModAssembly(false, null, false,
            melonVersions: ["[14.2.7,15.0)", "~15.1", "~15.1"]));
        File.Delete(Path.Combine(game.Root, "Mods/user.dll"));
        var entry = Assert.Single(ModCatalog.Read(game.Root));
        Assert.False(entry.Enabled);
        var mod = entry.Metadata;
        Assert.Equal(">=14.2.7 <15.0.0 or >=15.1.0 <15.2.0", mod.SupportedGameVersion);
        Assert.True(mod.SupportsGameVersion("14.3.0"));
        Assert.False(mod.SupportsGameVersion("15.0.0"));
        Assert.True(mod.SupportsGameVersion("15.1.3"));
        Assert.Null(mod.SupportsGameVersion(null));
        Assert.Null(mod.GameVersionSupport("15.1.3", null).Compatible);
        var upstream = mod.GameVersionSupport("15.1.3", MelonVersionCheck.Exact);
        Assert.Equal("[14.2.7,15.0) or ~15.1", upstream.Display);
        Assert.False(upstream.Compatible);
        Assert.Equal(entry, Assert.Single(ModCatalog.Read(game.Root)));
    }

    [Theory]
    [InlineData("15.0.0", "15.0.0", true, true, true, true)]
    [InlineData("^15.0.0", "15.1.4", true, true, true, false)]
    [InlineData("^15.0.0", "15.2.0", true, false, false, false)]
    [InlineData("14.2.7", "15.1.4", false, true, false, false)]
    [InlineData("14.2.7", null, null, null, null, null)]
    public void ADeclarationFromOneSourceCannotMaskAMismatchFromTheOther(string melon, string? version,
        bool? melonMatch, bool? anomalyMatch, bool? standalone, bool? upstream)
    {
        using var stream = new MemoryStream(CreateModAssembly(false, null, true, melonVersions: [melon]));
        var mod = ModAssemblyMetadata.Read(stream);
        var check = mod.GameVersionSupport(version, MelonVersionCheck.SemVer);
        Assert.Equal(melonMatch, check.MelonMatch);
        Assert.Equal(anomalyMatch, check.AnomalyMatch);
        Assert.Equal(standalone, check.Compatible);
        Assert.Equal(upstream, mod.GameVersionSupport(version, MelonVersionCheck.Exact).Compatible);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void EmptyMelonDeclarationOverridesOnlyTheMelonRestrictions(string? universal)
    {
        using var stream = new MemoryStream(CreateModAssembly(false, null, true, melonVersions: ["14.2.7", universal]));
        var mod = ModAssemblyMetadata.Read(stream);
        foreach (var check in Enum.GetValues<MelonVersionCheck>())
        {
            Assert.True(mod.GameVersionSupport("15.1.5", check).Compatible);
            Assert.False(mod.GameVersionSupport("15.2.0", check).Compatible);
        }
    }

    [Fact]
    public void DisabledFilenameRetainsDllExtensionAndRoundTripsTheOriginalBytes()
    {
        using var game = new TestGame();
        game.Write("Mods/user.dll", CreateModAssembly(numeric: false, identifier: null, includeAnomaly: true));
        ModEntry original = ModCatalog.Read(game.Root).Single(e => e.RelativePath == "Mods/user.dll");
        var disabled = ModCatalog.SetEnabled(game.Root, original, false);
        Assert.Equal("Mods/user.dll.DISABLED", disabled.RelativePath);
        Assert.False(File.Exists(Path.Combine(game.Root, original.RelativePath)));
        Assert.Equal(original.Sha256, FileOps.Hash(Path.Combine(game.Root, disabled.RelativePath)));
        Assert.Equal(original.Metadata, disabled.Metadata);
        Assert.Equal(disabled, Assert.Single(ModCatalog.Read(game.Root)));
        var enabled = ModCatalog.SetEnabled(game.Root, disabled, true);
        Assert.Equal(original, enabled);
    }

    [Fact]
    public void AChangedModCannotBeRenamedUsingAStaleSnapshot()
    {
        using var game = new TestGame();
        var original = ModCatalog.Read(game.Root).Single(e => e.RelativePath == "Mods/user.dll");
        game.Write(original.RelativePath, [99]);
        Assert.Throws<IOException>(() => ModCatalog.SetEnabled(game.Root, original, false));
        Assert.Equal(new byte[] { 99 }, File.ReadAllBytes(Path.Combine(game.Root, original.RelativePath)));
        Assert.False(File.Exists(Path.Combine(game.Root, original.RelativePath + ".DISABLED")));
    }

    [Theory]
    [InlineData("user.dll.DISABLED")]
    [InlineData("USER.DLL.disabled")]
    public void ExistingDestinationIsNeverOverwrittenIncludingCaseVariants(string conflictingName)
    {
        using var game = new TestGame();
        var original = ModCatalog.Read(game.Root).Single(e => e.RelativePath == "Mods/user.dll");
        string relative = "Mods/" + conflictingName;
        game.Write(relative, [88]);
        Assert.Throws<IOException>(() => ModCatalog.SetEnabled(game.Root, original, false));
        Assert.Equal(original.Sha256, FileOps.Hash(Path.Combine(game.Root, original.RelativePath)));
        Assert.Equal(new byte[] { 88 }, File.ReadAllBytes(Path.Combine(game.Root, relative)));
    }

    [Theory]
    [InlineData("../outside.dll")]
    [InlineData("MelonLoader/net6/MelonLoader.dll")]
    [InlineData("Mods/assets/dependency.dll")]
    [InlineData("Mods/readme.txt")]
    [InlineData("Plugins/plugin.dll")]
    [InlineData("Plugins/disabled.dll.DISABLED")]
    public void ForgedEntriesCannotRenameDependenciesPluginsOrFilesOutsideMods(string relative)
    {
        using var game = new TestGame();
        var entry = new ModEntry(relative, "forged", true, new string('A', 64));
        Assert.Throws<InvalidDataException>(() => ModCatalog.SetEnabled(game.Root, entry, false));
    }

    [Fact]
    public void CurrentStateRequestDoesNotTouchTheFileTimestamp()
    {
        using var game = new TestGame();
        var entry = ModCatalog.Read(game.Root).First();
        string path = Path.Combine(game.Root, entry.RelativePath);
        DateTime timestamp = File.GetLastWriteTimeUtc(path);
        Assert.Equal(entry, ModCatalog.SetEnabled(game.Root, entry, entry.Enabled));
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public void SymlinkedModCannotExposeOrRenameAnOutsideFile()
    {
        using var game = new TestGame();
        string outside = Path.Combine(game.Root, "outside.dll");
        string link = Path.Combine(game.Root, "Mods/linked.dll");
        File.WriteAllBytes(outside, [1, 2, 3]);
        try { File.CreateSymbolicLink(link, outside); }
        catch (UnauthorizedAccessException) { return; }
        catch (IOException) when (OperatingSystem.IsWindows()) { return; }
        try { Assert.Throws<InvalidDataException>(() => ModCatalog.Read(game.Root)); }
        finally { File.Delete(link); }
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(outside));
    }

    private static byte[] CreateModAssembly(bool numeric, string? identifier, bool includeAnomaly, string? extraDeclaration = null,
        string?[]? melonVersions = null)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("Fixture.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        var assembly = metadata.AddAssembly(metadata.GetOrAddString("Fixture"), new Version(9, 0), default, default, 0, AssemblyHashAlgorithm.None);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

        var system = AddReference("System.Runtime");
        var systemType = metadata.AddTypeReference(system, metadata.GetOrAddString("System"), metadata.GetOrAddString("Type"));
        var melon = AddReference("MelonLoader");
        var melonInfo = metadata.AddTypeReference(melon, metadata.GetOrAddString("MelonLoader"), metadata.GetOrAddString("MelonInfoAttribute"));
        const string modName = "Fixture Mélon";
        if (!numeric)
            AddAttribute(melonInfo, typeof(ModCatalogTests), modName, "1.2.3+build", "Author", null);
        else if (identifier is null)
            AddAttribute(melonInfo, typeof(ModCatalogTests), modName, 1, 2, 3, "Author", null);
        else
            AddAttribute(melonInfo, typeof(ModCatalogTests), modName, 1, 2, 3, identifier, "Author", null);

        if (melonVersions != null)
        {
            var versionAttribute = metadata.AddTypeReference(melon, metadata.GetOrAddString("MelonLoader"),
                metadata.GetOrAddString("MelonGameVersionAttribute"));
            foreach (string? version in melonVersions) AddAttribute(versionAttribute, version);
        }
        if (includeAnomaly)
        {
            var anomaly = AddReference("Anomaly.Client.Api");
            var supportedGameVersion = metadata.AddTypeReference(anomaly, metadata.GetOrAddString("Anomaly.Client.Api.Compatibility"),
                metadata.GetOrAddString("SupportedGameVersionAttribute"));
            AddAttribute(supportedGameVersion, "15.0.0");
            AddAttribute(supportedGameVersion, "15.1.0^");
            AddAttribute(supportedGameVersion, "15.0.0");
            if (extraDeclaration is not null)
                AddAttribute(supportedGameVersion, extraDeclaration);
        }

        var image = new BlobBuilder();
        new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll),
            new MetadataRootBuilder(metadata), new BlobBuilder(), flags: CorFlags.ILOnly).Serialize(image);
        return image.ToArray();

        AssemblyReferenceHandle AddReference(string name) => metadata.AddAssemblyReference(metadata.GetOrAddString(name),
            new Version(6, 0), default, default, 0, default);

        void AddAttribute(TypeReferenceHandle type, params object?[] arguments)
        {
            var signature = new BlobBuilder();
            var value = new BlobBuilder();
            value.WriteUInt16(1);
            new BlobEncoder(signature).MethodSignature(isInstanceMethod: true)
                .Parameters(arguments.Length, result => result.Void(), parameters =>
                {
                    foreach (object? argument in arguments)
                    {
                        var parameter = parameters.AddParameter().Type();
                        switch (argument)
                        {
                            case Type argumentType:
                                parameter.Type(systemType, isValueType: false);
                                value.WriteSerializedString(argumentType.FullName);
                                break;
                            case int number:
                                parameter.Int32();
                                value.WriteInt32(number);
                                break;
                            default:
                                parameter.String();
                                value.WriteSerializedString((string?)argument);
                                break;
                        }
                    }
                });
            value.WriteUInt16(0);
            var constructor = metadata.AddMemberReference(type, metadata.GetOrAddString(".ctor"), metadata.GetOrAddBlob(signature));
            metadata.AddCustomAttribute(assembly, constructor, metadata.GetOrAddBlob(value));
        }
    }
}
