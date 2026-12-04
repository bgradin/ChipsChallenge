/* x86 arithmetic for translated blocks, with the flag masks of the AMD64 lowering, for 8-, 16- and
 * 32-bit operands: a C port of Win16ManagedAlu (src/Win16.Runtime/Win16ManagedExecution.cs). Undefined
 * flags keep their modeled value. Called by Win16MipsProgramGenerator code; game-agnostic.
 *
 * Packed arguments keep every call within the four o32 argument registers:
 *   opWidth = operation | (width << 8), width in bits (8, 16 or 32). */
enum
{
    ALU_CF = 0x1,
    ALU_PF = 0x4,
    ALU_AF = 0x10,
    ALU_ZF = 0x40,
    ALU_SF = 0x80,
    ALU_OF = 0x800
};
enum
{
    ALU_ADD,
    ALU_ADC,
    ALU_SUB,
    ALU_SBB,
    ALU_CMP,
    ALU_AND,
    ALU_OR,
    ALU_XOR,
    ALU_TEST
};
enum
{
    ALU_INC,
    ALU_DEC,
    ALU_NEG,
    ALU_NOT
};
enum
{
    ALU_SHL,
    ALU_SHR,
    ALU_SAR,
    ALU_RCL,
    ALU_RCR
};

static u32 alu_mask(u32 width)
{
    return width == 32
        ? 0xffffffffu
        : (1u << width) - 1;
}

static u32 alu_results(u32 result, u32 width)
{
    u32 low = result & 0xff;
    low ^= low >> 4;
    low ^= low >> 2;
    low ^= low >> 1;
    return ((result & alu_mask(width)) == 0
                ? ALU_ZF
                : 0) |
        ((result & (1u << (width - 1))) != 0
                ? ALU_SF
                : 0) |
        ((low & 1) == 0
                ? ALU_PF
                : 0);
}

static void alu_set(State *s, u32 mask, u32 flags)
{
    s->flags = (u16)((s->flags & ~mask) | (flags & mask));
}

u32 __n64_binary(State *s, u32 opWidth, u32 left, u32 right)
{
    u32 operation = opWidth & 0xff, width = opWidth >> 8;
    u32 mask = alu_mask(width), sign = 1u << (width - 1);
    left &= mask;
    right &= mask;
    u32 result, flags;
    switch (operation)
    {
    case ALU_ADD:
    case ALU_ADC:
    {
        u32 carry = operation == ALU_ADC && (s->flags & ALU_CF);
        u64 sum = (u64)left + right + carry;
        result = (u32)sum & mask;
        flags = alu_results(result, width) | (sum > mask
                                                    ? ALU_CF
                                                    : 0) |
            (((left ^ right ^ result) & 0x10)
                    ? ALU_AF
                    : 0) |
            ((~(left ^ right) & (left ^ result) & sign)
                    ? ALU_OF
                    : 0);
        break;
    }
    case ALU_SUB:
    case ALU_SBB:
    case ALU_CMP:
    {
        u32 borrow = operation == ALU_SBB && (s->flags & ALU_CF);
        result = (left - right - borrow) & mask;
        flags = alu_results(result, width) | ((u64)left < (u64)right + borrow
                                                    ? ALU_CF
                                                    : 0) |
            (((left ^ right ^ result) & 0x10)
                    ? ALU_AF
                    : 0) |
            (((left ^ right) & (left ^ result) & sign)
                    ? ALU_OF
                    : 0);
        break;
    }
    case ALU_AND:
    case ALU_TEST:
        result = left & right;
        flags = alu_results(result, width);
        break;
    case ALU_OR:
        result = left | right;
        flags = alu_results(result, width);
        break;
    default:
        result = left ^ right;
        flags = alu_results(result, width);
        break;
    }
    alu_set(s, ALU_CF | ALU_PF | ALU_AF | ALU_ZF | ALU_SF | ALU_OF, flags);
    return result;
}

u32 __n64_unary(State *s, u32 opWidth, u32 value)
{
    u32 operation = opWidth & 0xff, width = opWidth >> 8;
    u32 mask = alu_mask(width), sign = 1u << (width - 1);
    value &= mask;
    u32 result;
    switch (operation)
    {
    case ALU_INC:
        result = (value + 1) & mask;
        alu_set(s, ALU_PF | ALU_AF | ALU_ZF | ALU_SF | ALU_OF,
                alu_results(result, width) | ((value & 0xf) == 0xf
                                                  ? ALU_AF
                                                  : 0) |
                    (result == sign
                         ? ALU_OF
                         : 0));
        return result;
    case ALU_DEC:
        result = (value - 1) & mask;
        alu_set(s, ALU_PF | ALU_AF | ALU_ZF | ALU_SF | ALU_OF,
                alu_results(result, width) | ((value & 0xf) == 0
                                                  ? ALU_AF
                                                  : 0) |
                    (value == sign
                         ? ALU_OF
                         : 0));
        return result;
    case ALU_NEG:
        result = (0u - value) & mask;
        alu_set(s, ALU_CF | ALU_PF | ALU_AF | ALU_ZF | ALU_SF | ALU_OF,
                alu_results(result, width) | (value
                                                  ? ALU_CF
                                                  : 0) |
                    ((value & 0xf)
                         ? ALU_AF
                         : 0) |
                    (value == sign
                         ? ALU_OF
                         : 0));
        return result;
    default:
        return ~value & mask;
    }
}

