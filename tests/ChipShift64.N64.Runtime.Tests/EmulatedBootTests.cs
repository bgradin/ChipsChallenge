using Xunit;
using ChipShift64.N64.Runtime;
using N64.Rom;
using N64.Runtime;
using N64.TestSupport;

namespace ChipShift64.N64.Runtime.Tests;

/// <summary>Runs ROMs in the headless emulator (tests/N64.TestSupport).</summary>
public sealed class EmulatedBootTests
{
    [Fact]
    public void RuntimeBootsAndRejectsAnEmptyProgram()
    {
        byte[] elf = N64Program.BuildElf(RuntimePayload.Image, new byte[92], new byte[16], 512, 352);
        byte[] rom = RomBuilder.Build(new RomHeader("N64 RUNTIME SMOKE", RomSaveType.Sram256K), elf, new RomFileSystem().Add("README", "runtime"u8.ToArray()).Build());
        var machine = new N64Machine(rom);
        machine.Boot();
        machine.Run(20_000_000, m => m.Log.Contains("FATAL"));
        machine.Run(200_000);
        Assert.Contains("heap bytes", machine.Log);
        Assert.Contains("FATAL: the program stopped with an error", machine.Log);
    }
}
