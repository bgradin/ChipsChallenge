using Win16_Runtime;

namespace Win16_Desktop;

/// <summary>One loaded sound or MIDI file.</summary>
public interface IAudioClip : IDisposable
{
    bool IsPlaying { get; }
    double LengthMs { get; }
    double PositionMs { get; }

    /// <summary>Starts playback; false if the host could not start it (no usable output device).</summary>
    bool Play(double fromMs);

    void Stop();
}

/// <summary>Host audio output for the multimedia backend.</summary>
public interface IDesktopAudio
{
    /// <summary>Loads a WAV (<paramref name="midi"/> false) or standard MIDI file; null if it cannot be played.</summary>
    IAudioClip? Open(string path, bool midi);
}

/// <summary>Plays nothing; for hosts without audio output.</summary>
public sealed class SilentAudio : IDesktopAudio
{
    public IAudioClip? Open(string path, bool midi) => File.Exists(path)
        ? new Clip()
        : null;

    private sealed class Clip : IAudioClip
    {
        public bool IsPlaying => false;
        public double LengthMs => 0;
        public double PositionMs => 0;

        public bool Play(double fromMs) => true;

        public void Stop()
        {
        }

        public void Dispose()
        {
        }
    }
}

/// <summary>The WinMM subset the Win16 MMSYSTEM adapters need (sndPlaySound and MCI waveaudio/sequencer),
/// over an <see cref="IDesktopAudio"/>. Notifications are posted through the desktop's thread-safe queue.</summary>
public sealed class DesktopMultimedia : IWin16MultimediaBackend
{
    private const uint MCI_OPEN = 0x803, MCI_CLOSE = 0x804, MCI_PLAY = 0x806, MCI_SEEK = 0x807, MCI_STOP = 0x808, MCI_PAUSE = 0x809, MCI_SET = 0x80D, MCI_STATUS = 0x814, MCI_RESUME = 0x855;
    private const uint MCI_NOTIFY = 1, MCI_FROM = 4, MCI_TO = 8;
    private const int NOTIFY_SUCCESSFUL = 1, NOTIFY_SUPERSEDED = 2, NOTIFY_ABORTED = 4;

    private sealed class Device
    {
        public required IAudioClip Clip;
        public nint NotifyWindow;
        public bool Started;
        public bool Paused;
        public double PausedAt;
    }

    private readonly IDesktopAudio _audio;
    private readonly Win32Desktop _desktop;
    private readonly Dictionary<uint, Device> _devices = new();
    private readonly Dictionary<string, IAudioClip> _sounds = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private readonly Timer _monitor;
    private IAudioClip? _sound;
    private uint _nextDevice = 1;

    public DesktopMultimedia(IDesktopAudio audio, Win32Desktop desktop)
    {
        _audio = audio;
        _desktop = desktop;
        _monitor = new Timer(_ => Monitor(), null, 100, 100);
    }

    public bool Load() => true;

    public bool HasExport(string name) => name is "sndPlaySoundW" or "midiOutGetNumDevs" or "waveOutGetNumDevs" or "mciSendCommandW" or "mciGetErrorStringW";

    public void Unload()
    {
    }

    public nint Call(string name, ReadOnlySpan<nint> a)
    {
        lock (_gate)
        {
            return name switch
            {
                "midiOutGetNumDevs" or "waveOutGetNumDevs" => 1,
                "sndPlaySoundW" => PlaySound(Native.Wide(a[0]), (uint)a[1])
                    ? 1
                    : 0,
                "mciSendCommandW" => (nint)Mci((uint)a[0], (uint)a[1], (uint)a[2], a[3]),
                "mciGetErrorStringW" => Native.CopyText(ErrorText((uint)a[0]), a[1], (int)a[2]) >= 0
                    ? 1
                    : 0,
                _ => 0
            };
        }
    }

