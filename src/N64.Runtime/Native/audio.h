/* Sound: sample voices streamed from cartridge ROM and a synthesizer for compiled MIDI files, mixed at
 * HAL_AUDIO_RATE in the audio interrupt. The files come from N64.Rom.Audio, stored in the ROM file system:
 *  - clips (RomAudio): big-endian "N64A", u32 sample rate (HAL_AUDIO_RATE), u32 channels (1 or 2), u32 frames,
 *    then signed 16-bit samples, interleaved. The mixer streams them from ROM.
 *  - sequences (MidiSequence): loaded into RAM when opened. The synthesizer only steps through timed events and
 *    mixes looped samples in integer arithmetic; N64.Rom's SequencePlayer does exactly the same.
 * Gains are out of 256. Call these from the main thread, not from interrupts. */
#ifndef N64_AUDIO_H
#define N64_AUDIO_H
#include "hal.h"

#define N64_AUDIO_VOICES 2
/* A sequence advances in blocks of this many frames. */
#define N64_SEQUENCE_BLOCK 32

typedef struct
{
    u32 rom, frames, channels;
} N64AudioClip;

/* A compiled MIDI file in RAM. */
typedef struct
{
    const u8 *file;
    u32 blocks, master, eventCount, quickRelease;
    const u8 *events, *regions, *pan;
    const s16 *samples;
} N64Sequence;

/* Starts the audio interface and the mixer. */
void n64_audio_init(void);

/* Finds a clip in the ROM file system; returns 0 if it is missing or not a valid clip. */
int n64_audio_clip(const char *name, N64AudioClip *clip);
/* Loads a sequence from the ROM file system into the heap; returns 0 if it is missing or invalid. */
int n64_sequence_load(const char *name, N64Sequence *sequence);
void n64_sequence_free(N64Sequence *sequence);

/* Plays a clip on a voice (0 to N64_AUDIO_VOICES - 1) from a frame, replacing what the voice was playing. */
void n64_voice_start(int voice, const N64AudioClip *clip, u32 frame, u32 gain, int loop);
void n64_voice_stop(int voice);
int n64_voice_active(int voice);
/* The frame the voice plays next. */
u32 n64_voice_position(int voice);

/* Plays a sequence from a frame: channel settings before it apply, notes before it are skipped. One sequence
 * plays at a time. */
void n64_sequence_start(const N64Sequence *sequence, u32 frame, u32 gain);
void n64_sequence_stop(void);
int n64_sequence_active(void);
u32 n64_sequence_position(void);
/* Length in frames. */
static inline u32 n64_sequence_frames(const N64Sequence *sequence)
{
    return sequence->blocks * N64_SEQUENCE_BLOCK;
}

/* What has finished playing on its own since the last call: bit v for a voice that reached its end (not when
 * stopped, nor when looping), N64_AUDIO_SEQUENCE_ENDED for the sequence. Taking clears them. */
#define N64_AUDIO_SEQUENCE_ENDED (1u << N64_AUDIO_VOICES)
u32 n64_audio_take_ended(void);

static inline u32 n64_audio_ms(u32 frames)
{
    return (u32)((unsigned long long)frames * 1000 / HAL_AUDIO_RATE);
}

static inline u32 n64_audio_frames(u32 ms)
{
    return (u32)((unsigned long long)ms * HAL_AUDIO_RATE / 1000);
}
#endif
