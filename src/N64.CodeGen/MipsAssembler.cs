using System.Buffers.Binary;

namespace N64.CodeGen;

/// <summary>General-purpose registers by their o32 names.</summary>
public enum Reg : byte
{
    Zero, At, V0, V1, A0, A1, A2, A3,
    T0, T1, T2, T3, T4, T5, T6, T7,
    S0, S1, S2, S3, S4, S5, S6, S7,
    T8, T9, K0, K1, Gp, Sp, Fp, Ra
}

/// <summary>A position inside the code being assembled; bound once with <see cref="MipsAssembler.Bind"/>.</summary>
public sealed class Label
{
    internal int Position = -1;

    public bool IsBound => Position >= 0;
}

public enum MipsRelocationKind
{
    /// <summary>The 26-bit word index of a J/JAL. Region-relative: the target must share the top 4 address bits.</summary>
    Jump26,
    /// <summary>The upper half of an absolute address, adjusted for the sign of the paired low half.</summary>
    Hi16,
    /// <summary>The signed low half of an absolute address.</summary>
    Lo16
}

/// <summary>A reference to an external symbol, resolved when the code's address is known.</summary>
public sealed record MipsRelocation(int Offset, string Symbol, MipsRelocationKind Kind, int Addend = 0);

/// <summary>A big-endian MIPS III assembler for the VR4300. Branches and jumps have one architectural delay
/// slot; the emit helpers for them fill it with a NOP unless <c>delaySlot</c> supplies the instruction.</summary>
public sealed class MipsAssembler
{
    private readonly List<uint> _words = [];
    private readonly List<(int Index, Label Target)> _branches = [];
    private readonly List<MipsRelocation> _relocations = [];

    public int Position => _words.Count * 4;

    public IReadOnlyList<MipsRelocation> Relocations => _relocations;

    public Label NewLabel() => new();

    public void Bind(Label label)
    {
        if (label.IsBound)
        {
            throw new InvalidOperationException("Label bound twice.");
        }

        label.Position = Position;
    }

    public int OffsetOf(Label label) => label.IsBound ? label.Position : throw new InvalidOperationException("Label is not bound.");

