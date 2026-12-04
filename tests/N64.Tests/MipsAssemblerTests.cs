using System.Buffers.Binary;
using N64.CodeGen;
using Xunit;

namespace N64.Tests;

public sealed class MipsAssemblerTests
{
    private static uint[] Words(MipsAssembler assembler)
    {
        byte[] bytes = assembler.ToArray();
        return Enumerable.Range(0, bytes.Length / 4).Select(i => BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(i * 4))).ToArray();
    }

    [Fact]
    public void EncodingsMatchInstructionsFromTheLibdragonBootCode()
    {
        // Reference words taken from the first instructions of libdragon's ipl3_prod.z64.
        var a = new MipsAssembler();
        a.Lui(Reg.Sp, 0xA400);
        a.Ori(Reg.Sp, Reg.Sp, 0x0FF0);
        a.Addiu(Reg.Sp, Reg.Sp, -32);
        a.Sw(Reg.Ra, 0x1C, Reg.Sp);
        a.Sw(Reg.S1, 0x18, Reg.Sp);
        a.Sw(Reg.S0, 0x14, Reg.Sp);
        a.Mfc0(Reg.A0, 9);
        a.Move(Reg.V0, Reg.Zero);
        a.Mtc0(Reg.V0, 13);
        Assert.Equal(new uint[] { 0x3C1DA400, 0x37BD0FF0, 0x27BDFFE0, 0xAFBF001C, 0xAFB10018, 0xAFB00014, 0x40044800, 0x00001025, 0x40826800 }, Words(a));
    }

    [Fact]
    public void RegisterFormEncodings()
    {
        var a = new MipsAssembler();
        a.Addu(Reg.V0, Reg.A0, Reg.A1);
        a.Subu(Reg.T0, Reg.T1, Reg.T2);
        a.Sll(Reg.T0, Reg.T1, 4);
        a.Sra(Reg.T0, Reg.T1, 31);
        a.Sltu(Reg.V0, Reg.A0, Reg.A1);
        a.Multu(Reg.A0, Reg.A1);
        a.Mflo(Reg.V0);
        a.Jr(Reg.Ra);
        Assert.Equal(new uint[] { 0x00851021, 0x012A4023, 0x00094100, 0x000947C3, 0x0085102B, 0x00850019, 0x00001012, 0x03E00008, 0x00000000 }, Words(a));
    }

    [Fact]
    public void BranchesResolveForwardAndBackwardWithDelaySlots()
    {
        var a = new MipsAssembler();
        var top = a.NewLabel();
        var end = a.NewLabel();
        a.Bind(top);
        a.Addiu(Reg.T0, Reg.T0, -1);
        a.Beq(Reg.T0, Reg.Zero, end);
        a.Bne(Reg.T0, Reg.Zero, top, () => a.Addiu(Reg.T1, Reg.T1, 1));
        a.Bind(end);
        a.Jr(Reg.Ra);
        uint[] words = Words(a);
        Assert.Equal(0x11000003u, words[1]); // beq t0,zero,+3 (over its delay slot and the bne pair)
        Assert.Equal(0x1500FFFCu, words[3]); // bne t0,zero,-4
        Assert.Equal(0x25290001u, words[4]); // delay slot supplied by the caller
    }

    [Fact]
    public void LoadImmediateUsesTheShortestForm()
    {
        var a = new MipsAssembler();
        a.Li(Reg.T0, 5);
        a.Li(Reg.T0, 0xFFFFFFFF);
        a.Li(Reg.T0, 0xFFFF);
        a.Li(Reg.T0, 0xA4400000);
        a.Li(Reg.T0, 0x12345678);
        Assert.Equal(new uint[] { 0x24080005, 0x2408FFFF, 0x3408FFFF, 0x3C08A440, 0x3C081234, 0x35085678 }, Words(a));
    }

    [Fact]
    public void RelocationsResolveAbsoluteSymbols()
    {
        var a = new MipsAssembler();
        a.La(Reg.T0, "data", 4);
        a.Jal("helper");
        byte[] code = a.ToArray();
        var symbols = new Dictionary<string, uint> { ["data"] = 0x8001FFFC, ["helper"] = 0x80000400 };
        MipsAssembler.Relocate(code, 0x80100000, a.Relocations, s => symbols[s]);
        var words = Enumerable.Range(0, code.Length / 4).Select(i => BinaryPrimitives.ReadUInt32BigEndian(code.AsSpan(i * 4))).ToArray();
        Assert.Equal(0x3C088002u, words[0]); // lui t0, %hi(0x80020000)
        Assert.Equal(0x25080000u, words[1]); // addiu t0, t0, %lo(0x80020000)
        Assert.Equal(0x0C000100u, words[2]); // jal 0x80000400
    }

    [Fact]
    public void JumpsMayNotLeaveTheirRegion()
    {
        var a = new MipsAssembler();
        a.Jal("far");
        byte[] code = a.ToArray();
        Assert.Throws<InvalidOperationException>(() => MipsAssembler.Relocate(code, 0x80000000, a.Relocations, _ => 0x90000000));
    }

    [Fact]
    public void DelaySlotsHoldExactlyOneInstruction()
    {
        var a = new MipsAssembler();
        var target = a.NewLabel();
        a.Bind(target);
        Assert.Throws<InvalidOperationException>(() => a.B(target, () =>
        {
            a.Nop();
            a.Nop();
        }));
    }
}
