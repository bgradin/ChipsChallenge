using System.Numerics;
using Translator.IR;

namespace Win16_Runtime;

/// <summary>Entry signature of one translated original basic block compiled to IL. The JIT lowers it
/// to the host architecture (arm64 or x64); <paramref name="entry"/> selects an original instruction
/// boundary inside the block. The result is the RET/RETF cleanup count, as with the AMD64 bodies.</summary>
public delegate ushort Win16ManagedBlock(Win16ManagedRoute route, ref MachineState state, int entry);

/// <summary>Per-invocation services available to translated IL blocks.</summary>
public sealed class Win16ManagedRoute(SegmentMemory memory, Win16CallDispatcher dispatcher)
{
    public SegmentMemory Memory { get; } = memory;
    public Win16CallDispatcher Dispatcher { get; } = dispatcher;
}

/// <summary>Helpers called by IL-translated blocks. These mirror the native helper contract used by
/// AMD64 bodies (<c>__win16_*</c>) one-for-one, so both backends share runtime semantics.</summary>
public static class Win16ManagedHelpers
{
    public static uint ReadByte(Win16ManagedRoute route, int segment, int offset) => route.Memory.ReadByte((ushort)segment, (ushort)offset);

    public static uint ReadWord(Win16ManagedRoute route, int segment, int offset) => route.Memory.ReadWord((ushort)segment, (ushort)offset);

    public static uint ReadDword(Win16ManagedRoute route, int segment, int offset) => route.Memory.ReadDword((ushort)segment, (ushort)offset);

    public static void WriteByte(Win16ManagedRoute route, int segment, int offset, uint value) => route.Memory.WriteByte((ushort)segment, (ushort)offset, (byte)value);

    public static void WriteWord(Win16ManagedRoute route, int segment, int offset, uint value) => route.Memory.WriteWord((ushort)segment, (ushort)offset, (ushort)value);

    public static void WriteDword(Win16ManagedRoute route, int segment, int offset, uint value) => route.Memory.WriteDword((ushort)segment, (ushort)offset, value);

    public static void Push(Win16ManagedRoute route, ref MachineState state, uint value)
    {
        state.SP = unchecked((ushort)(state.SP - 2));
        route.Memory.WriteWord(state.SS, state.SP, (ushort)value);
    }

    public static uint Pop(Win16ManagedRoute route, ref MachineState state)
    {
        ushort sp = state.SP;
        state.SP = unchecked((ushort)(sp + 2));
        return route.Memory.ReadWord(state.SS, sp);
    }

    public static void Service(Win16ManagedRoute route, ref MachineState state, int service)
    {
        string name = Win16ApiRegistry.Get((ushort)service).Identity.CanonicalName;
        route.Dispatcher.Call(ref state, route.Memory, name, CallDistance.Far);
    }

    public static void String(Win16ManagedRoute route, ref MachineState state, int operation, int prefix) => Win16InstructionServices.String(ref state, route.Memory, (ushort)operation, (RepeatPrefix)prefix);

    public static void Divide(ref MachineState state, uint value, int form) => Win16InstructionServices.Divide(ref state, value, (ushort)form);

    public static void Interrupt(Win16ManagedRoute route, ref MachineState state, int vector) => route.Dispatcher.Interrupt(ref state, route.Memory, checked((byte)vector));

    public static void Flow(Win16ManagedRoute route, ref MachineState state, uint value, int form)
    {
        var transfer = route.Dispatcher.ControlTransfer ?? throw new InvalidOperationException("No whole-program control context.");
        transfer(ref state, route.Memory, value, (ushort)form);
    }

    public static void CallTarget(Win16ManagedRoute route, ref MachineState state, uint value, int far) => route.Dispatcher.Call(ref state, route.Memory, new Win16CodeAddress((ushort)(value >> 16), (ushort)value), far == 1
        ? CallDistance.Far
        : CallDistance.Near);

