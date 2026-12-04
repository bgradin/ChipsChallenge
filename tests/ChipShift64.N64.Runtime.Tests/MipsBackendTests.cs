using System.Buffers.Binary;
using ChipShift64.N64.Runtime;
using N64.CodeGen;
using N64.Runtime;
using N64.TestSupport;
using Translator.CodeGen;
using Translator.IR;
using Translator.Linker;
using Win16_Runtime;
using Xunit;
using Xunit.Abstractions;

namespace ChipShift64.N64.Runtime.Tests;

/// <summary>The runtime's C port of the x86 ALU (Native/alu.c), run in the emulator, against Win16ManagedAlu.</summary>
public sealed class RuntimeAluTests
{
    private const uint StateAddress = 0x80380000, Stack = 0x80390000;

    private static N64Machine Machine()
    {
        var machine = new N64Machine(new byte[16]);
        machine.Write(RuntimePayload.LoadAddress, RuntimePayload.Bytes);
        return machine;
    }

    private static MachineState RandomState(Random random) => MipsBackendHarness.Decode(Enumerable.Range(0, MachineState.AbiSize).Select(_ => (byte)random.Next(256)).ToArray()) with { };

    private static uint Operand(Random random, int width) => random.Next(4) switch
    {
        0 => 0,
        1 => width == 32 ? 0x80000000 : 1u << (width - 1),
        2 => width == 32 ? uint.MaxValue : (1u << width) - 1,
        _ => (uint)random.NextInt64(0, 1L << 32)
    };

    [Fact]
    public void BinaryUnaryShiftAndMultiplyMatchTheManagedAlu()
    {
        var machine = Machine();
        var random = new Random(64);
        uint binary = RuntimePayload.Exports["__n64_binary"], unary = RuntimePayload.Exports["__n64_unary"];
        uint shift = RuntimePayload.Exports["__n64_shift"], multiply = RuntimePayload.Exports["__n64_multiply"];
        for (int i = 0; i < 20000; i++)
        {
            int width = new[] { 8, 16, 32 }[random.Next(3)];
            var state = RandomState(random);
            uint left = Operand(random, width), right = Operand(random, width);
            var expected = state;
            uint result;
            uint actual;
            string what;
            machine.Write(StateAddress, MipsBackendHarness.Encode(state));
            switch (random.Next(4))
            {
                case 0:
                    {
                        int op = random.Next(9);
                        result = Win16ManagedAlu.Binary(ref expected, op, left, right, width);
                        actual = machine.Call(binary, Stack, 100_000, StateAddress, (uint)(op | width << 8), left, right);
                        what = $"binary {op}";
                        break;
                    }

                case 1:
                    {
                        int op = random.Next(4);
                        result = Win16ManagedAlu.Unary(ref expected, op, left, width);
                        actual = machine.Call(unary, Stack, 100_000, StateAddress, (uint)(op | width << 8), left);
                        what = $"unary {op}";
                        break;
                    }

                case 2:
                    {
                        int op = random.Next(5);
                        uint count = (uint)random.Next(40);
                        result = Win16ManagedAlu.Shift(ref expected, op, left, count, width);
                        actual = machine.Call(shift, Stack, 100_000, StateAddress, (uint)(op | width << 8), left, count);
                        what = $"shift {op} by {count}";
                        break;
                    }

                default:
                    {
                        int signed = random.Next(2);
                        Win16ManagedAlu.Multiply(ref expected, left, width, signed);
                        machine.Call(multiply, Stack, 100_000, StateAddress, left, (uint)(width | signed << 8));
                        result = actual = 0;
                        what = $"multiply signed={signed}";
                        break;
                    }
            }

            var after = MipsBackendHarness.Decode(machine.Read(StateAddress, MachineState.AbiSize));
            Assert.True(result == actual && MipsBackendHarness.Encode(after).AsSpan().SequenceEqual(MipsBackendHarness.Encode(expected)), $"{what} width {width} of {left:X8}, {right:X8}: result {actual:X8} expected {result:X8}; flags {after.Flags:X4} expected {expected.Flags:X4}");
        }
    }
}

