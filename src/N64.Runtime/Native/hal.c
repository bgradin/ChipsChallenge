#include "hal.h"

extern char n64_vector_stub[], n64_vector_stub_end[];
static u16 *fatal_framebuffer;
static u32 fatal_width, fatal_height;

/* Word-sized views that may alias anything, for the copies below. */
typedef u32 __attribute__((may_alias)) word_alias;
typedef u16 __attribute__((may_alias)) half_alias;

void *hal_memset(void *destination, int value, u32 length)
{
    u8 *d = destination;
    while (((u32)d & 3) && length)
    {
        *d++ = (u8)value;
        length--;
    }
    u32 fill = (u8)value * 0x01010101u;
    word_alias *w = (word_alias *)d;
    while (length >= 16)
    {
        w[0] = fill;
        w[1] = fill;
        w[2] = fill;
        w[3] = fill;
        w += 4;
        length -= 16;
    }
    while (length >= 4)
    {
        *w++ = fill;
        length -= 4;
    }
    d = (u8 *)w;
    while (length--)
    {
        *d++ = (u8)value;
    }
    return destination;
}

/* Stores count copies of a 16-bit value, a word at a time where possible. */
void hal_fill16(u16 *destination, u16 value, u32 count)
{
    half_alias *d = (half_alias *)destination;
    if (((u32)d & 2) && count)
    {
        *d++ = value;
        count--;
    }
    u32 fill = (u32)value << 16 | value;
    word_alias *w = (word_alias *)d;
    while (count >= 8)
    {
        w[0] = fill;
        w[1] = fill;
        w[2] = fill;
        w[3] = fill;
        w += 4;
        count -= 8;
    }
    d = (half_alias *)w;
    while (count--)
    {
        *d++ = value;
    }
}

/* Copies forwards, a word at a time when both ends share word alignment (a halfword at a time when they
 * share halfword alignment). Safe for overlapping ranges when destination is below source. */
void hal_copy64(void *destination, const void *source, u32 count);

static void copy_forward(u8 *d, const u8 *s, u32 length)
{
    u32 skew = (u32)d ^ (u32)s;
    if (!(skew & 7) && length >= 32)
    {
        /* Doubleword copies (each pair loaded before it is stored, so still safe when d is below s). */
        while ((u32)d & 7)
        {
            *d++ = *s++;
            length--;
        }
        hal_copy64(d, s, length / 8);
        d += length & ~7u;
        s += length & ~7u;
        length &= 7;
    }
    else if (!(skew & 3))
    {
        while (((u32)d & 3) && length)
        {
            *d++ = *s++;
            length--;
        }
        word_alias *dw = (word_alias *)d;
        const word_alias *sw = (const word_alias *)s;
        while (length >= 16)
        {
            u32 a = sw[0], b = sw[1], c = sw[2], e = sw[3];
            dw[0] = a;
            dw[1] = b;
            dw[2] = c;
            dw[3] = e;
            dw += 4;
            sw += 4;
            length -= 16;
        }
        while (length >= 4)
        {
            *dw++ = *sw++;
            length -= 4;
        }
        d = (u8 *)dw;
        s = (const u8 *)sw;
    }
    else if (!(skew & 1))
    {
        if (((u32)d & 1) && length)
        {
            *d++ = *s++;
            length--;
        }
        half_alias *dh = (half_alias *)d;
        const half_alias *sh = (const half_alias *)s;
        while (length >= 2)
        {
            *dh++ = *sh++;
            length -= 2;
        }
        d = (u8 *)dh;
        s = (const u8 *)sh;
    }
    while (length--)
    {
        *d++ = *s++;
    }
}

/* The same, backwards from the ends: for overlapping ranges when destination is above source. */
static void copy_backward(u8 *d, const u8 *s, u32 length)
{
    d += length;
    s += length;
    u32 skew = (u32)d ^ (u32)s;
    if (!(skew & 3))
    {
        while (((u32)d & 3) && length)
        {
            *--d = *--s;
            length--;
        }
        word_alias *dw = (word_alias *)d;
        const word_alias *sw = (const word_alias *)s;
        while (length >= 16)
        {
            u32 a = sw[-1], b = sw[-2], c = sw[-3], e = sw[-4];
            dw[-1] = a;
            dw[-2] = b;
            dw[-3] = c;
            dw[-4] = e;
            dw -= 4;
            sw -= 4;
            length -= 16;
        }
        while (length >= 4)
        {
            *--dw = *--sw;
            length -= 4;
        }
        d = (u8 *)dw;
        s = (const u8 *)sw;
    }
    else if (!(skew & 1))
    {
        if (((u32)d & 1) && length)
        {
            *--d = *--s;
            length--;
        }
        half_alias *dh = (half_alias *)d;
        const half_alias *sh = (const half_alias *)s;
        while (length >= 2)
        {
            *--dh = *--sh;
            length -= 2;
        }
        d = (u8 *)dh;
        s = (const u8 *)sh;
    }
    while (length--)
    {
        *--d = *--s;
    }
}

