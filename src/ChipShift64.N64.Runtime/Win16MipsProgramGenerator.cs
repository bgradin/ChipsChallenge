using N64.CodeGen;
using Translator.CodeGen;
using Translator.IR;
using Win16_Runtime;

namespace ChipShift64.N64.Runtime;

/// <summary>Translated MIPS code for a whole Win16 program.</summary>
/// <param name="Code">Block bodies, then entry stubs, then import stubs. Position-independent apart from
/// <paramref name="Relocations"/>: absolute <c>j</c>/<c>jal</c> into the fixed-address runtime.</param>
/// <param name="EntryStubs">Per block, per entry label: the offset of the entry's stub, which the runtime
/// calls as <c>u16 entry(Runtime *, State *)</c>.</param>
/// <param name="ImportStubs">Per requested import, the offset of its stub, called the same way.</param>
public sealed record MipsProgram(byte[] Code, IReadOnlyList<MipsRelocation> Relocations, IReadOnlyList<IReadOnlyList<int>> EntryStubs, IReadOnlyList<int> ImportStubs);

/// <summary>An imported procedure served by the runtime's <c>__win16_import_dispatch</c>.</summary>
public readonly record struct MipsImport(ushort Module, ushort Ordinal);

/// <summary>
/// Lowers the normalized whole-program block IR (the input of <see cref="Win16IlProgramGenerator"/>) to
/// MIPS III code for the VR4300, for the Win16-on-N64 runtime (<see cref="RuntimePayload"/>). Instruction semantics,
/// operand widths, approved-target checks and helper order follow the IL lowering one-for-one; memory,
/// control and service operations call the same <c>__win16_*</c> helpers as the AMD64 lowering, and flags
/// come from the runtime's <c>__n64_*</c> port of <see cref="Win16ManagedAlu"/>.
/// </summary>
/// <remarks>
/// Block ABI (see Native/blocks.S): an entry stub jumps to <c>n64_block_enter_k</c>, which
/// saves the C callee-saved registers and enters the body with s0 = Runtime*, s1 = State* (big-endian
/// fields at the MachineState offsets). The body keeps values that must survive helper calls in s2-s7,
/// and leaves with v0 = RET cleanup (or 0 after a control transfer) through <c>n64_block_exit</c>.
/// </remarks>
public sealed class Win16MipsProgramGenerator
{
    public const string EnterSymbolPrefix = "n64_block_enter_";
    public const string ExitSymbol = "n64_block_exit";
    /// <summary>Entry stubs address the code in regions of this many bytes (one <c>ori</c> word index each).</summary>
    public const int EnterRegionBytes = 0x40000;
    public const int EnterRegions = 16;

    // Values that survive helper calls.
    private const Reg Value = Reg.S2, Scratch = Reg.S3, Exchange = Reg.S4, Segment = Reg.S5, Offset = Reg.S6, Other = Reg.S7;
    private const Reg RuntimeRegister = Reg.S0, StateRegister = Reg.S1;
    private const int FlagsOffset = 26, InstructionPointerOffset = 16;

    private static readonly string[] _stringOperations = ["LODSB", "LODSW", "MOVSB", "MOVSW", "STOSB", "SCASB", "CMPSB", "CMPSW"];

    private MipsAssembler _asm = null!;
    private IrFunction _function = null!;
    private IrInstruction _instruction = null!;
    private IReadOnlyDictionary<string, int> _bindings = new Dictionary<string, int>();
    private IReadOnlyDictionary<string, Win16CodeAddress>? _targets;
    private IrModule? _module;
    private readonly Dictionary<string, Label> _labels = new(StringComparer.Ordinal);

    public MipsProgram Generate(IReadOnlyList<Win16IlBlock> blocks, IReadOnlyDictionary<string, int> symbols, IReadOnlyDictionary<string, Win16CodeAddress> targets, IReadOnlyList<MipsImport>? imports = null, IrModule? module = null)
    {
        _asm = new MipsAssembler();
        _bindings = symbols;
        _targets = targets;
        _module = module;
        var entries = new List<Label[]>();
        foreach (var block in blocks)
        {
            entries.Add(Lower(block));
        }

        var stubs = new List<IReadOnlyList<int>>();
        foreach (var labels in entries)
        {
            var offsets = new int[labels.Length];
            for (int i = 0; i < labels.Length; i++)
            {
                offsets[i] = _asm.Position;
                int words = _asm.OffsetOf(labels[i]) / 4;
                int region = words >> 16;
                if (region >= EnterRegions)
                {
                    throw new NotSupportedException($"Translated code exceeds {EnterRegions * EnterRegionBytes / (1024 * 1024)} MiB.");
                }

                _asm.J(EnterSymbolPrefix + region, () => _asm.Ori(Reg.A2, Reg.Zero, words & 0xFFFF));
            }

            stubs.Add(offsets);
        }

        var importStubs = new List<int>();
        foreach (var import in imports ?? [])
        {
            importStubs.Add(_asm.Position);
            _asm.Ori(Reg.A2, Reg.Zero, import.Module);
            _asm.J("__win16_import_dispatch", () => _asm.Ori(Reg.A3, Reg.Zero, import.Ordinal));
        }

        return new(_asm.ToArray(), _asm.Relocations.ToArray(), stubs, importStubs);
    }

