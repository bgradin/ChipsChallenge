using System.Security.Cryptography;

namespace N64.Rom;

/// <summary>The vendored libdragon open-source IPL3 (production build r8, signed for CIC-6102). It occupies
/// the ROM from offset 0, including a template header that <see cref="RomBuilder"/> replaces, and boots by
/// scanning the ROM for a 256-byte-aligned ELF whose PT_LOAD segments it copies to RDRAM.</summary>
public static class Ipl3
{
    /// <summary>MD5 published in libdragon's IPL3 ChangeLog for release r8.</summary>
    public const string ReleaseMd5 = "419c213307cdb855934852c67759102b";

    /// <summary>Highest RDRAM the loaded program may occupy: IPL3 reserves the last 64 KiB of RDRAM.</summary>
    public const uint ReservedTopBytes = 64 * 1024;

    private static readonly Lazy<byte[]> _image = new(() =>
    {
        using var stream = typeof(Ipl3).Assembly.GetManifestResourceStream("N64.Rom.ipl3_prod.z64") ?? throw new InvalidOperationException("The IPL3 boot code is missing from this build.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        if (!Convert.ToHexString(MD5.HashData(bytes)).Equals(ReleaseMd5, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The embedded IPL3 boot code does not match libdragon release r8.");
        }

        return bytes;
    });

    /// <summary>A copy of the boot image: a 64-byte template header followed by the IPL3 code.</summary>
    public static byte[] Image => (byte[])_image.Value.Clone();
}
