using System.Buffers.Binary;
using System.Text;
using N64.Rom;

namespace N64.TestSupport;

/// <summary>A failure inside the emulated console (an exception the runtime would treat as fatal).</summary>
public sealed class N64MachineException(string message, uint pc) : Exception($"{message} at PC 0x{pc:X8}")
{
    public uint Pc { get; } = pc;
}

/// <summary>
/// A headless Nintendo 64 for tests: a VR4300 (MIPS III) interpreter with RDRAM, cartridge ROM and SRAM,
/// PI and SI DMA, a joybus controller, a VI that counts lines and fields, an AI that plays (and records)
/// the buffers it is given, MI interrupts for the VI and AI, and the IS-Viewer debug port. It implements
/// what N64.Runtime's HAL uses, deterministically, so ROMs can run to a known point and the log,
/// framebuffer and audio can be checked. The TLB is not implemented, and any exception other than an interrupt
/// stops the machine.
/// <para>Time runs on estimated CPU cycles (<see cref="Cycles"/>), not instructions, so a program that would be
/// too slow on a console is too slow here as well: instruction and data cache misses, uncached memory, cartridge
/// and register accesses, and multiply and divide latencies cost what they roughly cost on a VR4300 (see
/// <see cref="Cost"/>). Caches are modelled only for timing; memory is always coherent.</para>
/// </summary>
public sealed class N64Machine
{
    /// <summary>CPU cycles per VI half-line: 93.75 MHz / (60 Hz * 525 half-lines) ≈ 2976.</summary>
    public const int CyclesPerLine = 2976;

    /// <summary>CPU cycles per second.</summary>
    public const int ClockRate = 93_750_000;

    private readonly byte[] _rdram;
    private readonly byte[] _rom;
    private readonly byte[] _dmem = new byte[0x2000];
    private readonly byte[] _pif = new byte[64];
    private readonly byte[] _isv = new byte[0x10000];
    private readonly uint[] _vi = new uint[16];
    private readonly uint[] _pi = new uint[16];
    private readonly uint[] _si = new uint[8];
    private readonly uint[] _ai = new uint[8];
    private readonly MemoryStream _audio = new();
    private uint _miIntr, _miMask, _previousOrigin;
    private long _nextEvent, _viInterruptField = -1, _aiEnd = -1, _siEnd = -1;
    private (uint Address, uint Length)? _aiQueued;
    private readonly ulong[] _gpr = new ulong[32];
    private readonly uint[] _cop0 = new uint[32];
    private readonly StringBuilder _log = new();
    private ulong _hi, _lo;
    private uint _pc, _next, _current;

    public N64Machine(byte[] rom, int memoryBytes = 4 * 1024 * 1024)
    {
        _rom = rom;
        _rdram = new byte[memoryBytes];
    }

    public byte[] Sram { get; } = new byte[0x8000];

    public long Instructions { get; private set; }

    /// <summary>Estimated CPU cycles run: the machine's clock.</summary>
    public long Cycles { get; private set; }

    /// <summary>Approximate VR4300 costs, in cycles beyond the one every instruction takes.</summary>
    public static class Cost
    {
        public const int InstructionCacheMiss = 40, DataCacheMiss = 30, DirtyWriteback = 16;
        public const int UncachedLoad = 35, UncachedStore = 6, RegisterLoad = 20, CartridgeLoad = 100;
        public const int Multiply = 4, DoubleMultiply = 7, Divide = 36, DoubleDivide = 68;
    }

    // Direct-mapped caches: 16 KiB of 32-byte instruction lines and 8 KiB of 16-byte data lines. A tag is the
    // physical line number + 1 (0 = empty).
    private readonly uint[] _instructionTags = new uint[512];
    private readonly uint[] _dataTags = new uint[512];
    private readonly bool[] _dataDirty = new bool[512];
    private bool _fetching, _executing;

    public string Log => _log.ToString();

    /// <summary>Controller 1: button bits as the PIF reports them (A = 0x8000, Start = 0x1000, ...).</summary>
    public ushort Buttons { get; set; }

    public sbyte StickX { get; set; }

    public sbyte StickY { get; set; }

    public uint Pc => _pc;

    /// <summary>The framebuffer's first line. An interlaced picture with a progressive framebuffer moves the
    /// origin one line down for one of its fields; this is the other field's origin.</summary>
    public uint VideoOrigin
    {
        get
        {
            uint current = _vi[1] & 0x00FFFFFF, previous = _previousOrigin & 0x00FFFFFF;
            uint line = (_vi[2] & 0xFFF) * 2;
            return previous != 0 && (current == previous + line || previous == current + line)
                ? Math.Min(current, previous)
                : current;
        }
    }

    /// <summary>Everything the AI has played: 16-bit big-endian stereo frames at <see cref="AudioRate"/>.</summary>
    public byte[] AudioOutput => _audio.ToArray();

    public int AudioRate => _ai[4] == 0 ? 0 : (int)(48681812 / (_ai[4] + 1));

