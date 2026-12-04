/* Minimal bare-metal Nintendo 64 HAL: memory, timing, cartridge ROM and SRAM, video, controller, interrupts and audio. */
#ifndef N64_HAL_H
#define N64_HAL_H
#include "n64_hw.h"

/* Bytes of RDRAM (4 MiB, or 8 MiB with an Expansion Pak). */
u32 hal_memory_size(void);
/* Milliseconds since boot, from the CPU cycle counter (wraps after ~91 s of COUNT; extended in software). */
u32 hal_milliseconds(void);
/* Debug text, shown by emulators and development cartridges that implement IS-Viewer 64. */
void hal_log(const char *text);
void hal_log_hex(const char *label, u32 value);
/* Shows a red screen, logs the reason, and stops. */
__attribute__((noreturn)) void hal_fatal(const char *reason, u32 code);

/* Reads cartridge ROM bytes (any alignment). */
void hal_rom_read(void *destination, u32 rom_offset, u32 length);
u32 hal_rom_word(u32 rom_offset);
/* Copies cartridge ROM to RAM by DMA: destination 8-byte aligned, rom_offset and length even. */
void hal_rom_dma(void *destination, u32 rom_offset, u32 length);

/* Battery-backed SRAM (256 Kbit = 32 KiB at domain 2). Buffers must be 8-byte aligned. */
#define HAL_SRAM_BYTES (32 * 1024)
void hal_sram_read(void *destination, u32 offset, u32 length);
void hal_sram_write(const void *source, u32 offset, u32 length);

/* Video: a width × height RGBA5551 framebuffer shown 1:1, centred in a 640×480 NTSC (or PAL) picture. */
void hal_video_init(u16 *framebuffer, u32 width, u32 height);
/* Waits for the start of the next video field. */
void hal_video_wait_vblank(void);
u32 hal_tv_type(void); /* 0 PAL, 1 NTSC, 2 MPAL */

/* Controller 1. Buttons use the standard bit layout; the stick is -80..80. */
typedef struct
{
    u16 buttons;
    signed char x, y;
    u8 connected;
} HalPad;
#define PAD_A 0x8000
#define PAD_B 0x4000
#define PAD_Z 0x2000
#define PAD_START 0x1000
#define PAD_UP 0x0800
#define PAD_DOWN 0x0400
#define PAD_LEFT 0x0200
#define PAD_RIGHT 0x0100
#define PAD_L 0x0020
#define PAD_R 0x0010
#define PAD_C_UP 0x0008
#define PAD_C_DOWN 0x0004
#define PAD_C_LEFT 0x0002
#define PAD_C_RIGHT 0x0001
/* The controller is read in the background every video field. hal_pad_read gives the latest state;
 * hal_pad_next takes the oldest unseen change of state (returns 0 when there is none), so no press is
 * missed however long the program goes without looking. */
void hal_pad_read(HalPad *pad);
int hal_pad_next(HalPad *pad);
int hal_pad_pending(void);
void hal_pad_flush(void);
/* Video fields shown since start-up. */
u32 hal_video_frame(void);

/* Interrupts (RCP: video fields, controller transfers and audio buffers). The returned status restores the previous state. */
u32 hal_irq_disable(void);
void hal_irq_restore(u32 status);

/* Audio: 22050 Hz stereo, mixed in the AI interrupt by the callback, which fills frames × (left, right). */
#define HAL_AUDIO_RATE 22050
#define HAL_AUDIO_FRAMES 512
typedef void (*HalAudioMix)(s16 *stereo, u32 frames);
void hal_audio_init(HalAudioMix mix);

void *hal_memset(void *destination, int value, u32 length);
void hal_fill16(u16 *destination, u16 value, u32 count);
void *hal_memcpy(void *destination, const void *source, u32 length);
void *hal_memmove(void *destination, const void *source, u32 length);
/* Copies count 8-byte units between 8-byte-aligned buffers with 64-bit loads and stores: one bus
 * transaction per unit when the destination is uncached (a framebuffer). */
void hal_copy64(void *destination, const void *source, u32 count);
#endif