void hal_copy64(void *destination, const void *source, u32 count)
{
    u8 *d = destination;
    const u8 *s = source;
    /* The o32 ABI keeps C at 32 bits, but the CPU (and the interrupt handler, which saves whole registers)
     * handles 64-bit registers. */
    for (; count >= 2; count -= 2, d += 16, s += 16)
    {
        __asm__ volatile("ld $8, 0(%1)\n\tld $9, 8(%1)\n\tsd $8, 0(%0)\n\tsd $9, 8(%0)"
                         :
                         : "r"(d), "r"(s)
                         : "$8", "$9", "memory");
    }
    if (count)
    {
        __asm__ volatile("ld $8, 0(%1)\n\tsd $8, 0(%0)" : : "r"(d), "r"(s) : "$8", "memory");
    }
}

void *hal_memcpy(void *destination, const void *source, u32 length)
{
    copy_forward(destination, source, length);
    return destination;
}

void *hal_memmove(void *destination, const void *source, u32 length)
{
    if ((u8 *)destination <= (const u8 *)source || (u8 *)destination >= (const u8 *)source + length)
    {
        copy_forward(destination, source, length);
    }
    else
    {
        copy_backward(destination, source, length);
    }
    return destination;
}

/* The compiler may emit calls to these for structure copies and clears. */
void *memset(void *destination, int value, unsigned int length)
{
    return hal_memset(destination, value, length);
}

void *memcpy(void *destination, const void *source, unsigned int length)
{
    return hal_memcpy(destination, source, length);
}

void *memmove(void *destination, const void *source, unsigned int length)
{
    return hal_memmove(destination, source, length);
}

void n64_install_vectors(void)
{
    u32 size = (u32)(n64_vector_stub_end - n64_vector_stub);
    static const u32 vectors[] = {0x80000000u, 0x80000080u, 0x80000100u, 0x80000180u};
    for (u32 i = 0; i < 4; i++)
    {
        hal_memcpy((void *)vectors[i], n64_vector_stub, size);
        data_cache_writeback_invalidate((void *)vectors[i], size);
        instruction_cache_invalidate((void *)vectors[i], size);
    }
}

u32 hal_memory_size(void)
{
    u32 size = DMEM_BOOT_MEMORY_SIZE;
    return size == 8u * 1024 * 1024
        ? size
        : 4u * 1024 * 1024;
}

u32 hal_tv_type(void)
{
    return (DMEM_BOOT_FLAGS >> 16) & 0xFF;
}

u32 hal_milliseconds(void)
{
    /* COUNT wraps every ~91.6 s; accumulate elapsed counts on each call (called at least every frame). */
    static u32 last, remainder, milliseconds;
    u32 now = cop0_count(), elapsed = now - last;
    last = now;
    remainder += elapsed;
    milliseconds += remainder / COUNTS_PER_MILLISECOND;
    remainder %= COUNTS_PER_MILLISECOND;
    return milliseconds;
}

/* ---- IS-Viewer 64 debug output (0x13FF0000 in cartridge space) ---- */
#define ISV_BASE 0xB3FF0000u
#define ISV_BUFFER (ISV_BASE + 0x20)
#define ISV_CAPACITY 0x200

void hal_log(const char *text)
{
    u32 length = 0;
    while (text[length])
    {
        length++;
    }
    for (u32 start = 0; start < length; start += ISV_CAPACITY)
    {
        u32 chunk = length - start < ISV_CAPACITY
            ? length - start
            : ISV_CAPACITY;
        for (u32 i = 0; i < chunk; i += 4)
        {
            u32 word = 0;
            for (u32 b = 0; b < 4; b++)
            {
                word = (word << 8) | (i + b < chunk
                                          ? (u8)text[start + i + b]
                                          : 0);
            }
            REG(ISV_BUFFER + i) = word;
        }
        REG(ISV_BASE + 0x14) = chunk;
    }
}

