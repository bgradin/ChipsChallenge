using System.Buffers.Binary;

namespace N64.Rom;

/// <summary>Assembles a bootable cartridge image:
/// <code>
/// 0x0000  header (RomHeader; 0x18 = ROM offset of the file system)
/// 0x0040  libdragon IPL3
/// ELF     256-byte aligned, found and loaded by IPL3
/// FS      16-byte aligned RomFileSystem
/// </code>
/// padded with 0xFF to a whole number of MiB (at least 2 MiB, so the CIC-6102 check code covers real bytes),
/// with the check code written last.</summary>
public static class RomBuilder
{
    public const int MiB = 1024 * 1024;

    public static byte[] Build(RomHeader header, byte[] elf, byte[] fileSystem)
    {
        byte[] boot = Ipl3.Image;
        int elfOffset = Align(boot.Length, 256);
        int fileSystemOffset = Align(elfOffset + elf.Length, 16);
        long used = (long)fileSystemOffset + fileSystem.Length;
        long size = Math.Max(2 * MiB, (used + MiB - 1) / MiB * MiB);
        if (size > 64 * MiB)
        {
            throw new InvalidDataException("The ROM would exceed 64 MiB, the largest cartridge address space.");
        }

        var rom = new byte[size];
        rom.AsSpan().Fill(0xFF);
        boot.CopyTo(rom, 0);
        header.WriteTo(rom);
        BinaryPrimitives.WriteUInt32BigEndian(rom.AsSpan(RomHeader.FileSystemOffsetField), (uint)fileSystemOffset);
        BinaryPrimitives.WriteUInt32BigEndian(rom.AsSpan(RomHeader.FileSystemOffsetField + 4), (uint)fileSystem.Length);
        rom.AsSpan(boot.Length, elfOffset - boot.Length).Clear();
        elf.CopyTo(rom, elfOffset);
        fileSystem.CopyTo(rom, fileSystemOffset);
        Cic6102.Write(rom);
        return rom;
    }

    /// <summary>Checks the structure of a built ROM: header magic, check code, and an ELF where IPL3 will find it.</summary>
    public static void Validate(ReadOnlySpan<byte> rom)
    {
        if (rom.Length < 2 * MiB || rom.Length % MiB != 0 || BinaryPrimitives.ReadUInt32BigEndian(rom) != RomHeader.PiDomain1Config)
        {
            throw new InvalidDataException("Output is not a big-endian (.z64) Nintendo 64 ROM.");
        }

        var (crc1, crc2) = Cic6102.Compute(rom);
        if (BinaryPrimitives.ReadUInt32BigEndian(rom[0x10..]) != crc1 || BinaryPrimitives.ReadUInt32BigEndian(rom[0x14..]) != crc2)
        {
            throw new InvalidDataException("ROM check code does not match its contents.");
        }

        int elfOffset = Align(Ipl3.Image.Length, 256);
        if (!rom.Slice(elfOffset, 4).SequenceEqual("\u007fELF"u8))
        {
            throw new InvalidDataException("ROM has no executable where the boot code expects one.");
        }

        uint fileSystemOffset = BinaryPrimitives.ReadUInt32BigEndian(rom[RomHeader.FileSystemOffsetField..]);
        uint fileSystemLength = BinaryPrimitives.ReadUInt32BigEndian(rom[(RomHeader.FileSystemOffsetField + 4)..]);
        if ((long)fileSystemOffset + fileSystemLength > rom.Length)
        {
            throw new InvalidDataException("ROM file system lies outside the ROM.");
        }

        RomFileSystem.Read(rom.Slice((int)fileSystemOffset, (int)fileSystemLength));
    }

    public static int ElfOffset => Align(Ipl3.Image.Length, 256);

    private static int Align(int value, int alignment) => (value + alignment - 1) & -alignment;
}
