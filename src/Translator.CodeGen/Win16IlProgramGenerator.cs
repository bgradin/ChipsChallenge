using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using Translator.IR;
using Win16_Runtime;

namespace Translator.CodeGen;

/// <summary>One translated original basic block: its normalized IR and the original-instruction entry labels
/// (index 0 is the block start). Index order matches <see cref="Win16ManagedCode"/> entry numbers.</summary>
public sealed record Win16IlBlock(IrFunction Function, IReadOnlyList<string> EntryLabels);

/// <summary>
/// Lowers the same normalized IR used by <see cref="Win16BodyCodeGenerator"/> to a persisted .NET assembly.
/// The host JIT compiles each block to the running architecture (arm64 or x64), so translated code does not
/// depend on AMD64 machine code. Instruction semantics, operand widths, approved-target checks and helper
/// order follow the AMD64 lowering one-for-one; flags use <see cref="Win16ManagedAlu"/>.
/// </summary>
public sealed class Win16IlProgramGenerator
{
    public const string BlocksTypeName = "Win16.Translated.Blocks";
    private static readonly Type _state = typeof(MachineState);
    private static readonly Type[] _parameters = [typeof(Win16ManagedRoute), typeof(MachineState).MakeByRefType(), typeof(int)];
    private ILGenerator _il = null!;
    private IrFunction _function = null!;
    private IrInstruction _instruction = null!;
    private IReadOnlyDictionary<string, int> _bindings = new Dictionary<string, int>();
    private IReadOnlyDictionary<string, Win16CodeAddress>? _targets;
    private IrModule? _module;
    private readonly Dictionary<string, Label> _labels = new(StringComparer.Ordinal);
    private LocalBuilder _value = null!, _scratch = null!, _other = null!, _exchange = null!, _segment = null!, _offset = null!;

