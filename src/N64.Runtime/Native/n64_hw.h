/* Nintendo 64 hardware: memory map, registers and cache helpers. */
#ifndef N64_HW_H
#define N64_HW_H

typedef unsigned char u8;
typedef unsigned short u16;
typedef signed char s8;
typedef short s16;
typedef unsigned int u32;
typedef unsigned long long u64;

#define KSEG0(physical) ((u32)(physical) | 0x80000000u)
#define KSEG1(physical) ((u32)(physical) | 0xA0000000u)
#define PHYSICAL(address) ((u32)(address) & 0x1FFFFFFFu)
#define REG(address) (*(volatile u32 *)(address))

/* RSP DMEM: libdragon's IPL3 leaves its boot flags at the start (memory size, TV type, reset type). */
#define DMEM_BOOT_MEMORY_SIZE REG(0xA4000000)
#define DMEM_BOOT_FLAGS REG(0xA4000008) /* byte 0 ROM type, 1 TV type, 2 reset type, 3 console type */

#define VI_BASE 0xA4400000u
#define VI_STATUS REG(VI_BASE + 0x00)
#define VI_ORIGIN REG(VI_BASE + 0x04)
#define VI_WIDTH REG(VI_BASE + 0x08)
#define VI_V_INTR REG(VI_BASE + 0x0C)
#define VI_V_CURRENT REG(VI_BASE + 0x10)
#define VI_BURST REG(VI_BASE + 0x14)
#define VI_V_SYNC REG(VI_BASE + 0x18)
#define VI_H_SYNC REG(VI_BASE + 0x1C)
#define VI_H_SYNC_LEAP REG(VI_BASE + 0x20)
#define VI_H_VIDEO REG(VI_BASE + 0x24)
#define VI_V_VIDEO REG(VI_BASE + 0x28)
#define VI_V_BURST REG(VI_BASE + 0x2C)
#define VI_X_SCALE REG(VI_BASE + 0x30)
#define VI_Y_SCALE REG(VI_BASE + 0x34)

#define AI_BASE 0xA4500000u
#define AI_DRAM_ADDR REG(AI_BASE + 0x00)
#define AI_LEN REG(AI_BASE + 0x04)
#define AI_CONTROL REG(AI_BASE + 0x08)
#define AI_STATUS REG(AI_BASE + 0x0C)
#define AI_DACRATE REG(AI_BASE + 0x10)
#define AI_BITRATE REG(AI_BASE + 0x14)

#define PI_BASE 0xA4600000u
#define PI_DRAM_ADDR REG(PI_BASE + 0x00)
#define PI_CART_ADDR REG(PI_BASE + 0x04)
#define PI_RD_LEN REG(PI_BASE + 0x08) /* RDRAM -> cartridge */
#define PI_WR_LEN REG(PI_BASE + 0x0C) /* cartridge -> RDRAM */
#define PI_STATUS REG(PI_BASE + 0x10)
#define PI_BSD_DOM2_LAT REG(PI_BASE + 0x24)
#define PI_BSD_DOM2_PWD REG(PI_BASE + 0x28)
#define PI_BSD_DOM2_PGS REG(PI_BASE + 0x2C)
#define PI_BSD_DOM2_RLS REG(PI_BASE + 0x30)

#define SI_BASE 0xA4800000u
#define SI_DRAM_ADDR REG(SI_BASE + 0x00)
#define SI_PIF_AD_RD64B REG(SI_BASE + 0x04)
#define SI_PIF_AD_WR64B REG(SI_BASE + 0x10)
#define SI_STATUS REG(SI_BASE + 0x18)

#define MI_BASE 0xA4300000u
#define MI_INTR REG(MI_BASE + 0x08)
#define MI_MASK REG(MI_BASE + 0x0C)

#define PIF_RAM 0x1FC007C0u
#define CART_ROM 0x10000000u /* domain 1, address 2 */
#define CART_SRAM 0x08000000u /* domain 2, address 2 */

/* Data cache lines are 16 bytes, instruction cache lines 32 bytes. */
static inline void data_cache_writeback_invalidate(const void *start, u32 length)
{
    u32 line = (u32)start & ~15u, end = (u32)start + length;
    for (; line < end; line += 16)
    {
        __asm__ volatile("cache 0x15, 0(%0)" ::"r"(line)); /* Hit Write Back Invalidate D */
    }
}

static inline void data_cache_invalidate(const void *start, u32 length)
{
    u32 line = (u32)start & ~15u, end = (u32)start + length;
    for (; line < end; line += 16)
    {
        __asm__ volatile("cache 0x11, 0(%0)" ::"r"(line)); /* Hit Invalidate D */
    }
}

static inline void instruction_cache_invalidate(const void *start, u32 length)
{
    u32 line = (u32)start & ~31u, end = (u32)start + length;
    for (; line < end; line += 32)
    {
        __asm__ volatile("cache 0x10, 0(%0)" ::"r"(line)); /* Hit Invalidate I */
    }
}

static inline u32 cop0_count(void)
{
    u32 value;
    __asm__ volatile("mfc0 %0, $9" : "=r"(value));
    return value;
}

/* COUNT increments at half the 93.75 MHz CPU clock. */
#define COUNTS_PER_SECOND 46875000u
#define COUNTS_PER_MILLISECOND 46875u

#endif
