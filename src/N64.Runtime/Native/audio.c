/* The mixer and synthesizer behind audio.h. Both run in the AI interrupt; the main thread changes their state
 * only with interrupts disabled. */
#include "audio.h"
#include "heap.h"
#include "romfs.h"

#define AUDIO_MAGIC 0x4E363441u /* "N64A" */
#define SEQ_MAGIC 0x4E363453u   /* "N64S" */
#define SEQ_BLOCK N64_SEQUENCE_BLOCK
#define SEQ_VOICES 24
#define SEQ_FULL (1u << 24)
#define SEQ_SILENT 16777u
#define AUDIO_HEADER 16

typedef struct
{
    u32 rom, frames, channels, position, gain;
    int active, loop;
} AudioVoice;

typedef struct
{
    u8 active, releasing, attacking, ending, channel, key;
    s8 panOffset;
    u32 keyGroup;
    int gain, ampL, ampR;
    const s16 *samples;
    u32 length, loopStart, loopLength;
    u32 index, frac, step, level, attack, decay, sustain, release;
} SeqVoice;

/* The synthesizer's state. */
static struct
{
    volatile int active;
    N64Sequence seq;
    u32 block, next, gain;
    SeqVoice voices[SEQ_VOICES];
    struct
    {
        int gain, pan;
        u32 bend;
    } channels[16];
} synth;

static volatile AudioVoice au_voices[N64_AUDIO_VOICES];
static volatile u32 au_ended;

/* ---------------------------------------------------------------- mixer (AI interrupt) */

static u32 au_words[HAL_AUDIO_FRAMES * 2 / 2 + 2];

/* Reads frames of a voice from ROM as 16-bit samples; returns how many frames were available. */
static u32 au_fetch(volatile AudioVoice *v, s16 *out, u32 frames)
{
    u32 left = v->frames - v->position;
    if (frames > left)
    {
        frames = left;
    }
    u32 first = v->rom + v->position * v->channels * 2, bytes = frames * v->channels * 2;
    u32 start = first & ~3u, words = (first + bytes - start + 3) / 4;
    while (PI_STATUS & 3)
    {
    }
    for (u32 i = 0; i < words; i++)
    {
        au_words[i] = REG(KSEG1(CART_ROM + start + i * 4));
    }
    const u8 *bytesIn = (const u8 *)au_words + (first - start);
    for (u32 i = 0; i < frames * v->channels; i++)
    {
        out[i] = (s16)(bytesIn[i * 2] << 8 | bytesIn[i * 2 + 1]);
    }
    return frames;
}

static s16 au_samples[HAL_AUDIO_FRAMES * 2];

static void au_add(volatile AudioVoice *v, int *mix, u32 frames, int *ended)
{
    u32 done = 0;
    while (v->active && done < frames)
    {
        u32 got = au_fetch(v, au_samples, frames - done);
        for (u32 i = 0; i < got; i++)
        {
            int l = au_samples[v->channels == 2
                                   ? i * 2
                                   : i],
                r = au_samples[v->channels == 2
                                   ? i * 2 + 1
                                   : i];
            mix[(done + i) * 2] += l * (int)v->gain;
            mix[(done + i) * 2 + 1] += r * (int)v->gain;
        }
        done += got;
        v->position += got;
        if (v->position >= v->frames)
        {
            if (v->loop)
            {
                v->position = 0;
            }
            else
            {
                v->active = 0;
                if (ended)
                {
                    *ended = 1;
                }
            }
        }
    }
}

/* ---------------------------------------------------------------- synthesizer (AI interrupt) */

static u32 seq_u32(const u8 *p)
{
    return (u32)p[0] << 24 | (u32)p[1] << 16 | (u32)p[2] << 8 | p[3];
}

static u32 seq_u16(const u8 *p)
{
    return (u32)p[0] << 8 | p[1];
}

static u32 seq_scale(u32 level, u32 factor)
{
    return (u32)(((unsigned long long)level * factor) >> 30);
}

/* A free voice, else the quietest releasing one, else the quietest (earliest on ties). */
static SeqVoice *seq_allocate(void)
{
    SeqVoice *best = 0;
    for (int i = 0; i < SEQ_VOICES; i++)
    {
        SeqVoice *v = &synth.voices[i];
        if (!v->active)
        {
            return v;
        }
        if (!best || (v->releasing && !best->releasing) || (v->releasing == best->releasing && v->level < best->level))
        {
            best = v;
        }
    }
    return best;
}