/// <summary>Differential tests of the MIPS backend against the IL backend on the same IR.</summary>
public sealed class MipsBackendTests(ITestOutputHelper output)
{
    private static readonly SourceLocation _source = new("synthetic", 0);
    private static readonly ushort[] _selectors = [0x1000, 0x1008, 0x1010, 0x1018];

    private static IrOperand R(X86Register r) => new("Register", r.ToString(), r switch
    {
        >= X86Register.EAX => RegisterWidth.Dword,
        >= X86Register.AL and <= X86Register.DH => RegisterWidth.Byte,
        _ => RegisterWidth.Word
    }, Register: r);

    private static IrOperand I(long value, RegisterWidth? width = null) => new("Immediate", value.ToString(System.Globalization.CultureInfo.InvariantCulture), width, ImmediateValue: value);

    private static IrOperand M(RegisterWidth? width, X86Register? baseRegister = null, X86Register? index = null, int displacement = 0, string? segment = null) => new("Memory", "memory", width, new MemoryReference("memory", width, segment, baseRegister, index, displacement));

    private static IrInstruction Op(string operation, params IrOperand[] operands) => new(operation, operands, _source, operation);

    private static IrInstruction Label(string name) => new("LABEL", [new("Label", name)], _source, name);

    private static IrInstruction Jump(ushort target) => new IrInstruction("FLOW", [I(target, RegisterWidth.Word)], _source, "jmp", CallDistance: CallDistance.Near) { ControlEffect = NativeControlEffect.NearJump };

    private static Win16IlBlock Block(params IrInstruction[] body) => new(new IrFunction("synthetic", [Label("e0"), .. body, Jump(0x1234)]) { ExplicitFrame = true }, ["e0"]);

