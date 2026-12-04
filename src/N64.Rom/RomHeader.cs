using System.Buffers.Binary;
using System.Text;

namespace N64.Rom;

public enum RomSaveType : byte
{
    None = 0,
    Eeprom4K = 1,
    Eeprom16K = 2,
    Sram256K = 3,
    Sram768K = 4,
    FlashRam = 5,
    Sram1M = 6
}

public enum ExpansionPakUse : byte
{
    Unspecified = 0,
    Unused = 1,
    Recommended = 2,
    Required = 3
}

/// <summary>The 64-byte cartridge header, using the "Advanced Homebrew ROM Header" convention
/// (n64brew.dev/wiki/ROM_Header) so emulators and flash carts pick the save type without a game database.</summary>
public sealed record RomHeader(string Title, RomSaveType SaveType, ExpansionPakUse ExpansionPak = ExpansionPakUse.Unspecified, bool RegionFree = true, byte Version = 0)
{
    public const int Size = 0x40;
    public const uint PiDomain1Config = 0x80371240;

    /// <summary>Header offset where <see cref="RomBuilder"/> records the ROM offset of the <see cref="RomFileSystem"/>
    /// (in the 8 reserved bytes after the check code; the runtime reads it back over the PI bus).</summary>
    public const int FileSystemOffsetField = 0x18;

    public void WriteTo(Span<byte> rom)
    {
        if (Title.Length > 20 || Title.Any(c => c is < ' ' or > '~'))
        {
            throw new ArgumentException("ROM titles are at most 20 printable ASCII characters.");
        }

        var header = rom[..Size];
        header.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(header, PiDomain1Config);
        BinaryPrimitives.WriteUInt32BigEndian(header[0x04..], 0x0000000F);
        // Boot address and libultra version are informational for libdragon's IPL3, which boots from the ELF.
        BinaryPrimitives.WriteUInt32BigEndian(header[0x08..], 0x80000400);
        BinaryPrimitives.WriteUInt32BigEndian(header[0x0C..], 0x0000144C);
        Encoding.ASCII.GetBytes(Title.PadRight(20), header[0x20..0x34]);
        // 0x34-0x37: controller types; 0 = no information (emulator defaults).
        header[0x3B] = (byte)'N';
        header[0x3C] = (byte)'E';
        header[0x3D] = (byte)'D';
        header[0x3E] = (byte)'A';
        header[0x3F] = (byte)(((byte)SaveType << 4) | ((byte)ExpansionPak << 2) | (RegionFree ? 2 : 0));
    }
}
