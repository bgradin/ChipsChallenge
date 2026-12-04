using System.Buffers.Binary;

namespace N64.Rom.Audio;

/// <summary>
/// A MIDI file compiled for the console's synthesizer (src/N64.Runtime/Native/audio.c), stored beside the original
/// as "NAME.MID.SEQ". Everything that needs General MIDI knowledge or floating point is decided here: which
/// instrument region each note plays, its pitch step, envelope rates and gain, the sustain pedal, channels a
/// General MIDI synthesizer would not play, and a master gain that sets the loudness. The console only steps
/// through timed events and mixes looped samples with integer arithmetic, exactly as <see cref="SequencePlayer"/>
/// does.
/// <para>Time is counted in blocks of <see cref="BlockFrames"/> output frames: events take effect at block
/// starts (within 1.5 ms of the MIDI time) and envelopes advance once per block.</para>
/// <para>Format, big-endian. Header (64 bytes): "N64S", u32 version (1), u32 sample rate, u32 song length in
/// blocks, u32 master gain (Q12), u32 region count, u32 regions offset, u32 event count, u32 events offset,
/// u32 sample count, u32 samples offset, u32 pan table offset, u32 quick-release factor (Q30), then zeros.
/// Region (20 bytes): u32 first sample, u32 length, u32 loop start, u32 loop length (0: plays once), u32 key
/// group. Event (32 bytes): u32 block, u8 kind, u8 channel, u8 key, s8 pan offset, then by kind:
/// note on (1): u16 region, u16 gain (Q15), u32 step (Q16.16 samples per frame), u32 attack step (Q24 per block),
/// u32 decay factor (Q30 per block; 0: straight to sustain), u32 sustain level (Q24), u32 release factor (Q30);
/// note off (2): nothing; channel (3): u16 gain (Q15), u8 pan (0-127), pad, u32 pitch bend ratio (Q16).
/// Samples: s16 mono. Pan table: 128 × (u16 left, u16 right), Q15.</para>
/// </summary>
public static class MidiSequence
{
    public const uint Magic = 0x4E363453; // "N64S"
    public const int Version = 1, BlockFrames = 32, HeaderSize = 64, RegionSize = 20, EventSize = 32;
    public const int NoteOn = 1, NoteOff = 2, ChannelState = 3;
    public const int MaxVoices = 24;
    public const int FullLevel = 1 << 24;
    /// <summary>A releasing voice below this level (-60 dB, inaudible under the music) stops.</summary>
    public const int SilentLevel = 16777;
    /// <summary>The loudest sample the master gain allows, of 32767.</summary>
    public const double Headroom = 0.9;

    private const int DrumChannel = 9;
    private const double QuickRelease = 0.005;

