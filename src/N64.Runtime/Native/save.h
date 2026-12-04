/* A few small named files kept in RAM and saved to battery-backed SRAM (256 Kbit) as one image:
 *   "N64P", u32 version 1, u32 count, then count × (32-byte name, u32 length, u32 CRC-32, data)
 * A missing or corrupt image loads as no files, like a first run. */
#ifndef N64_SAVE_H
#define N64_SAVE_H
#include "hal.h"

#define N64_SAVE_FILES 4
#define N64_SAVE_NAME 32
#define N64_SAVE_HEADER 12
#define N64_SAVE_ENTRY (N64_SAVE_NAME + 8)

typedef struct
{
    char name[N64_SAVE_NAME]; /* NUL-terminated; empty for an unused slot */
    u32 length;
    char data[(HAL_SRAM_BYTES - N64_SAVE_HEADER) / N64_SAVE_FILES - N64_SAVE_ENTRY];
} N64SaveFile;

/* Reads the files from SRAM; returns 0 (and starts with none) if there is no valid image. */
int n64_save_load(void);
/* The file with exactly this name, or with create set, a new empty one; 0 if the name is empty or too long, or
 * all slots are used. */
N64SaveFile *n64_save_file(const char *name, int create);
/* Writes every file back to SRAM. */
void n64_save_commit(void);

/* The image format, for tests: decode returns 0 (and loads nothing) if any part is invalid; encode returns the
 * bytes used. */
int n64_save_decode(const u8 *image, u32 size);
u32 n64_save_encode(u8 *image);
#endif