void hal_log_hex(const char *label, u32 value)
{
    char line[64];
    u32 n = 0;
    while (*label && n < 40)
    {
        line[n++] = *label++;
    }
    line[n++] = ' ';
    line[n++] = '0';
    line[n++] = 'x';
    for (int shift = 28; shift >= 0; shift -= 4)
    {
        line[n++] = "0123456789ABCDEF"[(value >> shift) & 15];
    }
    line[n++] = '\n';
    line[n] = 0;
    hal_log(line);
}

__attribute__((noreturn)) void hal_fatal(const char *reason, u32 code)
{
    hal_log("FATAL: ");
    hal_log(reason);
    hal_log_hex("\ncode", code);
    if (fatal_framebuffer)
    {
        for (u32 i = 0; i < fatal_width * fatal_height; i++)
        {
            fatal_framebuffer[i] = 0xF801;
        }
        data_cache_writeback_invalidate(fatal_framebuffer, fatal_width * fatal_height * 2);
    }
    for (;;)
    {
    }
}

void n64_exception(u32 cause, u32 epc, u32 bad_address, u32 return_address)
{
    hal_log_hex("CPU exception, cause", cause);
    hal_log_hex("EPC", epc);
    hal_log_hex("BadVAddr", bad_address);
    hal_log_hex("RA", return_address);
    hal_fatal("unhandled CPU exception", (cause >> 2) & 31);
}

/* ---- PI: cartridge ROM and SRAM ---- */
static void pi_wait(void)
{
    while (PI_STATUS & 3)
    {
    }
}

u32 hal_rom_word(u32 rom_offset)
{
    pi_wait();
    return REG(KSEG1(CART_ROM + (rom_offset & ~3u)));
}

void hal_rom_read(void *destination, u32 rom_offset, u32 length)
{
    u8 *d = destination;
    while (length)
    {
        u32 word = hal_rom_word(rom_offset);
        u32 skip = rom_offset & 3;
        for (u32 b = skip; b < 4 && length; b++, length--, rom_offset++)
        {
            *d++ = (u8)(word >> (24 - b * 8));
        }
    }
}

static int sram_ready;

static void sram_init(void)
{
    if (!sram_ready)
    {
        pi_wait();
        PI_BSD_DOM2_LAT = 0x05;
        PI_BSD_DOM2_PWD = 0x0C;
        PI_BSD_DOM2_PGS = 0x0D;
        PI_BSD_DOM2_RLS = 0x02;
        sram_ready = 1;
    }
}

void hal_rom_dma(void *destination, u32 rom_offset, u32 length)
{
    /* In 4 KiB pieces, so the audio interrupt (whose ROM reads wait for the bus) never waits long. */
    u8 *d = destination;
    data_cache_writeback_invalidate(d, length);
    for (u32 done = 0; done < length;)
    {
        u32 piece = length - done > 4096
            ? 4096
            : length - done;
        pi_wait();
        PI_DRAM_ADDR = PHYSICAL(d + done);
        PI_CART_ADDR = CART_ROM + rom_offset + done;
        PI_WR_LEN = piece - 1;
        pi_wait();
        done += piece;
    }
    data_cache_invalidate(destination, length);
}

void hal_sram_read(void *destination, u32 offset, u32 length)
{
    sram_init();
    data_cache_writeback_invalidate(destination, length);
    pi_wait();
    PI_DRAM_ADDR = PHYSICAL(destination);
    PI_CART_ADDR = CART_SRAM + offset;
    PI_WR_LEN = length - 1;
    pi_wait();
    data_cache_invalidate(destination, length);
}

void hal_sram_write(const void *source, u32 offset, u32 length)
{
    sram_init();
    data_cache_writeback_invalidate(source, length);
    pi_wait();
    PI_DRAM_ADDR = PHYSICAL(source);
    PI_CART_ADDR = CART_SRAM + offset;
    PI_RD_LEN = length - 1;
    pi_wait();
}

/* ---- interrupts ---- */
u32 hal_irq_disable(void)
{
    u32 status;
    __asm__ volatile("mfc0 %0, $12" : "=r"(status));
    __asm__ volatile("mtc0 %0, $12\n\tnop\n\tnop" ::"r"(status & ~1u));
    return status;
}

void hal_irq_restore(u32 status)
{
    __asm__ volatile("mtc0 %0, $12\n\tnop\n\tnop" ::"r"(status));
}

