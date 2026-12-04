using System.Buffers.Binary;
using System.Reflection;
using ChipShift64.N64.Runtime;
using N64.CodeGen;
using N64.Runtime;
using N64.TestSupport;
using Translator.CodeGen;
using Translator.IR;
using Win16_Runtime;

namespace ChipShift64.N64.Runtime.Tests;

/// <summary>What one translated block did: its result, the control transfer it requested, or its failure, the
/// final registers and the memory it ran against.</summary>
public sealed record BlockOutcome(ushort Result, string? Transfer, string? Error, MachineState State, SegmentMemory Memory, IReadOnlyList<ushort> Selectors)
{
    public string Describe() => $"result {Result}, transfer {Transfer ?? "-"}, error {Error ?? "-"}, AX {State.AX:X4} BX {State.BX:X4} CX {State.CX:X4} DX {State.DX:X4} SI {State.SI:X4} DI {State.DI:X4} BP {State.BP:X4} SP {State.SP:X4} IP {State.IP:X4} CS {State.CS:X4} DS {State.DS:X4} ES {State.ES:X4} SS {State.SS:X4} F {State.Flags:X4} H {State.AXHigh:X4}{State.BXHigh:X4}{State.CXHigh:X4}{State.DXHigh:X4}{State.SIHigh:X4}{State.DIHigh:X4}{State.BPHigh:X4}{State.SPHigh:X4}";

    public bool SameMemory(BlockOutcome other) => Selectors.All(s => Memory.GetSegment(s).Memory.Span.SequenceEqual(other.Memory.GetSegment(s).Memory.Span));

    public bool SameAs(BlockOutcome other) => Describe() == other.Describe() && SameMemory(other);
}

/// <summary>
/// Runs the same translated blocks through the IL backend (Win16IlProgramGenerator, executed by the host JIT)
/// and the MIPS backend (Win16MipsProgramGenerator, executed by the emulator with the real runtime payload's
/// ALU helpers and block entry/exit). Memory, string, divide, interrupt and control helpers are served on both
/// sides by the same managed services, so any difference is a difference between the two lowerings or in the
/// C ALU port.
/// </summary>
public sealed class MipsBackendHarness
{
    private const uint CodeAddress = 0x80100000, StateAddress = 0x80380000, StackTop = 0x80390000, RuntimeAddress = 0x80381000;
    private readonly Type _il;
    private readonly MipsProgram _mips;
    private readonly N64Machine _machine;
    private readonly ushort[] _selectors;
    private SegmentMemory _memory = null!;
    private MachineState _state;
    private string? _transfer, _error;

    public MipsBackendHarness(IReadOnlyList<Win16IlBlock> blocks, IReadOnlyDictionary<string, int> symbols, IReadOnlyDictionary<string, Win16CodeAddress> targets, IEnumerable<ushort> selectors)
    {
        _selectors = selectors.ToArray();
        byte[] assembly = new Win16IlProgramGenerator().Generate("Differential", blocks, symbols, targets);
        _il = Assembly.Load(assembly).GetType(Win16IlProgramGenerator.BlocksTypeName, throwOnError: true)!;
        _mips = new Win16MipsProgramGenerator().Generate(blocks, symbols, targets);
        byte[] code = (byte[])_mips.Code.Clone();
        MipsAssembler.Relocate(code, CodeAddress, _mips.Relocations, s => RuntimePayload.Exports[s]);
        _machine = new N64Machine(new byte[16], 4 * 1024 * 1024);
        _machine.Write(RuntimePayload.LoadAddress, RuntimePayload.Bytes);
        _machine.Write(CodeAddress, code);
        var codeBase = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(codeBase, CodeAddress);
        _machine.Write(RuntimePayload.Exports["n64_code_base"], codeBase);
        Hook("__win16_read_byte", m => m.SetRegister(2, _memory.ReadByte((ushort)m.Register(5), (ushort)m.Register(6))));
        Hook("__win16_read_word", m => m.SetRegister(2, _memory.ReadWord((ushort)m.Register(5), (ushort)m.Register(6))));
        Hook("__win16_read_dword", m => m.SetRegister(2, _memory.ReadDword((ushort)m.Register(5), (ushort)m.Register(6))));
        Hook("__win16_write_byte", m => _memory.WriteByte((ushort)m.Register(5), (ushort)m.Register(6), (byte)m.Register(7)));
        Hook("__win16_write_word", m => _memory.WriteWord((ushort)m.Register(5), (ushort)m.Register(6), Checked16(m.Register(7))));
        Hook("__win16_write_dword", m => _memory.WriteDword((ushort)m.Register(5), (ushort)m.Register(6), m.Register(7)));
        Hook("__win16_string", m => WithState(m, (ref MachineState s) => Win16InstructionServices.String(ref s, _memory, Checked16(m.Register(6)), (RepeatPrefix)Checked16(m.Register(7)))));
        Hook("__win16_divide", m => WithState(m, (ref MachineState s) => Win16InstructionServices.Divide(ref s, m.Register(6), Checked16(m.Register(7)))));
        Hook("__win16_interrupt", m =>
        {
            WithState(m, (ref MachineState s) => Dispatcher().Interrupt(ref s, _memory, checked((byte)m.Register(6))));
            m.SetRegister(2, 1);
        });
        Hook("__win16_flow_transfer", m => _transfer ??= $"{m.Register(6):X8}/{Checked16(m.Register(7))}");
        Hook("__win16_dispatch_fault", _ => _error ??= "fault");
        Hook("__n64_fallthrough", m =>
        {
            _error ??= "fallthrough";
            m.SetRegister(2, 0);
        });
    }

    public int Blocks => _mips.EntryStubs.Count;