    private Label[] Lower(Win16IlBlock block)
    {
        var input = block.Function;
        _function = input;
        _labels.Clear();
        _instruction = input.Instructions.FirstOrDefault() ?? new("NOP", Array.Empty<IrOperand>(), input.Start ?? new("<assembly>", 0), "");
        if (!input.ExplicitFrame)
        {
            Fail("MIPS lowering requires explicit original frames (whole-program blocks)");
        }

        foreach (var item in input.Instructions.Where(i => i.Operation.Equals("LABEL", StringComparison.OrdinalIgnoreCase)))
        {
            if (!_labels.TryAdd(item.Operands.Single().Text, _asm.NewLabel()))
            {
                _instruction = item;
                Fail("duplicate label");
            }
        }

        var entries = block.EntryLabels.Select(l => _labels.TryGetValue(l, out var label)
            ? label
            : throw new UnsupportedInstructionException(input.Name, _instruction, $"entry label '{l}' is not defined")).ToArray();
        foreach (var item in input.Instructions)
        {
            _instruction = item;
            if (item.Operands.Any(o => o.Memory is { Width: null }) && item.Operation is not ("PUSH" or "POP" or "IMUL" or "MUL" or "CALL" or "LEA" or "LDS" or "LES") && !item.Operands.Any(o => o.Kind is "Register" or "Memory" && o.Width is not null))
            {
                Fail("memory operand width is ambiguous; specify word explicitly");
            }

            if (item.Prefix != RepeatPrefix.None && !_stringOperations.Contains(item.Operation))
            {
                Fail($"prefix {item.Prefix} requires a supported string instruction");
            }

            LowerInstruction(item);
        }

        // An unexpected fallthrough must not masquerade as a Win16 return.
        Context();
        Call("__n64_fallthrough");
        Return(0);
        return entries;
    }