static void irq_enable_rcp(void)
{
    u32 status;
    __asm__ volatile("mfc0 %0, $12" : "=r"(status));
    status |= 0x401; /* IE, and IM2: the RCP interrupt line */
    __asm__ volatile("mtc0 %0, $12\n\tnop\n\tnop" ::"r"(status));
}

static void audio_interrupt(void);

/* ---- VI ---- */
static u32 video_origin, video_line_bytes;
static volatile u32 video_frames;

/* Interlaced 480-line output with a progressive framebuffer: each field shows every other framebuffer line
 * (Y scale 2.0). The odd field starts one line further in, set here before each field. No interpolation is
 * enabled, so every framebuffer pixel reaches the screen unfiltered. */
static void pad_start(void);
static void si_interrupt(void);

static void video_interrupt(void)
{
    VI_V_CURRENT = 0; /* acknowledge */
    u32 field = VI_V_CURRENT & 1;
    VI_ORIGIN = video_origin + (field
                                    ? 0
                                    : video_line_bytes);
    video_frames++;
    pad_start();
}

void hal_video_init(u16 *framebuffer, u32 width, u32 height)
{
    fatal_framebuffer = framebuffer;
    fatal_width = width;
    fatal_height = height;
    int pal = hal_tv_type() == 0;
    /* 640×480 interlaced timing; the active window is narrowed to width × height at scale 1.0. */
    u32 h_start = 0x06C + (640 - width) / 2, v_start = (pal
                                                           ? 0x05F
                                                           : 0x023) +
        (480 - height) / 2;
    video_origin = PHYSICAL(framebuffer);
    video_line_bytes = width * 2;
    VI_STATUS = 0;
    VI_ORIGIN = video_origin;
    VI_WIDTH = width;
    VI_V_INTR = 2;
    VI_BURST = pal
        ? 0x0404233A
        : 0x03E52239;
    VI_V_SYNC = pal
        ? 0x271
        : 0x20C;
    VI_H_SYNC = pal
        ? 0x00170C69
        : 0x00000C15;
    VI_H_SYNC_LEAP = pal
        ? 0x0C6F0C6E
        : 0x0C150C15;
    VI_H_VIDEO = (h_start << 16) | (h_start + width);
    VI_V_VIDEO = (v_start << 16) | (v_start + height);
    VI_V_BURST = pal
        ? 0x0009026B
        : 0x000E0204;
    VI_X_SCALE = 0x400;  /* 1:1 horizontally */
    VI_Y_SCALE = 0x800;  /* two framebuffer lines per field line; fields differ by origin, not offset */
    VI_STATUS = 0x00003342; /* 16-bit, no gamma, no anti-aliasing or resampling (pixels replicated), serrate */
    MI_MASK = 0x80 | 0x08; /* set VI, set SI */
    irq_enable_rcp();
}

/* Returns at the start of the next field: when the VI interrupt has counted one, or when the scanline
 * counter wraps (it is also watched directly, so a missed or masked interrupt never stalls the caller). */
u32 hal_video_frame(void)
{
    return video_frames;
}

void hal_video_wait_vblank(void)
{
    u32 frames = video_frames, previous = VI_V_CURRENT;
    for (;;)
    {
        if (video_frames != frames)
        {
            return;
        }
        u32 line = VI_V_CURRENT;
        if (line < previous)
        {
            return;
        }
        previous = line;
    }
}

/* Called by crt0.S for every interrupt. */
void n64_interrupt(void)
{
    u32 pending = MI_INTR & MI_MASK;
    if (pending & 0x08)
    {
        video_interrupt();
    }
    if (pending & 0x04)
    {
        audio_interrupt();
    }
    if (pending & 0x02)
    {
        si_interrupt();
    }
}

/* ---- AI ---- */
#define AUDIO_BUFFERS 3
static HalAudioMix audio_mix;
static s16 audio_buffers[AUDIO_BUFFERS][HAL_AUDIO_FRAMES * 2] __attribute__((aligned(16)));
static u32 audio_next;

/* Keeps the AI's two-entry queue full. Called from the AI interrupt (a buffer started playing, so a queue
 * entry is free) and once at start-up. At most two buffers per call, so a status register that never
 * reports "full" cannot loop forever. */
static void audio_fill(void)
{
    for (int n = 0; n < 2 && !(AI_STATUS & 0x80000000u); n++)
    {
        s16 *buffer = audio_buffers[audio_next];
        audio_next = (audio_next + 1) % AUDIO_BUFFERS;
        audio_mix(buffer, HAL_AUDIO_FRAMES);
        data_cache_writeback_invalidate(buffer, sizeof(audio_buffers[0]));
        AI_DRAM_ADDR = PHYSICAL(buffer);
        AI_LEN = sizeof(audio_buffers[0]);
    }
}

