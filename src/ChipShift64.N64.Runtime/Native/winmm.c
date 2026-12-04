/* The WinMM subset the shared MMSYSTEM adapters call (sndPlaySoundW and MCI waveaudio/sequencer devices), played
 * by the N64.Runtime mixer and synthesizer (audio.h). Semantics follow Win16.Desktop/DesktopMultimedia.cs.
 * Game-agnostic.
 *
 * The ROM builder stores every sound file the program may play converted beside the original (N64.Rom RomAudio):
 * "NAME.WAV.PCM" for a wave, played on a voice, and "NAME.MID.SEQ" for a MIDI file, played by the synthesizer. */

#define AU_SFX 0   /* sndPlaySound */
#define AU_MUSIC 1 /* MCI waveaudio devices */
#define AUDIO_DEVICES 8
#define AUDIO_SFX_GAIN 256 /* of 256 */
#define AUDIO_MUSIC_GAIN 160

typedef struct
{
    int used, started, paused;
    u32 id, pausedAt;  /* frames */
    N64AudioClip clip; /* a wave file, or */
    N64Sequence seq;   /* a MIDI file (seq.file set) */
    iptr notify;
} AudioDevice;

static struct
{
    AudioDevice devices[AUDIO_DEVICES];
    int playing; /* device bound to the music voice or the synthesizer, or -1 */
    u32 nextId;
} au = {.playing = -1, .nextId = 1};

/* The ROM file system name of the converted form of a DOS path: its final component plus suffix. */
static int au_file_name(const u16 *path, const char *suffix, char *name, u32 capacity)
{
    if (!path)
    {
        return 0;
    }
    const u16 *last = path;
    for (const u16 *p = path; *p; p++)
    {
        if (*p == '\\' || *p == '/' || *p == ':')
        {
            last = p + 1;
        }
    }
    u32 n = 0;
    while (last[n] && n < 30)
    {
        if (last[n] > 0x7E)
        {
            return 0;
        }
        name[n] = (char)last[n];
        n++;
    }
    if (last[n] || n + 5 > capacity)
    {
        return 0;
    }
    for (u32 i = 0; suffix[i]; i++)
    {
        name[n++] = suffix[i];
    }
    name[n] = 0;
    return 1;
}

/* The converted wave for a DOS path. */
static int au_find(const u16 *path, N64AudioClip *clip)
{
    char name[40];
    return au_file_name(path, ".PCM", name, sizeof name) && n64_audio_clip(name, clip);
}

/* Loads the compiled MIDI file for a DOS path. */
static int seq_load(const u16 *path, N64Sequence *seq)
{
    char name[40];
    return au_file_name(path, ".SEQ", name, sizeof name) && n64_sequence_load(name, seq);
}

/* ---------------------------------------------------------------- WinMM */

#define MCI_OPEN 0x803
#define MCI_CLOSE 0x804
#define MCI_PLAY 0x806
#define MCI_SEEK 0x807
#define MCI_STOP 0x808
#define MCI_PAUSE 0x809
#define MCI_SET 0x80D
#define MCI_STATUS 0x814
#define MCI_RESUME 0x855
#define MCI_NOTIFY 1u
#define MCI_FROM 4u
#define MM_MCINOTIFY 0x3B9

static void au_notify(iptr window, int code, u32 device)
{
    if (window)
    {
        dk_post(window, MM_MCINOTIFY, code, (iptr)device);
    }
}

/* Called by the desktop whenever it looks for messages: a finished song notifies its window. */
static void audio_poll(void)
{
    if (!(n64_audio_take_ended() & (1u << AU_MUSIC | N64_AUDIO_SEQUENCE_ENDED)))
    {
        return;
    }
    if (au.playing >= 0)
    {
        AudioDevice *d = &au.devices[au.playing];
        au.playing = -1;
        if (d->used && d->started && !d->paused)
        {
            iptr window = d->notify;
            d->notify = 0;
            d->started = 0;
            au_notify(window, 1, d->id);
        }
    }
}

/* A device plays a song (compiled MIDI) on the synthesizer or a wave on the music voice. */
static int au_playing(const AudioDevice *d)
{
    return au.playing >= 0 && &au.devices[au.playing] == d && (d->seq.file
                                                                    ? n64_sequence_active()
                                                                    : n64_voice_active(AU_MUSIC));
}

static u32 au_length(const AudioDevice *d)
{
    return d->seq.file
        ? n64_sequence_frames(&d->seq)
        : d->clip.frames;
}

static u32 au_position(const AudioDevice *d)
{
    return !au_playing(d)
        ? 0
        : d->seq.file
            ? n64_sequence_position()
            : n64_voice_position(AU_MUSIC);
}

