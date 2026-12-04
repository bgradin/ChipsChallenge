using System.Buffers.Binary;

namespace N64.Rom.Audio;

/// <summary>A channel message at a time in seconds.</summary>
public readonly record struct MidiEvent(double Time, byte Status, byte Data1, byte Data2)
{
    public int Channel => Status & 15;
    public int Kind => Status & 0xF0;
}

/// <summary>A standard MIDI file (format 0 or 1, ticks per quarter note) flattened to timed channel messages.</summary>
public sealed class MidiFile
{
    public required IReadOnlyList<MidiEvent> Events { get; init; }

    /// <summary>When the last track ends: where an MCI sequencer reports the song finished.</summary>
    public required double Length { get; init; }

    /// <summary>The file carries Microsoft's MPC authoring marker (sequencer-specific meta 00 00 41): its channels
    /// 13-16 duplicate 1-10 for base-level synthesizers, and a General MIDI synthesizer plays only 1-10.</summary>
    public required bool MicrosoftAuthored { get; init; }

    public static MidiFile Parse(byte[] bytes)
    {
        var data = bytes.AsSpan();
        if (data.Length < 14 || !data[..4].SequenceEqual("MThd"u8))
        {
            throw new InvalidDataException("Not a standard MIDI file.");
        }

        int headerLength = (int)BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        int tracks = BinaryPrimitives.ReadUInt16BigEndian(data[10..]);
        int division = BinaryPrimitives.ReadUInt16BigEndian(data[12..]);
        if ((division & 0x8000) != 0 || division == 0)
        {
            throw new InvalidDataException("SMPTE-timed MIDI files are not supported.");
        }

        // (tick, order, status, d1, d2); tempo changes use status 0xFF with the tempo in d1/d2 slots of a side list.
        var raw = new List<(long Tick, int Order, byte Status, byte D1, byte D2)>();
        var tempos = new List<(long Tick, int Microseconds)>();
        bool microsoft = false;
        long end = 0;
        int order = 0, at = 8 + headerLength;
        for (int t = 0; t < tracks && at + 8 <= data.Length; t++)
        {
            if (!data.Slice(at, 4).SequenceEqual("MTrk"u8))
            {
                throw new InvalidDataException("Missing MIDI track.");
            }

            int length = (int)BinaryPrimitives.ReadUInt32BigEndian(data[(at + 4)..]);
            int p = at + 8, stop = Math.Min(data.Length, p + length);
            long tick = 0;
            byte running = 0;
            while (p < stop)
            {
                tick += Vlq(data, ref p);
                byte status = data[p];
                if ((status & 0x80) != 0)
                {
                    p++;
                    if (status < 0xF0)
                    {
                        running = status;
                    }
                }
                else
                {
                    status = running;
                }

                if (status == 0xFF)
                {
                    byte type = data[p++];
                    int size = Vlq(data, ref p);
                    var body = data.Slice(p, Math.Min(size, stop - p));
                    if (type == 0x51 && body.Length >= 3)
                    {
                        tempos.Add((tick, body[0] << 16 | body[1] << 8 | body[2]));
                    }
                    else if (type == 0x7F && body.Length >= 3 && body[0] == 0 && body[1] == 0 && body[2] == 0x41)
                    {
                        microsoft = true;
                    }
                    else if (type == 0x2F)
                    {
                        end = Math.Max(end, tick);
                    }

                    p += size;
                }
                else if (status is 0xF0 or 0xF7)
                {
                    p += Vlq(data, ref p);
                }
                else if (status >= 0x80)
                {
                    int kind = status & 0xF0;
                    byte d1 = data[p++], d2 = kind is 0xC0 or 0xD0 ? (byte)0 : data[p++];
                    raw.Add((tick, order++, status, d1, d2));
                    end = Math.Max(end, tick);
                }
                else
                {
                    throw new InvalidDataException("MIDI data without a status byte.");
                }
            }

            at += 8 + length;
        }

        raw.Sort((a, b) => a.Tick != b.Tick ? a.Tick.CompareTo(b.Tick) : a.Order.CompareTo(b.Order));
        tempos.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        double Seconds(long tick)
        {
            double seconds = 0;
            long last = 0;
            int tempo = 500000;
            foreach (var (at, microseconds) in tempos)
            {
                if (at >= tick)
                {
                    break;
                }

                seconds += (at - last) * (tempo / 1e6) / division;
                last = at;
                tempo = microseconds;
            }

            return seconds + (tick - last) * (tempo / 1e6) / division;
        }

        return new MidiFile
        {
            Events = raw.Select(e => new MidiEvent(Seconds(e.Tick), e.Status, e.D1, e.D2)).ToArray(),
            Length = Seconds(end),
            MicrosoftAuthored = microsoft
        };
    }

    private static int Vlq(ReadOnlySpan<byte> data, ref int p)
    {
        int value = 0;
        for (int i = 0; i < 4 && p < data.Length; i++)
        {
            byte b = data[p++];
            value = value << 7 | (b & 0x7F);
            if ((b & 0x80) == 0)
            {
                break;
            }
        }

        return value;
    }
}