static void seq_apply(const u8 *e)
{
    u32 kind = e[4], channel = e[5] & 15, key = e[6];
    if (kind == 3)
    {
        synth.channels[channel].gain = (int)seq_u16(e + 8);
        synth.channels[channel].pan = e[10];
        synth.channels[channel].bend = seq_u32(e + 12);
        return;
    }
    if (kind == 2)
    {
        for (int i = 0; i < SEQ_VOICES; i++)
        {
            SeqVoice *v = &synth.voices[i];
            if (v->active && !v->releasing && v->channel == channel && v->key == key)
            {
                v->releasing = 1;
            }
        }
        return;
    }
    if (kind != 1)
    {
        return;
    }
    const u8 *region = synth.seq.regions + seq_u16(e + 8) * 20;
    u32 keyGroup = seq_u32(region + 16);
    for (int i = 0; i < SEQ_VOICES; i++)
    {
        SeqVoice *v = &synth.voices[i];
        if (v->active && v->channel == channel && (v->key == key || (keyGroup && v->keyGroup == keyGroup)))
        {
            v->releasing = 1;
            v->release = synth.seq.quickRelease;
        }
    }
    SeqVoice *v = seq_allocate();
    v->active = 1;
    v->releasing = v->ending = 0;
    v->attacking = 1;
    v->channel = (u8)channel;
    v->key = (u8)key;
    v->keyGroup = keyGroup;
    v->panOffset = (s8)e[7];
    v->gain = (int)seq_u16(e + 10);
    v->step = seq_u32(e + 12);
    v->attack = seq_u32(e + 16);
    v->decay = seq_u32(e + 20);
    v->sustain = seq_u32(e + 24);
    v->release = seq_u32(e + 28);
    v->samples = synth.seq.samples + seq_u32(region);
    v->length = seq_u32(region + 4);
    v->loopStart = seq_u32(region + 8);
    v->loopLength = seq_u32(region + 12);
    v->index = v->frac = v->level = 0;
    v->ampL = v->ampR = 0;
}

/* One voice's block: the envelope steps once, then the block is mixed with the volume ramping smoothly from
 * the last block's to this one's. */
static void seq_voice(SeqVoice *v, int *left, int *right)
{
    if (v->releasing)
    {
        v->level = seq_scale(v->level, v->release);
        if (v->level < SEQ_SILENT)
        {
            v->level = 0;
            v->ending = 1;
        }
    }
    else if (v->attacking)
    {
        v->level += v->attack;
        if (v->level >= SEQ_FULL)
        {
            v->level = SEQ_FULL;
            v->attacking = 0;
        }
    }
    else if (!v->decay)
    {
        v->level = v->sustain;
    }
    else if (v->level > v->sustain)
    {
        v->level = seq_scale(v->level, v->decay);
        if (v->level < v->sustain)
        {
            v->level = v->sustain;
        }
    }
    int amplitude = v->gain * synth.channels[v->channel].gain >> 15;
    amplitude = amplitude * (int)(v->level >> 9) >> 15;
    int pan = synth.channels[v->channel].pan + v->panOffset;
    pan = pan < 0
        ? 0
        : pan > 127
            ? 127
            : pan;
    int targetL = amplitude * (int)seq_u16(synth.seq.pan + pan * 4) >> 15;
    int targetR = amplitude * (int)seq_u16(synth.seq.pan + pan * 4 + 2) >> 15;
    int stepL = (targetL - v->ampL) >> 5, stepR = (targetR - v->ampR) >> 5;
    int ampL = v->ampL, ampR = v->ampR;
    u32 step = (u32)(((unsigned long long)v->step * synth.channels[v->channel].bend) >> 16);
    u32 loopEnd = v->loopLength
        ? v->loopStart + v->loopLength
        : v->length;
    const s16 *samples = v->samples;
    u32 index = v->index, frac = v->frac;
    /* Usually the block cannot reach the loop point or the end: then no sample needs checking. The result is
     * the same as the checked loop's. */
    u32 reach = (u32)(((unsigned long long)step * SEQ_BLOCK + frac) >> 16) + 1;
    if (index + reach < loopEnd && index + reach < v->length)
    {
        for (int i = 0; i < SEQ_BLOCK; i++)
        {
            int a = samples[index], b = samples[index + 1];
            int x = a + ((b - a) * (int)(frac >> 2) >> 14);
            left[i] += x * ampL >> 15;
            right[i] += x * ampR >> 15;
            ampL += stepL;
            ampR += stepR;
            frac += step;
            index += frac >> 16;
            frac &= 0xFFFF;
        }
        v->index = index;
        v->frac = frac;
        v->ampL = targetL;
        v->ampR = targetR;
        if (v->ending)
        {
            v->active = 0;
        }
        return;
    }
    for (int i = 0; i < SEQ_BLOCK; i++)
    {
        int a = samples[index];
        u32 next = index + 1;
        if (next >= loopEnd && v->loopLength)
        {
            next = v->loopStart;
        }
        int b = next < v->length
            ? samples[next]
            : 0;
        int x = a + ((b - a) * (int)(frac >> 2) >> 14);
        left[i] += x * ampL >> 15;
        right[i] += x * ampR >> 15;
        ampL += stepL;
        ampR += stepR;
        frac += step;
        index += frac >> 16;
        frac &= 0xFFFF;
        if (index >= loopEnd)
        {
            if (v->loopLength)
            {
                while (index >= loopEnd)
                {
                    index -= v->loopLength;
                }
            }
            else
            {
                v->ending = 1;
                break;
            }
        }
    }
    v->index = index;
    v->frac = frac;
    v->ampL = targetL;
    v->ampR = targetR;
    if (v->ending)
    {
        v->active = 0;
    }
}

