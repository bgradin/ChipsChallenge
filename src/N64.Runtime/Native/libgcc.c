/* 64-bit division helpers the compiler calls on 32-bit MIPS (normally from libgcc). */
typedef unsigned long long u64;
typedef long long s64;

u64 __udivmoddi4(u64 numerator, u64 denominator, u64 *remainder)
{
    if (!denominator)
    {
        if (remainder)
        {
            *remainder = numerator;
        }
        return ~0ull;
    }
    u64 quotient = 0, rest = 0;
    for (int bit = 63; bit >= 0; bit--)
    {
        rest = (rest << 1) | ((numerator >> bit) & 1);
        if (rest >= denominator)
        {
            rest -= denominator;
            quotient |= 1ull << bit;
        }
    }
    if (remainder)
    {
        *remainder = rest;
    }
    return quotient;
}

u64 __udivdi3(u64 a, u64 b)
{
    return __udivmoddi4(a, b, 0);
}

u64 __umoddi3(u64 a, u64 b)
{
    u64 r;
    __udivmoddi4(a, b, &r);
    return r;
}

s64 __divdi3(s64 a, s64 b)
{
    int negative = (a < 0) != (b < 0);
    u64 q = __udivmoddi4(a < 0
                             ? -(u64)a
                             : (u64)a,
                         b < 0
                             ? -(u64)b
                             : (u64)b,
                         0);
    return negative
        ? -(s64)q
        : (s64)q;
}

s64 __moddi3(s64 a, s64 b)
{
    u64 r;
    __udivmoddi4(a < 0
                     ? -(u64)a
                     : (u64)a,
                 b < 0
                     ? -(u64)b
                     : (u64)b,
                 &r);
    return a < 0
        ? -(s64)r
        : (s64)r;
}