static void au_play_from(AudioDevice *d, u32 frame)
{
    if (frame >= au_length(d))
    {
        frame = 0;
    }
    if (d->seq.file)
    {
        n64_sequence_start(&d->seq, frame, AUDIO_MUSIC_GAIN);
    }
    else
    {
        n64_voice_start(AU_MUSIC, &d->clip, frame, AUDIO_MUSIC_GAIN, 0);
    }
}

static void au_supersede(AudioDevice *d, int code)
{
    if (d->notify)
    {
        au_notify(d->notify, code, d->id);
        d->notify = 0;
    }
}

static void au_halt(AudioDevice *d)
{
    if (au.playing >= 0 && &au.devices[au.playing] == d)
    {
        n64_voice_stop(AU_MUSIC);
        n64_sequence_stop();
        au.playing = -1;
        n64_audio_take_ended();
    }
}

static void au_close(AudioDevice *d)
{
    au_halt(d);
    au_supersede(d, 4);
    n64_sequence_free(&d->seq);
    d->used = 0;
}

static AudioDevice *au_device(u32 id)
{
    for (int i = 0; i < AUDIO_DEVICES; i++)
    {
        if (au.devices[i].used && au.devices[i].id == id)
        {
            return &au.devices[i];
        }
    }
    return 0;
}

static ABI iptr au_sndPlaySoundW(iptr path, iptr flags)
{
    if (!path)
    {
        n64_voice_stop(AU_SFX);
        return 1;
    }
    if ((flags & 0x10) && n64_voice_active(AU_SFX))
    {
        return 0;
    }
    N64AudioClip clip;
    if (!au_find((const u16 *)path, &clip))
    {
        return 0;
    }
    n64_voice_start(AU_SFX, &clip, 0, AUDIO_SFX_GAIN, !!(flags & 8));
    if (!(flags & 1))
    {
        /* Synchronous: wait for the sound, but no longer than it lasts. */
        u32 end = hal_milliseconds() + n64_audio_ms(clip.frames) + 250;
        while (n64_voice_active(AU_SFX) && (s32)(hal_milliseconds() - end) < 0)
        {
            hal_video_wait_vblank();
        }
    }
    return 1;
}

static ABI iptr au_numDevs(void)
{
    return 1;
}

static ABI iptr au_mciSendCommandW(iptr id, iptr command, iptr flags, iptr data)
{
    u8 *p = (u8 *)data;
    u32 f = (u32)flags;
    if (command == MCI_OPEN)
    {
        if (!p)
        {
            return 0x100 + 0x1E;
        }
        if (!(f & 0x200))
        {
            return 0x100 + 0x0B;
        }
        AudioDevice *d = 0;
        for (int i = 0; i < AUDIO_DEVICES && !d; i++)
        {
            if (!au.devices[i].used)
            {
                d = &au.devices[i];
            }
        }
        if (!d)
        {
            return 0x100 + 0x08; /* MCIERR_OUT_OF_MEMORY */
        }
        const u16 *path = *(const u16 **)(p + 20);
        N64AudioClip clip = {0};
        N64Sequence seq = {0};
        if (!seq_load(path, &seq) && !au_find(path, &clip))
        {
            return 0x100 + 0x13;
        }
        hal_memset(d, 0, sizeof *d);
        d->used = 1;
        d->clip = clip;
        d->seq = seq;
        d->id = au.nextId++;
        ui_put32(p + 8, d->id);
        if (f & MCI_NOTIFY)
        {
            au_notify(*(iptr *)p, 1, d->id);
        }
        return 0;
    }
    if ((u32)id == 0xFFFF && command == MCI_CLOSE)
    {
        for (int i = 0; i < AUDIO_DEVICES; i++)
        {
            if (au.devices[i].used)
            {
                au_close(&au.devices[i]);
            }
        }
        return 0;
    }
    AudioDevice *d = au_device((u32)id);
    if (!d)
    {
        return 0x100 + 0x01;
    }
    iptr callback = p && (f & MCI_NOTIFY)
        ? *(iptr *)p
        : 0;
    switch ((u32)command)
    {
    case MCI_CLOSE:
        au_close(d);
        au_notify(callback, 1, (u32)id);
        return 0;
    case MCI_PLAY:
    {
        u32 from = (f & MCI_FROM) && p
            ? n64_audio_frames(ui_get32(p + 8))
            : d->paused
                ? d->pausedAt
                : au_position(d);
        au_supersede(d, 2);
        /* One song at a time: another playing device is stopped and told so. */
        if (au.playing >= 0 && &au.devices[au.playing] != d)
        {
            AudioDevice *other = &au.devices[au.playing];
            au_halt(other);
            other->started = 0;
            au_supersede(other, 4);
        }
        n64_audio_take_ended();
        au_play_from(d, from);
        au.playing = (int)(d - au.devices);
        d->started = 1;
        d->paused = 0;
        d->notify = callback;
        return 0;
    }
    case MCI_STOP:
    case MCI_PAUSE:
        d->pausedAt = au_position(d);
        d->paused = command == MCI_PAUSE;
        au_halt(d);
        au_supersede(d, 4);
        au_notify(callback, 1, (u32)id);
        return 0;
    case MCI_RESUME:
        if (d->paused)
        {
            d->paused = 0;
            au_play_from(d, d->pausedAt);
            au.playing = (int)(d - au.devices);
        }
        return 0;
    case MCI_SEEK:
        au_halt(d);
        au_supersede(d, 4);
        d->started = 0;
        d->paused = 0;
        au_notify(callback, 1, (u32)id);
        return 0;
    case MCI_SET:
        au_notify(callback, 1, (u32)id);
        return 0;
    case MCI_STATUS:
    {
        if (!p)
        {
            return 0x100 + 0x1E;
        }
        u32 item = ui_get32(p + 16);
        long long value;
        switch (item)
        {
        case 1:
            value = n64_audio_ms(au_length(d));
            break;
        case 2:
            value = n64_audio_ms(au_playing(d)
                              ? au_position(d)
                              : d->paused
                                  ? d->pausedAt
                                  : 0);
            break;
        case 3:
        case 5:
        case 7:
        case 8:
            value = 1;
            break;
        case 4:
            value = au_playing(d)
                ? 526
                : d->paused
                    ? 529
                    : 525;
            break;
        case 6:
            value = 0;
            break;
        case 0x4002:
            value = 120;
            break;
        case 0x4003:
            value = 0xFFFF;
            break;
        case 0x4004:
        case 0x4005:
            value = 0x4004;
            break;
        case 0x4006:
            value = 0;
            break;
        case 0x4007:
            value = 0x4000;
            break;
        default:
            return 0x100 + 0x24;
        }
        *(unsigned long long *)(p + 8) = (unsigned long long)value;
        au_notify(callback, 1, (u32)id);
        return 0;
    }
    default:
        return 0x100 + 0x05;
    }
}