    public static ushort Tail(Win16ManagedRoute route, ref MachineState state, uint pointer, int far) => route.Dispatcher.Tail(ref state, route.Memory, new((ushort)(pointer >> 16), (ushort)pointer), far != 0);

    public static Exception DispatchFault() => new InvalidOperationException("Unapproved original indirect target or table index.");

    public static Exception Fallthrough() => new InvalidOperationException("Translated block fell through without a control transfer.");
}

/// <summary>x86 arithmetic with the exact flag masks used by the AMD64 lowering, for 8-, 16- and
/// 32-bit operands. Undefined flags follow that lowering: they keep their modeled value.</summary>
public static class Win16ManagedAlu
{
    public const int Add = 0, AddWithCarry = 1, Subtract = 2, SubtractWithBorrow = 3, Compare = 4, And = 5, Or = 6, Xor = 7, Test = 8;
    public const int Increment = 0, Decrement = 1, Negate = 2, Not = 3;
    public const int ShiftLeft = 0, ShiftRight = 1, ShiftArithmeticRight = 2, RotateCarryLeft = 3, RotateCarryRight = 4;
    private const int CF = 0x1, PF = 0x4, AF = 0x10, ZF = 0x40, SF = 0x80, OF = 0x800;

    private static uint Mask(int width) => width == 32
        ? uint.MaxValue
        : (1u << width) - 1;

    private static uint Sign(int width) => 1u << (width - 1);

    private static int Results(uint result, int width) => ((result & Mask(width)) == 0
        ? ZF
        : 0) | ((result & Sign(width)) != 0
        ? SF
        : 0) | ((BitOperations.PopCount(result & 0xFF) & 1) == 0
        ? PF
        : 0);

    private static void Set(ref MachineState state, int mask, int flags) => state.Flags = (ushort)((state.Flags & ~mask) | (flags & mask));

    public static uint Binary(ref MachineState state, int operation, uint left, uint right, int width)
    {
        uint mask = Mask(width), sign = Sign(width);
        left &= mask;
        right &= mask;
        uint result;
        int flags;
        switch (operation)
        {
            case Add:
            case AddWithCarry:
                {
                    uint carry = operation == AddWithCarry && (state.Flags & CF) != 0
                        ? 1u
                        : 0u;
                    ulong sum = (ulong)left + right + carry;
                    result = (uint)sum & mask;
                    flags = Results(result, width) | (sum > mask
                        ? CF
                        : 0) | (((left ^ right ^ result) & 0x10) != 0
                        ? AF
                        : 0) | ((~(left ^ right) & (left ^ result) & sign) != 0
                        ? OF
                        : 0);
                    break;
                }

            case Subtract:
            case SubtractWithBorrow:
            case Compare:
                {
                    uint borrow = operation == SubtractWithBorrow && (state.Flags & CF) != 0
                        ? 1u
                        : 0u;
                    result = unchecked(left - right - borrow) & mask;
                    flags = Results(result, width) | ((ulong)left < (ulong)right + borrow
                        ? CF
                        : 0) | (((left ^ right ^ result) & 0x10) != 0
                        ? AF
                        : 0) | (((left ^ right) & (left ^ result) & sign) != 0
                        ? OF
                        : 0);
                    break;
                }

            case And:
            case Test:
                result = left & right;
                flags = Results(result, width);
                break;
            case Or:
                result = left | right;
                flags = Results(result, width);
                break;
            case Xor:
                result = left ^ right;
                flags = Results(result, width);
                break;
            default:
                throw new NotSupportedException("Unknown binary operation.");
        }

        Set(ref state, CF | PF | AF | ZF | SF | OF, flags);
        return result;
    }

