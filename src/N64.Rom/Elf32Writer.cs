using System.Buffers.Binary;

namespace N64.Rom;

/// <summary>One loadable segment: <paramref name="Bytes"/> are copied to <paramref name="Address"/> and the rest of
/// <paramref name="MemorySize"/> is zero-filled.</summary>
public sealed record ElfSegment(uint Address, byte[] Bytes, uint MemorySize, bool Executable, bool Writable)
{
    public uint End => Address + MemorySize;
}

/// <summary>Writes the minimal statically-linked big-endian MIPS ELF32 executable that libdragon's IPL3 loads:
/// program headers only (IPL3 ignores sections), 8-byte-aligned virtual addresses, 2-byte-aligned file offsets.</summary>
public static class Elf32Writer
{
    private const int HeaderSize = 52, ProgramHeaderSize = 32;
    private const ushort EmMips = 8;
    private const uint EfMipsArch3 = 0x20000000, PtLoad = 1, PfX = 1, PfW = 2, PfR = 4;

    public static byte[] Write(uint entry, IReadOnlyList<ElfSegment> segments)
    {
        if (segments.Count == 0)
        {
            throw new ArgumentException("An executable needs at least one segment.");
        }

        var ordered = segments.OrderBy(s => s.Address).ToArray();
        for (int i = 0; i < ordered.Length; i++)
        {
            var segment = ordered[i];
            if (segment.Address % 8 != 0 || segment.MemorySize < segment.Bytes.Length)
            {
                throw new ArgumentException($"Segment at 0x{segment.Address:X8} must be 8-byte aligned and no larger in the file than in memory.");
            }

            if (i > 0 && ordered[i - 1].End > segment.Address)
            {
                throw new ArgumentException($"Segment at 0x{segment.Address:X8} overlaps the previous segment.");
            }
        }

        if (!ordered.Any(s => s.Executable && entry >= s.Address && entry < s.End))
        {
            throw new ArgumentException("The entry point is outside executable memory.");
        }

        int offset = Align(HeaderSize + ProgramHeaderSize * ordered.Length, 16);
        var offsets = new int[ordered.Length];
        for (int i = 0; i < ordered.Length; i++)
        {
            offsets[i] = offset;
            offset = Align(offset + ordered[i].Bytes.Length, 16);
        }

        var image = new byte[offset];
        var span = image.AsSpan();
        span[0] = 0x7F;
        span[1] = (byte)'E';
        span[2] = (byte)'L';
        span[3] = (byte)'F';
        span[4] = 1; // ELFCLASS32
        span[5] = 2; // ELFDATA2MSB
        span[6] = 1; // EV_CURRENT
        BinaryPrimitives.WriteUInt16BigEndian(span[16..], 2); // ET_EXEC
        BinaryPrimitives.WriteUInt16BigEndian(span[18..], EmMips);
        BinaryPrimitives.WriteUInt32BigEndian(span[20..], 1);
        BinaryPrimitives.WriteUInt32BigEndian(span[24..], entry);
        BinaryPrimitives.WriteUInt32BigEndian(span[28..], HeaderSize);
        BinaryPrimitives.WriteUInt32BigEndian(span[32..], 0);
        BinaryPrimitives.WriteUInt32BigEndian(span[36..], EfMipsArch3);
        BinaryPrimitives.WriteUInt16BigEndian(span[40..], HeaderSize);
        BinaryPrimitives.WriteUInt16BigEndian(span[42..], ProgramHeaderSize);
        BinaryPrimitives.WriteUInt16BigEndian(span[44..], (ushort)ordered.Length);
        BinaryPrimitives.WriteUInt16BigEndian(span[46..], 40);
        for (int i = 0; i < ordered.Length; i++)
        {
            var segment = ordered[i];
            var header = span[(HeaderSize + i * ProgramHeaderSize)..];
            BinaryPrimitives.WriteUInt32BigEndian(header, PtLoad);
            BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)offsets[i]);
            BinaryPrimitives.WriteUInt32BigEndian(header[8..], segment.Address);
            BinaryPrimitives.WriteUInt32BigEndian(header[12..], segment.Address);
            BinaryPrimitives.WriteUInt32BigEndian(header[16..], (uint)segment.Bytes.Length);
            BinaryPrimitives.WriteUInt32BigEndian(header[20..], segment.MemorySize);
            BinaryPrimitives.WriteUInt32BigEndian(header[24..], PfR | (segment.Writable ? PfW : 0) | (segment.Executable ? PfX : 0));
            BinaryPrimitives.WriteUInt32BigEndian(header[28..], 16);
            segment.Bytes.CopyTo(span[offsets[i]..]);
        }

        return image;
    }

    private static int Align(int value, int alignment) => (value + alignment - 1) & -alignment;
}