    public int VideoWidth => (int)(_vi[2] & 0xFFF);

    /// <summary>Called with each IS-Viewer chunk as the runtime logs it.</summary>
    public Action<string>? LogWritten { get; set; }

    /// <summary>Does what libdragon's IPL3 does for the ROM: loads the ELF's segments, records the memory
    /// size and TV type in DMEM, and starts at the ELF entry point.</summary>
    public void Boot(int tvType = 1)
    {
        var elf = _rom.AsSpan(RomBuilder.ElfOffset);
        uint entry = BinaryPrimitives.ReadUInt32BigEndian(elf[24..]);
        int programHeaders = (int)BinaryPrimitives.ReadUInt32BigEndian(elf[28..]);
        int size = BinaryPrimitives.ReadUInt16BigEndian(elf[42..]);
        int count = BinaryPrimitives.ReadUInt16BigEndian(elf[44..]);
        for (int i = 0; i < count; i++)
        {
            var header = elf[(programHeaders + i * size)..];
            if (BinaryPrimitives.ReadUInt32BigEndian(header) != 1)
            {
                continue;
            }

            int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
            uint address = BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
            int fileSize = (int)BinaryPrimitives.ReadUInt32BigEndian(header[16..]);
            int memorySize = (int)BinaryPrimitives.ReadUInt32BigEndian(header[20..]);
            uint physical = address & 0x1FFFFFFF;
            elf.Slice(offset, fileSize).CopyTo(_rdram.AsSpan((int)physical));
            _rdram.AsSpan((int)physical + fileSize, memorySize - fileSize).Clear();
        }

        BinaryPrimitives.WriteUInt32BigEndian(_dmem, (uint)_rdram.Length);
        _dmem[9] = (byte)tvType;
        _cop0[12] = 0x34000000;
        _gpr[29] = Extend(0x80000000u + (uint)_rdram.Length - Ipl3.ReservedTopBytes);
        _pc = entry;
        _next = entry + 4;
    }

    /// <summary>Runs until <paramref name="stop"/> returns true (checked before each instruction), or for at
    /// most <paramref name="limit"/> instructions. Returns true if <paramref name="stop"/> ended the run.</summary>
    public bool Run(long limit, Func<N64Machine, bool>? stop = null)
    {
        long end = Instructions + limit;
        while (Instructions < end)
        {
            if (stop is not null && stop(this))
            {
                return true;
            }

            Step();
        }

        return false;
    }

    /// <summary>Runs until execution reaches <paramref name="address"/>.</summary>
    public bool RunTo(uint address, long limit) => Run(limit, m => m._pc == address);

    public uint Register(int index) => (uint)_gpr[index];

    public byte ReadByte(uint address) => (byte)Load(address, 1);

    public uint ReadWord(uint address) => (uint)Load(address, 4);

    public string ReadString(uint address, int maximum = 256)
    {
        var text = new StringBuilder();
        for (int i = 0; i < maximum; i++)
        {
            byte b = ReadByte(address + (uint)i);
            if (b == 0)
            {
                break;
            }

            text.Append((char)b);
        }

        return text.ToString();
    }

    /// <summary>The 16-bit RGBA5551 framebuffer the VI is showing, as RGB24 rows.</summary>
    public byte[] Framebuffer(int width, int height)
    {
        var rgb = new byte[width * height * 3];
        uint origin = VideoOrigin;
        for (int i = 0; i < width * height; i++)
        {
            int pixel = BinaryPrimitives.ReadUInt16BigEndian(_rdram.AsSpan((int)origin + i * 2));
            rgb[i * 3] = (byte)((pixel >> 11 & 31) * 255 / 31);
            rgb[i * 3 + 1] = (byte)((pixel >> 6 & 31) * 255 / 31);
            rgb[i * 3 + 2] = (byte)((pixel >> 1 & 31) * 255 / 31);
        }

        return rgb;
    }

    /// <summary>Functions implemented by the test instead of emulated: when execution reaches a key, the
    /// action runs (reading a0-a3, setting v0) and the machine returns to ra.</summary>
    public Dictionary<uint, Action<N64Machine>> Hooks { get; } = [];

    public void SetRegister(int index, uint value) => _gpr[index] = Extend(value);

