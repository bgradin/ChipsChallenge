/* The contract between this runtime and the program built on it.
 *
 * The ROM builder (N64.Runtime.N64Program) places a boot record right after the runtime image, at
 * __n64_payload_end, followed by the program's data and code:
 *   u32 magic "N64B", version 1, data, dataLength, code, codeLength, end
 *   u16 screenWidth, screenHeight
 * (big-endian, as the CPU reads it). At boot, main.c sets up a framebuffer of that size at the top of RDRAM, the
 * heap between end and the framebuffer, and the ROM file system, then calls n64_app_main. */
#ifndef N64_APP_H
#define N64_APP_H
#include "n64_hw.h"

typedef struct
{
    const u8 *data;
    u32 dataLength;
    const u8 *code;
    u32 codeLength;
    /* RGBA5551, width × height, shown 1:1; uncached, so writes reach the screen directly. */
    u16 *screen;
    int width, height;
} N64App;

/* Defined by the program. A nonzero result stops the console with a fatal error; zero leaves it idle. */
int n64_app_main(const N64App *app);
#endif