    private void LowerInstruction(IrInstruction item)
    {
        var a = _asm;
        switch (item.Operation.ToUpperInvariant())
        {
            case "LABEL":
                a.Bind(_labels[item.Operands.Single().Text]);
                break;
            case "MOV":
                Require(2);
                ValidateBinaryForm();
                Read(item.Operands[1], Value);
                Write(item.Operands[0], Value);
                break;
            case "LEA":
                Require(2);
                if (item.Operands[0].Kind != "Register" || item.Operands[0].Width != RegisterWidth.Word || item.Operands[1].Memory is null)
                {
                    Fail("LEA requires a word register and memory address");
                }

                Address(item.Operands[1].Memory!);
                Write(item.Operands[0], Offset);
                break;
            case "LDS":
            case "LES":
                Require(2);
                if (item.Operands[0].Kind != "Register" || item.Operands[0].Width != RegisterWidth.Word || item.Operands[1].Memory is null)
                {
                    Fail("LDS/LES requires a word register and far-pointer memory operand");
                }

                Address(item.Operands[1].Memory!);
                ReadMemory(RegisterWidth.Dword, Scratch);
                Write(item.Operands[0], Scratch);
                a.Srl(Reg.T2, Scratch, 16);
                StoreRegister(item.Operation == "LDS"
                    ? X86Register.DS
                    : X86Register.ES, Reg.T2);
                break;
            case "CLD":
                Require(0);
                UpdateFlags(0xFBFF, 0);
                break;
            case "STD":
                Require(0);
                UpdateFlags(0xFFFF, 0x400);
                break;
            case "CLC":
                Require(0);
                UpdateFlags(0xFFFE, 0);
                break;
            case "STC":
                Require(0);
                UpdateFlags(0xFFFF, 1);
                break;
            case "CMC":
                Require(0);
                a.Lhu(Reg.T0, FlagsOffset, StateRegister);
                a.Xori(Reg.T0, Reg.T0, 1);
                a.Sh(Reg.T0, FlagsOffset, StateRegister);
                break;
            case "LODSB":
            case "LODSW":
            case "MOVSB":
            case "MOVSW":
            case "STOSB":
            case "SCASB":
            case "CMPSB":
            case "CMPSW":
                Require(0);
                a.Ori(Reg.A2, Reg.Zero, Array.IndexOf(_stringOperations, item.Operation));
                a.Ori(Reg.A3, Reg.Zero, (int)item.Prefix);
                Context();
                Call("__win16_string");
                break;
            case "FLOW":
                LowerFlow(item);
                break;
            case "INT":
                {
                    Require(1);
                    if (item.Operands[0].Kind != "Immediate" || item.Operands[0].ImmediateValue is not (>= 0 and <= 255))
                    {
                        Fail("INT requires an original byte vector");
                    }

                    if (item.BinarySource is { } interruptSource && item.Size is int interruptSize)
                    {
                        SetInstructionPointer(unchecked((ushort)(interruptSource.Offset + interruptSize)));
                    }

                    a.Ori(Reg.A2, Reg.Zero, (int)item.Operands[0].ImmediateValue!.Value);
                    a.Move(Reg.A3, Reg.Zero);
                    Context();
                    Call("__win16_interrupt");
                    // As in the AMD64 lowering, a failed interrupt service ends the block.
                    var resumed = a.NewLabel();
                    a.Bne(Reg.V0, Reg.Zero, resumed);
                    Return(0);
                    a.Bind(resumed);
                    break;
                }

            case "DYNAMICJMP":
                Require(1);
                if (item.CallDistance is not (CallDistance.Near or CallDistance.Far))
                {
                    Fail("indirect jump requires near/far distance");
                }

                if (item.Operands[0].Memory is { } jumpMemory)
                {
                    Address(jumpMemory);
                    ReadMemory(item.CallDistance == CallDistance.Far
                        ? RegisterWidth.Dword
                        : RegisterWidth.Word, Value);
                }
                else
                {
                    if (item.CallDistance != CallDistance.Near || item.Operands[0].Kind != "Register" || item.Operands[0].Width != RegisterWidth.Word)
                    {
                        Fail("near indirect jump requires a word register or pointer memory");
                    }

                    Read(item.Operands[0], Value);
                }

                if (item.CallDistance == CallDistance.Near)
                {
                    OrCodeSegment(Value);
                }

                EmitTail(item.CallDistance == CallDistance.Far);
                break;
            case "DIV":
            case "IDIV":
                Require(1);
                if (item.Operands[0].Kind is not ("Register" or "Memory"))
                {
                    Fail("division requires a register or memory divisor");
                }

                Read(item.Operands[0], Reg.A2);
                a.Ori(Reg.A3, Reg.Zero, (int)Width(item.Operands[0]) | (item.Operation == "IDIV"
                    ? 0x100
                    : 0));
                Context();
                Call("__win16_divide");
                break;
            case "XCHG":
                Require(2);
                ValidateBinaryForm();
                if (item.Operands.Any(o => o.Kind is not ("Register" or "Memory")))
                {
                    Fail("XCHG requires two writable operands");
                }

                Read(item.Operands[1], Scratch);
                Read(item.Operands[0], Exchange);
                // Write memory before changing a register that may participate in its address.
                if (item.Operands[0].Memory is not null)
                {
                    Write(item.Operands[0], Scratch);
                    Write(item.Operands[1], Exchange);
                }
                else
                {
                    Write(item.Operands[1], Exchange);
                    Write(item.Operands[0], Scratch);
                }

                break;
            case "ADD":
            case "ADC":
            case "SUB":
            case "SBB":
            case "CMP":
            case "AND":
            case "OR":
            case "XOR":
            case "TEST":
                Binary(item.Operation.ToUpperInvariant());
                break;
            case "INC":
            case "DEC":
            case "NEG":
            case "NOT":
                Require(1);
                Read(item.Operands[0], Reg.A2);
                Alu("__n64_unary", item.Operation switch
                {
                    "INC" => Win16ManagedAlu.Increment,
                    "DEC" => Win16ManagedAlu.Decrement,
                    "NEG" => Win16ManagedAlu.Negate,
                    _ => Win16ManagedAlu.Not
                }, Width(item.Operands[0]));
                Write(item.Operands[0], Reg.V0);
                break;
            case "MUL":
            case "IMUL":
                Require(1);
                if (item.Operands[0].Kind is not ("Register" or "Memory"))
                {
                    Fail("one-operand multiplication requires a register or memory operand");
                }

                Read(item.Operands[0], Reg.A1);
                a.Ori(Reg.A2, Reg.Zero, (int)Width(item.Operands[0]) | (item.Operation == "IMUL"
                    ? 0x100
                    : 0));
                Call("__n64_multiply", () => a.Move(Reg.A0, StateRegister));
                break;
            case "CWD":
                Require(0);
                a.Lhu(Reg.T0, RegisterOffset(X86Register.AX), StateRegister);
                a.Srl(Reg.T0, Reg.T0, 15);
                a.Subu(Reg.T0, Reg.Zero, Reg.T0);
                StoreRegister(X86Register.DX, Reg.T0);
                break;
            case "PUSH":
                Require(1);
                if (item.Operands[0].Kind == "Register" && item.Operands[0].Width == RegisterWidth.Byte)
                {
                    Fail("x86 cannot PUSH a byte register");
                }

                Read(item.Operands[0], Value);
                if (Width(item.Operands[0]) == RegisterWidth.Dword)
                {
                    a.Srl(Scratch, Value, 16);
                    Push(Scratch);
                }

                Push(Value);
                break;
            case "POP":
                Require(1);
                if (item.Operands[0].Width == RegisterWidth.Byte)
                {
                    Fail("x86 cannot POP a byte operand");
                }

                Pop();
                if (Width(item.Operands[0]) == RegisterWidth.Dword)
                {
                    a.Move(Scratch, Reg.V0);
                    Pop();
                    a.Sll(Reg.V0, Reg.V0, 16);
                    a.Or(Reg.V0, Reg.V0, Scratch);
                }

                Write(item.Operands[0], Reg.V0);
                break;
            case "SHL":
            case "SHR":
            case "SAR":
            case "RCL":
            case "RCR":
                Require(2);
                ReadShiftCount(item.Operands[1], Scratch);
                Read(item.Operands[0], Reg.A2);
                a.Move(Reg.A3, Scratch);
                Alu("__n64_shift", item.Operation switch
                {
                    "SHL" => Win16ManagedAlu.ShiftLeft,
                    "SHR" => Win16ManagedAlu.ShiftRight,
                    "SAR" => Win16ManagedAlu.ShiftArithmeticRight,
                    "RCR" => Win16ManagedAlu.RotateCarryRight,
                    _ => Win16ManagedAlu.RotateCarryLeft
                }, Width(item.Operands[0]));
                Write(item.Operands[0], Reg.V0);
                break;
            case "RET":
            case "RETN":
            case "RETF":
                if ((item.Operation == "RETF"
                    ? CallDistance.Far
                    : CallDistance.Near) != _function.EntryDistance)
                {
                    Fail("return distance disagrees with the registered function entry");
                }

                Return(item.ReturnCleanup ?? 0);
                break;
            case "FAULT":
                Require(0);
                DispatchFault();
                break;
            case "DISPATCH":
                {
                    Require(1);
                    if (item.IndirectTransfer is not { Targets.Count: > 0 } dispatch || dispatch.Distance != CallDistance.Near || dispatch.Targets.Any(t => t.Label is null))
                    {
                        Fail("local dispatch requires a verified nonempty near target set");
                        return;
                    }

                    var fault = a.NewLabel();
                    if (dispatch.TableEntries is int count)
                    {
                        LoadRegister(X86Register.BX, Reg.T0);
                        a.Andi(Reg.T1, Reg.T0, 1);
                        a.Bne(Reg.T1, Reg.Zero, fault);
                        Compare(Reg.T1, Reg.T0, (uint)(count * 2));
                        a.Beq(Reg.T1, Reg.Zero, fault);
                    }

                    Read(item.Operands[0], Value);
                    foreach (var candidate in dispatch.Targets)
                    {
                        a.Li(Reg.T0, candidate.Offset);
                        a.Beq(Value, Reg.T0, Target(candidate.Label!));
                    }

                    a.Bind(fault);
                    DispatchFault();
                    break;
                }

            case "TAIL":
                {
                    Require(1);
                    if (item.IndirectTransfer is not { Targets.Count: 1 })
                    {
                        Fail("tail transfer requires one verified translated target");
                    }

                    string tailName = item.IndirectTransfer!.Targets[0].Function!;
                    if (_targets is null || !_targets.ContainsKey(tailName))
                    {
                        Fail("tail transfer lacks native binding");
                    }

                    var tail = _targets![tailName];
                    if (item.Operands[0].Memory is { } pointerMemory)
                    {
                        Address(pointerMemory);
                        ReadMemory(item.CallDistance == CallDistance.Far
                            ? RegisterWidth.Dword
                            : RegisterWidth.Word, Value);
                        var approved = a.NewLabel();
                        a.Li(Reg.T0, item.CallDistance == CallDistance.Far
                            ? Pack(tail)
                            : tail.Offset);
                        a.Beq(Value, Reg.T0, approved);
                        DispatchFault();
                        a.Bind(approved);
                    }

                    a.Li(Value, Pack(tail));
                    EmitTail(item.CallDistance == CallDistance.Far);
                    break;
                }

            case "CALL":
                LowerCall(item);
                break;
            case "JMP":
                Require(1);
                a.B(Target(item.Operands[0].Text));
                break;
            case "JCXZ":
            case "LOOP":
                Require(1);
                LoadRegister(X86Register.CX, Reg.T0);
                if (item.Operation == "LOOP")
                {
                    a.Addiu(Reg.T0, Reg.T0, -1);
                    a.Andi(Reg.T0, Reg.T0, 0xFFFF);
                    StoreRegister(X86Register.CX, Reg.T0);
                    a.Bne(Reg.T0, Reg.Zero, Target(item.Operands[0].Text));
                }
                else
                {
                    a.Beq(Reg.T0, Reg.Zero, Target(item.Operands[0].Text));
                }

                break;
            case "NOP":
                Require(0);
                break;
            default:
                if (item.Condition != BranchCondition.None)
                {
                    Require(1);
                    ConditionalBranch(item.Condition, Target(item.Operands[0].Text));
                }
                else
                {
                    Fail("no MIPS lowering is registered for this instruction form");
                }

                break;
        }
    }