    private static IEnumerable<Win16IlBlock> SyntheticBlocks()
    {
        var byteRegisters = new[] { X86Register.AL, X86Register.BH, X86Register.CL, X86Register.DH };
        var wordRegisters = new[] { X86Register.AX, X86Register.CX, X86Register.SI, X86Register.BP };
        var dwordRegisters = new[] { X86Register.EAX, X86Register.EDX };
        var widths = new (RegisterWidth Width, X86Register[] Registers, long Immediate)[] { (RegisterWidth.Byte, byteRegisters, 0x9C), (RegisterWidth.Word, wordRegisters, -3), (RegisterWidth.Dword, dwordRegisters, 0x12345678) };
        foreach (string op in new[] { "ADD", "ADC", "SUB", "SBB", "CMP", "AND", "OR", "XOR", "TEST", "MOV" })
        {
            foreach (var (width, registers, immediate) in widths)
            {
                yield return Block(Op(op, R(registers[0]), R(registers[1])));
                yield return Block(Op(op, R(registers[1]), I(immediate)));
                yield return Block(Op(op, M(width, X86Register.BX, X86Register.SI, 7), R(registers[0])));
                yield return Block(Op(op, R(registers[0]), M(width, X86Register.BP, null, -2)));
                yield return Block(Op(op, M(width, null, null, 0x1234, "ES"), I(immediate)));
            }
        }

        foreach (string op in new[] { "INC", "DEC", "NEG", "NOT" })
        {
            foreach (var (width, registers, _) in widths)
            {
                yield return Block(Op(op, R(registers[1])));
                yield return Block(Op(op, M(width, X86Register.DI)));
            }
        }

        foreach (string op in new[] { "SHL", "SHR", "SAR", "RCL", "RCR" })
        {
            foreach (var (width, registers, _) in widths)
            {
                yield return Block(Op(op, R(registers[0]), I(1, RegisterWidth.Byte)));
                yield return Block(Op(op, R(registers[1]), I(3, RegisterWidth.Byte)));
                yield return Block(Op(op, R(registers[1]), R(X86Register.CL)));
                yield return Block(Op(op, M(width, X86Register.BX), R(X86Register.CL)));
            }
        }

        foreach (string op in new[] { "MUL", "IMUL", "DIV", "IDIV" })
        {
            yield return Block(Op(op, R(X86Register.BL)));
            yield return Block(Op(op, R(X86Register.CX)));
            yield return Block(Op(op, M(RegisterWidth.Word, X86Register.SI)));
        }

        yield return Block(Op("MUL", R(X86Register.EBX)));
        yield return Block(Op("IMUL", R(X86Register.ECX)));
        yield return Block(Op("DIV", R(X86Register.EBX)));
        foreach (string op in new[] { "CWD", "CMC", "CLC", "STC", "CLD", "STD", "NOP" })
        {
            yield return Block(Op(op));
        }

        yield return Block(Op("MOV", R(X86Register.DS), R(X86Register.AX)), Op("MOV", R(X86Register.BX), M(RegisterWidth.Word, X86Register.SI)));
        yield return Block(Op("MOV", R(X86Register.AH), R(X86Register.DL)), Op("MOV", R(X86Register.BL), R(X86Register.CH)));
        yield return Block(Op("XCHG", R(X86Register.AX), R(X86Register.DX)));
        yield return Block(Op("XCHG", R(X86Register.BL), R(X86Register.AH)));
        yield return Block(Op("XCHG", M(RegisterWidth.Word, X86Register.BX), R(X86Register.BX)));
        yield return Block(Op("XCHG", R(X86Register.SI), M(RegisterWidth.Word, X86Register.SI, null, 4)));
        yield return Block(Op("LEA", R(X86Register.DI), M(null, X86Register.BP, X86Register.SI, -0x1235)));
        yield return Block(Op("LDS", R(X86Register.SI), M(null, X86Register.BX)));
        yield return Block(Op("LES", R(X86Register.DI), M(null, X86Register.BP, null, 6)));
        yield return Block(Op("PUSH", R(X86Register.AX)), Op("PUSH", I(-1, RegisterWidth.Byte)), Op("PUSH", M(RegisterWidth.Word, X86Register.BX)), Op("POP", R(X86Register.CX)), Op("POP", M(RegisterWidth.Word, X86Register.DI)));
        yield return Block(Op("PUSH", R(X86Register.EAX)), Op("POP", R(X86Register.EDX)));
        yield return Block(Op("PUSH", R(X86Register.DS)), Op("POP", R(X86Register.ES)));
        foreach (string op in new[] { "LODSB", "LODSW", "MOVSB", "MOVSW", "STOSB", "SCASB", "CMPSB", "CMPSW" })
        {
            yield return Block(Op("MOV", R(X86Register.CX), I(5)), Op(op));
            yield return Block(Op("MOV", R(X86Register.CX), I(9)), Op(op) with { Prefix = op is "SCASB" or "CMPSB" or "CMPSW" ? RepeatPrefix.Repe : RepeatPrefix.Rep });
            if (op is "SCASB" or "CMPSB" or "CMPSW")
            {
                yield return Block(Op("MOV", R(X86Register.CX), I(9)), Op(op) with { Prefix = RepeatPrefix.Repne });
            }
        }

        foreach (var condition in Enum.GetValues<BranchCondition>().Where(c => c is not (BranchCondition.None or BranchCondition.CounterZero or BranchCondition.Loop)))
        {
            yield return Branching(Op("J" + condition, new IrOperand("Label", "taken")) with { Condition = condition });
        }

        yield return Branching(Op("JCXZ", new IrOperand("Label", "taken")));
        yield return Branching(Op("LOOP", new IrOperand("Label", "taken")));
        yield return Branching(Op("JMP", new IrOperand("Label", "taken")));
        yield return Block(Op("ADD", R(X86Register.AX), R(X86Register.BX)), Op("ADC", R(X86Register.DX), R(X86Register.CX)), Op("SBB", R(X86Register.SI), I(0)));
        yield return Block(Op("INT", I(0x21)) with { BinarySource = new(1, 0x40, "CD21", "CD", "", []), Size = 2 });
        yield return new(new IrFunction("returns", [Label("e0"), Op("RETF") with { ReturnCleanup = 6 }]) { ExplicitFrame = true }, ["e0"]);
        yield return new(new IrFunction("fault", [Label("e0"), Op("FAULT")]) { ExplicitFrame = true }, ["e0"]);
        yield return new(new IrFunction("interior", [Label("e0"), Op("INC", R(X86Register.AX)), Label("e1"), Op("INC", R(X86Register.BX)), Label("e2"), Jump(0x40)]) { ExplicitFrame = true }, ["e0", "e1", "e2"]);
        yield return new(new IrFunction("call", [Label("e0"), new IrInstruction("FLOW", [R(X86Register.BX)], _source, "call bx", CallDistance: CallDistance.Near) { ControlEffect = NativeControlEffect.NearCall, BinarySource = new(1, 0x80, "FFD3", "FF", "", []), Size = 2 }]) { ExplicitFrame = true }, ["e0"]);
        yield return new(new IrFunction("far", [Label("e0"), new IrInstruction("FLOW", [I(0x10080042, RegisterWidth.Dword)], _source, "call far", CallDistance: CallDistance.Far) { ControlEffect = NativeControlEffect.FarCall, BinarySource = new(1, 0x90, "9A", "9A", "", []), Size = 5 }]) { ExplicitFrame = true }, ["e0"]);

        static Win16IlBlock Branching(IrInstruction branch) => new(new IrFunction("branch", [Label("e0"), branch, Jump(0x1111), Label("taken"), Jump(0x2222)]) { ExplicitFrame = true }, ["e0"]);
    }

