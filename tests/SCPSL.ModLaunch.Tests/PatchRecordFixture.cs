using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SCPSL.ModLaunch.Tests;

internal static class PatchRecordFixture
{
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
