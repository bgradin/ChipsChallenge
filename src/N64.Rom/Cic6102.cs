using System.Buffers.Binary;
using System.Numerics;

namespace N64.Rom;

/// <summary>The CIC-6102 check code over ROM bytes 0x1000–0x100FFF, stored at header offset 0x10.</summary>
public static class Cic6102
{
    public const uint Seed = 0xF8CA4DDC;
    public const int Start = 0x1000;
    public const int Length = 0x100000;

    public static (uint Crc1, uint Crc2) Compute(ReadOnlySpan<byte> rom)
    {
        if (rom.Length < Start + Length)
        {
            throw new ArgumentException("A ROM must hold at least 0x101000 bytes for its check code.");
        }

        uint t1 = Seed, t2 = Seed, t3 = Seed, t4 = Seed, t5 = Seed, t6 = Seed;
        for (int i = Start; i < Start + Length; i += 4)
        {
            uint d = BinaryPrimitives.ReadUInt32BigEndian(rom[i..]);
            if (t6 + d < t6)
            {
                t4++;
            }

            t6 += d;
            t3 ^= d;
            uint r = BitOperations.RotateLeft(d, (int)(d & 0x1F));
            t5 += r;
            t2 = t2 > d ? t2 ^ r : t2 ^ t6 ^ d;
            t1 += t5 ^ d;
        }

        return (t6 ^ t4 ^ t3, t5 ^ t2 ^ t1);
    }

    public static void Write(Span<byte> rom)
    {
        var (crc1, crc2) = Compute(rom);
        BinaryPrimitives.WriteUInt32BigEndian(rom[0x10..], crc1);
        BinaryPrimitives.WriteUInt32BigEndian(rom[0x14..], crc2);
    }
}