static void audio_interrupt(void)
{
    AI_STATUS = 0; /* acknowledge */
    if (audio_mix)
    {
        audio_fill();
    }
}

void hal_audio_init(HalAudioMix mix)
{
    u32 clock = hal_tv_type() == 0
        ? 49656530u
        : hal_tv_type() == 2
            ? 48628316u
            : 48681812u;
    u32 dacrate = (2 * clock / HAL_AUDIO_RATE + 1) / 2 - 1;
    AI_DACRATE = dacrate;
    AI_BITRATE = dacrate / 66 > 16
        ? 15
        : dacrate / 66 - 1;
    AI_CONTROL = 1;
    u32 status = hal_irq_disable();
    audio_mix = mix;
    MI_MASK = 0x20; /* set AI */
    audio_fill();
    hal_irq_restore(status);
    irq_enable_rcp();
}

/* ---- SI / PIF: controller 1 ----
 * Read in the background: every video field the VI interrupt sends the PIF a "read buttons" command, the SI
 * interrupt that ends the write starts the read-back, and the one that ends the read records the result.
 * Every change of state is queued, so a press and release between two looks by the program are both seen,
 * and nothing waits on the serial bus. */
static u64 pif_block[8] __attribute__((aligned(16)));
static volatile u32 pad_stage; /* 0 idle, 1 command written, 2 reading back */
static HalPad pad_latest;
#define PAD_QUEUE 32
static HalPad pad_queue[PAD_QUEUE];
static volatile u32 pad_head, pad_tail;

static void pad_start(void)
{
    /* Channel 0 reads buttons (cmd 0x01, 1 byte tx, 4 bytes rx); 0xFE ends; control byte 1. */
    static const u8 command[64] = {0xFF, 0x01, 0x04, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFE, [63] = 0x01};
    if (pad_stage || (SI_STATUS & 3))
    {
        return;
    }
    hal_memcpy(pif_block, command, 64);
    data_cache_writeback_invalidate(pif_block, 64);
    pad_stage = 1;
    SI_DRAM_ADDR = PHYSICAL(pif_block);
    SI_PIF_AD_WR64B = PIF_RAM;
}

static void si_interrupt(void)
{
    SI_STATUS = 0; /* acknowledge */
    if (pad_stage == 1)
    {
        pad_stage = 2;
        data_cache_invalidate(pif_block, 64);
        SI_DRAM_ADDR = PHYSICAL(pif_block);
        SI_PIF_AD_RD64B = PIF_RAM;
        return;
    }
    if (pad_stage != 2)
    {
        return;
    }
    pad_stage = 0;
    data_cache_invalidate(pif_block, 64);
    const u8 *block = (const u8 *)pif_block;
    HalPad pad;
    /* byte 2 holds the rx length and error flags: 0x80 = no device. */
    pad.connected = !(block[2] & 0xC0);
    pad.buttons = pad.connected
        ? (u16)(block[4] << 8 | block[5])
        : 0;
    pad.x = pad.connected
        ? (signed char)block[6]
        : 0;
    pad.y = pad.connected
        ? (signed char)block[7]
        : 0;
    pad_latest = pad;
    static HalPad queued; /* the last state put in the queue */
    if (queued.buttons != pad.buttons || queued.x != pad.x || queued.y != pad.y || queued.connected != pad.connected)
    {
        if (pad_tail - pad_head < PAD_QUEUE)
        {
            pad_queue[pad_tail % PAD_QUEUE] = pad;
            pad_tail++;
        }
        queued = pad;
    }
}

void hal_pad_read(HalPad *pad)
{
    u32 status = hal_irq_disable();
    *pad = pad_latest;
    hal_irq_restore(status);
}

int hal_pad_next(HalPad *pad)
{
    u32 status = hal_irq_disable();
    int any = pad_head != pad_tail;
    if (any)
    {
        *pad = pad_queue[pad_head % PAD_QUEUE];
        pad_head++;
    }
    hal_irq_restore(status);
    return any;
}

int hal_pad_pending(void)
{
    return pad_head != pad_tail;
}

void hal_pad_flush(void)
{
    u32 status = hal_irq_disable();
    pad_head = pad_tail;
    hal_irq_restore(status);
}