    private void LowerFlow(IrInstruction item)
    {
        var a = _asm;
        Require(1);
        if (item.ControlEffect is null || !Enum.IsDefined(item.ControlEffect.Value))
        {
            Fail("invalid whole-program control effect");
        }

        Read(item.Operands[0], Value);
        if (item.ControlEffect is NativeControlEffect.NearJump or NativeControlEffect.NearCall && item.CallDistance == CallDistance.Near)
        {
            OrCodeSegment(Value);
        }

        if (item.IndirectTransfer is { } flowSet)
        {
            var accepted = a.NewLabel();
            if (flowSet.Distance == CallDistance.Near)
            {
                a.Andi(Reg.T1, Value, 0xFFFF);
            }

            foreach (var candidate in flowSet.Targets)
            {
                if (candidate.Function is null || _targets is null || !_targets.TryGetValue(candidate.Function, out var address))
                {
                    Fail("whole-program target set has no original-address binding");
                    return;
                }

                if (flowSet.Distance == CallDistance.Near)
                {
                    a.Li(Reg.T0, address.Offset);
                    a.Beq(Reg.T1, Reg.T0, accepted);
                }
                else
                {
                    a.Li(Reg.T0, Pack(address));
                    a.Beq(Value, Reg.T0, accepted);
                }
            }

            DispatchFault();
            a.Bind(accepted);
        }

        if (item.ControlEffect is NativeControlEffect.NearCall or NativeControlEffect.FarCall && item.BinarySource is { } callSource && item.Size is int callSize)
        {
            SetInstructionPointer(unchecked((ushort)(callSource.Offset + callSize)));
        }

        a.Move(Reg.A2, Value);
        a.Ori(Reg.A3, Reg.Zero, (int)item.ControlEffect!.Value);
        Context();
        Call("__win16_flow_transfer");
        Return(0);
    }

