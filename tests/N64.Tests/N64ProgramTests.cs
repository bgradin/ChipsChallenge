using System.Buffers.Binary;
using N64.Runtime;
using Xunit;

namespace N64.Tests;

/// <summary>Placement of a program after a runtime image (the boot record main.c reads), with a stand-in image.</summary>
public sealed class N64ProgramTests
{
    private static readonly N64RuntimeImage Runtime = new(0x80000400, 0x80010000, new byte[0x100], new Dictionary<string, uint>());

    [Fact]
    public void BootRecordFollowsTheRuntimeAndDescribesDataAndCode()
    {
        byte[] data = [1, 2, 3], code = new byte[20];
        uint linkedAt = 0;
        byte[] elf = N64Program.BuildElf(Runtime, data, code, 320, 240, link: (_, address) => linkedAt = address);

        int at = Find(elf, "N64B"u8);
        var record = elf.AsSpan(at, N64Program.BootRecordSize);
        uint dataAddress = BinaryPrimitives.ReadUInt32BigEndian(record[8..]);
        uint codeAddress = BinaryPrimitives.ReadUInt32BigEndian(record[16..]);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(record[4..]));
        Assert.Equal(Runtime.End + N64Program.BootRecordSize, dataAddress);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(record[12..]));
        Assert.Equal(dataAddress + 16, codeAddress);
        Assert.Equal(codeAddress, linkedAt);
        Assert.Equal(20u, BinaryPrimitives.ReadUInt32BigEndian(record[20..]));
        Assert.Equal(codeAddress + 32, BinaryPrimitives.ReadUInt32BigEndian(record[24..]));
        Assert.Equal(320, BinaryPrimitives.ReadUInt16BigEndian(record[28..]));
        Assert.Equal(240, BinaryPrimitives.ReadUInt16BigEndian(record[30..]));
        Assert.Equal(data, elf.AsSpan(at + (int)(dataAddress - Runtime.End), 3).ToArray());
    }

    [Fact]
    public void ProgramsThatDoNotFitInFourMegabytesAreRefused()
    {
        Assert.Throws<InvalidDataException>(() => N64Program.BuildElf(Runtime, new byte[92], new byte[3 * 1024 * 1024], 512, 352));
    }

    private static int Find(byte[] haystack, ReadOnlySpan<byte> needle)
    {
        int at = haystack.AsSpan().IndexOf(needle);
        Assert.True(at >= 0, "No boot record in the ELF.");
        return at;
    }
}
