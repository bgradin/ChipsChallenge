/* Layout: "N64F", u32 version 1, u32 count, then count × (32-byte name, u32 offset from the start, u32 size). */
#include "romfs.h"
#include "hal.h"

#define ROMFS_MAGIC 0x4E363446u
#define ROMFS_NAME 32

static struct
{
    u32 base, count;
} romfs;

void n64_romfs_init(void)
{
    u32 base = hal_rom_word(0x18);
    if (hal_rom_word(base) != ROMFS_MAGIC || hal_rom_word(base + 4) != 1)
    {
        hal_fatal("ROM file system missing", base);
    }
    romfs.base = base;
    romfs.count = hal_rom_word(base + 8);
}

static u8 upper(u8 c)
{
    return c >= 'a' && c <= 'z'
        ? (u8)(c - 32)
        : c;
}

int n64_romfs_find(const char *name, u32 *start, u32 *size)
{
    for (u32 i = 0; i < romfs.count; i++)
    {
        u32 entry = romfs.base + 12 + i * (ROMFS_NAME + 8);
        u8 stored[ROMFS_NAME];
        hal_rom_read(stored, entry, ROMFS_NAME);
        u32 c = 0;
        while (c < ROMFS_NAME && stored[c] && upper((u8)name[c]) == stored[c])
        {
            c++;
        }
        if (c < ROMFS_NAME && !stored[c] && !name[c])
        {
            *start = romfs.base + hal_rom_word(entry + ROMFS_NAME);
            *size = hal_rom_word(entry + ROMFS_NAME + 4);
            return 1;
        }
    }
    return 0;
}