/* Adds the song to the mix (as 16-bit samples times gain); returns 1 when it has just ended. */
static int seq_add(int *mix, u32 frames, u32 gain)
{
    int left[SEQ_BLOCK], right[SEQ_BLOCK];
    for (u32 done = 0; done + SEQ_BLOCK <= frames; done += SEQ_BLOCK)
    {
        if (!synth.active)
        {
            return 0;
        }
        if (synth.block >= synth.seq.blocks)
        {
            synth.active = 0;
            return 1;
        }
        while (synth.next < synth.seq.eventCount && seq_u32(synth.seq.events + synth.next * 32) <= synth.block)
        {
            seq_apply(synth.seq.events + synth.next * 32);
            synth.next++;
        }
        for (int i = 0; i < SEQ_BLOCK; i++)
        {
            left[i] = right[i] = 0;
        }
        for (int i = 0; i < SEQ_VOICES; i++)
        {
            if (synth.voices[i].active)
            {
                seq_voice(&synth.voices[i], left, right);
            }
        }
        for (int i = 0; i < SEQ_BLOCK; i++)
        {
            int l = (int)(((long long)left[i] * (int)synth.seq.master) >> 12);
            int r = (int)(((long long)right[i] * (int)synth.seq.master) >> 12);
            l = l > 32767
                ? 32767
                : l < -32768
                    ? -32768
                    : l;
            r = r > 32767
                ? 32767
                : r < -32768
                    ? -32768
                    : r;
            mix[(done + i) * 2] += l * (int)gain;
            mix[(done + i) * 2 + 1] += r * (int)gain;
        }
        synth.block++;
    }
    return 0;
}

static int au_mix_buffer[HAL_AUDIO_FRAMES * 2];

static void au_mix(s16 *stereo, u32 frames)
{
    for (u32 i = 0; i < frames * 2; i++)
    {
        au_mix_buffer[i] = 0;
    }
    u32 ended = 0;
    if (seq_add(au_mix_buffer, frames, synth.gain))
    {
        ended |= N64_AUDIO_SEQUENCE_ENDED;
    }
    for (int i = N64_AUDIO_VOICES - 1; i >= 0; i--)
    {
        int voiceEnded = 0;
        au_add(&au_voices[i], au_mix_buffer, frames, &voiceEnded);
        if (voiceEnded)
        {
            ended |= 1u << i;
        }
    }
    au_ended |= ended;
    for (u32 i = 0; i < frames * 2; i++)
    {
        int s = au_mix_buffer[i] >> 8;
        stereo[i] = (s16)(s > 32767
                              ? 32767
                              : s < -32768
                                  ? -32768
                                  : s);
    }
}

void n64_audio_init(void)
{
    hal_audio_init(au_mix);
}

u32 n64_audio_take_ended(void)
{
    u32 status = hal_irq_disable();
    u32 ended = au_ended;
    au_ended = 0;
    hal_irq_restore(status);
    return ended;
}

/* ---------------------------------------------------------------- clips and sequences */

int n64_audio_clip(const char *name, N64AudioClip *clip)
{
    u32 start, size;
    if (!n64_romfs_find(name, &start, &size) || size < AUDIO_HEADER || hal_rom_word(start) != AUDIO_MAGIC)
    {
        return 0;
    }
    clip->channels = hal_rom_word(start + 8);
    clip->frames = hal_rom_word(start + 12);
    clip->rom = start + AUDIO_HEADER;
    if (hal_rom_word(start + 4) != HAL_AUDIO_RATE || (clip->channels != 1 && clip->channels != 2) ||
        clip->frames > (size - AUDIO_HEADER) / (clip->channels * 2))
    {
        return 0;
    }
    return 1;
}