    public void Write(uint address, ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            Store(address + (uint)i, 1, bytes[i]);
        }
    }

    public byte[] Read(uint address, int length)
    {
        var bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = (byte)Load(address + (uint)i, 1);
        }

        return bytes;
    }

    /// <summary>Calls an o32 function with up to four arguments on <paramref name="stack"/> and returns v0.</summary>
    public uint Call(uint function, uint stack, long limit, params uint[] arguments)
    {
        const uint Return = 0x80000010; // inside the exception vector area, never executed by a test
        for (int i = 0; i < 4; i++)
        {
            _gpr[4 + i] = Extend(i < arguments.Length ? arguments[i] : 0);
        }

        _gpr[29] = Extend(stack);
        _gpr[31] = Extend(Return);
        _pc = function;
        _next = function + 4;
        if (!RunTo(Return, limit))
        {
            throw new N64MachineException($"Call did not return within {limit} instructions", _pc);
        }

        return (uint)_gpr[2];
    }

    public void Step()
    {
        if (Hooks.Count != 0 && Hooks.TryGetValue(_pc, out var hook))
        {
            _current = _pc;
            hook(this);
            _pc = (uint)_gpr[31];
            _next = _pc + 4;
            return;
        }

        if (Cycles >= _nextEvent)
        {
            Events();
        }

        if ((_miIntr & _miMask) != 0 && (_cop0[12] & 0x403) == 0x401 && _next == _pc + 4)
        {
            // Interrupt (never in a branch delay slot here): resume at the interrupted instruction.
            _cop0[14] = _pc;
            _cop0[13] = 0x400;
            _cop0[12] |= 2;
            _pc = 0x80000180;
            _next = _pc + 4;
        }

        uint pc = _current = _pc;
        _fetching = true;
        uint op = (uint)Load(pc, 4);
        _fetching = false;
        _pc = _next;
        _next += 4;
        Instructions++;
        Cycles++;
        _gpr[0] = 0;
        _executing = true;
        Execute(pc, op);
        _executing = false;
        _gpr[0] = 0;
    }

    private const long FieldCycles = (long)CyclesPerLine * 525;

    /// <summary>VI field starts and interrupts, and the AI finishing a buffer.</summary>
    private void Events()
    {
        long field = Cycles / FieldCycles, line = Cycles % FieldCycles / CyclesPerLine;
        if (line == (_vi[3] & 0x3FF) && _viInterruptField != field)
        {
            _viInterruptField = field;
            _miIntr |= 0x08;
        }

        if (_siEnd >= 0 && Cycles >= _siEnd)
        {
            _siEnd = -1;
            _miIntr |= 0x02;
        }

        if (_aiEnd >= 0 && Cycles >= _aiEnd)
        {
            _aiEnd = -1;
            if (_aiQueued is { } next)
            {
                _aiQueued = null;
                AiStart(next.Address, next.Length);
            }
        }

        long nextLine = (Cycles / CyclesPerLine + 1) * CyclesPerLine;
        _nextEvent = _aiEnd >= 0 ? Math.Min(nextLine, _aiEnd) : nextLine;
        if (_siEnd >= 0)
        {
            _nextEvent = Math.Min(_nextEvent, _siEnd);
        }
    }

    private void AiStart(uint address, uint length)
    {
        int start = (int)(address & 0x00FFFFF8), bytes = (int)(length & 0x3FFF8);
        _audio.Write(_rdram, start, Math.Min(bytes, _rdram.Length - start));
        double cyclesPerFrame = (double)ClockRate / Math.Max(1, AudioRate);
        _aiEnd = Cycles + (long)(bytes / 4 * cyclesPerFrame);
        _nextEvent = Math.Min(_nextEvent, _aiEnd);
        _miIntr |= 0x04;
    }

    private static ulong Extend(uint value) => (ulong)(long)(int)value;

    private ulong Rs(uint op) => _gpr[op >> 21 & 31];

    private ulong Rt(uint op) => _gpr[op >> 16 & 31];

    private void SetRt(uint op, ulong value) => _gpr[op >> 16 & 31] = value;

    private void SetRd(uint op, ulong value) => _gpr[op >> 11 & 31] = value;

    private static int Immediate(uint op) => (short)(op & 0xFFFF);

    private void Branch(uint pc, bool taken, uint op)
    {
        if (taken)
        {
            _next = pc + 4 + (uint)(Immediate(op) << 2);
        }
    }

    private void BranchLikely(uint pc, bool taken, uint op)
    {
        if (taken)
        {
            _next = pc + 4 + (uint)(Immediate(op) << 2);
        }
        else
        {
            // Skip the delay slot.
            _pc = _next;
            _next += 4;
        }
    }

    private void Execute(uint pc, uint op)
    {
        uint rs32 = (uint)Rs(op), rt32 = (uint)Rt(op);
        int sa = (int)(op >> 6 & 31);
        uint address = (uint)((long)Rs(op) + Immediate(op));
        switch (op >> 26)
        {
            case 0x00:
                Special(pc, op, rs32, rt32, sa);
                break;
            case 0x01:
                RegImm(pc, op);
                break;
            case 0x02:
                _next = (pc + 4 & 0xF0000000) | (op & 0x03FFFFFF) << 2;
                break;
            case 0x03:
                _gpr[31] = Extend(pc + 8);
                _next = (pc + 4 & 0xF0000000) | (op & 0x03FFFFFF) << 2;
                break;
            case 0x04:
                Branch(pc, Rs(op) == Rt(op), op);
                break;
            case 0x05:
                Branch(pc, Rs(op) != Rt(op), op);
                break;
            case 0x06:
                Branch(pc, (long)Rs(op) <= 0, op);
                break;
            case 0x07:
                Branch(pc, (long)Rs(op) > 0, op);
                break;
            case 0x08:
                {
                    long sum = (long)(int)rs32 + Immediate(op);
                    if (sum != (int)sum)
                    {
                        throw new N64MachineException("Integer overflow (ADDI)", pc);
                    }

                    SetRt(op, Extend((uint)sum));
                    break;
                }

            case 0x09:
                SetRt(op, Extend(rs32 + (uint)Immediate(op)));
                break;
            case 0x0A:
                SetRt(op, (long)Rs(op) < Immediate(op) ? 1UL : 0);
                break;
            case 0x0B:
                SetRt(op, Rs(op) < (ulong)(long)Immediate(op) ? 1UL : 0);
                break;
            case 0x0C:
                SetRt(op, Rs(op) & (op & 0xFFFF));
                break;
            case 0x0D:
                SetRt(op, Rs(op) | (op & 0xFFFF));
                break;
            case 0x0E:
                SetRt(op, Rs(op) ^ (op & 0xFFFF));
                break;
            case 0x0F:
                SetRt(op, Extend((op & 0xFFFF) << 16));
                break;
            case 0x10:
                Cop0(pc, op);
                break;
            case 0x14:
                BranchLikely(pc, Rs(op) == Rt(op), op);
                break;
            case 0x15:
                BranchLikely(pc, Rs(op) != Rt(op), op);
                break;
            case 0x16:
                BranchLikely(pc, (long)Rs(op) <= 0, op);
                break;
            case 0x17:
                BranchLikely(pc, (long)Rs(op) > 0, op);
                break;
            case 0x18:
            case 0x19:
                SetRt(op, Rs(op) + (ulong)(long)Immediate(op));
                break;
            case 0x1A:
                {
                    int shift = (int)(address & 7) * 8;
                    ulong memory = Load(address & ~7u, 8);
                    SetRt(op, shift == 0 ? memory : (Rt(op) & ((1UL << shift) - 1)) | memory << shift);
                    break;
                }

            case 0x1B:
                {
                    int shift = (7 - (int)(address & 7)) * 8;
                    ulong memory = Load(address & ~7u, 8);
                    SetRt(op, shift == 0 ? memory : (Rt(op) & ~(ulong.MaxValue >> shift)) | memory >> shift);
                    break;
                }

            case 0x20:
                SetRt(op, (ulong)(long)(sbyte)Load(address, 1));
                break;
            case 0x21:
                SetRt(op, (ulong)(long)(short)Load(address, 2));
                break;
            case 0x22:
                {
                    int shift = (int)(address & 3) * 8;
                    uint memory = (uint)Load(address & ~3u, 4);
                    uint value = shift == 0 ? memory : (rt32 & ((1u << shift) - 1)) | memory << shift;
                    SetRt(op, Extend(value));
                    break;
                }

            case 0x23:
                SetRt(op, Extend((uint)Load(address, 4)));
                break;
            case 0x24:
                SetRt(op, Load(address, 1));
                break;
            case 0x25:
                SetRt(op, Load(address, 2));
                break;
            case 0x26:
                {
                    int shift = (3 - (int)(address & 3)) * 8;
                    uint memory = (uint)Load(address & ~3u, 4);
                    uint value = shift == 0 ? memory : (rt32 & ~(uint.MaxValue >> shift)) | memory >> shift;
                    SetRt(op, Extend(value));
                    break;
                }

            case 0x27:
                SetRt(op, Load(address, 4));
                break;
            case 0x28:
                Store(address, 1, rt32);
                break;
            case 0x29:
                Store(address, 2, rt32);
                break;
            case 0x2A:
                {
                    int shift = (int)(address & 3) * 8;
                    uint memory = (uint)Load(address & ~3u, 4);
                    uint mask = uint.MaxValue >> shift;
                    Store(address & ~3u, 4, (memory & ~mask) | (rt32 >> shift));
                    break;
                }

            case 0x2B:
                Store(address, 4, rt32);
                break;
            case 0x2C:
                {
                    int shift = (int)(address & 7) * 8;
                    ulong memory = Load(address & ~7u, 8);
                    ulong mask = ulong.MaxValue >> shift;
                    Store(address & ~7u, 8, (memory & ~mask) | (Rt(op) >> shift));
                    break;
                }

            case 0x2D:
                {
                    int shift = (7 - (int)(address & 7)) * 8;
                    ulong memory = Load(address & ~7u, 8);
                    ulong mask = ulong.MaxValue << shift;
                    Store(address & ~7u, 8, (memory & ~mask) | (Rt(op) << shift));
                    break;
                }

            case 0x2E:
                {
                    int shift = (3 - (int)(address & 3)) * 8;
                    uint memory = (uint)Load(address & ~3u, 4);
                    uint mask = uint.MaxValue << shift;
                    Store(address & ~3u, 4, (memory & ~mask) | (rt32 << shift));
                    break;
                }

            case 0x2F:
                CacheOperation(op, address);
                break;
            case 0x37:
                SetRt(op, Load(address, 8));
                break;
            case 0x3F:
                Store(address, 8, Rt(op));
                break;
            default:
                throw new N64MachineException($"Unimplemented opcode 0x{op:X8}", pc);
        }
    }

    private void Special(uint pc, uint op, uint rs32, uint rt32, int sa)
    {
        switch (op & 63)
        {
            case 0x00:
                SetRd(op, Extend(rt32 << sa));
                break;
            case 0x02:
                SetRd(op, Extend(rt32 >> sa));
                break;
            case 0x03:
                SetRd(op, Extend((uint)((int)rt32 >> sa)));
                break;
            case 0x04:
                SetRd(op, Extend(rt32 << (int)(rs32 & 31)));
                break;
            case 0x06:
                SetRd(op, Extend(rt32 >> (int)(rs32 & 31)));
                break;
            case 0x07:
                SetRd(op, Extend((uint)((int)rt32 >> (int)(rs32 & 31))));
                break;
            case 0x08:
                _next = rs32;
                break;
            case 0x09:
                SetRd(op, Extend(pc + 8));
                _next = rs32;
                break;
            case 0x0C:
                throw new N64MachineException("SYSCALL", pc);
            case 0x0D:
                throw new N64MachineException("BREAK", pc);
            case 0x0F:
                break; // SYNC
            case 0x10:
                SetRd(op, _hi);
                break;
            case 0x11:
                _hi = Rs(op);
                break;
            case 0x12:
                SetRd(op, _lo);
                break;
            case 0x13:
                _lo = Rs(op);
                break;
            case 0x14:
                SetRd(op, Rt(op) << (int)(rs32 & 63));
                break;
            case 0x16:
                SetRd(op, Rt(op) >> (int)(rs32 & 63));
                break;
            case 0x17:
                SetRd(op, (ulong)((long)Rt(op) >> (int)(rs32 & 63)));
                break;
            case 0x18:
                {
                    Cycles += Cost.Multiply;
                    long product = (long)(int)rs32 * (int)rt32;
                    _lo = Extend((uint)product);
                    _hi = Extend((uint)(product >> 32));
                    break;
                }

            case 0x19:
                {
                    Cycles += Cost.Multiply;
                    ulong product = (ulong)rs32 * rt32;
                    _lo = Extend((uint)product);
                    _hi = Extend((uint)(product >> 32));
                    break;
                }

            case 0x1A:
                Cycles += Cost.Divide;
                if (rt32 != 0)
                {
                    int left = (int)rs32, right = (int)rt32;
                    bool overflow = left == int.MinValue && right == -1;
                    _lo = Extend((uint)(overflow ? left : left / right));
                    _hi = Extend((uint)(overflow ? 0 : left % right));
                }

                break;
            case 0x1B:
                Cycles += Cost.Divide;
                if (rt32 != 0)
                {
                    _lo = Extend(rs32 / rt32);
                    _hi = Extend(rs32 % rt32);
                }

                break;
            case 0x1C:
                {
                    Cycles += Cost.DoubleMultiply;
                    Int128 product = (Int128)(long)Rs(op) * (long)Rt(op);
                    _lo = (ulong)product;
                    _hi = (ulong)(product >> 64);
                    break;
                }

            case 0x1D:
                {
                    Cycles += Cost.DoubleMultiply;
                    UInt128 product = (UInt128)Rs(op) * Rt(op);
                    _lo = (ulong)product;
                    _hi = (ulong)(product >> 64);
                    break;
                }

            case 0x1E:
                Cycles += Cost.DoubleDivide;
                if (Rt(op) != 0)
                {
                    long left = (long)Rs(op), right = (long)Rt(op);
                    bool overflow = left == long.MinValue && right == -1;
                    _lo = (ulong)(overflow ? left : left / right);
                    _hi = (ulong)(overflow ? 0 : left % right);
                }

                break;
            case 0x1F:
                Cycles += Cost.DoubleDivide;
                if (Rt(op) != 0)
                {
                    _lo = Rs(op) / Rt(op);
                    _hi = Rs(op) % Rt(op);
                }

                break;
            case 0x20:
                {
                    long sum = (long)(int)rs32 + (int)rt32;
                    if (sum != (int)sum)
                    {
                        throw new N64MachineException("Integer overflow (ADD)", pc);
                    }

                    SetRd(op, Extend((uint)sum));
                    break;
                }

            case 0x21:
                SetRd(op, Extend(rs32 + rt32));
                break;
            case 0x22:
                {
                    long difference = (long)(int)rs32 - (int)rt32;
                    if (difference != (int)difference)
                    {
                        throw new N64MachineException("Integer overflow (SUB)", pc);
                    }

                    SetRd(op, Extend((uint)difference));
                    break;
                }

            case 0x23:
                SetRd(op, Extend(rs32 - rt32));
                break;
            case 0x24:
                SetRd(op, Rs(op) & Rt(op));
                break;
            case 0x25:
                SetRd(op, Rs(op) | Rt(op));
                break;
            case 0x26:
                SetRd(op, Rs(op) ^ Rt(op));
                break;
            case 0x27:
                SetRd(op, ~(Rs(op) | Rt(op)));
                break;
            case 0x2A:
                SetRd(op, (long)Rs(op) < (long)Rt(op) ? 1UL : 0);
                break;
            case 0x2B:
                SetRd(op, Rs(op) < Rt(op) ? 1UL : 0);
                break;
            case 0x2C:
            case 0x2D:
                SetRd(op, Rs(op) + Rt(op));
                break;
            case 0x2E:
            case 0x2F:
                SetRd(op, Rs(op) - Rt(op));
                break;
            case 0x30:
                Trap(pc, (long)Rs(op) >= (long)Rt(op));
                break;
            case 0x31:
                Trap(pc, Rs(op) >= Rt(op));
                break;
            case 0x32:
                Trap(pc, (long)Rs(op) < (long)Rt(op));
                break;
            case 0x33:
                Trap(pc, Rs(op) < Rt(op));
                break;
            case 0x34:
                Trap(pc, Rs(op) == Rt(op));
                break;
            case 0x36:
                Trap(pc, Rs(op) != Rt(op));
                break;
            case 0x38:
                SetRd(op, Rt(op) << sa);
                break;
            case 0x3A:
                SetRd(op, Rt(op) >> sa);
                break;
            case 0x3B:
                SetRd(op, (ulong)((long)Rt(op) >> sa));
                break;
            case 0x3C:
                SetRd(op, Rt(op) << (sa + 32));
                break;
            case 0x3E:
                SetRd(op, Rt(op) >> (sa + 32));
                break;
            case 0x3F:
                SetRd(op, (ulong)((long)Rt(op) >> (sa + 32)));
                break;
            default:
                throw new N64MachineException($"Unimplemented SPECIAL 0x{op:X8}", pc);
        }
    }

    private static void Trap(uint pc, bool condition)
    {
        if (condition)
        {
            throw new N64MachineException("Trap (for example, an integer division by zero)", pc);
        }
    }

    private void RegImm(uint pc, uint op)
    {
        long rs = (long)Rs(op);
        switch (op >> 16 & 31)
        {
            case 0x00:
                Branch(pc, rs < 0, op);
                break;
            case 0x01:
                Branch(pc, rs >= 0, op);
                break;
            case 0x02:
                BranchLikely(pc, rs < 0, op);
                break;
            case 0x03:
                BranchLikely(pc, rs >= 0, op);
                break;
            case 0x10:
                _gpr[31] = Extend(pc + 8);
                Branch(pc, rs < 0, op);
                break;
            case 0x11:
                _gpr[31] = Extend(pc + 8);
                Branch(pc, rs >= 0, op);
                break;
            default:
                throw new N64MachineException($"Unimplemented REGIMM 0x{op:X8}", pc);
        }
    }

    private void Cop0(uint pc, uint op)
    {
        int rd = (int)(op >> 11 & 31);
        switch (op >> 21 & 31)
        {
            case 0x00:
                SetRt(op, Extend(rd switch
                {
                    9 => (uint)(Cycles / 2),
                    13 => (_cop0[13] & ~0x400u) | ((_miIntr & _miMask) != 0 ? 0x400u : 0),
                    _ => _cop0[rd]
                }));
                break;
            case 0x04:
                _cop0[rd] = (uint)Rt(op);
                break;
            case 0x10 when (op & 63) == 0x18: // ERET
                _pc = _cop0[14];
                _next = _pc + 4;
                _cop0[12] &= ~2u;
                break;
            default:
                throw new N64MachineException($"Unimplemented COP0 0x{op:X8}", pc);
        }
    }

    /// <summary>Adds the cycles an access costs beyond the instruction itself.</summary>
    private void Charge(uint address, uint physical, bool store)
    {
        if (!_executing && !_fetching)
        {
            return;
        }

        bool cached = address < 0xA0000000;
        if (_fetching)
        {
            if (!cached)
            {
                Cycles += Cost.UncachedLoad;
                return;
            }

            uint line = physical >> 5, index = line & 511;
            if (_instructionTags[index] != line + 1)
            {
                _instructionTags[index] = line + 1;
                Cycles += Cost.InstructionCacheMiss;
            }

            return;
        }

        if (physical >= _rdram.Length)
        {
            Cycles += physical >= 0x10000000 && physical < 0x13FF0000
                ? Cost.CartridgeLoad
                : store ? Cost.UncachedStore : Cost.RegisterLoad;
            return;
        }

        if (!cached)
        {
            Cycles += store ? Cost.UncachedStore : Cost.UncachedLoad;
            return;
        }

        uint dataLine = physical >> 4, dataIndex = dataLine & 511;
        if (_dataTags[dataIndex] != dataLine + 1)
        {
            Cycles += Cost.DataCacheMiss + (_dataDirty[dataIndex] ? Cost.DirtyWriteback : 0);
            _dataTags[dataIndex] = dataLine + 1;
            _dataDirty[dataIndex] = false;
        }

        _dataDirty[dataIndex] |= store;
    }

    /// <summary>The timing side of the CACHE instruction: invalidating (and writing back) a line.</summary>
    private void CacheOperation(uint op, uint address)
    {
        uint physical = address & 0x1FFFFFFF;
        if ((op >> 16 & 3) == 0)
        {
            uint line = physical >> 5, index = line & 511;
            if ((op >> 18 & 7) == 0 || _instructionTags[index] == line + 1)
            {
                _instructionTags[index] = 0;
            }
        }
        else if ((op >> 16 & 3) == 1)
        {
            uint line = physical >> 4, index = line & 511;
            if ((op >> 18 & 7) is 0 or 6 || _dataTags[index] == line + 1)
            {
                Cycles += _dataDirty[index] && (op >> 18 & 7) != 4 ? Cost.DirtyWriteback : 0;
                _dataTags[index] = 0;
                _dataDirty[index] = false;
            }
        }
    }

    private static uint Physical(uint address, uint pc)
    {
        if (address is < 0x80000000 or >= 0xC0000000)
        {
            throw new N64MachineException($"Address 0x{address:X8} needs the TLB", pc);
        }

        return address & 0x1FFFFFFF;
    }

    private ulong Load(uint address, int size)
    {
        if ((address & (uint)(size - 1)) != 0)
        {
            throw new N64MachineException($"Unaligned {size}-byte read of 0x{address:X8}", _current);
        }

        uint physical = Physical(address, _current);
        Charge(address, physical, store: false);
        if (physical < _rdram.Length)
        {
            return Read(_rdram, (int)physical, size);
        }

        if (physical is >= 0x04000000 and < 0x04002000)
        {
            return Read(_dmem, (int)(physical - 0x04000000), size);
        }

        if (physical is >= 0x10000000 and < 0x13FF0000)
        {
            int offset = (int)(physical - 0x10000000);
            return offset + size <= _rom.Length ? Read(_rom, offset, size) : 0;
        }

        if (physical is >= 0x13FF0000 and < 0x14000000)
        {
            return Read(_isv, (int)(physical - 0x13FF0000), size);
        }

        if (size != 4)
        {
            throw new N64MachineException($"{size}-byte register read of 0x{address:X8}", _current);
        }

        int index = (int)(physical & 0xFF) / 4;
        return (physical & 0xFFF00000) switch
        {
            // Half-line counter; its lowest bit is the field.
            0x04400000 when index == 4 => (uint)(Cycles % FieldCycles / CyclesPerLine & ~1L) | (uint)(Cycles / FieldCycles & 1),
            0x04400000 => _vi[index & 15],
            0x04600000 when index == 4 => 0, // PI_STATUS: DMA completes instantly.
            0x04600000 => _pi[index & 15],
            // SI_STATUS: DMA busy (bit 0), interrupt pending (bit 12).
            0x04800000 when index == 6 => (_siEnd >= 0 ? 1u : 0) | ((_miIntr & 0x02) != 0 ? 0x1000u : 0),
            0x04800000 => _si[index & 7],
            0x04300000 when index == 1 => 0x02020102, // MI_VERSION
            0x04300000 when index == 2 => _miIntr,
            0x04300000 when index == 3 => _miMask,
            0x04300000 => 0,
            0x04500000 when index == 3 => (_aiQueued is null ? 0u : 0x80000001u) | (_aiEnd >= 0 ? 0x40000000u : 0),
            0x04500000 when index == 1 => _aiEnd >= 0 ? (uint)Math.Max(0, (_aiEnd - Cycles) * 4 * AudioRate / ClockRate) & 0x3FFF8 : 0,
            0x04500000 => _ai[index & 7],
            0x08000000 => Read(Sram, (int)(physical & 0x7FFF), 4),
            _ => throw new N64MachineException($"Read of unmapped 0x{address:X8}", _current)
        };
    }

    private void Store(uint address, int size, ulong value)
    {
        if ((address & (uint)(size - 1)) != 0)
        {
            throw new N64MachineException($"Unaligned {size}-byte write of 0x{address:X8}", _current);
        }

        uint physical = Physical(address, _current);
        Charge(address, physical, store: true);
        if (physical < _rdram.Length)
        {
            Write(_rdram, (int)physical, size, value);
            return;
        }

        if (physical is >= 0x04000000 and < 0x04002000)
        {
            Write(_dmem, (int)(physical - 0x04000000), size, value);
            return;
        }

        if (physical is >= 0x13FF0000 and < 0x14000000)
        {
            uint offset = physical - 0x13FF0000;
            Write(_isv, (int)offset, size, value);
            if (offset == 0x14)
            {
                string text = Encoding.Latin1.GetString(_isv, 0x20, (int)Math.Min((uint)value, 0x10000 - 0x20));
                _log.Append(text);
                LogWritten?.Invoke(text);
            }

            return;
        }

        if (size != 4)
        {
            throw new N64MachineException($"{size}-byte register write of 0x{address:X8}", _current);
        }

        uint word = (uint)value;
        int index = (int)(physical & 0xFF) / 4;
        switch (physical & 0xFFF00000)
        {
            case 0x04400000:
                if (index == 4)
                {
                    _miIntr &= ~0x08u; // acknowledge
                }
                else
                {
                    if (index == 1 && word != _vi[1])
                    {
                        _previousOrigin = _vi[1];
                    }

                    _vi[index & 15] = word;
                }

                break;
            case 0x04600000:
                _pi[index & 15] = word;
                if (index == 2)
                {
                    PiDma(toCartridge: true, word + 1);
                }
                else if (index == 3)
                {
                    PiDma(toCartridge: false, word + 1);
                }

                break;
            case 0x04800000:
                _si[index & 7] = word;
                if (index == 6)
                {
                    _miIntr &= ~0x02u; // acknowledge
                }
                else if (index == 1)
                {
                    _pif.CopyTo(_rdram, (int)(_si[0] & 0x00FFFFFF));
                    SiStart();
                }
                else if (index == 4)
                {
                    _rdram.AsSpan((int)(_si[0] & 0x00FFFFFF), 64).CopyTo(_pif);
                    Joybus();
                    SiStart();
                }

                break;
            case 0x04300000:
                if (index == 3)
                {
                    for (int bit = 0; bit < 6; bit++)
                    {
                        if ((word >> (bit * 2) & 1) != 0)
                        {
                            _miMask &= ~(1u << bit);
                        }

                        if ((word >> (bit * 2 + 1) & 1) != 0)
                        {
                            _miMask |= 1u << bit;
                        }
                    }
                }

                break;
            case 0x04500000:
                if (index == 3)
                {
                    _miIntr &= ~0x04u; // acknowledge
                }
                else if (index == 1)
                {
                    if (_aiEnd < 0)
                    {
                        AiStart(_ai[0], word);
                    }
                    else
                    {
                        _aiQueued ??= (_ai[0], word);
                    }
                }
                else
                {
                    _ai[index & 7] = word;
                }

                break;
            case 0x08000000:
                Write(Sram, (int)(physical & 0x7FFF), 4, word);
                break;
            default:
                throw new N64MachineException($"Write of unmapped 0x{address:X8}", _current);
        }
    }

    /// <summary>A PIF transfer: the data moves at once, but the SI stays busy for the time a 64-byte transfer and
    /// the joybus exchange take (about 0.1 ms), then raises its interrupt.</summary>
    private void SiStart()
    {
        _siEnd = Cycles + 10_000;
        _nextEvent = Math.Min(_nextEvent, _siEnd);
    }

    private void PiDma(bool toCartridge, uint length)
    {
        int dram = (int)(_pi[0] & 0x00FFFFFF);
        uint cart = _pi[1];
        if (cart is >= 0x08000000 and < 0x08008000)
        {
            int offset = (int)(cart - 0x08000000);
            if (toCartridge)
            {
                _rdram.AsSpan(dram, (int)length).CopyTo(Sram.AsSpan(offset));
            }
            else
            {
                Sram.AsSpan(offset, (int)length).CopyTo(_rdram.AsSpan(dram));
            }
        }
        else if (!toCartridge && cart >= 0x10000000)
        {
            int offset = (int)(cart - 0x10000000);
            var target = _rdram.AsSpan(dram, (int)length);
            target.Clear();
            _rom.AsSpan(offset, Math.Min((int)length, Math.Max(0, _rom.Length - offset))).CopyTo(target);
        }
        else
        {
            throw new N64MachineException($"PI DMA to unsupported cartridge address 0x{cart:X8}", _current);
        }
    }

    /// <summary>Answers a "read buttons" request on channel 0 (the only joybus command the runtime sends).</summary>
    private void Joybus()
    {
        if (_pif[1] == 0x01 && _pif[2] == 0x04 && _pif[3] == 0x01)
        {
            _pif[4] = (byte)(Buttons >> 8);
            _pif[5] = (byte)Buttons;
            _pif[6] = (byte)StickX;
            _pif[7] = (byte)StickY;
        }
    }

    private static ulong Read(byte[] memory, int offset, int size) => size switch
    {
        1 => memory[offset],
        2 => BinaryPrimitives.ReadUInt16BigEndian(memory.AsSpan(offset)),
        4 => BinaryPrimitives.ReadUInt32BigEndian(memory.AsSpan(offset)),
        _ => BinaryPrimitives.ReadUInt64BigEndian(memory.AsSpan(offset))
    };

    private static void Write(byte[] memory, int offset, int size, ulong value)
    {
        switch (size)
        {
            case 1:
                memory[offset] = (byte)value;
                break;
            case 2:
                BinaryPrimitives.WriteUInt16BigEndian(memory.AsSpan(offset), (ushort)value);
                break;
            case 4:
                BinaryPrimitives.WriteUInt32BigEndian(memory.AsSpan(offset), (uint)value);
                break;
            default:
                BinaryPrimitives.WriteUInt64BigEndian(memory.AsSpan(offset), value);
                break;
        }
    }
}
