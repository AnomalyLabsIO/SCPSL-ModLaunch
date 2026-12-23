using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using SCPSL.ModLaunch.Core.Provisioning;

namespace SCPSL.ModLaunch.Core;

/// <summary>Recovers a standalone ModPatch installation without executing its DLL.</summary>
internal static class GameAssemblyRecovery
{
    private const string CopyAdvice = "Use Copy game files... with a clean installation.";

    private static string? MatchingInstall(string root, string originalHash)
    {
        var checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return GameCopySource.Find(root, source =>
        {
            if (!checkedPaths.Add(Path.GetFullPath(source))) return false;
            try { return ArtifactCache.Matches(FileOps.SafePath(source, "GameAssembly.dll"), originalHash); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
        });
    }

    internal static byte[] Recover(string root, string path, GameAssemblyPatchRecord record)
    {
        if (MatchingInstall(root, record.BaseDllSha256) is { } source)
        {
            try
            {
                byte[] data = File.ReadAllBytes(FileOps.SafePath(source, "GameAssembly.dll"));
                if (Matches(data)) return data;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }

        // Reverting the last edit can leave only the PE resource. The complete base hash still has to match.
        if (record.ConfiguredWrites.Count != record.ConfiguredPatches.Count)
            throw new InvalidDataException("This ModPatch record lacks the original bytes. " + CopyAdvice);

        try
        {
            byte[] original = RemoveResource(path, record);
            if (Matches(original)) return original;
        }
        catch (Exception ex) when (ex is BadImageFormatException or OverflowException or ArgumentOutOfRangeException)
        {
            throw new InvalidDataException("Invalid GameAssembly image. " + CopyAdvice, ex);
        }
        throw new InvalidDataException("The recovered GameAssembly.dll does not match its original SHA-256. " + CopyAdvice);

        bool Matches(byte[] data) => FileOps.HashEquals(Convert.ToHexString(SHA256.HashData(data)), record.BaseDllSha256);
    }

    // ModPatch's Windows resource writer inserts .rsrc immediately before .reloc
    // (or at the end). Deleting just the JSON leaves a different PE layout. Reverse
    // that insertion, including the moved certificate overlay, entirely in memory.
    private static byte[] RemoveResource(string path, GameAssemblyPatchRecord record)
    {
        using var file = File.OpenRead(path);
        using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
        var headers = pe.PEHeaders;
        var header = headers.PEHeader ?? throw Unsupported();
        var sections = headers.SectionHeaders;
        int count = sections.Length;
        if (count < 2 || header.Magic != PEMagic.PE32Plus || header.FileAlignment <= 0 ||
            header.SectionAlignment <= 0 || header.NumberOfRvaAndSizes < 6) throw Unsupported();
        bool movedRelocations = sections[^1].Name == ".reloc";
        int index = count - (movedRelocations ? 2 : 1);
        var resource = sections[index];
        int start = resource.PointerToRawData;
        int size = resource.SizeOfRawData;
        int optional = headers.PEHeaderStartOffset;
        int directories = optional + 112; // PE32+ data directories
        const int sectionSize = 40;
        int table = optional + headers.CoffHeader.SizeOfOptionalHeader;
        int end = checked(start + size);
        if (resource.Name != ".rsrc" || resource.VirtualAddress != header.ResourceTableDirectory.RelativeVirtualAddress ||
            resource.VirtualSize <= 0 || size <= 0 || start < table + count * sectionSize || end > file.Length)
            throw Unsupported();

        byte[] data = new byte[checked((int)file.Length - size)];
        file.Position = 0;
        int offset = 0;
        while (offset < start)
        {
            int read = file.Read(data, offset, start - offset);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
        file.Position = end;
        using (var tail = new MemoryStream(data, start, data.Length - start, writable: true))
            file.CopyTo(tail);

        foreach (var write in record.ConfiguredWrites) Undo(write.FileOffset, write.After, write.Before);
        foreach (var write in record.VersionWrites) Undo(write.FileOffset, [write.After], [write.Before]);

        int virtualSize = Align(resource.VirtualSize, header.SectionAlignment);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(headers.CoffHeaderStartOffset + 2), checked((ushort)(count - 1)));
        Write(directories + 2 * 8, 0);
        Write(directories + 2 * 8 + 4, 0);
        Write(optional + 56, checked(header.SizeOfImage - virtualSize));
        if (header.CertificateTableDirectory is { Size: > 0 } certificate)
        {
            if (certificate.RelativeVirtualAddress < end ||
                (long)certificate.RelativeVirtualAddress + certificate.Size > file.Length) throw Unsupported();
            Write(directories + 4 * 8, certificate.RelativeVirtualAddress - size);
        }
        int last = table + (count - 1) * sectionSize;
        if (movedRelocations)
        {
            var reloc = sections[^1];
            if (reloc.PointerToRawData != end || reloc.VirtualAddress != checked(resource.VirtualAddress + virtualSize) ||
                header.BaseRelocationTableDirectory.RelativeVirtualAddress != reloc.VirtualAddress) throw Unsupported();
            int previous = last - sectionSize;
            data.AsSpan(last, sectionSize).CopyTo(data.AsSpan(previous));
            Write(previous + 12, resource.VirtualAddress);
            Write(previous + 20, start);
            Write(directories + 5 * 8, resource.VirtualAddress);
        }
        data.AsSpan(last, sectionSize).Clear();

        // The linker counts the aligned virtual size of initialized sections, including
        // zero-filled data. UpdateResource instead sums their on-disk sizes.
        int initialized = sections.Where(s => s.Name != ".rsrc" &&
            s.SectionCharacteristics.HasFlag(SectionCharacteristics.ContainsInitializedData))
            .Sum(s => Align(s.VirtualSize, header.FileAlignment));
        Write(optional + 8, initialized);
        return data;

        void Undo(int at, ReadOnlySpan<byte> after, ReadOnlySpan<byte> before)
        {
            if (at < 0 || at > start - after.Length || before.Length != after.Length ||
                !data.AsSpan(at, after.Length).SequenceEqual(after))
                throw new InvalidDataException("The recorded patch bytes no longer match GameAssembly.dll. " + CopyAdvice);
            before.CopyTo(data.AsSpan(at));
        }

        void Write(int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(at), value);
        static int Align(int value, int alignment) => checked((value + alignment - 1) / alignment * alignment);
        static InvalidDataException Unsupported() => new("Unrecognized ModPatch resource layout. " + CopyAdvice);
    }
}
