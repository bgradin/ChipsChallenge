using System.Buffers.Binary;
using N64.CodeGen;
using N64.Rom;
using Xunit;

namespace N64.Tests;

public sealed class RomTests
{
    [Fact]
    public void BootCodeIsTheVerifiedLibdragonRelease()
    {
        byte[] image = Ipl3.Image;
        Assert.Equal(0x80371240u, BinaryPrimitives.ReadUInt32BigEndian(image));
        Assert.True(image.Length > 0x1000, "The production IPL3 is larger than the classic 4 KiB boot area.");
    }

    [Fact]
    public void CheckCodeOfBlankDataFollowsTheAlgorithm()
    {
        // With all-zero data only t1 accumulates: t1 = seed + 0x40000 * seed.
        var rom = new byte[Cic6102.Start + Cic6102.Length];
        var (crc1, crc2) = Cic6102.Compute(rom);
        Assert.Equal(Cic6102.Seed, crc1);
        Assert.Equal(unchecked(Cic6102.Seed * 0x40001u), crc2);
    }

    [Fact]
    public void CheckCodeCoversOnlyTheFirstMegabyteAfterTheBootCode()
    {
        var rom = new byte[2 * RomBuilder.MiB];
        Random.Shared.NextBytes(rom);
        var baseline = Cic6102.Compute(rom);
        rom[0x0FFF] ^= 1;
        rom[0x101000] ^= 1;
        Assert.Equal(baseline, Cic6102.Compute(rom));
        rom[0x1000] ^= 1;
        Assert.NotEqual(baseline, Cic6102.Compute(rom));
    }

    [Fact]
    public void HeaderUsesTheAdvancedHomebrewConvention()
    {
        var rom = new byte[RomHeader.Size];
        new RomHeader("TEST GAME", RomSaveType.Sram256K, ExpansionPakUse.Recommended).WriteTo(rom);
        Assert.Equal("TEST GAME           ", System.Text.Encoding.ASCII.GetString(rom, 0x20, 20));
        Assert.Equal("NEDA", System.Text.Encoding.ASCII.GetString(rom, 0x3B, 4));
        Assert.Equal(0x3A, rom[0x3F]); // SRAM 256K (3<<4) | recommended Expansion Pak (2<<2) | region free (2)
        Assert.Throws<ArgumentException>(() => new RomHeader("THIS TITLE IS TOO LONG", RomSaveType.None).WriteTo(rom));
    }

    [Fact]
    public void ElfHasBigEndianMipsProgramHeaders()
    {
        byte[] code = [0x03, 0xE0, 0x00, 0x08, 0, 0, 0, 0];
        byte[] elf = Elf32Writer.Write(0x80000400, [new(0x80000400, code, 0x100, true, false), new(0x80010000, [1, 2, 3], 8, false, true)]);
        Assert.Equal("\u007fELF"u8.ToArray(), elf[..4]);
        Assert.Equal(2, elf[5]);
        Assert.Equal(8, BinaryPrimitives.ReadUInt16BigEndian(elf.AsSpan(18)));
        Assert.Equal(0x80000400u, BinaryPrimitives.ReadUInt32BigEndian(elf.AsSpan(24)));
        Assert.Equal(2, BinaryPrimitives.ReadUInt16BigEndian(elf.AsSpan(44)));
        uint offset = BinaryPrimitives.ReadUInt32BigEndian(elf.AsSpan(52 + 4));
        Assert.Equal(0u, offset % 2);
        Assert.Equal(code, elf.AsSpan((int)offset, code.Length).ToArray());
        Assert.Equal(0x100u, BinaryPrimitives.ReadUInt32BigEndian(elf.AsSpan(52 + 20)));
    }

    [Fact]
    public void ElfRejectsOverlapsMisalignmentAndStrayEntries()
    {
        Assert.Throws<ArgumentException>(() => Elf32Writer.Write(0x80000400, [new(0x80000402, [0], 8, true, false)]));
        Assert.Throws<ArgumentException>(() => Elf32Writer.Write(0x80000400, [new(0x80000400, [0], 16, true, false), new(0x80000408, [0], 8, false, true)]));
        Assert.Throws<ArgumentException>(() => Elf32Writer.Write(0x80001000, [new(0x80000400, [0], 16, true, false)]));
    }