    private void LowerCall(IrInstruction item)
    {
        var a = _asm;
        Require(1);
        if (item.BinarySource is { } source)
        {
            // Dispatcher return addresses must refer to the next original Win16 instruction.
            SetInstructionPointer(unchecked((ushort)(source.Offset + item.Size!.Value)));
        }

        if (item.Operands[0].Kind != "Symbol" || item.Operands[0].Text.Contains(':'))
        {
            var operand = item.Operands[0];
            if (operand.Text.Contains(':') && operand.Kind == "Symbol")
            {
                var pair = operand.Text.Split(':');
                if (pair.Length != 2 || !Enum.TryParse<X86Register>(pair[0], true, out var segment) || !Enum.TryParse<X86Register>(pair[1], true, out var offset))
                {
                    Fail("far register pair must be segment:offset registers");
                    return;
                }

                LoadRegister(segment, Reg.T0);
                LoadRegister(offset, Value);
                a.Sll(Reg.T0, Reg.T0, 16);
                a.Or(Value, Value, Reg.T0);
            }
            else if (operand.Memory is not null)
            {
                Address(operand.Memory);
                ReadMemory(item.CallDistance == CallDistance.Far
                    ? RegisterWidth.Dword
                    : RegisterWidth.Word, Value);
            }
            else
            {
                if (item.CallDistance == CallDistance.Far)
                {
                    Fail("far indirect register calls require an explicit segment:offset pair");
                }

                if (operand.Width != RegisterWidth.Word)
                {
                    Fail("near indirect calls require word offsets");
                }

                Read(operand, Value);
            }

            if (item.IndirectTransfer is { } approved)
            {
                var accepted = a.NewLabel();
                foreach (var candidate in approved.Targets)
                {
                    if (_targets is null || candidate.Function is null || !_targets.TryGetValue(candidate.Function, out var address))
                    {
                        Fail("approved indirect call lacks native binding");
                        return;
                    }

                    a.Li(Reg.T0, item.CallDistance == CallDistance.Far
                        ? Pack(address)
                        : address.Offset);
                    a.Beq(Value, Reg.T0, accepted);
                }

                DispatchFault();
                a.Bind(accepted);
            }

            if (item.CallDistance != CallDistance.Far)
            {
                a.Andi(Value, Value, 0xFFFF);
                OrCodeSegment(Value);
            }

            EmitTargetCall(item.CallDistance);
            return;
        }

        if (_targets is not null && _targets.TryGetValue(item.Operands[0].Text, out var target))
        {
            a.Li(Value, Pack(target));
            EmitTargetCall(item.CallDistance);
            return;
        }

        var resolution = Win16ImportResolver.Resolve(item.Operands[0].Text, _module);
        if (resolution.Kind != Win16CallTargetKind.Imported || resolution.Api is null || !resolution.Api.Supported)
        {
            Fail($"CALL target '{item.Operands[0].Text}' is {resolution.Kind}: {resolution.Diagnostic}; implement call linkage or register an API binding");
        }

        if (item.CallDistance != CallDistance.Far)
        {
            Fail("imported procedures require a far call");
        }

        a.Li(Reg.A2, resolution.Api!.ServiceId);
        Context();
        Call("__win16_call_service");
    }

    private void ValidateBinaryForm()
    {
        if (_instruction.Operands[0].Kind is not ("Register" or "Memory"))
        {
            Fail("destination must be a register or memory operand");
        }

        if (_instruction.Operands.Where(o => o.Kind is "Register" or "Memory").Select(Width).Distinct().Count() > 1)
        {
            Fail("binary operand widths do not match");
        }

        if (_instruction.Operands.All(o => o.Memory is not null))
        {
            Fail("memory-to-memory binary instruction forms are not valid 8086 instructions");
        }
    }

    private void Binary(string op)
    {
        Require(2);
        ValidateBinaryForm();
        Read(_instruction.Operands[1], Scratch);
        Read(_instruction.Operands[0], Reg.A2);
        _asm.Move(Reg.A3, Scratch);
        Alu("__n64_binary", op switch
        {
            "ADD" => Win16ManagedAlu.Add,
            "ADC" => Win16ManagedAlu.AddWithCarry,
            "SUB" => Win16ManagedAlu.Subtract,
            "SBB" => Win16ManagedAlu.SubtractWithBorrow,
            "CMP" => Win16ManagedAlu.Compare,
            "AND" => Win16ManagedAlu.And,
            "OR" => Win16ManagedAlu.Or,
            "XOR" => Win16ManagedAlu.Xor,
            _ => Win16ManagedAlu.Test
        }, Width(_instruction.Operands[0]));
        if (op is not ("CMP" or "TEST"))
        {
            Write(_instruction.Operands[0], Reg.V0);
        }
    }

    /// <summary>Calls an ALU helper: a0 = State, a1 = operation | width &lt;&lt; 8; the caller has set a2/a3.</summary>
    private void Alu(string helper, int operation, RegisterWidth width)
    {
        _asm.Ori(Reg.A1, Reg.Zero, operation | (int)width << 8);
        Call(helper, () => _asm.Move(Reg.A0, StateRegister));
    }