    public int Entries(int block) => _mips.EntryStubs[block].Count;

    public int CodeBytes => _mips.Code.Length;

    /// <summary>A reproducible starting point: random registers and flags, segment registers on mapped
    /// selectors, and random bytes in every mapped segment.</summary>
    public (MachineState State, Func<SegmentMemory> Memory) Scenario(int seed)
    {
        ulong x = (ulong)seed * 0x9E3779B97F4A7C15UL + 0x2545F4914F6CDD1DUL;
        ulong Next()
        {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            return x;
        }

        ushort Word() => (ushort)Next();
        ushort Selector() => _selectors[(int)(Next() % (ulong)_selectors.Length)];
        var state = new MachineState
        {
            AX = Word(), BX = Word(), CX = Word(), DX = Word(), SI = Word(), DI = Word(), BP = Word(), SP = Word(),
            IP = Word(), CS = Selector(), DS = Selector(), ES = Selector(), SS = Selector(),
            Flags = (ushort)(Word() & 0x0FD5 | 0x0002),
            AXHigh = Word(), BXHigh = Word(), CXHigh = Word(), DXHigh = Word(), SIHigh = Word(), DIHigh = Word(), BPHigh = Word(), SPHigh = Word()
        };
        var contents = _selectors.Select(_ =>
        {
            var bytes = new byte[0x10000];
            var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(bytes.AsSpan());
            for (int i = 0; i < words.Length; i++)
            {
                words[i] = Next();
            }

            return bytes;
        }).ToArray();
        return (state, () =>
        {
            var memory = new SegmentMemory();
            for (int i = 0; i < _selectors.Length; i++)
            {
                memory.Map(memory.CreateSegment(_selectors[i], 0x10000, initialized: contents[i]));
            }

            return memory;
        });
    }

    public BlockOutcome RunIl(int block, int entry, MachineState state, SegmentMemory memory)
    {
        Begin(state, memory);
        var dispatcher = Dispatcher();
        dispatcher.ControlTransfer = (ref MachineState s, SegmentMemory _, uint value, ushort form) => _transfer ??= $"{value:X8}/{form}";
        var body = _il.GetMethod(Win16ManagedCode.BlockMethodName(block))!.CreateDelegate<Win16ManagedBlock>();
        ushort result = 0;
        try
        {
            result = body(new Win16ManagedRoute(memory, dispatcher), ref _state, entry);
        }
        catch (Exception e)
        {
            _error ??= e.Message switch
            {
                "Unapproved original indirect target or table index." => "fault",
                "Translated block fell through without a control transfer." => "fallthrough",
                _ => e.GetType().Name
            };
            result = 0;
        }

        return End(result);
    }

    public BlockOutcome RunMips(int block, int entry, MachineState state, SegmentMemory memory)
    {
        Begin(state, memory);
        _machine.Write(StateAddress, Encode(state));
        ushort result = 0;
        try
        {
            result = (ushort)_machine.Call(CodeAddress + (uint)_mips.EntryStubs[block][entry], StackTop, 10_000_000, RuntimeAddress, StateAddress);
        }
        catch (Exception e) when (e is not N64MachineException)
        {
            _error ??= e.GetType().Name;
        }

        _state = Decode(_machine.Read(StateAddress, MachineState.AbiSize));
        return End(result);
    }

    private void Begin(MachineState state, SegmentMemory memory)
    {
        _state = state;
        _memory = memory;
        _transfer = null;
        _error = null;
    }

    private BlockOutcome End(ushort result) => new(result, _transfer, _error, _state, _memory, _selectors);

    private static Win16CallDispatcher Dispatcher()
    {
        var dispatcher = new Win16CallDispatcher();
        dispatcher.RegisterInterrupt(0x21, (ref MachineState _, SegmentMemory _, byte _) => { });
        return dispatcher;
    }

    private delegate void StateAction(ref MachineState state);

    private static void WithState(N64Machine machine, StateAction action)
    {
        uint address = machine.Register(5);
        var state = Decode(machine.Read(address, MachineState.AbiSize));
        action(ref state);
        machine.Write(address, Encode(state));
    }

    /// <summary>o32 callers must zero-extend u16 arguments; a wider value is a codegen defect.</summary>
    private static ushort Checked16(uint value) => value <= 0xFFFF
        ? (ushort)value
        : throw new InvalidDataException($"A u16 helper argument was not zero-extended: 0x{value:X8}.");

    private void Hook(string symbol, Action<N64Machine> action) => _machine.Hooks[RuntimePayload.Exports[symbol]] = action;

    public static byte[] Encode(MachineState s)
    {
        var bytes = new byte[MachineState.AbiSize];
        ushort[] fields = [s.AX, s.BX, s.CX, s.DX, s.SI, s.DI, s.BP, s.SP, s.IP, s.CS, s.DS, s.ES, s.SS, s.Flags, s.AXHigh, s.BXHigh, s.CXHigh, s.DXHigh, s.SIHigh, s.DIHigh, s.BPHigh, s.SPHigh];
        for (int i = 0; i < fields.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i * 2), fields[i]);
        }

        return bytes;
    }

    public static MachineState Decode(byte[] b)
    {
        ushort F(int i) => BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(i * 2));
        return new MachineState
        {
            AX = F(0), BX = F(1), CX = F(2), DX = F(3), SI = F(4), DI = F(5), BP = F(6), SP = F(7), IP = F(8), CS = F(9), DS = F(10), ES = F(11), SS = F(12), Flags = F(13),
            AXHigh = F(14), BXHigh = F(15), CXHigh = F(16), DXHigh = F(17), SIHigh = F(18), DIHigh = F(19), BPHigh = F(20), SPHigh = F(21)
        };
    }
}