    public static byte[] Compile(MidiFile song, DlsBank? bank, int rate)
    {
        bank ??= DlsBank.Builtin();
        var skipped = SkippedChannels(song);
        var regions = new List<DlsRegion>();
        var regionIndex = new Dictionary<DlsRegion, int>(ReferenceEqualityComparer.Instance);
        var events = new List<byte[]>();
        var channels = Enumerable.Range(0, 16).Select(_ => new Channel()).ToArray();
        double blockSeconds = BlockFrames / (double)rate;
        int Block(double time) => (int)Math.Round(time / blockSeconds);

        // Channels start in their MIDI defaults; only channels that play notes need them.
        var playing = song.Events.Where(e => e.Kind == 0x90 && e.Data2 > 0 && !skipped[e.Channel]).Select(e => e.Channel).ToHashSet();
        foreach (int c in Enumerable.Range(0, 16).Where(playing.Contains))
        {
            events.Add(ChannelEvent(0, c, channels[c]));
        }

        foreach (var e in song.Events)
        {
            if (skipped[e.Channel])
            {
                continue;
            }

            int block = Block(e.Time);
            var ch = channels[e.Channel];
            switch (e.Kind)
            {
                case 0x90 when e.Data2 > 0:
                    {
                        var region = FindRegion(bank, e.Channel == DrumChannel, ch, e.Data1, e.Data2);
                        if (region is null)
                        {
                            break;
                        }

                        if (!regionIndex.TryGetValue(region, out int index))
                        {
                            regionIndex[region] = index = regions.Count;
                            regions.Add(region);
                        }

                        ch.Sounding.Remove(e.Data1);
                        events.Add(NoteOnEvent(block, e.Channel, e.Data1, e.Data2, region, index, rate));
                        break;
                    }

                case 0x80 or 0x90:
                    if (ch.Sustain)
                    {
                        ch.Sounding.Add(e.Data1);
                    }
                    else
                    {
                        events.Add(NoteOffEvent(block, e.Channel, e.Data1));
                    }

                    break;
                case 0xB0:
                    if (Control(ch, e.Data1, e.Data2) is { } released)
                    {
                        events.AddRange(released.Select(key => NoteOffEvent(block, e.Channel, key)));
                    }

                    if (e.Data1 is 7 or 10 or 11 or 121 or 6 or 38)
                    {
                        events.Add(ChannelEvent(block, e.Channel, ch));
                    }

                    break;
                case 0xC0:
                    ch.Program = e.Data1;
                    break;
                case 0xE0:
                    ch.Bend = e.Data1 | e.Data2 << 7;
                    events.Add(ChannelEvent(block, e.Channel, ch));
                    break;
            }
        }

        // Events in block order; within a block, in file order (List.Sort is not stable).
        var ordered = events.Select((bytes, order) => (bytes, order))
            .OrderBy(x => BinaryPrimitives.ReadUInt32BigEndian(x.bytes)).ThenBy(x => x.order).Select(x => x.bytes).ToList();
        int blocks = (int)Math.Ceiling(song.Length / blockSeconds);
        var samples = new List<short>();
        var waveAt = new Dictionary<DlsWave, int>(ReferenceEqualityComparer.Instance);
        var regionBytes = new List<byte[]>();
        foreach (var r in regions)
        {
            var region = new byte[RegionSize];
            int length = r.Wave.Samples.Length;
            if (!waveAt.TryGetValue(r.Wave, out int first))
            {
                waveAt[r.Wave] = first = samples.Count;
                samples.AddRange(r.Wave.Samples.Select(s => (short)Math.Clamp(MathF.Round(s * 32767f), -32768, 32767)));
            }

            BinaryPrimitives.WriteUInt32BigEndian(region, (uint)first);
            BinaryPrimitives.WriteUInt32BigEndian(region.AsSpan(4), (uint)length);
            bool loops = r.Loops && r.LoopStart + r.LoopLength <= length;
            BinaryPrimitives.WriteUInt32BigEndian(region.AsSpan(8), loops ? (uint)r.LoopStart : 0);
            BinaryPrimitives.WriteUInt32BigEndian(region.AsSpan(12), loops ? (uint)r.LoopLength : 0);
            BinaryPrimitives.WriteUInt32BigEndian(region.AsSpan(16), (uint)r.KeyGroup);
            regionBytes.Add(region);
        }

        byte[] file = Layout(rate, blocks, 1 << 12, regionBytes, ordered, samples);
        // Loudness: play it once at unity gain and scale the loudest sample to the headroom.
        int peak = 1;
        foreach (short s in SequencePlayer.Render(file))
        {
            peak = Math.Max(peak, Math.Abs((int)s));
        }

        uint master = (uint)Math.Clamp(Math.Round(Headroom * 32767 * 4096 / peak), 1, 1 << 20);
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(16), master);
        return file;
    }

    /// <summary>Channels a General MIDI synthesizer would not play. Files authored for Microsoft's MPC guidelines
    /// carry each part twice: channels 1-10 for extended synthesizers and 13-16 for base-level ones. Windows' MIDI
    /// Mapper sends only one set to the synthesizer, so 13-16 are dropped when the file is marked as authored that
    /// way, or when a channel there just repeats the notes of one of channels 1-10.</summary>
    internal static bool[] SkippedChannels(MidiFile song)
    {
        var skipped = new bool[16];
        var notes = Enumerable.Range(0, 16)
            .Select(c => song.Events.Where(e => e.Channel == c && e.Kind == 0x90 && e.Data2 > 0).Select(e => (e.Time, e.Data1)).ToArray())
            .ToArray();
        for (int c = 12; c < 16; c++)
        {
            skipped[c] = song.MicrosoftAuthored
                || (notes[c].Length > 0 && Enumerable.Range(0, 10).Any(o => notes[o].SequenceEqual(notes[c])));
        }

        return skipped;
    }

    private sealed class Channel
    {
        public int Program, BankMsb, BankLsb, Volume = 100, Expression = 127, Pan = 64, Bend = 8192, Rpn = 0x3FFF;
        public double BendRange = 2;
        public bool Sustain;
        public readonly HashSet<int> Sounding = []; // keys released while the pedal was down
    }

    /// <summary>Applies a controller; returns keys to release (pedal up, all notes off), or null.</summary>
    private static IEnumerable<int>? Control(Channel ch, int controller, int value)
    {
        switch (controller)
        {
            case 0: ch.BankMsb = value; break;
            case 32: ch.BankLsb = value; break;
            case 7: ch.Volume = value; break;
            case 10: ch.Pan = value; break;
            case 11: ch.Expression = value; break;
            case 64:
                bool down = value >= 64;
                if (ch.Sustain && !down)
                {
                    ch.Sustain = false;
                    var keys = ch.Sounding.ToArray();
                    ch.Sounding.Clear();
                    return keys;
                }

                ch.Sustain = down;
                break;
            case 101: ch.Rpn = (ch.Rpn & 0x7F) | value << 7; break;
            case 100: ch.Rpn = (ch.Rpn & 0x3F80) | value; break;
            case 6 when ch.Rpn == 0: ch.BendRange = value + (ch.BendRange - Math.Floor(ch.BendRange)); break;
            case 38 when ch.Rpn == 0: ch.BendRange = Math.Floor(ch.BendRange) + value / 100.0; break;
            case 121:
                ch.Volume = 100; ch.Expression = 127; ch.Pan = 64; ch.Bend = 8192; ch.Sustain = false;
                break;
            case 120 or 123:
                ch.Sustain = false;
                ch.Sounding.Clear();
                return Enumerable.Range(0, 128);
        }

        return null;
    }

    private static DlsRegion? FindRegion(DlsBank bank, bool drums, Channel ch, int key, int velocity)
    {
        var instrument = bank.Find(drums, ch.BankMsb, ch.BankLsb, ch.Program);
        var region = instrument?.Regions.FirstOrDefault(r =>
                key >= r.LowKey && key <= r.HighKey && velocity >= r.LowVelocity && velocity <= r.HighVelocity)
            ?? instrument?.Regions.FirstOrDefault(r => key >= r.LowKey && key <= r.HighKey);
        return region is { Wave.Samples.Length: > 0 } ? region : null;
    }

    private static byte[] NoteOnEvent(int block, int channel, int key, int velocity, DlsRegion region, int index, int rate)
    {
        var art = region.Articulation;
        double blockSeconds = BlockFrames / (double)rate;
        double gain = velocity / 127.0 * (velocity / 127.0) * Math.Pow(10, region.GainDb / 20);
        double step = region.Wave.Rate / (double)rate * Math.Pow(2, (key - region.UnityNote + region.FineTune / 100.0) / 12);
        double attackBlocks = art.Attack / blockSeconds;
        double decay = art.DecayFor(key);
        var e = Event(block, NoteOn, channel, key);
        e[7] = (byte)(sbyte)Math.Round(art.Pan * 127);
        BinaryPrimitives.WriteUInt16BigEndian(e.AsSpan(8), (ushort)index);
        BinaryPrimitives.WriteUInt16BigEndian(e.AsSpan(10), (ushort)Math.Clamp(Math.Round(gain * 32767), 0, 32767));
        BinaryPrimitives.WriteUInt32BigEndian(e.AsSpan(12), (uint)Math.Clamp(Math.Round(step * 65536), 1, uint.MaxValue / 4));
        BinaryPrimitives.WriteUInt32BigEndian(e.AsSpan(16), attackBlocks < 1 ? FullLevel : (uint)Math.Max(1, Math.Round(FullLevel / attackBlocks)));
        BinaryPrimitives.WriteUInt32BigEndian(e.AsSpan(20), decay <= 0 ? 0 : Factor(decay, blockSeconds));
        BinaryPrimitives.WriteUInt32BigEndian(e.AsSpan(24), (uint)Math.Round(Math.Max(art.Sustain, 1e-4) * FullLevel));
        BinaryPrimitives.WriteUInt32BigEndian(e.AsSpan(28), Factor(Math.Max(art.Release, 0.001), blockSeconds));
        return e;
    }

    /// <summary>The per-block level multiplier (Q30) of a fall of 96 dB over <paramref name="seconds"/>.</summary>
    private static uint Factor(double seconds, double blockSeconds) =>
        (uint)Math.Round((1 << 30) * Math.Pow(10, -96.0 / 20 * blockSeconds / seconds));

    private static byte[] NoteOffEvent(int block, int channel, int key) => Event(block, NoteOff, channel, key);

    private static byte[] ChannelEvent(int block, int channel, Channel ch)
    {
        double gain = ch.Volume / 127.0 * (ch.Volume / 127.0) * (ch.Expression / 127.0) * (ch.Expression / 127.0);
        double bend = (ch.Bend - 8192) / 8192.0 * ch.BendRange;
        var e = Event(block, ChannelState, channel, 0);
        BinaryPrimitives.WriteUInt16BigEndian(e.AsSpan(8), (ushort)Math.Round(gain * 32767));
        e[10] = (byte)ch.Pan;
        BinaryPrimitives.WriteUInt32BigEndian(e.AsSpan(12), (uint)Math.Round(65536 * Math.Pow(2, bend / 12)));
        return e;
    }

    private static byte[] Event(int block, int kind, int channel, int key)
    {
        var e = new byte[EventSize];
        BinaryPrimitives.WriteUInt32BigEndian(e, (uint)block);
        e[4] = (byte)kind;
        e[5] = (byte)channel;
        e[6] = (byte)key;
        return e;
    }

    private static byte[] Layout(int rate, int blocks, uint master, List<byte[]> regions, List<byte[]> events, List<short> samples)
    {
        int regionsAt = HeaderSize, eventsAt = regionsAt + regions.Count * RegionSize;
        int panAt = eventsAt + events.Count * EventSize, samplesAt = panAt + 128 * 4;
        var file = new byte[samplesAt + samples.Count * 2];
        var span = file.AsSpan();
        uint[] header =
        [
            Magic, Version, (uint)rate, (uint)blocks, master, (uint)regions.Count, (uint)regionsAt, (uint)events.Count,
            (uint)eventsAt, (uint)samples.Count, (uint)samplesAt, (uint)panAt,
            Factor(QuickRelease, BlockFrames / (double)rate)
        ];
        for (int i = 0; i < header.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(span[(i * 4)..], header[i]);
        }

        for (int i = 0; i < regions.Count; i++)
        {
            regions[i].CopyTo(span[(regionsAt + i * RegionSize)..]);
        }

        for (int i = 0; i < events.Count; i++)
        {
            events[i].CopyTo(span[(eventsAt + i * EventSize)..]);
        }

        for (int p = 0; p < 128; p++)
        {
            double angle = p / 127.0 * Math.PI / 2;
            BinaryPrimitives.WriteUInt16BigEndian(span[(panAt + p * 4)..], (ushort)Math.Round(Math.Cos(angle) * 32767));
            BinaryPrimitives.WriteUInt16BigEndian(span[(panAt + p * 4 + 2)..], (ushort)Math.Round(Math.Sin(angle) * 32767));
        }

        for (int i = 0; i < samples.Count; i++)
        {
            BinaryPrimitives.WriteInt16BigEndian(span[(samplesAt + i * 2)..], samples[i]);
        }

        return file;
    }
}