    [Fact]
    public void FileSystemRoundTripsAlignedFiles()
    {
        var fs = new RomFileSystem().Add("chips.dat", [1, 2, 3]).Add("Sound/Pop2.pcm", new byte[33]);
        byte[] image = fs.Build();
        var read = RomFileSystem.Read(image);
        Assert.Equal(["CHIPS.DAT", "SOUND/POP2.PCM"], read.Files.Select(f => f.Name));
        Assert.Equal(new byte[] { 1, 2, 3 }, read.Files[0].Bytes);
        Assert.Equal(33, read.Files[1].Bytes.Length);
        Assert.All(Enumerable.Range(0, 2), i => Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian(image.AsSpan(12 + i * 40 + 32)) % 16));
        Assert.Throws<ArgumentException>(() => fs.Add("CHIPS.DAT", []));
    }

    [Fact]
    public void BuiltRomValidatesAndPlacesTheElfWhereBootCodeLooks()
    {
        byte[] rom = HelloRom.Build();
        RomBuilder.Validate(rom);
        Assert.Equal(0, RomBuilder.ElfOffset % 256);
        Assert.True(RomBuilder.ElfOffset >= Ipl3.Image.Length);
        uint fsOffset = BinaryPrimitives.ReadUInt32BigEndian(rom.AsSpan(RomHeader.FileSystemOffsetField));
        Assert.Equal(0u, fsOffset % 16);
        rom[0x2000] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => RomBuilder.Validate(rom));
    }

    /// <summary>Writes the HAL smoke-test ROM to bin/test-temp so it can be booted in an emulator by hand.</summary>
    [Fact]
    public void HelloRomIsWrittenForManualBootChecks()
    {
        string directory = Path.GetFullPath("../../../../../bin/test-temp", AppContext.BaseDirectory);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "n64-hello.z64"), HelloRom.Build());
    }
}

/// <summary>A minimal program assembled directly (no C toolchain): it programs the VI for 320×240 RGBA5551 NTSC
/// and fills the framebuffer with horizontal colour bands, proving the header → IPL3 → ELF → entry chain.</summary>
internal static class HelloRom
{
    public static byte[] Build()
    {
        const uint entry = 0x80000400, framebuffer = 0x00100000;
        var a = new MipsAssembler();
        a.Li(Reg.T0, 0xA4400000);
        uint[] vi =
        [
            0x0000320E, framebuffer, 320, 2, 0, 0x03E52239, 0x0000020D, 0x00000C15,
            0x0C150C15, 0x006C02EC, 0x002501FF, 0x000E0204, 0x00000200, 0x00000400
        ];
        for (int i = 0; i < vi.Length; i++)
        {
            a.Li(Reg.T1, vi[i]);
            a.Sw(Reg.T1, i * 4, Reg.T0);
        }

        // t2 = pixel pointer (uncached), t3 = end, t4 = colour pair; colour changes every 40 rows.
        a.Li(Reg.T2, 0xA0000000 | framebuffer);
        a.Li(Reg.T5, 0);
        uint[] colours = [0xF801F801, 0x07C107C1, 0x003F003F, 0xFFFFFFFF, 0xFFC1FFC1, 0xF83FF83F];
        foreach (uint colour in colours)
        {
            var loop = a.NewLabel();
            a.Li(Reg.T4, colour);
            a.Li(Reg.T3, 40 * 320 * 2);
            a.Addu(Reg.T3, Reg.T3, Reg.T2);
            a.Bind(loop);
            a.Sw(Reg.T4, 0, Reg.T2);
            a.Bne(Reg.T2, Reg.T3, loop, () => a.Addiu(Reg.T2, Reg.T2, 4));
        }

        var halt = a.NewLabel();
        a.Bind(halt);
        a.B(halt);
        byte[] code = a.ToArray();
        byte[] elf = Elf32Writer.Write(entry, [new(entry, code, (uint)code.Length, true, false)]);
        return RomBuilder.Build(new RomHeader("CHIPSHIFT64 HELLO", RomSaveType.None), elf, new RomFileSystem().Add("README", "hello"u8.ToArray()).Build());
    }
}