    public byte[] Generate(string assemblyName, IReadOnlyList<Win16IlBlock> blocks, IReadOnlyDictionary<string, int> symbols, IReadOnlyDictionary<string, Win16CodeAddress> targets, IrModule? module = null)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(assemblyName), typeof(object).Assembly);
        var type = assembly.DefineDynamicModule(assemblyName).DefineType(BlocksTypeName, TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class);
        _bindings = symbols;
        _targets = targets;
        _module = module;
        for (int i = 0; i < blocks.Count; i++)
        {
            var method = type.DefineMethod(Win16ManagedCode.BlockMethodName(i), MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, typeof(ushort), _parameters);
            method.DefineParameter(1, ParameterAttributes.None, "route");
            method.DefineParameter(2, ParameterAttributes.None, "state");
            method.DefineParameter(3, ParameterAttributes.None, "entry");
            Lower(method.GetILGenerator(), blocks[i]);
        }

        type.CreateType();
        using var stream = new MemoryStream();
        assembly.Save(stream);
        return stream.ToArray();
    }

    private void Lower(ILGenerator il, Win16IlBlock block)
    {
        var input = block.Function;
        _il = il;
        _function = input;
        _labels.Clear();
        _instruction = input.Instructions.FirstOrDefault() ?? new("NOP", Array.Empty<IrOperand>(), input.Start ?? new("<assembly>", 0), "");
        if (!input.ExplicitFrame)
        {
            Fail("IL lowering requires explicit original frames (whole-program blocks)");
        }

        _value = il.DeclareLocal(typeof(uint));
        _scratch = il.DeclareLocal(typeof(uint));
        _other = il.DeclareLocal(typeof(uint));
        _exchange = il.DeclareLocal(typeof(uint));
        _segment = il.DeclareLocal(typeof(int));
        _offset = il.DeclareLocal(typeof(int));
        foreach (var item in input.Instructions.Where(i => i.Operation.Equals("LABEL", StringComparison.OrdinalIgnoreCase)))
        {
            if (!_labels.TryAdd(item.Operands.Single().Text, il.DefineLabel()))
            {
                _instruction = item;
                Fail("duplicate label");
            }
        }

        if (block.EntryLabels.Count > 1)
        {
            var targets = block.EntryLabels.Select(l => _labels.TryGetValue(l, out var label)
                ? label
                : throw new UnsupportedInstructionException(input.Name, _instruction, $"entry label '{l}' is not defined")).ToArray();
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Switch, targets);
        }

        foreach (var item in input.Instructions)
        {
            _instruction = item;
            if (item.Operands.Any(o => o.Memory is { Width: null }) && item.Operation is not ("PUSH" or "POP" or "IMUL" or "MUL" or "CALL" or "LEA" or "LDS" or "LES") && !item.Operands.Any(o => o.Kind is "Register" or "Memory" && o.Width is not null))
            {
                Fail("memory operand width is ambiguous; specify word explicitly");
            }

            if (item.Prefix != RepeatPrefix.None && item.Operation is not ("LODSB" or "LODSW" or "MOVSB" or "MOVSW" or "STOSB" or "SCASB" or "CMPSB" or "CMPSW"))
            {
                Fail($"prefix {item.Prefix} requires a supported string instruction");
            }

            LowerInstruction(item);
        }

        // An unexpected fallthrough must not masquerade as a Win16 return.
        Throw(nameof(Win16ManagedHelpers.Fallthrough));
    }

    private void LowerInstruction(IrInstruction item)
    {
        var il = _il;
        switch (item.Operation.ToUpperInvariant())
        {
            case "LABEL":
                il.MarkLabel(_labels[item.Operands.Single().Text]);
                break;
            case "MOV":
                Require(2);
                ValidateBinaryForm();
                Read(item.Operands[1]);
                Write(item.Operands[0]);
                break;
            case "LEA":
                Require(2);
                if (item.Operands[0].Kind != "Register" || item.Operands[0].Width != RegisterWidth.Word || item.Operands[1].Memory is null)
                {
                    Fail("LEA requires a word register and memory address");
                }

                Address(item.Operands[1].Memory!);
                il.Emit(OpCodes.Ldloc, _offset);
                Write(item.Operands[0]);
                break;
            case "LDS":
            case "LES":
                Require(2);
                if (item.Operands[0].Kind != "Register" || item.Operands[0].Width != RegisterWidth.Word || item.Operands[1].Memory is null)
                {
                    Fail("LDS/LES requires a word register and far-pointer memory operand");
                }

                Address(item.Operands[1].Memory!);
                ReadMemory(RegisterWidth.Dword);
                il.Emit(OpCodes.Stloc, _scratch);
                il.Emit(OpCodes.Ldloc, _scratch);
                Write(item.Operands[0]);
                il.Emit(OpCodes.Ldloc, _scratch);
                il.Emit(OpCodes.Ldc_I4, 16);
                il.Emit(OpCodes.Shr_Un);
                StoreRegister(item.Operation == "LDS"
                    ? X86Register.DS
                    : X86Register.ES);
                break;
            case "CLD":
            case "STD":
                Require(0);
                // STD sets only DF, as in the AMD64 lowering (OR 0x400); it must not clear the other flags.
                UpdateFlags(item.Operation == "CLD"
                    ? ~0x400
                    : -1, item.Operation == "STD"
                    ? 0x400
                    : 0);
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
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldc_I4, Array.IndexOf(new[] { "LODSB", "LODSW", "MOVSB", "MOVSW", "STOSB", "SCASB", "CMPSB", "CMPSW" }, item.Operation));
                il.Emit(OpCodes.Ldc_I4, (int)item.Prefix);
                Helper(nameof(Win16ManagedHelpers.String));
                break;
            case "FLOW":
                {
                    Require(1);
                    if (item.ControlEffect is null || !Enum.IsDefined(item.ControlEffect.Value))
                    {
                        Fail("invalid whole-program control effect");
                    }

                    Read(item.Operands[0]);
                    if (item.ControlEffect is NativeControlEffect.NearJump or NativeControlEffect.NearCall && item.CallDistance == CallDistance.Near)
                    {
                        OrCodeSegment();
                    }

                    il.Emit(OpCodes.Stloc, _value);
                    if (item.IndirectTransfer is { } flowSet)
                    {
                        var accepted = il.DefineLabel();
                        foreach (var candidate in flowSet.Targets)
                        {
                            if (candidate.Function is null || _targets is null || !_targets.TryGetValue(candidate.Function, out var address))
                            {
                                Fail("whole-program target set has no original-address binding");
                                return;
                            }

                            il.Emit(OpCodes.Ldloc, _value);
                            if (flowSet.Distance == CallDistance.Near)
                            {
                                il.Emit(OpCodes.Ldc_I4, 0xFFFF);
                                il.Emit(OpCodes.And);
                                il.Emit(OpCodes.Ldc_I4, (int)address.Offset);
                            }
                            else
                            {
                                il.Emit(OpCodes.Ldc_I4, Pack(address));
                            }

                            il.Emit(OpCodes.Beq, accepted);
                        }

                        Throw(nameof(Win16ManagedHelpers.DispatchFault));
                        il.MarkLabel(accepted);
                    }

                    if (item.ControlEffect is NativeControlEffect.NearCall or NativeControlEffect.FarCall && item.BinarySource is { } callSource && item.Size is int callSize)
                    {
                        SetInstructionPointer(unchecked((ushort)(callSource.Offset + callSize)));
                    }

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldloc, _value);
                    il.Emit(OpCodes.Ldc_I4, (int)item.ControlEffect!.Value);
                    Helper(nameof(Win16ManagedHelpers.Flow));
                    Return(0);
                    break;
                }

            case "INT":
                Require(1);
                if (item.Operands[0].Kind != "Immediate" || item.Operands[0].ImmediateValue is not (>= 0 and <= 255))
                {
                    Fail("INT requires an original byte vector");
                }

                if (item.BinarySource is { } interruptSource && item.Size is int interruptSize)
                {
                    SetInstructionPointer(unchecked((ushort)(interruptSource.Offset + interruptSize)));
                }

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldc_I4, (int)item.Operands[0].ImmediateValue!.Value);
                Helper(nameof(Win16ManagedHelpers.Interrupt));
                break;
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
                        : RegisterWidth.Word);
                }
                else
                {
                    if (item.CallDistance != CallDistance.Near || item.Operands[0].Kind != "Register" || item.Operands[0].Width != RegisterWidth.Word)
                    {
                        Fail("near indirect jump requires a word register or pointer memory");
                    }

                    Read(item.Operands[0]);
                }

                if (item.CallDistance == CallDistance.Near)
                {
                    OrCodeSegment();
                }

                il.Emit(OpCodes.Stloc, _value);
                EmitTail(item.CallDistance == CallDistance.Far);
                break;
            case "DIV":
            case "IDIV":
                Require(1);
                if (item.Operands[0].Kind is not ("Register" or "Memory"))
                {
                    Fail("division requires a register or memory divisor");
                }

                Read(item.Operands[0]);
                il.Emit(OpCodes.Stloc, _value);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldloc, _value);
                il.Emit(OpCodes.Ldc_I4, (int)Width(item.Operands[0]) | (item.Operation == "IDIV"
                    ? 0x100
                    : 0));
                Helper(nameof(Win16ManagedHelpers.Divide));
                break;
            case "XCHG":
                Require(2);
                ValidateBinaryForm();
                if (item.Operands.Any(o => o.Kind is not ("Register" or "Memory")))
                {
                    Fail("XCHG requires two writable operands");
                }

                Read(item.Operands[1]);
                il.Emit(OpCodes.Stloc, _scratch);
                Read(item.Operands[0]);
                il.Emit(OpCodes.Stloc, _exchange);
                // Write memory before changing a register that may participate in its address.
                if (item.Operands[0].Memory is not null)
                {
                    il.Emit(OpCodes.Ldloc, _scratch);
                    Write(item.Operands[0]);
                    il.Emit(OpCodes.Ldloc, _exchange);
                    Write(item.Operands[1]);
                }
                else
                {
                    il.Emit(OpCodes.Ldloc, _exchange);
                    Write(item.Operands[1]);
                    il.Emit(OpCodes.Ldloc, _scratch);
                    Write(item.Operands[0]);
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
                Read(item.Operands[0]);
                il.Emit(OpCodes.Stloc, _value);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldc_I4, item.Operation switch
                {
                    "INC" => Win16ManagedAlu.Increment,
                    "DEC" => Win16ManagedAlu.Decrement,
                    "NEG" => Win16ManagedAlu.Negate,
                    _ => Win16ManagedAlu.Not
                });
                il.Emit(OpCodes.Ldloc, _value);
                il.Emit(OpCodes.Ldc_I4, (int)Width(item.Operands[0]));
                Alu(nameof(Win16ManagedAlu.Unary));
                Write(item.Operands[0]);
                break;
            case "MUL":
            case "IMUL":
                Require(1);
                if (item.Operands[0].Kind is not ("Register" or "Memory"))
                {
                    Fail("one-operand multiplication requires a register or memory operand");
                }

                Read(item.Operands[0]);
                il.Emit(OpCodes.Stloc, _value);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldloc, _value);
                il.Emit(OpCodes.Ldc_I4, (int)Width(item.Operands[0]));
                il.Emit(OpCodes.Ldc_I4, item.Operation == "IMUL"
                    ? 1
                    : 0);
                Alu(nameof(Win16ManagedAlu.Multiply));
                break;
            case "CWD":
                {
                    Require(0);
                    var negative = il.DefineLabel();
                    var done = il.DefineLabel();
                    LoadRegister(X86Register.AX);
                    il.Emit(OpCodes.Ldc_I4, 0x8000);
                    il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Brtrue, negative);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Br, done);
                    il.MarkLabel(negative);
                    il.Emit(OpCodes.Ldc_I4, 0xFFFF);
                    il.MarkLabel(done);
                    StoreRegister(X86Register.DX);
                    break;
                }

            case "PUSH":
                Require(1);
                if (item.Operands[0].Kind == "Register" && item.Operands[0].Width == RegisterWidth.Byte)
                {
                    Fail("x86 cannot PUSH a byte register");
                }

                Read(item.Operands[0]);
                il.Emit(OpCodes.Stloc, _value);
                if (Width(item.Operands[0]) == RegisterWidth.Dword)
                {
                    il.Emit(OpCodes.Ldloc, _value);
                    il.Emit(OpCodes.Ldc_I4, 16);
                    il.Emit(OpCodes.Shr_Un);
                    Push();
                }

                il.Emit(OpCodes.Ldloc, _value);
                Push();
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
                    il.Emit(OpCodes.Stloc, _scratch);
                    Pop();
                    il.Emit(OpCodes.Ldc_I4, 16);
                    il.Emit(OpCodes.Shl);
                    il.Emit(OpCodes.Ldloc, _scratch);
                    il.Emit(OpCodes.Or);
                }

                Write(item.Operands[0]);
                break;
            case "CMC":
                Require(0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldfld, Field("Flags"));
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Xor);
                il.Emit(OpCodes.Conv_U2);
                il.Emit(OpCodes.Stfld, Field("Flags"));
                break;
            case "CLC":
            case "STC":
                Require(0);
                UpdateFlags(item.Operation == "CLC"
                    ? ~1
                    : -1, item.Operation == "STC"
                    ? 1
                    : 0);
                break;
            case "SHL":
            case "SHR":
            case "SAR":
            case "RCL":
            case "RCR":
                Require(2);
                ReadShiftCount(item.Operands[1]);
                il.Emit(OpCodes.Stloc, _scratch);
                Read(item.Operands[0]);
                il.Emit(OpCodes.Stloc, _value);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldc_I4, item.Operation switch
                {
                    "SHL" => Win16ManagedAlu.ShiftLeft,
                    "SHR" => Win16ManagedAlu.ShiftRight,
                    "SAR" => Win16ManagedAlu.ShiftArithmeticRight,
                    "RCR" => Win16ManagedAlu.RotateCarryRight,
                    _ => Win16ManagedAlu.RotateCarryLeft
                });
                il.Emit(OpCodes.Ldloc, _value);
                il.Emit(OpCodes.Ldloc, _scratch);
                il.Emit(OpCodes.Ldc_I4, (int)Width(item.Operands[0]));
                Alu(nameof(Win16ManagedAlu.Shift));
                Write(item.Operands[0]);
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
                Throw(nameof(Win16ManagedHelpers.DispatchFault));
                break;
            case "DISPATCH":
                {
                    Require(1);
                    if (item.IndirectTransfer is not { Targets.Count: > 0 } dispatch || dispatch.Distance != CallDistance.Near || dispatch.Targets.Any(t => t.Label is null))
                    {
                        Fail("local dispatch requires a verified nonempty near target set");
                        return;
                    }

                    var fault = il.DefineLabel();
                    if (dispatch.TableEntries is int count)
                    {
                        LoadRegister(X86Register.BX);
                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Brtrue, fault);
                        LoadRegister(X86Register.BX);
                        il.Emit(OpCodes.Ldc_I4, count * 2);
                        il.Emit(OpCodes.Bge_Un, fault);
                    }

                    Read(item.Operands[0]);
                    il.Emit(OpCodes.Stloc, _value);
                    foreach (var candidate in dispatch.Targets)
                    {
                        il.Emit(OpCodes.Ldloc, _value);
                        il.Emit(OpCodes.Ldc_I4, (int)candidate.Offset);
                        il.Emit(OpCodes.Beq, Target(candidate.Label!));
                    }

                    il.MarkLabel(fault);
                    Throw(nameof(Win16ManagedHelpers.DispatchFault));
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
                            : RegisterWidth.Word);
                        var approved = il.DefineLabel();
                        il.Emit(OpCodes.Ldc_I4, item.CallDistance == CallDistance.Far
                            ? Pack(tail)
                            : tail.Offset);
                        il.Emit(OpCodes.Beq, approved);
                        Throw(nameof(Win16ManagedHelpers.DispatchFault));
                        il.MarkLabel(approved);
                    }

                    il.Emit(OpCodes.Ldc_I4, Pack(tail));
                    il.Emit(OpCodes.Stloc, _value);
                    EmitTail(item.CallDistance == CallDistance.Far);
                    break;
                }

            case "CALL":
                LowerCall(item);
                break;
            case "JMP":
                Require(1);
                il.Emit(OpCodes.Br, Target(item.Operands[0].Text));
                break;
            case "JCXZ":
            case "LOOP":
                Require(1);
                if (item.Operation == "LOOP")
                {
                    LoadRegister(X86Register.CX);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Sub);
                    il.Emit(OpCodes.Ldc_I4, 0xFFFF);
                    il.Emit(OpCodes.And);
                    StoreRegister(X86Register.CX);
                }

                LoadRegister(X86Register.CX);
                il.Emit(item.Operation == "LOOP"
                    ? OpCodes.Brtrue
                    : OpCodes.Brfalse, Target(item.Operands[0].Text));
                break;
            case "NOP":
                Require(0);
                break;
            default:
                if (item.Condition != BranchCondition.None)
                {
                    Require(1);
                    if (item.Condition is BranchCondition.CounterZero or BranchCondition.Loop)
                    {
                        Fail($"condition {item.Condition} is not lowered");
                    }

                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, Field("Flags"));
                    il.Emit(OpCodes.Ldc_I4, (int)item.Condition);
                    Alu(nameof(Win16ManagedAlu.Condition));
                    il.Emit(OpCodes.Brtrue, Target(item.Operands[0].Text));
                }
                else
                {
                    Fail("no IL lowering is registered for this instruction form");
                }

                break;
        }
    }

    private void LowerCall(IrInstruction item)
    {
        var il = _il;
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

                LoadRegister(segment);
                il.Emit(OpCodes.Ldc_I4, 16);
                il.Emit(OpCodes.Shl);
                LoadRegister(offset);
                il.Emit(OpCodes.Or);
            }
            else if (operand.Memory is not null)
            {
                Address(operand.Memory);
                ReadMemory(item.CallDistance == CallDistance.Far
                    ? RegisterWidth.Dword
                    : RegisterWidth.Word);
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

                Read(operand);
            }

            il.Emit(OpCodes.Stloc, _value);
            if (item.IndirectTransfer is { } approved)
            {
                var accepted = il.DefineLabel();
                foreach (var candidate in approved.Targets)
                {
                    if (_targets is null || candidate.Function is null || !_targets.TryGetValue(candidate.Function, out var address))
                    {
                        Fail("approved indirect call lacks native binding");
                        return;
                    }

                    il.Emit(OpCodes.Ldloc, _value);
                    il.Emit(OpCodes.Ldc_I4, item.CallDistance == CallDistance.Far
                        ? Pack(address)
                        : address.Offset);
                    il.Emit(OpCodes.Beq, accepted);
                }

                Throw(nameof(Win16ManagedHelpers.DispatchFault));
                il.MarkLabel(accepted);
            }

            if (item.CallDistance != CallDistance.Far)
            {
                il.Emit(OpCodes.Ldloc, _value);
                il.Emit(OpCodes.Ldc_I4, 0xFFFF);
                il.Emit(OpCodes.And);
                OrCodeSegment();
                il.Emit(OpCodes.Stloc, _value);
            }

            EmitTargetCall(item.CallDistance);
            return;
        }

        if (_targets is not null && _targets.TryGetValue(item.Operands[0].Text, out var target))
        {
            il.Emit(OpCodes.Ldc_I4, Pack(target));
            il.Emit(OpCodes.Stloc, _value);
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

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4, (int)resolution.Api!.ServiceId);
        Helper(nameof(Win16ManagedHelpers.Service));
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
        var il = _il;
        Require(2);
        ValidateBinaryForm();
        Read(_instruction.Operands[1]);
        il.Emit(OpCodes.Stloc, _scratch);
        Read(_instruction.Operands[0]);
        il.Emit(OpCodes.Stloc, _value);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4, op switch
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
        });
        il.Emit(OpCodes.Ldloc, _value);
        il.Emit(OpCodes.Ldloc, _scratch);
        il.Emit(OpCodes.Ldc_I4, (int)Width(_instruction.Operands[0]));
        Alu(nameof(Win16ManagedAlu.Binary));
        if (op is "CMP" or "TEST")
        {
            il.Emit(OpCodes.Pop);
        }
        else
        {
            Write(_instruction.Operands[0]);
        }
    }

    /// <summary>Pushes the operand's value (uint) on the evaluation stack.</summary>
    private void Read(IrOperand operand)
    {
        if (operand.Kind == "Register")
        {
            LoadRegister(Register(operand));
            return;
        }

        if (operand.Kind == "Immediate")
        {
            _il.Emit(OpCodes.Ldc_I4, ImmediateValue(operand, operand.ImmediateValue ?? ParseImmediate(operand.Text)));
            return;
        }

        if (operand.Kind == "Symbol" && _bindings.TryGetValue(operand.Text, out int constant))
        {
            _il.Emit(OpCodes.Ldc_I4, ImmediateValue(operand, constant));
            return;
        }

        if (operand.Memory is null)
        {
            Fail($"unresolved operand '{operand.Text}'");
            return;
        }

        Address(operand.Memory);
        ReadMemory(Width(operand));
    }

    /// <summary>Consumes a uint from the evaluation stack and stores it in the operand.</summary>
    private void Write(IrOperand operand)
    {
        if (operand.Kind == "Register")
        {
            StoreRegister(Register(operand));
            return;
        }

        if (operand.Memory is null)
        {
            Fail("destination must be a register or resolved memory reference");
            return;
        }

        var il = _il;
        il.Emit(OpCodes.Stloc, _other);
        Address(operand.Memory);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, _segment);
        il.Emit(OpCodes.Ldloc, _offset);
        il.Emit(OpCodes.Ldloc, _other);
        Helper(Width(operand) switch
        {
            RegisterWidth.Byte => nameof(Win16ManagedHelpers.WriteByte),
            RegisterWidth.Dword => nameof(Win16ManagedHelpers.WriteDword),
            _ => nameof(Win16ManagedHelpers.WriteWord)
        });
    }

    private void ReadMemory(RegisterWidth width)
    {
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldloc, _segment);
        _il.Emit(OpCodes.Ldloc, _offset);
        Helper(width switch
        {
            RegisterWidth.Byte => nameof(Win16ManagedHelpers.ReadByte),
            RegisterWidth.Dword => nameof(Win16ManagedHelpers.ReadDword),
            _ => nameof(Win16ManagedHelpers.ReadWord)
        });
    }

    /// <summary>Stores the effective selector and 16-bit offset in the address locals.</summary>
    private void Address(MemoryReference memory)
    {
        var il = _il;
        if (!EffectiveAddress.IsLegal8086Addressing(memory.Base, memory.Index))
        {
            Fail("illegal 8086 effective-address registers");
        }

        int displacement = memory.Displacement;
        var arg = _function.Arguments?.FirstOrDefault(a => a.Name == memory.Symbol || (memory.Symbol?.StartsWith(a.Name + "+", StringComparison.Ordinal) == true));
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

        il.Emit(OpCodes.Ldc_I4, displacement);
        foreach (var r in new[] { baseRegister, memory.Index }.Where(r => r is not null))
        {
            LoadRegister(r!.Value);
            il.Emit(OpCodes.Add);
        }

        il.Emit(OpCodes.Ldc_I4, 0xFFFF);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Stloc, _offset);
        var segmentRegister = segment is not null
            ? Enum.TryParse<X86Register>(segment, true, out var parsed) && parsed is X86Register.CS or X86Register.DS or X86Register.ES or X86Register.SS
                ? parsed
                : throw new UnsupportedInstructionException(_function.Name, _instruction, "invalid segment override")
            : baseRegister == X86Register.BP || memory.Index == X86Register.BP
                ? X86Register.SS
                : X86Register.DS;
        LoadRegister(segmentRegister);
        il.Emit(OpCodes.Stloc, _segment);
    }

    private void Push()
    {
        var il = _il;
        il.Emit(OpCodes.Stloc, _other);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, _other);
        Helper(nameof(Win16ManagedHelpers.Push));
    }

    private void Pop()
    {
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldarg_1);
        Helper(nameof(Win16ManagedHelpers.Pop));
    }

    private void ReadShiftCount(IrOperand operand)
    {
        if (operand.Kind == "Register" && Register(operand) == X86Register.CL)
        {
            LoadRegister(X86Register.CX);
            _il.Emit(OpCodes.Ldc_I4, 255);
            _il.Emit(OpCodes.And);
            return;
        }

        if (operand.Kind != "Immediate" && !(operand.Kind == "Symbol" && _bindings.ContainsKey(operand.Text)))
        {
            Fail("shift count must be an immediate, bound constant or CL");
        }

        Read(operand);
    }

    private void UpdateFlags(int and, int or)
    {
        var il = _il;
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldfld, Field("Flags"));
        il.Emit(OpCodes.Ldc_I4, and);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Ldc_I4, or);
        il.Emit(OpCodes.Or);
        il.Emit(OpCodes.Conv_U2);
        il.Emit(OpCodes.Stfld, Field("Flags"));
    }

    private void SetInstructionPointer(ushort value)
    {
        _il.Emit(OpCodes.Ldarg_1);
        _il.Emit(OpCodes.Ldc_I4, (int)value);
        _il.Emit(OpCodes.Conv_U2);
        _il.Emit(OpCodes.Stfld, Field("IP"));
    }

    /// <summary>Combines the 16-bit value on the stack with CS in the high word.</summary>
    private void OrCodeSegment()
    {
        LoadRegister(X86Register.CS);
        _il.Emit(OpCodes.Ldc_I4, 16);
        _il.Emit(OpCodes.Shl);
        _il.Emit(OpCodes.Or);
    }

    private void EmitTargetCall(CallDistance distance)
    {
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldarg_1);
        _il.Emit(OpCodes.Ldloc, _value);
        _il.Emit(OpCodes.Ldc_I4, distance == CallDistance.Far
            ? 1
            : 0);
        Helper(nameof(Win16ManagedHelpers.CallTarget));
    }

    private void EmitTail(bool far)
    {
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldarg_1);
        _il.Emit(OpCodes.Ldloc, _value);
        _il.Emit(OpCodes.Ldc_I4, far
            ? 1
            : 0);
        Helper(nameof(Win16ManagedHelpers.Tail));
        _il.Emit(OpCodes.Ret);
    }

    private void Return(int cleanup)
    {
        _il.Emit(OpCodes.Ldc_I4, cleanup);
        _il.Emit(OpCodes.Ret);
    }

    private void Throw(string factory)
    {
        Helper(factory);
        _il.Emit(OpCodes.Throw);
    }

    private Label Target(string name) => _labels.TryGetValue(name, out var label)
        ? label
        : throw new UnsupportedInstructionException(_function.Name, _instruction, $"unresolved branch target '{name}'");

    private void Helper(string name) => _il.Emit(OpCodes.Call, typeof(Win16ManagedHelpers).GetMethod(name, BindingFlags.Public | BindingFlags.Static)!);

    private void Alu(string name) => _il.Emit(OpCodes.Call, typeof(Win16ManagedAlu).GetMethod(name, BindingFlags.Public | BindingFlags.Static)!);

    private static FieldInfo Field(string name) => _state.GetField(name)!;

    private void LoadRegister(X86Register r)
    {
        var il = _il;
        string name = r.ToString();
        if (r is >= X86Register.EAX)
        {
            string word = name[1..];
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, Field(word));
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, Field(word + "High"));
            il.Emit(OpCodes.Ldc_I4, 16);
            il.Emit(OpCodes.Shl);
            il.Emit(OpCodes.Or);
            return;
        }

        if (r is >= X86Register.AL and <= X86Register.DH)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, Field(name[0] + "X"));
            if (name[1] == 'H')
            {
                il.Emit(OpCodes.Ldc_I4_8);
                il.Emit(OpCodes.Shr_Un);
            }
            else
            {
                il.Emit(OpCodes.Ldc_I4, 0xFF);
                il.Emit(OpCodes.And);
            }

            return;
        }

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldfld, Field(name));
    }

    /// <summary>Consumes a uint from the evaluation stack.</summary>
    private void StoreRegister(X86Register r)
    {
        var il = _il;
        string name = r.ToString();
        il.Emit(OpCodes.Stloc, _other);
        if (r is >= X86Register.EAX)
        {
            string word = name[1..];
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, _other);
            il.Emit(OpCodes.Conv_U2);
            il.Emit(OpCodes.Stfld, Field(word));
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, _other);
            il.Emit(OpCodes.Ldc_I4, 16);
            il.Emit(OpCodes.Shr_Un);
            il.Emit(OpCodes.Conv_U2);
            il.Emit(OpCodes.Stfld, Field(word + "High"));
            return;
        }

        if (r is >= X86Register.AL and <= X86Register.DH)
        {
            var field = Field(name[0] + "X");
            bool high = name[1] == 'H';
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ldc_I4, high
                ? 0x00FF
                : 0xFF00);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Ldloc, _other);
            il.Emit(OpCodes.Ldc_I4, 0xFF);
            il.Emit(OpCodes.And);
            if (high)
            {
                il.Emit(OpCodes.Ldc_I4_8);
                il.Emit(OpCodes.Shl);
            }

            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Conv_U2);
            il.Emit(OpCodes.Stfld, field);
            return;
        }

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, _other);
        il.Emit(OpCodes.Conv_U2);
        il.Emit(OpCodes.Stfld, Field(name));
    }

    private static int Pack(Win16CodeAddress a) => unchecked((int)((uint)a.Segment << 16 | a.Offset));

    private RegisterWidth Width(IrOperand operand) => operand.Kind is "Immediate" or "Symbol"
        ? operand.Width == RegisterWidth.Dword
            ? RegisterWidth.Dword
            : RegisterWidth.Word
        : operand.Width ?? _instruction.Operands.FirstOrDefault(o => o.Kind == "Register")?.Width ?? RegisterWidth.Word;

    private X86Register Register(IrOperand operand) => operand.Register ?? Enum.Parse<X86Register>(operand.Text, true);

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

    private long ParseImmediate(string text)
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