/// <summary>Plays a compiled sequence exactly as the console's synthesizer does (the same integer arithmetic in
/// the same order), producing interleaved stereo 16-bit frames before the runtime's music gain. Used to set the
/// master gain and, in tests, as the reference for what the console must play.</summary>
public sealed class SequencePlayer
{
    private readonly byte[] _file;
    private readonly int _blocks, _eventCount, _eventsAt, _regionsAt, _samplesAt, _panAt;
    private readonly uint _master, _quickRelease;
    private readonly Voice[] _voices = Enumerable.Range(0, MidiSequence.MaxVoices).Select(_ => new Voice()).ToArray();
    private readonly (int Gain, int Pan, uint Bend)[] _channels = new (int, int, uint)[16];
    private int _block, _next;

    private sealed class Voice
    {
        public bool Active, Releasing, Attacking, Ending;
        public int Channel, Key, KeyGroup, Gain, PanOffset, AmpL, AmpR;
        public int First, Length, LoopStart, LoopLength;
        public uint Index, Frac, Step, Level, Attack, Decay, Sustain, Release;
    }

    public SequencePlayer(byte[] file)
    {
        _file = file;
        if (U32(0) != MidiSequence.Magic || U32(4) != MidiSequence.Version)
        {
            throw new InvalidDataException("Not a compiled MIDI sequence.");
        }

        _blocks = (int)U32(12);
        _master = U32(16);
        _regionsAt = (int)U32(24);
        _eventCount = (int)U32(28);
        _eventsAt = (int)U32(32);
        _samplesAt = (int)U32(40);
        _panAt = (int)U32(44);
        _quickRelease = U32(48);
    }

