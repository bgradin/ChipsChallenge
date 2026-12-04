/* The read-only file system N64.Rom.RomFileSystem writes into the cartridge; its ROM offset is in the
 * cartridge header at 0x18. Files are read in place with hal_rom_read / hal_rom_dma. */
#ifndef N64_ROMFS_H
#define N64_ROMFS_H
#include "n64_hw.h"

/* Stops with a fatal error if the ROM has no file system. Called by main.c before n64_app_main. */
void n64_romfs_init(void);
/* Finds a file by name (names are stored upper-case; the lookup ignores case). On success sets its ROM
 * offset and size and returns 1. */
int n64_romfs_find(const char *name, u32 *start, u32 *size);
#endif