    /// <summary>Branches to <paramref name="target"/> when the x86 condition holds for the modeled flags.</summary>
    private void ConditionalBranch(BranchCondition condition, Label target)
    {
        var a = _asm;
        a.Lhu(Reg.T0, FlagsOffset, StateRegister);
        switch (condition)
        {
            case BranchCondition.Equal:
            case BranchCondition.NotEqual:
            case BranchCondition.Below:
            case BranchCondition.AboveOrEqual:
            case BranchCondition.BelowOrEqual:
            case BranchCondition.Above:
            case BranchCondition.Sign:
            case BranchCondition.NotSign:
            case BranchCondition.Overflow:
            case BranchCondition.NotOverflow:
                {
                    int mask = condition switch
                    {
                        BranchCondition.Equal or BranchCondition.NotEqual => 0x40,
                        BranchCondition.Below or BranchCondition.AboveOrEqual => 0x1,
                        BranchCondition.BelowOrEqual or BranchCondition.Above => 0x41,
                        BranchCondition.Sign or BranchCondition.NotSign => 0x80,
                        _ => 0x800
                    };
                    a.Andi(Reg.T0, Reg.T0, mask);
                    if (condition is BranchCondition.Equal or BranchCondition.Below or BranchCondition.BelowOrEqual or BranchCondition.Sign or BranchCondition.Overflow)
                    {
                        a.Bne(Reg.T0, Reg.Zero, target);
                    }
                    else
                    {
                        a.Beq(Reg.T0, Reg.Zero, target);
                    }

                    break;
                }

            case BranchCondition.Less:
            case BranchCondition.GreaterOrEqual:
            case BranchCondition.LessOrEqual:
            case BranchCondition.Greater:
                {
                    // Bit 7 of flags ^ ((flags >> 4) & 0x80) is SF != OF (OF is bit 11); bit 6 stays ZF.
                    a.Srl(Reg.T1, Reg.T0, 4);
                    a.Andi(Reg.T1, Reg.T1, 0x80);
                    a.Xor(Reg.T0, Reg.T0, Reg.T1);
                    a.Andi(Reg.T0, Reg.T0, condition is BranchCondition.Less or BranchCondition.GreaterOrEqual
                        ? 0x80
                        : 0xC0);
                    if (condition is BranchCondition.Less or BranchCondition.LessOrEqual)
                    {
                        a.Bne(Reg.T0, Reg.Zero, target);
                    }
                    else
                    {
                        a.Beq(Reg.T0, Reg.Zero, target);
                    }

                    break;
                }

            default:
                Fail($"condition {condition} is not lowered");
                break;
        }
    }

    /// <summary>Loads the operand's value into <paramref name="destination"/>. Memory reads call a helper, so a
    /// value needed afterwards must already be in s2-s7.</summary>
    private void Read(IrOperand operand, Reg destination)
    {
        if (operand.Kind == "Register")
        {
            LoadRegister(Register(operand), destination);
            return;
        }

        if (operand.Kind == "Immediate")
        {
            _asm.Li(destination, unchecked((uint)ImmediateValue(operand, operand.ImmediateValue ?? ParseImmediate(operand.Text))));
            return;
        }

        if (operand.Kind == "Symbol" && _bindings.TryGetValue(operand.Text, out int constant))
        {
            _asm.Li(destination, unchecked((uint)ImmediateValue(operand, constant)));
            return;
        }

        if (operand.Memory is null)
        {
            Fail($"unresolved operand '{operand.Text}'");
            return;
        }

        Address(operand.Memory);
        ReadMemory(Width(operand), destination);
    }

    /// <summary>Stores <paramref name="source"/> in the operand. <paramref name="source"/> must not be t0-t2 or a0-a3.</summary>
    private void Write(IrOperand operand, Reg source)
    {
        if (operand.Kind == "Register")
        {
            StoreRegister(Register(operand), source);
            return;
        }

        if (operand.Memory is null)
        {
            Fail("destination must be a register or resolved memory reference");
            return;
        }

        Address(operand.Memory);
        // o32 callers extend sub-word arguments: __win16_write_word takes a u16 value.
        if (Width(operand) == RegisterWidth.Word)
        {
            _asm.Andi(Reg.A3, source, 0xFFFF);
        }
        else
        {
            _asm.Move(Reg.A3, source);
        }

        _asm.Move(Reg.A1, Segment);
        _asm.Move(Reg.A2, Offset);
        Call(Width(operand) switch
        {
            RegisterWidth.Byte => "__win16_write_byte",
            RegisterWidth.Dword => "__win16_write_dword",
            _ => "__win16_write_word"
        }, () => _asm.Move(Reg.A0, RuntimeRegister));
    }

    /// <summary>Reads memory at the last <see cref="Address"/> into <paramref name="destination"/>.</summary>
    private void ReadMemory(RegisterWidth width, Reg destination)
    {
        _asm.Move(Reg.A0, RuntimeRegister);
        _asm.Move(Reg.A1, Segment);
        Call(width switch
        {
            RegisterWidth.Byte => "__win16_read_byte",
            RegisterWidth.Dword => "__win16_read_dword",
            _ => "__win16_read_word"
        }, () => _asm.Move(Reg.A2, Offset));
        if (destination != Reg.V0)
        {
            _asm.Move(destination, Reg.V0);
        }
    }