    [Fact]
    public void SyntheticBlocksMatchTheIlBackend()
    {
        var blocks = SyntheticBlocks().ToArray();
        var harness = new MipsBackendHarness(blocks, new Dictionary<string, int>(), new Dictionary<string, Win16CodeAddress>(), _selectors);
        int runs = Compare(harness, seeds: 24);
        output.WriteLine($"{blocks.Length} synthetic blocks, {runs} runs, {harness.CodeBytes} bytes of MIPS code");
    }

    [Fact]
    public void EverySuppliedProgramBlockMatchesTheIlBackend()
    {
        string? input = Environment.GetEnvironmentVariable("CHIPS_NE_INPUT");
        if (!File.Exists(input))
        {
            output.WriteLine("Set CHIPS_NE_INPUT to a Win16 executable to compare every one of its translated blocks.");
            return;
        }

        var artifact = NeWholeProgramControlCompiler.Compile(File.ReadAllBytes(input), backend: NeCodeBackend.Ir);
        var harness = new MipsBackendHarness(artifact.Blocks, artifact.SelectorBindings, artifact.AddressBindings, artifact.Selectors.Values.Distinct().Order());
        int runs = Compare(harness, seeds: 1);
        output.WriteLine($"{artifact.Blocks.Count} blocks, {runs} runs, {harness.CodeBytes} bytes of MIPS code");
    }

    private static int Compare(MipsBackendHarness harness, int seeds)
    {
        int runs = 0;
        var failures = new List<string>();
        for (int block = 0; block < harness.Blocks; block++)
        {
            for (int entry = 0; entry < harness.Entries(block); entry++)
            {
                for (int seed = 0; seed < seeds; seed++)
                {
                    var (state, memory) = harness.Scenario(block * 7919 + entry * 31 + seed);
                    var il = harness.RunIl(block, entry, state, memory());
                    var mips = harness.RunMips(block, entry, state, memory());
                    runs++;
                    if (!il.SameAs(mips) && failures.Count < 20)
                    {
                        failures.Add($"block {block} entry {entry} seed {seed}\n  IL   {il.Describe()}\n  MIPS {mips.Describe()}{(il.SameMemory(mips) ? "" : "\n  memory differs")}");
                    }
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
        return runs;
    }
}