    public int Blocks => _blocks;

    public static short[] Render(byte[] file)
    {
        var player = new SequencePlayer(file);
        var output = new short[player.Blocks * MidiSequence.BlockFrames * 2];
        for (int b = 0; b < player.Blocks; b++)
        {
            player.RenderBlock(output.AsSpan(b * MidiSequence.BlockFrames * 2, MidiSequence.BlockFrames * 2));
        }

        return output;
    }

    private uint U32(int at) => BinaryPrimitives.ReadUInt32BigEndian(_file.AsSpan(at));
    private int U16(int at) => BinaryPrimitives.ReadUInt16BigEndian(_file.AsSpan(at));
    private int Sample(int index) => BinaryPrimitives.ReadInt16BigEndian(_file.AsSpan(_samplesAt + index * 2));

    /// <summary>Applies this block's events, then mixes one block (stereo frames) into <paramref name="output"/>.</summary>
    public void RenderBlock(Span<short> output)
    {
        for (; _next < _eventCount && U32(_eventsAt + _next * MidiSequence.EventSize) <= (uint)_block; _next++)
        {
            Apply(_eventsAt + _next * MidiSequence.EventSize);
        }

        Span<int> left = stackalloc int[MidiSequence.BlockFrames], right = stackalloc int[MidiSequence.BlockFrames];
        foreach (var v in _voices)
        {
            if (v.Active)
            {
                Mix(v, left, right);
            }
        }

        for (int i = 0; i < MidiSequence.BlockFrames; i++)
        {
            output[i * 2] = Clamp((int)((long)left[i] * _master >> 12));
            output[i * 2 + 1] = Clamp((int)((long)right[i] * _master >> 12));
        }

        _block++;
    }

