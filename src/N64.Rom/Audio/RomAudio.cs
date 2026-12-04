using System.Buffers.Binary;

namespace N64.Rom.Audio;

/// <summary>Sound files converted for the runtime (src/N64.Runtime/Native/audio.c), stored beside the originals:
/// "NAME.WAV.PCM" for the mixer, and "NAME.MID.SEQ" (<see cref="MidiSequence"/>) for the synthesizer. PCM format,
/// big-endian: "N64A", u32 sample rate, u32 channels, u32 frames, then signed 16-bit samples, interleaved.</summary>
public static class RomAudio
{
    public const int SampleRate = 22050;
    public const uint Magic = 0x4E363441; // "N64A"
    public const int HeaderSize = 16;
    public const string Suffix = ".PCM", SequenceSuffix = ".SEQ";

    /// <summary>Adds the converted form of every WAV and MIDI file in <paramref name="files"/>. MIDI instruments come
    /// from <paramref name="bank"/>, or the built-in set when it is null.</summary>
    public static void AddConverted(RomFileSystem files, DlsBank? bank)
    {
        foreach (var (name, bytes) in files.Files.ToArray())
        {
            if (Convert(name, bytes, bank) is { } converted)
            {
                files.Add(converted.Name, converted.Bytes);
            }
        }
    }

    /// <summary>The converted file for a sound file (its name and contents), or null if <paramref name="name"/> is
    /// not one.</summary>
    public static (string Name, byte[] Bytes)? Convert(string name, byte[] bytes, DlsBank? bank)
    {
        string extension = Path.GetExtension(name).ToUpperInvariant();
        return extension switch
        {
            ".WAV" => (name + Suffix, Encode(WaveDecoder.Decode(bytes, SampleRate), 1)),
            ".MID" or ".RMI" => (name + SequenceSuffix, MidiSequence.Compile(MidiFile.Parse(bytes), bank, SampleRate)),
            _ => null
        };
    }

    public static byte[] Encode(short[] samples, int channels)
    {
        int frames = samples.Length / channels;
        var output = new byte[HeaderSize + frames * channels * 2];
        var span = output.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(span, Magic);
        BinaryPrimitives.WriteUInt32BigEndian(span[4..], SampleRate);
        BinaryPrimitives.WriteUInt32BigEndian(span[8..], (uint)channels);
        BinaryPrimitives.WriteUInt32BigEndian(span[12..], (uint)frames);
        for (int i = 0; i < frames * channels; i++)
        {
            BinaryPrimitives.WriteInt16BigEndian(span[(HeaderSize + i * 2)..], samples[i]);
        }

        return output;
    }

    /// <summary>Reads a converted file: (sample rate, channels, samples).</summary>
    public static (int Rate, int Channels, short[] Samples) Decode(ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length < HeaderSize || BinaryPrimitives.ReadUInt32BigEndian(pcm) != Magic)
        {
            throw new InvalidDataException("Not a converted audio file.");
        }

        int rate = (int)BinaryPrimitives.ReadUInt32BigEndian(pcm[4..]);
        int channels = (int)BinaryPrimitives.ReadUInt32BigEndian(pcm[8..]);
        int frames = (int)BinaryPrimitives.ReadUInt32BigEndian(pcm[12..]);
        var samples = new short[frames * channels];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = BinaryPrimitives.ReadInt16BigEndian(pcm[(HeaderSize + i * 2)..]);
        }

        return (rate, channels, samples);
    }
}

/// <summary>Reads RIFF WAVE PCM (8- or 16-bit, mono or stereo) and resamples it to mono.</summary>
public static class WaveDecoder
{
    public static short[] Decode(byte[] wav, int rate)
    {
        if (wav.Length < 12 || !wav.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !wav.AsSpan(8, 4).SequenceEqual("WAVE"u8))
        {
            throw new InvalidDataException("Not a WAVE file.");
        }

        int channels = 0, sourceRate = 0, bits = 0;
        ReadOnlySpan<byte> data = default;
        int at = 12;
        while (at + 8 <= wav.Length)
        {
            var id = wav.AsSpan(at, 4);
            int size = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(at + 4)), (uint)(wav.Length - at - 8));
            var body = wav.AsSpan(at + 8, size);
            if (id.SequenceEqual("fmt "u8))
            {
                if (BinaryPrimitives.ReadUInt16LittleEndian(body) != 1)
                {
                    throw new InvalidDataException("Only PCM WAVE files are supported.");
                }

                channels = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
                sourceRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
                bits = BinaryPrimitives.ReadUInt16LittleEndian(body[14..]);
            }
            else if (id.SequenceEqual("data"u8))
            {
                data = body;
            }

            at += 8 + size + (size & 1);
        }

        if (channels is < 1 or > 2 || bits is not (8 or 16) || sourceRate <= 0)
        {
            throw new InvalidDataException("Unsupported WAVE format.");
        }

        int bytesPerSample = bits / 8, frames = data.Length / (bytesPerSample * channels);
        var mono = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            float sum = 0;
            for (int c = 0; c < channels; c++)
            {
                int offset = (i * channels + c) * bytesPerSample;
                sum += bits == 8
                    ? (data[offset] - 128) / 128f
                    : BinaryPrimitives.ReadInt16LittleEndian(data[offset..]) / 32768f;
            }

            mono[i] = sum / channels;
        }

        return ToShort(Resample(mono, sourceRate, rate), 1f);
    }

    internal static float[] Resample(float[] input, int from, int to)
    {
        if (from == to || input.Length == 0)
        {
            return input;
        }

        int length = (int)((long)input.Length * to / from);
        var output = new float[length];
        double step = (double)from / to;
        for (int i = 0; i < length; i++)
        {
            double position = i * step;
            int index = (int)position;
            float fraction = (float)(position - index);
            float a = input[Math.Min(index, input.Length - 1)], b = input[Math.Min(index + 1, input.Length - 1)];
            output[i] = a + (b - a) * fraction;
        }

        return output;
    }

    internal static short[] ToShort(float[] samples, float gain)
    {
        var output = new short[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            output[i] = (short)Math.Clamp(MathF.Round(samples[i] * gain * 32767f), -32768, 32767);
        }

        return output;
    }
}
