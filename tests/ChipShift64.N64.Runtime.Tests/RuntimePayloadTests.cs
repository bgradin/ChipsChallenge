using ChipShift64.N64.Runtime;
using N64.Rom;
using N64.Runtime;
using Xunit;

namespace ChipShift64.N64.Runtime.Tests;

public sealed class RuntimePayloadTests
{
    [Fact]
    public void RuntimeImageIsTheOneItsAddressesBelongTo()
    {
        // Bytes checks the embedded image against the SHA-256 recorded beside its addresses.
        byte[] image = RuntimePayload.Bytes;
        Assert.True(image.Length > 0x1000);
        Assert.True(RuntimePayload.LoadAddress + (uint)image.Length <= RuntimePayload.End);
        Assert.All(RuntimePayload.Exports.Values, a => Assert.InRange(a, RuntimePayload.LoadAddress, RuntimePayload.End));
        image[0] ^= 1;
        Assert.NotEqual(image, RuntimePayload.Bytes); // each caller gets its own copy
    }

    [Fact]
    public void ImageDescribesThePayload()
    {
        var image = RuntimePayload.Image;
        Assert.Equal(RuntimePayload.LoadAddress, image.LoadAddress);
        Assert.Equal(RuntimePayload.End, image.End);
        Assert.Equal(RuntimePayload.Bytes, image.Bytes);
        Assert.Equal(RuntimePayload.Exports["__win16_package_bootstrap"], image.Resolve("__win16_package_bootstrap"));
        Assert.Throws<InvalidDataException>(() => image.Resolve("no_such_symbol"));
    }
}

/// <summary>The runtime payload booted with a program whose task image is deliberately empty: the runtime starts,
/// sets up video, the ROM file system and saved profiles, then rejects the program and shows its red error screen.
/// Written to bin/test-temp/n64-runtime-smoke.z64 for manual emulator checks.</summary>
public sealed class RuntimeBootTests
{
    [Fact]
    public void RuntimeSmokeRomBuildsAndValidates()
    {
        byte[] elf = N64Program.BuildElf(RuntimePayload.Image, new byte[92], new byte[16], 512, 352);
        byte[] rom = RomBuilder.Build(new RomHeader("N64 RUNTIME SMOKE", RomSaveType.Sram256K), elf, new RomFileSystem().Add("README", "runtime"u8.ToArray()).Build());
        RomBuilder.Validate(rom);
        string directory = Path.GetFullPath("../../../../../bin/test-temp", AppContext.BaseDirectory);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "n64-runtime-smoke.z64"), rom);
    }
}