    private bool PlaySound(string? path, uint flags)
    {
        const uint SND_ASYNC = 1, SND_NOSTOP = 0x10;
        if (path is null)
        {
            _sound?.Stop();
            _sound = null;
            return true;
        }

        if ((flags & SND_NOSTOP) != 0 && _sound is { IsPlaying: true })
        {
            return false;
        }

        if (!_sounds.TryGetValue(path, out var clip))
        {
            clip = _audio.Open(path, false);
            if (clip is null)
            {
                return false;
            }

            _sounds[path] = clip;
        }

        if (_sound is not null && _sound != clip)
        {
            _sound.Stop();
        }

        _sound = clip;
        if (!clip.Play(0))
        {
            return false;
        }

        if ((flags & SND_ASYNC) == 0)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(Math.Min(10000, clip.LengthMs + 250));
            while (clip.IsPlaying && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(5);
            }
        }

        return true;
    }

    private uint Mci(uint id, uint command, uint flags, nint data)
    {
        if (command == MCI_OPEN)
        {
            if (data == 0)
            {
                return 0x100 + 0x1E; // MCIERR_NULL_PARAMETER_BLOCK
            }

            string? element = (flags & 0x200) != 0
                ? Native.Wide(Native.Ptr(data, 20))
                : null;
            if (element is null)
            {
                return 0x100 + 0x0B; // MCIERR_MISSING_PARAMETER
            }

            string type = (flags & 0x2000) != 0 && (flags & 0x1000) == 0
                ? Native.Wide(Native.Ptr(data, 12)) ?? ""
                : "";
            bool midi = type.Equals("sequencer", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(element).Equals(".mid", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(element).Equals(".rmi", StringComparison.OrdinalIgnoreCase);
            var clip = _audio.Open(element, midi);
            if (clip is null)
            {
                return 0x100 + 0x13; // MCIERR_FILE_NOT_FOUND
            }

            uint device = _nextDevice++;
            _devices[device] = new Device
            {
                Clip = clip
            };
            Native.W32(data, 8, (int)device);
            if ((flags & MCI_NOTIFY) != 0)
            {
                Notify(Native.Ptr(data, 0), NOTIFY_SUCCESSFUL, device);
            }

            return 0;
        }

        if (id == 0xFFFF && command == MCI_CLOSE)
        {
            foreach (uint key in _devices.Keys.ToArray())
            {
                Close(key);
            }

            return 0;
        }

        if (!_devices.TryGetValue(id, out var d))
        {
            return 0x100 + 0x01; // MCIERR_INVALID_DEVICE_ID
        }

        nint callback = data != 0 && (flags & MCI_NOTIFY) != 0
            ? Native.Ptr(data, 0)
            : 0;
        switch (command)
        {
            case MCI_CLOSE:
                Close(id);
                if (callback != 0)
                {
                    Notify(callback, NOTIFY_SUCCESSFUL, id);
                }

                return 0;
            case MCI_PLAY:
                {
                    double from = (flags & MCI_FROM) != 0 && data != 0
                        ? Native.U32(data, 8)
                        : d.Paused
                            ? d.PausedAt
                            : d.Clip.IsPlaying
                                ? d.Clip.PositionMs
                                : d.Started && d.Clip.PositionMs < d.Clip.LengthMs
                                    ? d.Clip.PositionMs
                                    : 0;
                    Supersede(d, id, NOTIFY_SUPERSEDED);
                    if (!d.Clip.Play(from))
                    {
                        // Like a Windows device that cannot start: an error and no notification,
                        // rather than an immediate "finished" that a looping program replays forever.
                        d.Started = false;
                        return 0x100 + 0x06; // MCIERR_HARDWARE
                    }

                    d.Started = true;
                    d.Paused = false;
                    d.NotifyWindow = callback;
                    return 0;
                }

            case MCI_STOP or MCI_PAUSE:
                d.PausedAt = d.Clip.PositionMs;
                d.Paused = command == MCI_PAUSE;
                d.Clip.Stop();
                Supersede(d, id, NOTIFY_ABORTED);
                if (callback != 0)
                {
                    Notify(callback, NOTIFY_SUCCESSFUL, id);
                }

                return 0;
            case MCI_RESUME:
                if (d.Paused)
                {
                    d.Paused = false;
                    if (!d.Clip.Play(d.PausedAt))
                    {
                        d.Started = false;
                        return 0x100 + 0x06; // MCIERR_HARDWARE
                    }
                }

                return 0;
            case MCI_SEEK:
                d.Clip.Stop();
                Supersede(d, id, NOTIFY_ABORTED);
                d.Started = false;
                d.Paused = false;
                if (callback != 0)
                {
                    Notify(callback, NOTIFY_SUCCESSFUL, id);
                }

                return 0;
            case MCI_SET:
                if (callback != 0)
                {
                    Notify(callback, NOTIFY_SUCCESSFUL, id);
                }

                return 0;
            case MCI_STATUS:
                {
                    if (data == 0)
                    {
                        return 0x100 + 0x1E;
                    }

                    uint item = Native.U32(data, 16);
                    nint value = item switch
                    {
                        1 => (nint)d.Clip.LengthMs,
                        2 => (nint)(d.Clip.IsPlaying
                            ? d.Clip.PositionMs
                            : d.Paused
                                ? d.PausedAt
                                : 0),
                        3 => 1,
                        4 => d.Clip.IsPlaying
                            ? 526
                            : d.Paused
                                ? 529
                                : 525,
                        5 => 1,
                        6 => 0,
                        7 => 1,
                        8 => 1,
                        0x4002 => 120, // MCI_SEQ_STATUS_TEMPO
                        0x4003 => 0xFFFF, // MCI_SEQ_STATUS_PORT: the MIDI mapper
                        0x4004 or 0x4005 => 0x4004, // MCI_SEQ_NONE sync
                        0x4006 => 0,
                        0x4007 => 0x4000, // MCI_SEQ_DIV_PPQN
                        _ => -1
                    };
                    if (value == -1)
                    {
                        return 0x100 + 0x24; // MCIERR_UNSUPPORTED_FUNCTION
                    }

                    Native.WP(data, 8, value);
                    if (callback != 0)
                    {
                        Notify(callback, NOTIFY_SUCCESSFUL, id);
                    }

                    return 0;
                }

            default:
                return 0x100 + 0x05; // MCIERR_UNRECOGNIZED_COMMAND
        }
    }

    private void Supersede(Device d, uint id, int code)
    {
        if (d.NotifyWindow != 0)
        {
            Notify(d.NotifyWindow, code, id);
            d.NotifyWindow = 0;
        }
    }

    private void Close(uint id)
    {
        if (_devices.Remove(id, out var d))
        {
            d.Clip.Stop();
            Supersede(d, id, NOTIFY_ABORTED);
            d.Clip.Dispose();
        }
    }

    private void Notify(nint window, int code, uint device)
    {
        if (window != 0)
        {
            _desktop.PostFromHost(window, W.MM_MCINOTIFY, code, (nint)device);
        }
    }

    private void Monitor()
    {
        if (!System.Threading.Monitor.TryEnter(_gate))
        {
            return;
        }

        try
        {
            foreach (var (id, d) in _devices)
            {
                if (d.NotifyWindow != 0 && d.Started && !d.Paused && !d.Clip.IsPlaying)
                {
                    nint window = d.NotifyWindow;
                    d.NotifyWindow = 0;
                    d.Started = false;
                    Notify(window, NOTIFY_SUCCESSFUL, id);
                }
            }
        }
        finally
        {
            System.Threading.Monitor.Exit(_gate);
        }
    }

    private static string ErrorText(uint error) => error switch
    {
        0x101 => "Invalid device ID.",
        0x105 => "The driver cannot recognize the specified command.",
        0x113 => "Cannot find the specified file.",
        0x124 => "The MCI device does not support this function.",
        _ => "An MCI error occurred (" + error + ")."
    };

    public void Dispose()
    {
        _monitor.Dispose();
        lock (_gate)
        {
            foreach (uint id in _devices.Keys.ToArray())
            {
                Close(id);
            }

            foreach (var clip in _sounds.Values)
            {
                clip.Stop();
                clip.Dispose();
            }

            _sounds.Clear();
        }
    }
}