    public static uint Unary(ref MachineState state, int operation, uint value, int width)
    {
        uint mask = Mask(width), sign = Sign(width);
        value &= mask;
        switch (operation)
        {
            case Increment:
                {
                    uint result = (value + 1) & mask;
                    Set(ref state, PF | AF | ZF | SF | OF, Results(result, width) | ((value & 0xF) == 0xF
                        ? AF
                        : 0) | (result == sign
                        ? OF
                        : 0));
                    return result;
                }

            case Decrement:
                {
                    uint result = (value - 1) & mask;
                    Set(ref state, PF | AF | ZF | SF | OF, Results(result, width) | ((value & 0xF) == 0
                        ? AF
                        : 0) | (value == sign
                        ? OF
                        : 0));
                    return result;
                }

            case Negate:
                {
                    uint result = unchecked(0u - value) & mask;
                    Set(ref state, CF | PF | AF | ZF | SF | OF, Results(result, width) | (value != 0
                        ? CF
                        : 0) | ((value & 0xF) != 0
                        ? AF
                        : 0) | (value == sign
                        ? OF
                        : 0));
                    return result;
                }

            case Not:
                return ~value & mask;
            default:
                throw new NotSupportedException("Unknown unary operation.");
        }
    }

    public static uint Shift(ref MachineState state, int operation, uint value, uint count, int width)
    {
        uint mask = Mask(width), sign = Sign(width);
        value &= mask;
        int c = (int)(count & 0x1F);
        if (c == 0)
        {
            return value;
        }

        uint result;
        bool carry, overflow;
        if (operation is RotateCarryLeft or RotateCarryRight)
        {
            int n = width switch
            {
                8 => c % 9,
                16 => c % 17,
                _ => c
            };
            carry = (state.Flags & CF) != 0;
            result = value;
            if (operation == RotateCarryLeft)
            {
                for (int i = 0; i < n; i++)
                {
                    bool next = (result & sign) != 0;
                    result = ((result << 1) | (carry
                        ? 1u
                        : 0u)) & mask;
                    carry = next;
                }

                overflow = ((result & sign) != 0) ^ carry;
            }
            else
            {
                overflow = ((value & sign) != 0) ^ carry;
                for (int i = 0; i < n; i++)
                {
                    bool next = (result & 1) != 0;
                    result = (result >> 1) | (carry
                        ? sign
                        : 0);
                    carry = next;
                }
            }

            int rotateMask = CF | (c == 1
                ? OF
                : 0);
            Set(ref state, rotateMask, (carry
                ? CF
                : 0) | (overflow
                ? OF
                : 0));
            return result;
        }

        switch (operation)
        {
            case ShiftLeft:
                {
                    ulong wide = (ulong)value << c;
                    result = (uint)wide & mask;
                    carry = ((wide >> width) & 1) != 0;
                    overflow = ((result & sign) != 0) ^ carry;
                    break;
                }

            case ShiftRight:
                result = (uint)((ulong)value >> c) & mask;
                carry = ((value >> (c - 1)) & 1) != 0;
                overflow = (value & sign) != 0;
                break;
            case ShiftArithmeticRight:
                {
                    long signed = (value & sign) != 0
                        ? (long)value - ((long)mask + 1)
                        : value;
                    result = (uint)(signed >> c) & mask;
                    carry = ((signed >> (c - 1)) & 1) != 0;
                    overflow = false;
                    break;
                }

            default:
                throw new NotSupportedException("Unknown shift operation.");
        }

        int shiftMask = CF | PF | ZF | SF | (c == 1
            ? OF
            : 0);
        Set(ref state, shiftMask, Results(result, width) | (carry
            ? CF
            : 0) | (overflow
            ? OF
            : 0));
        return result;
    }

