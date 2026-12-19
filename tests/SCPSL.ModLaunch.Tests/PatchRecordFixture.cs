using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SCPSL.ModLaunch.Core.Provisioning;

namespace SCPSL.ModLaunch.Tests;

internal static class PatchRecordFixture
{
    // A reproducible pair of PE images, with configured and version edits in the DOS stub.
    internal static (byte[] Original, byte[] Patched) Standalone(bool ranges = true, bool relocations = false)
    {
        byte[] original = Image(null);
        var record = Record(PersistentTools.Hash(original), "3.2.0", new string('c', 64), "14.2.7");
        if (ranges)
        {
            var writes = record["patches"]![0]!["writes"]!.AsArray();
            writes[0] = new JsonObject { ["patchMethodIndex"] = 0, ["fileOffset"] = 40,
                ["beforeHex"] = Convert.ToHexString(original, 40, 2), ["afterHex"] = "aabb" };
            writes.Add(new JsonObject { ["source"] = "buildTypeOverride", ["fileOffset"] = 46,
                ["beforeHex"] = original[46].ToString("x2"), ["afterHex"] = "31" });
            writes.Add(new JsonObject { ["source"] = "gameVersionEdit", ["fileOffset"] = 48,
                ["beforeHex"] = original[48].ToString("x2"), ["afterHex"] = "23" });
        }
        byte[] patched = Image(record.ToJsonString());
        patched[40] = 0xaa;
        patched[41] = 0xbb;
        if (ranges) { patched[46] = 0x31; patched[48] = 0x23; }
        return (original, patched);

        byte[] Image(string? json)
        {
            byte[] data = Create(json);
            using var reader = new PEReader(new MemoryStream(data));
            var headers = reader.PEHeaders;
            data.AsSpan(headers.CoffHeaderStartOffset + 4, 4).Clear();
            if (!relocations) return data;

            // Model the game's last .reloc section and a certificate overlay. The
            // resource section in the patched image shifts both file and RVA offsets.
            var pe = headers.PEHeader!;
            int optional = headers.PEHeaderStartOffset;
            int count = headers.SectionHeaders.Length;
            int table = optional + headers.CoffHeader.SizeOfOptionalHeader;
            int raw = data.Length;
            int overlay = raw + pe.FileAlignment;
            Array.Resize(ref data, overlay + 16);
            using var writer = new BinaryWriter(new MemoryStream(data));
            writer.BaseStream.Position = headers.CoffHeaderStartOffset + 2;
            writer.Write((ushort)(count + 1));
            writer.BaseStream.Position = optional + 8;
            writer.Write(pe.SizeOfInitializedData + pe.FileAlignment);
            writer.BaseStream.Position = optional + 56;
            writer.Write(pe.SizeOfImage + pe.SectionAlignment);
            writer.BaseStream.Position = optional + 112 + 4 * 8;
            writer.Write(overlay);
            writer.Write(16);
            writer.Write(pe.SizeOfImage);
            writer.Write(8);
            writer.BaseStream.Position = table + count * 40;
            writer.Write(".reloc\0\0"u8);
            writer.Write(8);
            writer.Write(pe.SizeOfImage);
            writer.Write(pe.FileAlignment);
            writer.Write(raw);
            writer.BaseStream.Position += 12;
            writer.Write((uint)(SectionCharacteristics.ContainsInitializedData | SectionCharacteristics.MemRead));
            writer.BaseStream.Position = raw;
            writer.Write(0x12345678);
            writer.BaseStream.Position = overlay;
            writer.Write("fixture-overlay!"u8);
            return data;
        }
    }

    internal static JsonObject Record(string baselineSha256, string modPatchVersion, string patchInfoSha256,
        string gameVersion = "15.0.0") => JsonSerializer.SerializeToNode(new
        {
            schemaVersion = 1, baseDllSha256 = baselineSha256, modPatchVersion, patchInfoSha256, profile = "Fixture profile",
            gameVersion, gameBuildType = "Release", unityVersion = "6000.4.11f1", metadataVersion = 39,
            patches = new[] { new { method = "Fixture$$Run", writes = new[] { new { patchMethodIndex = 0 } } } }
        })!.AsObject();

    internal static byte[] Create(string? json, bool player = false)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("GameAssembly.dll"), metadata.GetOrAddGuid(new Guid(1, 0, 0, new byte[8])),
            default, default);
        metadata.AddAssembly(metadata.GetOrAddString("Fixture"), new Version(1, 0), default, default, 0, AssemblyHashAlgorithm.None);
        var image = new BlobBuilder();
        new ManagedPEBuilder(new PEHeaderBuilder(machine: Machine.Amd64,
            subsystem: player ? Subsystem.WindowsGui : Subsystem.WindowsCui,
            imageCharacteristics: player ? Characteristics.ExecutableImage : Characteristics.ExecutableImage | Characteristics.Dll),
            new MetadataRootBuilder(metadata), new BlobBuilder(),
            nativeResources: json == null ? null : new Resource(Encoding.UTF8.GetBytes(json)), flags: CorFlags.ILOnly).Serialize(image);
        return image.ToArray();
    }

    private sealed class Resource(byte[] payload) : ResourceSectionBuilder
    {
        protected override void Serialize(BlobBuilder builder, SectionLocation location)
        {
            const uint directory = 0x80000000;
            const uint typeOffset = 24;
            const uint nameDirectoryOffset = 48;
            const uint dataEntryOffset = 72;
            const uint nameOffset = 88;
            const string name = "SCPSL_MODPATCH";
            int payloadOffset = ((int)nameOffset + 2 + name.Length * 2 + 3) & ~3;

            Directory(0, 1);
            builder.WriteUInt32(10);
            builder.WriteUInt32(typeOffset | directory);
            Directory(1, 0);
            builder.WriteUInt32(nameOffset | directory);
            builder.WriteUInt32(nameDirectoryOffset | directory);
            Directory(0, 1);
            builder.WriteUInt32(0);
            builder.WriteUInt32(dataEntryOffset);
            builder.WriteInt32(location.RelativeVirtualAddress + payloadOffset);
            builder.WriteInt32(payload.Length);
            builder.WriteInt32(0);
            builder.WriteInt32(0);
            builder.WriteUInt16((ushort)name.Length);
            builder.WriteBytes(Encoding.Unicode.GetBytes(name));
            builder.Align(4);
            builder.WriteBytes(payload);

            void Directory(ushort nameCount, ushort idCount)
            {
                builder.WriteBytes(0, 12);
                builder.WriteUInt16(nameCount);
                builder.WriteUInt16(idCount);
            }
        }
    }
}