    private static short Clamp(int s) => (short)(s > 32767 ? 32767 : s < -32768 ? -32768 : s);

    private void Apply(int at)
    {
        int kind = _file[at + 4], channel = _file[at + 5], key = _file[at + 6];
        if (kind == MidiSequence.ChannelState)
        {
            _channels[channel] = (U16(at + 8), _file[at + 10], U32(at + 12));
        }
        else if (kind == MidiSequence.NoteOff)
        {
            foreach (var v in _voices)
            {
                if (v.Active && !v.Releasing && v.Channel == channel && v.Key == key)
                {
                    v.Releasing = true;
                }
            }
        }
        else if (kind == MidiSequence.NoteOn)
        {
            int region = _regionsAt + U16(at + 8) * MidiSequence.RegionSize;
            int keyGroup = (int)U32(region + 16);
            foreach (var v in _voices)
            {
                if (v.Active && v.Channel == channel && (v.Key == key || (keyGroup != 0 && v.KeyGroup == keyGroup)))
                {
                    v.Releasing = true;
                    v.Release = _quickRelease;
                }
            }

            var voice = Allocate();
            voice.Active = true;
            voice.Releasing = voice.Ending = false;
            voice.Attacking = true;
            voice.Channel = channel;
            voice.Key = key;
            voice.KeyGroup = keyGroup;
            voice.PanOffset = (sbyte)_file[at + 7];
            voice.Gain = U16(at + 10);
            voice.Step = U32(at + 12);
            voice.Attack = U32(at + 16);
            voice.Decay = U32(at + 20);
            voice.Sustain = U32(at + 24);
            voice.Release = U32(at + 28);
            voice.First = (int)U32(region);
            voice.Length = (int)U32(region + 4);
            voice.LoopStart = (int)U32(region + 8);
            voice.LoopLength = (int)U32(region + 12);
            voice.Index = voice.Frac = voice.Level = 0;
            voice.AmpL = voice.AmpR = 0;
        }
    }

