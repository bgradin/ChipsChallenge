using System.Runtime.InteropServices;
using Win16_Desktop;

namespace ChipShift64.Mac;

/// <summary>macOS audio for the portable desktop: AVAudioPlayer (AVFoundation) for WAV and the
/// AudioToolbox MusicPlayer with the default General MIDI sound bank for MIDI, called through
/// the Objective-C runtime and C APIs.</summary>
internal sealed unsafe class MacAudio : IDesktopAudio
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    [DllImport(ObjC)]
    private static extern nint objc_getClass(string name);

    [DllImport(ObjC)]
    private static extern nint sel_registerName(string name);

    [DllImport(ObjC)]
    private static extern nint objc_autoreleasePoolPush();

    [DllImport(ObjC)]
    private static extern void objc_autoreleasePoolPop(nint pool);

    private static readonly nint Send = NativeLibrary.GetExport(NativeLibrary.Load(ObjC), "objc_msgSend");
    private static bool _loaded;

    public static bool IsSupported => OperatingSystem.IsMacOS();

    public MacAudio()
    {
        if (!_loaded)
        {
            NativeLibrary.Load("/System/Library/Frameworks/AVFoundation.framework/AVFoundation");
            _loaded = true;
        }
    }

    private static nint Sel(string name) => sel_registerName(name);

    private static nint Msg(nint target, string selector) => ((delegate* unmanaged<nint, nint, nint>)Send)(target, Sel(selector));

    private static nint Msg(nint target, string selector, nint a) => ((delegate* unmanaged<nint, nint, nint, nint>)Send)(target, Sel(selector), a);

    private static nint Msg(nint target, string selector, nint a, nint b) => ((delegate* unmanaged<nint, nint, nint, nint, nint>)Send)(target, Sel(selector), a, b);

    private static nint Msg(nint target, string selector, nint a, nint b, nint c) => ((delegate* unmanaged<nint, nint, nint, nint, nint, nint>)Send)(target, Sel(selector), a, b, c);

    private static bool Bool(nint target, string selector) => ((delegate* unmanaged<nint, nint, byte>)Send)(target, Sel(selector)) != 0;

    private static double Double(nint target, string selector) => ((delegate* unmanaged<nint, nint, double>)Send)(target, Sel(selector));

    private static void SetDouble(nint target, string selector, double value) => ((delegate* unmanaged<nint, nint, double, void>)Send)(target, Sel(selector), value);

    private static nint Url(string path)
    {
        nint text = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            nint str = Msg(objc_getClass("NSString"), "stringWithUTF8String:", text);
            return Msg(objc_getClass("NSURL"), "fileURLWithPath:", str);
        }
        finally
        {
            Marshal.FreeCoTaskMem(text);
        }
    }

    public IAudioClip? Open(string path, bool midi)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        nint pool = objc_autoreleasePoolPush();
        try
        {
            nint url = Url(path);
            if (midi)
            {
                // AVMIDIPlayer reports failures by raising Objective-C exceptions, which would
                // terminate the process; the AudioToolbox sequencer returns status codes instead.
                return MidiClip.Open(url);
            }

            nint player = Msg(Msg(objc_getClass("AVAudioPlayer"), "alloc"), "initWithContentsOfURL:error:", url, 0);
            if (player == 0)
            {
                return null;
            }

            Msg(player, "prepareToPlay");
            return new Clip(player);
        }
        finally
        {
            objc_autoreleasePoolPop(pool);
        }
    }

    private sealed class Clip(nint player) : IAudioClip
    {
        private nint _player = player;
        private readonly object _gate = new();

        public bool IsPlaying
        {
            get
            {
                lock (_gate)
                {
                    return _player != 0 && Bool(_player, "isPlaying");
                }
            }
        }

        public double LengthMs
        {
            get
            {
                lock (_gate)
                {
                    return _player == 0
                        ? 0
                        : Double(_player, "duration") * 1000;
                }
            }
        }

        public double PositionMs
        {
            get
            {
                lock (_gate)
                {
                    return _player == 0
                        ? 0
                        : Double(_player, "currentTime") * 1000;
                }
            }
        }

        public bool Play(double fromMs)
        {
            lock (_gate)
            {
                if (_player == 0)
                {
                    return false;
                }

                nint pool = objc_autoreleasePoolPush();
                try
                {
                    if (Bool(_player, "isPlaying"))
                    {
                        Msg(_player, "stop");
                    }

                    SetDouble(_player, "setCurrentTime:", fromMs / 1000);
                    return Bool(_player, "play");
                }
                finally
                {
                    objc_autoreleasePoolPop(pool);
                }
            }
        }

        public void Stop()
        {
            lock (_gate)
            {
                if (_player != 0 && Bool(_player, "isPlaying"))
                {
                    Msg(_player, "stop");
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_player != 0)
                {
                    if (Bool(_player, "isPlaying"))
                    {
                        Msg(_player, "stop");
                    }

                    Msg(_player, "release");
                    _player = 0;
                }
            }
        }
    }
    private const string Toolbox = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";

    [DllImport(Toolbox)]
    private static extern int NewMusicSequence(out nint sequence);

    [DllImport(Toolbox)]
    private static extern int DisposeMusicSequence(nint sequence);

    [DllImport(Toolbox)]
    private static extern int MusicSequenceFileLoad(nint sequence, nint url, uint typeHint, uint flags);

    [DllImport(Toolbox)]
    private static extern int MusicSequenceGetTrackCount(nint sequence, out uint count);

    [DllImport(Toolbox)]
    private static extern int MusicSequenceGetIndTrack(nint sequence, uint index, out nint track);

    [DllImport(Toolbox)]
    private static extern int MusicTrackGetProperty(nint track, uint property, out double value, ref uint length);

    [DllImport(Toolbox)]
    private static extern int MusicSequenceGetSecondsForBeats(nint sequence, double beats, out double seconds);

    [DllImport(Toolbox)]
    private static extern int MusicSequenceGetBeatsForSeconds(nint sequence, double seconds, out double beats);

    [DllImport(Toolbox)]
    private static extern int NewMusicPlayer(out nint player);

    [DllImport(Toolbox)]
    private static extern int DisposeMusicPlayer(nint player);

    [DllImport(Toolbox)]
    private static extern int MusicPlayerSetSequence(nint player, nint sequence);

    [DllImport(Toolbox)]
    private static extern int MusicPlayerPreroll(nint player);

    [DllImport(Toolbox)]
    private static extern int MusicPlayerStart(nint player);

    [DllImport(Toolbox)]
    private static extern int MusicPlayerStop(nint player);

    [DllImport(Toolbox)]
    private static extern int MusicPlayerSetTime(nint player, double beats);

    [DllImport(Toolbox)]
    private static extern int MusicPlayerGetTime(nint player, out double beats);

    [DllImport(Toolbox)]
    private static extern int MusicPlayerIsPlaying(nint player, out byte playing);

    /// <summary>A standard MIDI file played by the AudioToolbox sequencer through the system's
    /// default General MIDI synthesizer.</summary>
    private sealed class MidiClip : IAudioClip
    {
        private const uint TrackLength = 5;
        private readonly object _gate = new();
        private nint _sequence;
        private nint _player;
        private readonly double _lengthBeats;

        private MidiClip(nint sequence, nint player, double lengthBeats)
        {
            _sequence = sequence;
            _player = player;
            _lengthBeats = lengthBeats;
        }

        public static MidiClip? Open(nint url)
        {
            if (NewMusicSequence(out nint sequence) != 0)
            {
                return null;
            }

            nint player = 0;
            if (MusicSequenceFileLoad(sequence, url, 0, 0) != 0 || NewMusicPlayer(out player) != 0 || MusicPlayerSetSequence(player, sequence) != 0)
            {
                if (player != 0)
                {
                    DisposeMusicPlayer(player);
                }

                DisposeMusicSequence(sequence);
                return null;
            }

            double length = 0;
            if (MusicSequenceGetTrackCount(sequence, out uint count) == 0)
            {
                for (uint i = 0; i < count; i++)
                {
                    uint size = sizeof(double);
                    if (MusicSequenceGetIndTrack(sequence, i, out nint track) == 0 && MusicTrackGetProperty(track, TrackLength, out double beats, ref size) == 0)
                    {
                        length = Math.Max(length, beats);
                    }
                }
            }

            MusicPlayerPreroll(player);
            return new MidiClip(sequence, player, length);
        }

        private double Beats()
        {
            return _player != 0 && MusicPlayerGetTime(_player, out double beats) == 0
                ? beats
                : 0;
        }

        private double Ms(double beats)
        {
            return _sequence != 0 && MusicSequenceGetSecondsForBeats(_sequence, Math.Max(0, beats), out double seconds) == 0
                ? seconds * 1000
                : 0;
        }

        public bool IsPlaying
        {
            get
            {
                lock (_gate)
                {
                    if (_player == 0 || MusicPlayerIsPlaying(_player, out byte playing) != 0 || playing == 0)
                    {
                        return false;
                    }

                    // The sequencer keeps running past the last event; the song is over then.
                    if (Beats() < _lengthBeats)
                    {
                        return true;
                    }

                    MusicPlayerStop(_player);
                    return false;
                }
            }
        }

        public double LengthMs
        {
            get
            {
                lock (_gate)
                {
                    return Ms(_lengthBeats);
                }
            }
        }

        public double PositionMs
        {
            get
            {
                lock (_gate)
                {
                    return Ms(Math.Min(Beats(), _lengthBeats));
                }
            }
        }

        public bool Play(double fromMs)
        {
            lock (_gate)
            {
                if (_player == 0)
                {
                    return false;
                }

                MusicPlayerStop(_player);
                double beats = MusicSequenceGetBeatsForSeconds(_sequence, Math.Max(0, fromMs) / 1000, out double b) == 0
                    ? b
                    : 0;
                MusicPlayerSetTime(_player, beats);
                MusicPlayerPreroll(_player);
                return MusicPlayerStart(_player) == 0;
            }
        }

        public void Stop()
        {
            lock (_gate)
            {
                if (_player != 0)
                {
                    MusicPlayerStop(_player);
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_player != 0)
                {
                    MusicPlayerStop(_player);
                    DisposeMusicPlayer(_player);
                    _player = 0;
                }

                if (_sequence != 0)
                {
                    DisposeMusicSequence(_sequence);
                    _sequence = 0;
                }
            }
        }
    }
}
