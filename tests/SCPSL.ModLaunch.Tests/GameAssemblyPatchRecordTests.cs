using System.Text.Json.Nodes;
using SCPSL.ModLaunch.Core;
using Xunit;

namespace SCPSL.ModLaunch.Tests;

public sealed class GameAssemblyPatchRecordTests
{
    private static string BaselineHash => new('a', 64);
    private static string DefinitionHash => new('b', 64);

    [Fact]
    public void ReadsAnUnstampedPeAsAbsent()
    {
        using var game = new TestGame();
        game.Write("GameAssembly.dll", PatchRecordFixture.Create(null));
        Assert.Null(GameAssemblyPatchRecord.Read(Path.Combine(game.Root, "GameAssembly.dll")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfiguredRangesVerifyAllPatchedBytesIncludingPadding(bool? legacyVerified)
    {
        using var game = new TestGame();
        var payload = RecordWithConfiguredRange();
        if (legacyVerified is bool verified) payload["patches"]![0]!["writes"]![0]!["verified"] = verified;
        byte[] image = PatchRecordFixture.Create(payload.ToJsonString());
        image[32] = 0x2b;
        new byte[] { 0xc3, 0x90, 0x90 }.CopyTo(image, 48);
        game.Write("GameAssembly.dll", image);
        string path = Path.Combine(game.Root, "GameAssembly.dll");

        var record = Assert.IsType<GameAssemblyPatchRecord>(GameAssemblyPatchRecord.Read(path));
        var write = Assert.Single(record.ConfiguredWrites);
        Assert.Equal(0, write.PatchMethodIndex);
        Assert.Equal(48, write.FileOffset);
        Assert.Equal(new byte[] { 0xaa, 0xbb, 0xcc }, write.Before);
        Assert.Equal(new byte[] { 0xc3, 0x90, 0x90 }, write.After);
        Assert.Equal("Fixture$$Run", record.ConfiguredPatches[write.PatchMethodIndex]);

        image[50] = 0xcc;
        game.Write("GameAssembly.dll", image);
        Assert.Throws<InvalidDataException>(() => GameAssemblyPatchRecord.Read(path));
    }

    [Theory]
    [InlineData("missing-offset")]
    [InlineData("missing-before")]
    [InlineData("missing-after")]
    [InlineData("null-before")]
    [InlineData("empty-hex")]
    [InlineData("odd-hex")]
    [InlineData("invalid-hex")]
    [InlineData("different-lengths")]
    [InlineData("negative-offset")]
    [InlineData("outside-file")]
    [InlineData("overlap-configured")]
    [InlineData("overlap-version")]
    public void ConfiguredRangesRejectIncompleteMalformedOrOverlappingWrites(string condition)
    {
        using var game = new TestGame();
        var payload = RecordWithConfiguredRange();
        var writes = payload["patches"]![0]!["writes"]!.AsArray();
        var write = writes[0]!.AsObject();
        switch (condition)
        {
            case "missing-offset": write.Remove("fileOffset"); break;
            case "missing-before": write.Remove("beforeHex"); break;
            case "missing-after": write.Remove("afterHex"); break;
            case "null-before": write["beforeHex"] = null; break;
            case "empty-hex": write["beforeHex"] = ""; break;
            case "odd-hex": write["afterHex"] = "c3909"; break;
            case "invalid-hex": write["beforeHex"] = "xxxxxx"; break;
            case "different-lengths": write["beforeHex"] = "aabb"; break;
            case "negative-offset": write["fileOffset"] = -1; break;
            case "outside-file": write["fileOffset"] = int.MaxValue; break;
            case "overlap-configured":
                writes.Add(JsonNode.Parse("""{"patchMethodIndex":1,"fileOffset":49,"beforeHex":"bbcc","afterHex":"9090"}"""));
                break;
            case "overlap-version": payload["patches"]![1]!["writes"]![0]!["fileOffset"] = 49; break;
        }
        byte[] image = PatchRecordFixture.Create(payload.ToJsonString());
        image[32] = 0x2b;
        new byte[] { 0xc3, 0x90, 0x90 }.CopyTo(image, 48);
        game.Write("GameAssembly.dll", image);
        Assert.Throws<InvalidDataException>(() => GameAssemblyPatchRecord.Read(Path.Combine(game.Root, "GameAssembly.dll")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public void ValidRecordVerifiesActualWritesRegardlessOfTheLegacyMarker(bool? legacyVerified)
    {
        using var game = new TestGame();
        var payload = RecordWithVersionWrite();
        if (legacyVerified is bool verified)
        {
            foreach (var group in payload["patches"]!.AsArray())
                foreach (var entry in group!["writes"]!.AsArray())
                    entry!["verified"] = verified;
        }
        byte[] image = PatchRecordFixture.Create(payload.ToJsonString());
        image[32] = 0x2b;
        game.Write("GameAssembly.dll", image);
        string path = Path.Combine(game.Root, "GameAssembly.dll");

        var record = Assert.IsType<GameAssemblyPatchRecord>(GameAssemblyPatchRecord.Read(path));
        Assert.Equal(BaselineHash, record.BaseDllSha256);
        Assert.Equal("3.0.0+fixture", record.ModPatchVersion);
        Assert.Equal(DefinitionHash, record.PatchInfoSha256);
        Assert.Equal("Fixture$$Run", record.ConfiguredPatches[0]);
        Assert.Empty(record.ConfiguredWrites);
        Assert.Equal(new GameAssemblyPatchRecord.VersionWrite("Fixture$$Version", "buildTypeOverride", 32, 0x1a, 0x2b),
            Assert.Single(record.VersionWrites));

        image[32] = 0x1a;
        game.Write("GameAssembly.dll", image);
        Assert.Throws<InvalidDataException>(() => GameAssemblyPatchRecord.Read(path));
    }

    [Theory]
    [InlineData("invalid-json")]
    [InlineData("unsupported-schema")]
    [InlineData("invalid-baseline")]
    [InlineData("missing-hash")]
    [InlineData("duplicate-index")]
    [InlineData("invalid-range")]
    [InlineData("invalid-hex")]
    public void MalformedOrUnsupportedRecordsAreDistinctFromAnAbsentResource(string condition)
    {
        using var game = new TestGame();
        var payload = RecordWithVersionWrite();
        var groups = payload["patches"]!.AsArray();
        var configured = groups[0]!["writes"]!.AsArray();
        var write = groups[1]!["writes"]![0]!;
        switch (condition)
        {
            case "unsupported-schema": payload["schemaVersion"] = 2; break;
            case "invalid-baseline": payload["baseDllSha256"] = new string('z', 64); break;
            case "missing-hash": payload.Remove("patchInfoSha256"); break;
            case "duplicate-index": configured.Add(JsonNode.Parse(configured[0]!.ToJsonString())); break;
            case "invalid-range": write["fileOffset"] = int.MaxValue; break;
            case "invalid-hex": write["afterHex"] = "xx"; break;
        }
        byte[] image = PatchRecordFixture.Create(condition == "invalid-json" ? "{" : payload.ToJsonString());
        image[32] = 0x2b;
        game.Write("GameAssembly.dll", image);
        Assert.Throws<InvalidDataException>(() => GameAssemblyPatchRecord.Read(Path.Combine(game.Root, "GameAssembly.dll")));
    }

    private static JsonObject RecordWithVersionWrite()
    {
        var payload = PatchRecordFixture.Record(BaselineHash, "3.0.0+fixture", DefinitionHash);
        payload["patches"]!.AsArray().Add(JsonNode.Parse("""
            {"method":"Fixture$$Version","writes":[{"source":"buildTypeOverride","fileOffset":32,
            "beforeHex":"1a","afterHex":"2b"}]}
            """));
        return payload;
    }

    private static JsonObject RecordWithConfiguredRange()
    {
        var payload = RecordWithVersionWrite();
        var write = payload["patches"]![0]!["writes"]![0]!;
        write["fileOffset"] = 48;
        write["beforeHex"] = "aabbcc";
        write["afterHex"] = "c39090";
        return payload;
    }
}