    /// <summary>A free voice, else the quietest releasing one, else the quietest (earliest on ties).</summary>
    private Voice Allocate()
    {
        Voice? best = null;
        foreach (var v in _voices)
        {
            if (!v.Active)
            {
                return v;
            }

            if (best is null || (v.Releasing && !best.Releasing) || (v.Releasing == best.Releasing && v.Level < best.Level))
            {
                best = v;
            }
        }

        return best!;
    }

    private void Mix(Voice v, Span<int> left, Span<int> right)
    {
        // Envelope, once per block.
        if (v.Releasing)
        {
            v.Level = (uint)((ulong)v.Level * v.Release >> 30);
            if (v.Level < MidiSequence.SilentLevel)
            {
                v.Level = 0;
                v.Ending = true;
            }
        }
        else if (v.Attacking)
        {
            v.Level += v.Attack;
            if (v.Level >= MidiSequence.FullLevel)
            {
                v.Level = MidiSequence.FullLevel;
                v.Attacking = false;
            }
        }
        else if (v.Decay == 0)
        {
            v.Level = v.Sustain;
        }
        else if (v.Level > v.Sustain)
        {
            v.Level = (uint)((ulong)v.Level * v.Decay >> 30);
            if (v.Level < v.Sustain)
            {
                v.Level = v.Sustain;
            }
        }

        var (channelGain, channelPan, bend) = _channels[v.Channel];
        int amplitude = v.Gain * channelGain >> 15;
        amplitude = amplitude * (int)(v.Level >> 9) >> 15;
        int pan = Math.Clamp(channelPan + v.PanOffset, 0, 127);
        int targetL = amplitude * U16(_panAt + pan * 4) >> 15, targetR = amplitude * U16(_panAt + pan * 4 + 2) >> 15;
        int stepL = (targetL - v.AmpL) >> 5, stepR = (targetR - v.AmpR) >> 5;
        int ampL = v.AmpL, ampR = v.AmpR;
        uint step = (uint)((ulong)v.Step * bend >> 16);
        uint loopEnd = (uint)(v.LoopLength != 0 ? v.LoopStart + v.LoopLength : v.Length);
        for (int i = 0; i < MidiSequence.BlockFrames; i++)
        {
            int a = Sample(v.First + (int)v.Index);
            uint nextIndex = v.Index + 1;
            if (nextIndex >= loopEnd && v.LoopLength != 0)
            {
                nextIndex = (uint)v.LoopStart;
            }

            int b = nextIndex < (uint)v.Length ? Sample(v.First + (int)nextIndex) : 0;
            int x = a + ((b - a) * (int)(v.Frac >> 2) >> 14);
            left[i] += x * ampL >> 15;
            right[i] += x * ampR >> 15;
            ampL += stepL;
            ampR += stepR;
            v.Frac += step;
            v.Index += v.Frac >> 16;
            v.Frac &= 0xFFFF;
            if (v.Index >= loopEnd)
            {
                if (v.LoopLength != 0)
                {
                    while (v.Index >= loopEnd)
                    {
                        v.Index -= (uint)v.LoopLength;
                    }
                }
                else
                {
                    v.Ending = true;
                    break;
                }
            }
        }

        v.AmpL = targetL;
        v.AmpR = targetR;
        if (v.Ending)
        {
            v.Active = false;
        }
    }
}