    /// <summary>Resolves local branches and returns the code. External symbols stay in <see cref="Relocations"/>.</summary>
    public byte[] ToArray()
    {
        foreach (var (index, target) in _branches)
        {
            if (!target.IsBound)
            {
                throw new InvalidOperationException("Branch to an unbound label.");
            }

            int delta = target.Position / 4 - (index + 1);
            if (delta is < short.MinValue or > short.MaxValue)
            {
                throw new InvalidOperationException("Branch target out of range.");
            }

            _words[index] = (_words[index] & 0xFFFF0000) | (ushort)delta;
        }

        var bytes = new byte[_words.Count * 4];
        for (int i = 0; i < _words.Count; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i * 4), _words[i]);
        }

        return bytes;
    }

    /// <summary>Applies <paramref name="relocations"/> to <paramref name="code"/> loaded at <paramref name="baseAddress"/>.</summary>
    public static void Relocate(Span<byte> code, uint baseAddress, IEnumerable<MipsRelocation> relocations, Func<string, uint> resolve)
    {
        foreach (var relocation in relocations)
        {
            uint target = unchecked(resolve(relocation.Symbol) + (uint)relocation.Addend);
            var slot = code[relocation.Offset..];
            uint word = BinaryPrimitives.ReadUInt32BigEndian(slot);
            switch (relocation.Kind)
            {
                case MipsRelocationKind.Jump26:
                    uint pc = baseAddress + (uint)relocation.Offset + 4;
                    if ((target & 3) != 0 || (target & 0xF0000000) != (pc & 0xF0000000))
                    {
                        throw new InvalidOperationException($"Jump to {relocation.Symbol} leaves the 256 MiB region.");
                    }

                    word = (word & 0xFC000000) | ((target >> 2) & 0x03FFFFFF);
                    break;
                case MipsRelocationKind.Hi16:
                    word = (word & 0xFFFF0000) | ((target + 0x8000) >> 16);
                    break;
                case MipsRelocationKind.Lo16:
                    word = (word & 0xFFFF0000) | (target & 0xFFFF);
                    break;
            }

            BinaryPrimitives.WriteUInt32BigEndian(slot, word);
        }
    }

    public void Word(uint word) => _words.Add(word);

    // ---- encodings ----
    private void R(uint function, Reg rs, Reg rt, Reg rd, int shift = 0) => Word(((uint)rs << 21) | ((uint)rt << 16) | ((uint)rd << 11) | ((uint)(shift & 31) << 6) | function);

    private void I(uint opcode, Reg rs, Reg rt, int immediate) => Word((opcode << 26) | ((uint)rs << 21) | ((uint)rt << 16) | (ushort)immediate);

    private static int Signed16(int value) => value is >= short.MinValue and <= short.MaxValue ? value : throw new ArgumentOutOfRangeException(nameof(value), "Immediate does not fit in 16 signed bits.");

    private static int Unsigned16(int value) => value is >= 0 and <= ushort.MaxValue ? value : throw new ArgumentOutOfRangeException(nameof(value), "Immediate does not fit in 16 unsigned bits.");

    public void Nop() => Word(0);

    public void Sll(Reg rd, Reg rt, int shift) => R(0x00, 0, rt, rd, shift);

    public void Srl(Reg rd, Reg rt, int shift) => R(0x02, 0, rt, rd, shift);

    public void Sra(Reg rd, Reg rt, int shift) => R(0x03, 0, rt, rd, shift);

    public void Sllv(Reg rd, Reg rt, Reg rs) => R(0x04, rs, rt, rd);

    public void Srlv(Reg rd, Reg rt, Reg rs) => R(0x06, rs, rt, rd);

    public void Srav(Reg rd, Reg rt, Reg rs) => R(0x07, rs, rt, rd);

    public void Mfhi(Reg rd) => R(0x10, 0, 0, rd);

    public void Mflo(Reg rd) => R(0x12, 0, 0, rd);

    public void Mult(Reg rs, Reg rt) => R(0x18, rs, rt, 0);

    public void Multu(Reg rs, Reg rt) => R(0x19, rs, rt, 0);

    public void Div(Reg rs, Reg rt) => R(0x1A, rs, rt, 0);

    public void Divu(Reg rs, Reg rt) => R(0x1B, rs, rt, 0);

    public void Addu(Reg rd, Reg rs, Reg rt) => R(0x21, rs, rt, rd);

    public void Subu(Reg rd, Reg rs, Reg rt) => R(0x23, rs, rt, rd);

    public void And(Reg rd, Reg rs, Reg rt) => R(0x24, rs, rt, rd);

    public void Or(Reg rd, Reg rs, Reg rt) => R(0x25, rs, rt, rd);

    public void Xor(Reg rd, Reg rs, Reg rt) => R(0x26, rs, rt, rd);

    public void Nor(Reg rd, Reg rs, Reg rt) => R(0x27, rs, rt, rd);

    public void Slt(Reg rd, Reg rs, Reg rt) => R(0x2A, rs, rt, rd);

    public void Sltu(Reg rd, Reg rs, Reg rt) => R(0x2B, rs, rt, rd);

    public void Move(Reg rd, Reg rs) => Or(rd, rs, Reg.Zero);

    public void Addiu(Reg rt, Reg rs, int immediate) => I(0x09, rs, rt, Signed16(immediate));

    public void Slti(Reg rt, Reg rs, int immediate) => I(0x0A, rs, rt, Signed16(immediate));

    public void Sltiu(Reg rt, Reg rs, int immediate) => I(0x0B, rs, rt, Signed16(immediate));

    public void Andi(Reg rt, Reg rs, int immediate) => I(0x0C, rs, rt, Unsigned16(immediate));

    public void Ori(Reg rt, Reg rs, int immediate) => I(0x0D, rs, rt, Unsigned16(immediate));

    public void Xori(Reg rt, Reg rs, int immediate) => I(0x0E, rs, rt, Unsigned16(immediate));

    public void Lui(Reg rt, int immediate) => I(0x0F, 0, rt, Unsigned16(immediate));

    public void Lb(Reg rt, int offset, Reg @base) => I(0x20, @base, rt, Signed16(offset));

    public void Lh(Reg rt, int offset, Reg @base) => I(0x21, @base, rt, Signed16(offset));

    public void Lw(Reg rt, int offset, Reg @base) => I(0x23, @base, rt, Signed16(offset));

    public void Lbu(Reg rt, int offset, Reg @base) => I(0x24, @base, rt, Signed16(offset));

    public void Lhu(Reg rt, int offset, Reg @base) => I(0x25, @base, rt, Signed16(offset));

    public void Sb(Reg rt, int offset, Reg @base) => I(0x28, @base, rt, Signed16(offset));

    public void Sh(Reg rt, int offset, Reg @base) => I(0x29, @base, rt, Signed16(offset));

    public void Sw(Reg rt, int offset, Reg @base) => I(0x2B, @base, rt, Signed16(offset));

    /// <summary>CACHE <paramref name="operation"/>, offset(base): e.g. 0x10 = Hit Invalidate I, 0x19 = Hit Write Back D.</summary>
    public void Cache(int operation, int offset, Reg @base) => I(0x2F, @base, (Reg)(operation & 31), Signed16(offset));

    public void Mfc0(Reg rt, int cop0) => Word((0x10u << 26) | ((uint)rt << 16) | ((uint)(cop0 & 31) << 11));

    public void Mtc0(Reg rt, int cop0) => Word((0x10u << 26) | (4u << 21) | ((uint)rt << 16) | ((uint)(cop0 & 31) << 11));

    public void Sync() => Word(0x0000000F);

    /// <summary>Loads any 32-bit constant with the fewest instructions.</summary>
    public void Li(Reg rt, uint value)
    {
        int signed = unchecked((int)value);
        if (signed is >= short.MinValue and <= short.MaxValue)
        {
            Addiu(rt, Reg.Zero, signed);
        }
        else if (value <= ushort.MaxValue)
        {
            Ori(rt, Reg.Zero, (int)value);
        }
        else
        {
            Lui(rt, (int)(value >> 16));
            if ((value & 0xFFFF) != 0)
            {
                Ori(rt, rt, (int)(value & 0xFFFF));
            }
        }
    }

    /// <summary>Loads the absolute address of <paramref name="symbol"/> (resolved by relocation).</summary>
    public void La(Reg rt, string symbol, int addend = 0)
    {
        _relocations.Add(new(Position, symbol, MipsRelocationKind.Hi16, addend));
        Lui(rt, 0);
        _relocations.Add(new(Position, symbol, MipsRelocationKind.Lo16, addend));
        Addiu(rt, rt, 0);
    }

    // ---- control transfer (each followed by its delay slot) ----
    private void Delay(Action? delaySlot)
    {
        if (delaySlot is null)
        {
            Nop();
        }
        else
        {
            int before = _words.Count;
            delaySlot();
            if (_words.Count != before + 1)
            {
                throw new InvalidOperationException("A delay slot holds exactly one instruction.");
            }
        }
    }

    private void Branch(uint opcode, Reg rs, Reg rt, Label target, Action? delaySlot)
    {
        _branches.Add((_words.Count, target));
        I(opcode, rs, rt, 0);
        Delay(delaySlot);
    }

    private void RegImmBranch(uint rt, Reg rs, Label target, Action? delaySlot)
    {
        _branches.Add((_words.Count, target));
        Word((0x01u << 26) | ((uint)rs << 21) | (rt << 16));
        Delay(delaySlot);
    }

    public void Beq(Reg rs, Reg rt, Label target, Action? delaySlot = null) => Branch(0x04, rs, rt, target, delaySlot);

    public void Bne(Reg rs, Reg rt, Label target, Action? delaySlot = null) => Branch(0x05, rs, rt, target, delaySlot);

    public void Blez(Reg rs, Label target, Action? delaySlot = null) => Branch(0x06, rs, 0, target, delaySlot);

    public void Bgtz(Reg rs, Label target, Action? delaySlot = null) => Branch(0x07, rs, 0, target, delaySlot);

    public void Bltz(Reg rs, Label target, Action? delaySlot = null) => RegImmBranch(0x00, rs, target, delaySlot);

    public void Bgez(Reg rs, Label target, Action? delaySlot = null) => RegImmBranch(0x01, rs, target, delaySlot);

    /// <summary>Branch-and-link (BGEZAL $zero): a PC-relative call, usable in position-independent code.</summary>
    public void Bal(Label target, Action? delaySlot = null) => RegImmBranch(0x11, Reg.Zero, target, delaySlot);

    public void B(Label target, Action? delaySlot = null) => Beq(Reg.Zero, Reg.Zero, target, delaySlot);

    /// <summary>JAL to an external symbol at a fixed address (resolved by a <see cref="MipsRelocationKind.Jump26"/> relocation).</summary>
    public void Jal(string symbol, Action? delaySlot = null)
    {
        _relocations.Add(new(Position, symbol, MipsRelocationKind.Jump26));
        Word(0x03u << 26);
        Delay(delaySlot);
    }

    /// <summary>J to an external symbol at a fixed address.</summary>
    public void J(string symbol, Action? delaySlot = null)
    {
        _relocations.Add(new(Position, symbol, MipsRelocationKind.Jump26));
        Word(0x02u << 26);
        Delay(delaySlot);
    }

    public void Jr(Reg rs, Action? delaySlot = null)
    {
        R(0x08, rs, 0, 0);
        Delay(delaySlot);
    }

    public void Jalr(Reg rs, Reg rd = Reg.Ra, Action? delaySlot = null)
    {
        R(0x09, rs, 0, rd);
        Delay(delaySlot);
    }
}
