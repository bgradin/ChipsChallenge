using System.Buffers.Binary;
using System.Text;

namespace N64.Rom;

/// <summary>A read-only file table in cartridge ROM, read by the runtime over the PI bus.
/// Layout (big-endian): "N64F", u32 version, u32 count, then count × (32-byte NUL-padded ASCII name, u32 offset
/// relative to the table start, u32 size), then file data. Each file starts on a 16-byte boundary so it can be
/// DMA'd directly (PI DMA needs 2-byte-aligned ROM addresses and 8-byte-aligned RDRAM addresses).</summary>
public sealed class RomFileSystem
{
    public const uint Magic = 0x4E363446; // "N64F"
    public const uint Version = 1;
    public const int NameLength = 32;
    private const int EntrySize = NameLength + 8;
    private readonly List<(string Name, byte[] Bytes)> _files = [];

    public IReadOnlyList<(string Name, byte[] Bytes)> Files => _files;

    /// <summary>Adds a file. Names are case-insensitive and stored upper-case; '/' separates folders.</summary>
    public RomFileSystem Add(string name, byte[] bytes)
    {
        string normalized = name.Replace('\\', '/').ToUpperInvariant();
        if (normalized.Length is 0 or >= NameLength || normalized.Any(c => c is < ' ' or > '~'))
        {
            throw new ArgumentException($"ROM file names are 1–{NameLength - 1} printable ASCII characters: {name}");
        }

        if (_files.Any(f => f.Name == normalized))
        {
            throw new ArgumentException($"Duplicate ROM file: {name}");
        }

        _files.Add((normalized, bytes));
        return this;
    }

    public byte[] Build()
    {
        int offset = Align(12 + EntrySize * _files.Count);
        var offsets = new int[_files.Count];
        for (int i = 0; i < _files.Count; i++)
        {
            offsets[i] = offset;
            offset = Align(offset + _files[i].Bytes.Length);
        }

        var image = new byte[offset];
        var span = image.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(span, Magic);
        BinaryPrimitives.WriteUInt32BigEndian(span[4..], Version);
        BinaryPrimitives.WriteUInt32BigEndian(span[8..], (uint)_files.Count);
        for (int i = 0; i < _files.Count; i++)
        {
            var entry = span[(12 + i * EntrySize)..];
            Encoding.ASCII.GetBytes(_files[i].Name, entry);
            BinaryPrimitives.WriteUInt32BigEndian(entry[NameLength..], (uint)offsets[i]);
            BinaryPrimitives.WriteUInt32BigEndian(entry[(NameLength + 4)..], (uint)_files[i].Bytes.Length);
            _files[i].Bytes.CopyTo(span[offsets[i]..]);
        }

        return image;
    }

    /// <summary>Reads a table written by <see cref="Build"/> (used for validation and tests).</summary>
    public static RomFileSystem Read(ReadOnlySpan<byte> image)
    {
        if (image.Length < 12 || BinaryPrimitives.ReadUInt32BigEndian(image) != Magic || BinaryPrimitives.ReadUInt32BigEndian(image[4..]) != Version)
        {
            throw new InvalidDataException("Not a ROM file system image.");
        }

        var result = new RomFileSystem();
        uint count = BinaryPrimitives.ReadUInt32BigEndian(image[8..]);
        for (int i = 0; i < count; i++)
        {
            var entry = image[(12 + i * EntrySize)..];
            string name = Encoding.ASCII.GetString(entry[..NameLength]).TrimEnd('\0');
            int offset = checked((int)BinaryPrimitives.ReadUInt32BigEndian(entry[NameLength..]));
            int size = checked((int)BinaryPrimitives.ReadUInt32BigEndian(entry[(NameLength + 4)..]));
            result.Add(name, image.Slice(offset, size).ToArray());
        }

        return result;
    }

    private static int Align(int value) => (value + 15) & ~15;
}