int n64_sequence_load(const char *name, N64Sequence *seq)
{
    u32 start, size;
    if (!n64_romfs_find(name, &start, &size) || size < 64 || hal_rom_word(start) != SEQ_MAGIC ||
        hal_rom_word(start + 4) != 1 || hal_rom_word(start + 8) != HAL_AUDIO_RATE)
    {
        return 0;
    }
    u8 *file = n64_heap_alloc((size + 7) & ~7u, 0);
    if (!file)
    {
        return 0;
    }
    hal_rom_dma(file, start, (size + 1) & ~1u);
    u32 regions = seq_u32(file + 24), events = seq_u32(file + 32), samples = seq_u32(file + 40),
        pan = seq_u32(file + 44), regionCount = seq_u32(file + 20), eventCount = seq_u32(file + 28),
        sampleCount = seq_u32(file + 36);
    if (regions + regionCount * 20 > size || events + eventCount * 32 > size || pan + 512 > size ||
        samples + sampleCount * 2 > size || (samples & 1))
    {
        n64_heap_free(file);
        return 0;
    }
    /* Every region must lie within the samples, so the interrupt never reads past them. */
    for (u32 i = 0; i < regionCount; i++)
    {
        const u8 *r = file + regions + i * 20;
        u32 first = seq_u32(r), length = seq_u32(r + 4), loopStart = seq_u32(r + 8), loopLength = seq_u32(r + 12);
        if (!length || first > sampleCount || length > sampleCount - first ||
            (loopLength && (loopStart >= length || loopLength > length - loopStart)))
        {
            n64_heap_free(file);
            return 0;
        }
    }
    for (u32 i = 0; i < eventCount; i++)
    {
        const u8 *e = file + events + i * 32;
        if (e[4] == 1 && seq_u16(e + 8) >= regionCount)
        {
            n64_heap_free(file);
            return 0;
        }
    }
    seq->file = file;
    seq->blocks = seq_u32(file + 12);
    seq->master = seq_u32(file + 16);
    seq->regions = file + regions;
    seq->eventCount = eventCount;
    seq->events = file + events;
    seq->samples = (const s16 *)(file + samples);
    seq->pan = file + pan;
    seq->quickRelease = seq_u32(file + 48);
    return 1;
}

void n64_sequence_free(N64Sequence *seq)
{
    if (seq->file)
    {
        n64_heap_free((void *)seq->file);
        seq->file = 0;
    }
}

/* ---------------------------------------------------------------- playback */

void n64_sequence_start(const N64Sequence *seq, u32 frame, u32 gain)
{
    u32 status = hal_irq_disable();
    synth.seq = *seq;
    synth.gain = gain;
    synth.block = frame / SEQ_BLOCK;
    synth.next = 0;
    hal_memset(synth.voices, 0, sizeof synth.voices);
    hal_memset(synth.channels, 0, sizeof synth.channels);
    while (synth.next < seq->eventCount && seq_u32(seq->events + synth.next * 32) < synth.block)
    {
        if (seq->events[synth.next * 32 + 4] == 3)
        {
            seq_apply(seq->events + synth.next * 32);
        }
        synth.next++;
    }
    synth.active = 1;
    hal_irq_restore(status);
}

void n64_sequence_stop(void)
{
    u32 status = hal_irq_disable();
    synth.active = 0;
    hal_irq_restore(status);
}

int n64_sequence_active(void)
{
    return synth.active;
}

u32 n64_sequence_position(void)
{
    return synth.block * SEQ_BLOCK;
}

void n64_voice_start(int voice, const N64AudioClip *clip, u32 frame, u32 gain, int loop)
{
    volatile AudioVoice *v = &au_voices[voice];
    u32 status = hal_irq_disable();
    v->rom = clip->rom;
    v->frames = clip->frames;
    v->channels = clip->channels;
    v->position = frame & ~1u; /* even frames keep ROM reads word-aligned for mono */
    v->gain = gain;
    v->loop = loop;
    v->active = 1;
    hal_irq_restore(status);
}

void n64_voice_stop(int voice)
{
    u32 status = hal_irq_disable();
    au_voices[voice].active = 0;
    hal_irq_restore(status);
}

int n64_voice_active(int voice)
{
    return au_voices[voice].active;
}

u32 n64_voice_position(int voice)
{
    return au_voices[voice].position;
}