u32 __n64_shift(State *s, u32 opWidth, u32 value, u32 count)
{
    u32 operation = opWidth & 0xff, width = opWidth >> 8;
    u32 mask = alu_mask(width), sign = 1u << (width - 1);
    value &= mask;
    u32 c = count & 0x1f;
    if (!c)
    {
        return value;
    }
    u32 result;
    int carry, overflow;
    if (operation == ALU_RCL || operation == ALU_RCR)
    {
        u32 n = width == 8
            ? c % 9
            : width == 16
            ? c % 17
            : c;
        carry = (s->flags & ALU_CF) != 0;
        result = value;
        if (operation == ALU_RCL)
        {
            for (u32 i = 0; i < n; i++)
            {
                int next = (result & sign) != 0;
                result = ((result << 1) | (u32)carry) & mask;
                carry = next;
            }
            overflow = ((result & sign) != 0) ^ carry;
        }
        else
        {
            overflow = ((value & sign) != 0) ^ carry;
            for (u32 i = 0; i < n; i++)
            {
                int next = (result & 1) != 0;
                result = (result >> 1) | (carry
                                              ? sign
                                              : 0);
                carry = next;
            }
        }
        alu_set(s, ALU_CF | (c == 1
                                 ? ALU_OF
                                 : 0),
                (carry
                     ? ALU_CF
                     : 0) |
                    (overflow
                         ? ALU_OF
                         : 0));
        return result;
    }
    switch (operation)
    {
    case ALU_SHL:
    {
        u64 wide = (u64)value << c;
        result = (u32)wide & mask;
        carry = ((wide >> width) & 1) != 0;
        overflow = ((result & sign) != 0) ^ carry;
        break;
    }
    case ALU_SHR:
        result = (value >> c) & mask;
        carry = ((value >> (c - 1)) & 1) != 0;
        overflow = (value & sign) != 0;
        break;
    default:
    {
        long long wide = (value & sign)
            ? (long long)value - ((long long)mask + 1)
            : (long long)value;
        result = (u32)(wide >> c) & mask;
        carry = ((wide >> (c - 1)) & 1) != 0;
        overflow = 0;
        break;
    }
    }
    alu_set(s, ALU_CF | ALU_PF | ALU_ZF | ALU_SF | (c == 1
                                                         ? ALU_OF
                                                         : 0),
            alu_results(result, width) | (carry
                                              ? ALU_CF
                                              : 0) |
                (overflow
                     ? ALU_OF
                     : 0));
    return result;
}

/* widthSigned = width | (signed << 8). */
void __n64_multiply(State *s, u32 operand, u32 widthSigned)
{
    u32 width = widthSigned & 0xff;
    int sign = (widthSigned >> 8) != 0, overflow;
    if (width == 8)
    {
        int product = sign
            ? (int)(signed char)s->ax * (int)(signed char)operand
            : (int)(u8)s->ax * (int)(u8)operand;
        s->ax = (u16)product;
        overflow = sign
            ? product != (int)(signed char)product
            : (product & 0xff00) != 0;
    }
    else if (width == 16)
    {
        long long product = sign
            ? (long long)(short)s->ax * (short)operand
            : (long long)s->ax * (u16)operand;
        s->ax = (u16)product;
        s->dx = (u16)(product >> 16);
        overflow = sign
            ? product != (long long)(short)product
            : ((u64)product >> 16) != 0;
    }
    else
    {
        u32 eax = s->ax | ((u32)s->high[0] << 16);
        u64 product;
        if (sign)
        {
            long long p = (long long)(int)eax * (int)operand;
            product = (u64)p;
            overflow = p != (long long)(int)p;
        }
        else
        {
            product = (u64)eax * operand;
            overflow = (product >> 32) != 0;
        }
        s->ax = (u16)product;
        s->high[0] = (u16)(product >> 16);
        s->dx = (u16)(product >> 32);
        s->high[3] = (u16)(product >> 48);
    }
    alu_set(s, ALU_CF | ALU_OF, overflow
                                    ? ALU_CF | ALU_OF
                                    : 0);
}

/* A translated block left through its end instead of a control transfer: a translator defect. */
u16 __n64_fallthrough(Runtime *r, State *s)
{
    (void)s;
    r->error = 8;
    hal_log("translated block fell through");
    return 0;
}