    /// <summary>Computes the effective selector into s5 and the 16-bit offset into s6 (uses t0).</summary>
    private void Address(MemoryReference memory)
    {
        var a = _asm;
        if (!EffectiveAddress.IsLegal8086Addressing(memory.Base, memory.Index))
        {
            Fail("illegal 8086 effective-address registers");
        }

        int displacement = memory.Displacement;
        var arg = _function.Arguments?.FirstOrDefault(x => x.Name == memory.Symbol || (memory.Symbol?.StartsWith(x.Name + "+", StringComparison.Ordinal) == true));
        X86Register? baseRegister = memory.Base;
        string? segment = memory.Segment;
        if (arg is not null)
        {
            if (baseRegister is not null || memory.Index is not null || segment is not null)
            {
                Fail("argument references cannot include explicit base/index or segment overrides");
            }

            baseRegister = X86Register.BP;
            segment = "SS";
            if (memory.Symbol != arg.Name)
            {
                string suffix = memory.Symbol![(arg.Name.Length + 1)..];
                if (!_bindings.TryGetValue(suffix, out int extra))
                {
                    Fail($"unresolved argument field {suffix}");
                }

                displacement += extra;
            }

            displacement += arg.Offset + (_function.EntryDistance == CallDistance.Far
                ? 6
                : 4);
        }
        else if (memory.Symbol is not null)
        {
            if (!_bindings.TryGetValue(memory.Symbol, out int value))
            {
                Fail($"unresolved memory symbol '{memory.Symbol}'");
            }

            displacement += value;
        }

        var registers = new[] { baseRegister, memory.Index }.Where(r => r is not null).Select(r => r!.Value).ToArray();
        if (registers.Length == 0)
        {
            a.Li(Offset, unchecked((uint)displacement) & 0xFFFF);
        }
        else
        {
            LoadRegister(registers[0], Offset);
            if (registers.Length > 1)
            {
                LoadRegister(registers[1], Reg.T0);
                a.Addu(Offset, Offset, Reg.T0);
            }

            AddConstant(Offset, displacement);
            a.Andi(Offset, Offset, 0xFFFF);
        }

        var segmentRegister = segment is not null
            ? Enum.TryParse<X86Register>(segment, true, out var parsed) && parsed is X86Register.CS or X86Register.DS or X86Register.ES or X86Register.SS
                ? parsed
                : throw new UnsupportedInstructionException(_function.Name, _instruction, "invalid segment override")
            : baseRegister == X86Register.BP || memory.Index == X86Register.BP
                ? X86Register.SS
                : X86Register.DS;
        LoadRegister(segmentRegister, Segment);
    }

    private void AddConstant(Reg register, int value)
    {
        value &= 0xFFFF;
        if (value == 0)
        {
            return;
        }

        // Only the low 16 bits of the sum are used, so a word displacement is a signed 16-bit add.
        _asm.Addiu(register, register, unchecked((short)value));
    }

    private void Push(Reg source)
    {
        var a = _asm;
        a.Lhu(Reg.A2, RegisterOffset(X86Register.SP), StateRegister);
        a.Addiu(Reg.A2, Reg.A2, -2);
        a.Andi(Reg.A2, Reg.A2, 0xFFFF);
        a.Sh(Reg.A2, RegisterOffset(X86Register.SP), StateRegister);
        a.Lhu(Reg.A1, RegisterOffset(X86Register.SS), StateRegister);
        a.Andi(Reg.A3, source, 0xFFFF);
        Call("__win16_write_word", () => a.Move(Reg.A0, RuntimeRegister));
    }

    /// <summary>Pops a word into v0.</summary>
    private void Pop()
    {
        var a = _asm;
        a.Lhu(Reg.A2, RegisterOffset(X86Register.SP), StateRegister);
        a.Addiu(Reg.T0, Reg.A2, 2);
        a.Sh(Reg.T0, RegisterOffset(X86Register.SP), StateRegister);
        a.Lhu(Reg.A1, RegisterOffset(X86Register.SS), StateRegister);
        Call("__win16_read_word", () => a.Move(Reg.A0, RuntimeRegister));
    }

    private void ReadShiftCount(IrOperand operand, Reg destination)
    {
        if (operand.Kind == "Register" && Register(operand) == X86Register.CL)
        {
            LoadRegister(X86Register.CL, destination);
            return;
        }

        if (operand.Kind != "Immediate" && !(operand.Kind == "Symbol" && _bindings.ContainsKey(operand.Text)))
        {
            Fail("shift count must be an immediate, bound constant or CL");
        }

        Read(operand, destination);
    }

    private void UpdateFlags(int and, int or)
    {
        _asm.Lhu(Reg.T0, FlagsOffset, StateRegister);
        if (and != 0xFFFF)
        {
            _asm.Andi(Reg.T0, Reg.T0, and);
        }

        if (or != 0)
        {
            _asm.Ori(Reg.T0, Reg.T0, or);
        }

        _asm.Sh(Reg.T0, FlagsOffset, StateRegister);
    }

    private void SetInstructionPointer(ushort value)
    {
        _asm.Li(Reg.T0, value);
        _asm.Sh(Reg.T0, InstructionPointerOffset, StateRegister);
    }

    /// <summary>Puts CS in the high word of the 16-bit offset in <paramref name="register"/>.</summary>
    private void OrCodeSegment(Reg register)
    {
        LoadRegister(X86Register.CS, Reg.T0);
        _asm.Sll(Reg.T0, Reg.T0, 16);
        _asm.Or(register, register, Reg.T0);
    }

    private void EmitTargetCall(CallDistance distance)
    {
        _asm.Move(Reg.A2, Value);
        _asm.Ori(Reg.A3, Reg.Zero, distance == CallDistance.Far
            ? 1
            : 0);
        Context();
        Call("__win16_call_target");
    }

    private void EmitTail(bool far)
    {
        _asm.Move(Reg.A2, Value);
        _asm.Ori(Reg.A3, Reg.Zero, far
            ? 1
            : 0);
        Context();
        Call("__win16_tail_target");
        _asm.J(ExitSymbol);
    }

    private void DispatchFault()
    {
        Context();
        Call("__win16_dispatch_fault");
        Return(0);
    }

    /// <summary>Leaves the block with v0 = <paramref name="cleanup"/>.</summary>
    private void Return(int cleanup) => _asm.J(ExitSymbol, () => _asm.Ori(Reg.V0, Reg.Zero, cleanup));