static ABI iptr au_mciGetErrorStringW(iptr error, iptr buffer, iptr capacity)
{
    const char *text = error == 0x101
        ? "Invalid device ID."
        : error == 0x105
            ? "The driver cannot recognize the specified command."
            : error == 0x113
                ? "Cannot find the specified file."
                : error == 0x124
                    ? "The MCI device does not support this function."
                    : "An MCI error occurred.";
    u16 *out = (u16 *)buffer;
    if (!out || capacity <= 0)
    {
        return 0;
    }
    iptr n = 0;
    while (text[n] && n + 1 < capacity)
    {
        out[n] = (u8)text[n];
        n++;
    }
    out[n] = 0;
    return 1;
}

/* WinMM as LoadLibrary / GetProcAddress see it. */
#define AUDIO_MODULE 0x7A0000

static int au_name_is(const u16 *name, const char *expected)
{
    u32 i = 0;
    for (; expected[i]; i++)
    {
        u16 c = name[i];
        if (c >= 'A' && c <= 'Z')
        {
            c += 32;
        }
        if (c != (u8)expected[i])
        {
            return 0;
        }
    }
    return !name[i];
}

static iptr audio_load_library(const u16 *name)
{
    return name && (au_name_is(name, "winmm.dll") || au_name_is(name, "winmm"))
        ? AUDIO_MODULE
        : 0;
}

static iptr audio_procedure(iptr module, const char *name)
{
    static const struct
    {
        const char *name;
        iptr procedure;
    } exports[] = {
        {"sndPlaySoundW", (iptr)au_sndPlaySoundW},
        {"midiOutGetNumDevs", (iptr)au_numDevs},
        {"waveOutGetNumDevs", (iptr)au_numDevs},
        {"mciSendCommandW", (iptr)au_mciSendCommandW},
        {"mciGetErrorStringW", (iptr)au_mciGetErrorStringW},
    };
    if (module != AUDIO_MODULE || !name)
    {
        return 0;
    }
    for (u32 i = 0; i < sizeof exports / sizeof exports[0]; i++)
    {
        u32 c = 0;
        while (exports[i].name[c] && exports[i].name[c] == name[c])
        {
            c++;
        }
        if (!exports[i].name[c] && !name[c])
        {
            return exports[i].procedure;
        }
    }
    return 0;
}
