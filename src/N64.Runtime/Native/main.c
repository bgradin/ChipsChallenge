/* Boot: locate the program the ROM builder placed after this runtime (see app.h), set up memory, video and the
 * ROM file system, then run the program. */
#include "app.h"
#include "hal.h"
#include "heap.h"
#include "romfs.h"

typedef struct
{
    u32 magic;   /* N64_BOOT_MAGIC */
    u32 version; /* 1 */
    u32 data, dataLength;
    u32 code, codeLength;
    u32 end; /* first free byte after the program */
    u16 screenWidth, screenHeight;
} N64BootRecord;
#define N64_BOOT_MAGIC 0x4E363442u /* "N64B" */

extern char __n64_payload_end[];

void n64_main(void)
{
    hal_log("N64 runtime\n");
    const N64BootRecord *boot = (const N64BootRecord *)__n64_payload_end;
    if (boot->magic != N64_BOOT_MAGIC || boot->version != 1)
    {
        hal_fatal("no program follows the runtime", boot->magic);
    }
    u32 memory = hal_memory_size();
    hal_log_hex("RDRAM bytes", memory);
    u32 width = boot->screenWidth, height = boot->screenHeight;
    u32 framebufferBytes = (width * height * 2 + 63) & ~63u;
    u32 framebuffer = KSEG0(memory) - framebufferBytes;
    if (!width || !height || boot->end >= framebuffer)
    {
        hal_fatal("program does not fit in memory", boot->end);
    }
    /* The VI scans out RDRAM directly. */
    u16 *screen = (u16 *)KSEG1(PHYSICAL(framebuffer));
    hal_memset(screen, 0, width * height * 2);
    hal_video_init(screen, width, height);
    n64_heap_init((void *)boot->end, (void *)framebuffer);
    hal_log_hex("heap bytes", framebuffer - boot->end);
    n64_romfs_init();
    N64App app = {
        .data = (const u8 *)boot->data,
        .dataLength = boot->dataLength,
        .code = (const u8 *)boot->code,
        .codeLength = boot->codeLength,
        .screen = screen,
        .width = (int)width,
        .height = (int)height,
    };
    int result = n64_app_main(&app);
    hal_log_hex("program finished", (u32)result);
    if (result)
    {
        hal_fatal("the program stopped with an error", (u32)result);
    }
    for (;;)
    {
        hal_video_wait_vblank();
    }
}