    /// <summary>a0 = Runtime*, a1 = State* (a2/a3 are set by the caller).</summary>
    private void Context()
    {
        _asm.Move(Reg.A0, RuntimeRegister);
        _asm.Move(Reg.A1, StateRegister);
    }

    private void Call(string symbol, Action? delaySlot = null) => _asm.Jal(symbol, delaySlot);

    /// <summary>destination = value &lt; constant (unsigned), for 16-bit values.</summary>
    private void Compare(Reg destination, Reg value, uint constant)
    {
        if (constant <= 0x7FFF)
        {
            _asm.Sltiu(destination, value, (int)constant);
        }
        else
        {
            _asm.Li(Reg.T2, constant);
            _asm.Sltu(destination, value, Reg.T2);
        }
    }

    private Label Target(string name) => _labels.TryGetValue(name, out var label)
        ? label
        : throw new UnsupportedInstructionException(_function.Name, _instruction, $"unresolved branch target '{name}'");

    /// <summary>Byte offset of a register's word in the big-endian State; byte registers add 1 for the low half.</summary>
    public static int RegisterOffset(X86Register r) => r switch
    {
        X86Register.AX or X86Register.AH or X86Register.EAX => 0,
        X86Register.AL => 1,
        X86Register.BX or X86Register.BH or X86Register.EBX => 2,
        X86Register.BL => 3,
        X86Register.CX or X86Register.CH or X86Register.ECX => 4,
        X86Register.CL => 5,
        X86Register.DX or X86Register.DH or X86Register.EDX => 6,
        X86Register.DL => 7,
        X86Register.SI or X86Register.ESI => 8,
        X86Register.DI or X86Register.EDI => 10,
        X86Register.BP or X86Register.EBP => 12,
        X86Register.SP or X86Register.ESP => 14,
        X86Register.CS => 18,
        X86Register.DS => 20,
        X86Register.ES => 22,
        X86Register.SS => 24,
        _ => throw new ArgumentOutOfRangeException(nameof(r))
    };

    private static int HighOffset(X86Register r) => 28 + 2 * (r - X86Register.EAX);

    private void LoadRegister(X86Register r, Reg destination)
    {
        int offset = RegisterOffset(r);
        if (r is >= X86Register.EAX)
        {
            _asm.Lhu(Reg.T9, HighOffset(r), StateRegister);
            _asm.Lhu(destination, offset, StateRegister);
            _asm.Sll(Reg.T9, Reg.T9, 16);
            _asm.Or(destination, destination, Reg.T9);
        }
        else if (r is >= X86Register.AL and <= X86Register.DH)
        {
            _asm.Lbu(destination, offset, StateRegister);
        }
        else
        {
            _asm.Lhu(destination, offset, StateRegister);
        }
    }

    private void StoreRegister(X86Register r, Reg source)
    {
        int offset = RegisterOffset(r);
        if (r is >= X86Register.EAX)
        {
            _asm.Sh(source, offset, StateRegister);
            _asm.Srl(Reg.T9, source, 16);
            _asm.Sh(Reg.T9, HighOffset(r), StateRegister);
        }
        else if (r is >= X86Register.AL and <= X86Register.DH)
        {
            _asm.Sb(source, offset, StateRegister);
        }
        else
        {
            _asm.Sh(source, offset, StateRegister);
        }
    }

    private static uint Pack(Win16CodeAddress a) => (uint)a.Segment << 16 | a.Offset;

    private RegisterWidth Width(IrOperand operand) => operand.Kind is "Immediate" or "Symbol"
        ? operand.Width == RegisterWidth.Dword
            ? RegisterWidth.Dword
            : RegisterWidth.Word
        : operand.Width ?? _instruction.Operands.FirstOrDefault(o => o.Kind == "Register")?.Width ?? RegisterWidth.Word;

    private static X86Register Register(IrOperand operand) => operand.Register ?? Enum.Parse<X86Register>(operand.Text, true);

    private int ImmediateValue(IrOperand operand, long value)
    {
        var width = _instruction.Operation is "PUSH" or "FLOW"
            ? (operand.Width == RegisterWidth.Dword
                ? RegisterWidth.Dword
                : RegisterWidth.Word)
            : _instruction.Operands.FirstOrDefault(o => o.Kind is "Register" or "Memory") is { } dest
                ? Width(dest)
                : RegisterWidth.Word;
        if (operand.Width == RegisterWidth.Byte && width != RegisterWidth.Byte)
        {
            if (value is < -128 or > 255)
            {
                Fail("encoded byte immediate is outside -128..255");
            }

            return unchecked((sbyte)value);
        }

        if (width == RegisterWidth.Dword)
        {
            if (value < int.MinValue || value > uint.MaxValue)
            {
                Fail("dword immediate out of range");
            }

            return unchecked((int)value);
        }

        if (width == RegisterWidth.Byte)
        {
            if (value is < -128 or > 255)
            {
                Fail("byte immediate out of range");
            }
        }
        else if (value is < short.MinValue or > ushort.MaxValue)
        {
            Fail("word immediate is outside -32768..65535");
        }

        return (int)value;
    }

    private static long ParseImmediate(string text)
    {
        bool negative = text.StartsWith('-');
        string value = text.TrimStart('+', '-');
        long result = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToInt64(value[2..], 16)
            : long.Parse(value);
        return negative
            ? -result
            : result;
    }

    private void Require(int count)
    {
        if (_instruction.Operands.Count != count)
        {
            Fail($"expected {count} operands");
        }
    }

    private void Fail(string reason) => throw new UnsupportedInstructionException(_function.Name, _instruction, reason);
}