    public static void Multiply(ref MachineState state, uint operand, int width, int signed)
    {
        bool overflow;
        switch (width)
        {
            case 8:
                {
                    int product = signed != 0
                        ? (sbyte)state.AX * (sbyte)operand
                        : (byte)state.AX * (byte)operand;
                    state.AX = (ushort)product;
                    overflow = signed != 0
                        ? product != (sbyte)product
                        : (product & 0xFF00) != 0;
                    break;
                }

            case 16:
                {
                    long product = signed != 0
                        ? (long)(short)state.AX * (short)operand
                        : (long)state.AX * (ushort)operand;
                    state.AX = (ushort)product;
                    state.DX = (ushort)(product >> 16);
                    overflow = signed != 0
                        ? product != (short)product
                        : ((ulong)product >> 16) != 0;
                    break;
                }

            case 32:
                if (signed != 0)
                {
                    long product = (long)(int)state.EAX * (int)operand;
                    state.EAX = (uint)product;
                    state.EDX = (uint)(product >> 32);
                    overflow = product != (int)product;
                }
                else
                {
                    ulong product = (ulong)state.EAX * operand;
                    state.EAX = (uint)product;
                    state.EDX = (uint)(product >> 32);
                    overflow = (product >> 32) != 0;
                }

                break;
            default:
                throw new NotSupportedException("Unsupported multiplication width.");
        }

        Set(ref state, CF | OF, overflow
            ? CF | OF
            : 0);
    }

    public static bool Condition(int flags, int condition)
    {
        bool cf = (flags & CF) != 0, zf = (flags & ZF) != 0, sf = (flags & SF) != 0, of = (flags & OF) != 0;
        return (BranchCondition)condition switch
        {
            BranchCondition.Equal => zf,
            BranchCondition.NotEqual => !zf,
            BranchCondition.Below => cf,
            BranchCondition.AboveOrEqual => !cf,
            BranchCondition.BelowOrEqual => cf || zf,
            BranchCondition.Above => !cf && !zf,
            BranchCondition.Less => sf != of,
            BranchCondition.GreaterOrEqual => sf == of,
            BranchCondition.LessOrEqual => zf || sf != of,
            BranchCondition.Greater => !zf && sf == of,
            BranchCondition.Sign => sf,
            BranchCondition.NotSign => !sf,
            BranchCondition.Overflow => of,
            BranchCondition.NotOverflow => !of,
            _ => throw new NotSupportedException($"Condition {(BranchCondition)condition} is not lowered.")
        };
    }
}

/// <summary>Executes IL-translated blocks. Each block method is bound to a delegate on first use, so
/// the JIT compiles only what the game reaches.</summary>
public sealed class Win16ManagedCode
{
    private readonly Type _blocks;
    private readonly Win16ManagedBlock?[] _compiled;
    private readonly Dictionary<string, (int Block, int Entry)> _entries;
    private Win16ManagedRoute? _route;

    public Win16ManagedCode(System.Reflection.Assembly assembly, string typeName, int blockCount, IReadOnlyDictionary<string, (int Block, int Entry)> entries)
    {
        _blocks = assembly.GetType(typeName, throwOnError: true)!;
        _compiled = new Win16ManagedBlock?[blockCount];
        _entries = new(entries, StringComparer.Ordinal);
    }

    public static string BlockMethodName(int block) => "B" + block.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public bool HasEntry(string name) => _entries.ContainsKey(name);

    public ushort Invoke(ref MachineState state, SegmentMemory memory, Win16CallDispatcher dispatcher, string entryName)
    {
        var (block, entry) = _entries[entryName];
        var body = _compiled[block] ??= _blocks.GetMethod(BlockMethodName(block))!.CreateDelegate<Win16ManagedBlock>();
        var route = _route;
        if (route is null || !ReferenceEquals(route.Memory, memory) || !ReferenceEquals(route.Dispatcher, dispatcher))
        {
            route = _route = new(memory, dispatcher);
        }

        try
        {
            return body(route, ref state, entry);
        }
        catch (Exception error) when (error is not Win16ManagedBlockException)
        {
            // Same boundary as NativeWin16Body: one helper failure per translated block.
            throw new Win16ManagedBlockException(error);
        }
    }
}

/// <summary>Helper failure inside a translated block, matching NativeWin16Body's failure contract.</summary>
public sealed class Win16ManagedBlockException(Exception inner) : InvalidOperationException("Native Win16 runtime helper failed.", inner);
