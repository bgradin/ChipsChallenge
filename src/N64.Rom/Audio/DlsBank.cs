using System.Buffers.Binary;

namespace N64.Rom.Audio;

/// <summary>A mono sample at its own rate.</summary>
public sealed record DlsWave(float[] Samples, int Rate);

/// <summary>A volume envelope (seconds; sustain as a 0-1 amplitude) and a pan (-0.5 left to 0.5 right).
/// <paramref name="DecayKeyScale"/> is how many octaves the decay time changes by from key 0 to key 128.</summary>
public sealed record DlsArticulation(double Attack, double Decay, double Sustain, double Release, double Pan, double DecayKeyScale = 0)
{
    public static DlsArticulation Default { get; } = new(0, 0, 1, 0.01, 0);

    public double DecayFor(int key) => Decay * Math.Pow(2, DecayKeyScale * key / 128.0);
}

/// <summary>A key and velocity range of an instrument, played with one wave.</summary>
public sealed record DlsRegion(
    int LowKey, int HighKey, int LowVelocity, int HighVelocity, int KeyGroup,
    DlsWave Wave, int UnityNote, int FineTune, double GainDb, int LoopStart, int LoopLength,
    DlsArticulation Articulation)
{
    public bool Loops => LoopLength > 0;
}

public sealed record DlsInstrument(bool Drums, int BankMsb, int BankLsb, int Program, IReadOnlyList<DlsRegion> Regions);

/// <summary>A Downloadable Sounds (DLS Level 1) bank: the format of the General MIDI wavetable sets that ship with
/// Windows (gm.dls) and macOS (gs_instruments.dls). Only what <see cref="MidiRenderer"/> uses is read.</summary>
public sealed class DlsBank
{
    public required IReadOnlyList<DlsInstrument> Instruments { get; init; }

    /// <summary>The instrument for a program, falling back to bank 0, and for drums to the standard kit.</summary>
    public DlsInstrument? Find(bool drums, int msb, int lsb, int program)
    {
        return Instruments.FirstOrDefault(i => i.Drums == drums && i.BankMsb == msb && i.BankLsb == lsb && i.Program == program)
            ?? Instruments.FirstOrDefault(i => i.Drums == drums && i.BankMsb == 0 && i.BankLsb == 0 && i.Program == program)
            ?? (drums ? Instruments.FirstOrDefault(i => i.Drums && i.Program == 0) ?? Instruments.FirstOrDefault(i => i.Drums) : null);
    }

    /// <summary>The operating system's General MIDI bank, or null when this machine has none.</summary>
    public static DlsBank? LoadSystem()
    {
        foreach (string path in SystemPaths())
        {
            try
            {
                if (File.Exists(path))
                {
                    return Parse(File.ReadAllBytes(path));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
            }
        }

        return null;
    }

    private static IEnumerable<string> SystemPaths()
    {
        if (OperatingSystem.IsMacOS())
        {
            yield return "/System/Library/Components/CoreAudio.component/Contents/Resources/gs_instruments.dls";
        }
        else if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "drivers", "gm.dls");
        }
    }

    public static DlsBank Parse(byte[] bytes)
    {
        var data = bytes.AsSpan();
        if (data.Length < 12 || !data[..4].SequenceEqual("RIFF"u8) || !data.Slice(8, 4).SequenceEqual("DLS "u8))
        {
            throw new InvalidDataException("Not a DLS file.");
        }

        var root = Chunk.Children(bytes, 12, Math.Min(data.Length, 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(data[4..])));
        var pool = root.FirstOrDefault(c => c.IsList("wvpl"));
        var table = root.FirstOrDefault(c => c.Id == "ptbl");
        if (pool is null || table is null)
        {
            throw new InvalidDataException("The DLS file has no wave pool.");
        }

        // Pool cues are offsets from the first byte after the 'wvpl' list type.
        var cues = new List<int>();
        var ptbl = table.Body(bytes);
        int header = (int)BinaryPrimitives.ReadUInt32LittleEndian(ptbl);
        int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(ptbl[4..]);
        for (int i = 0; i < count && header + i * 4 + 4 <= ptbl.Length; i++)
        {
            cues.Add((int)BinaryPrimitives.ReadUInt32LittleEndian(ptbl[(header + i * 4)..]));
        }

        var waves = new Dictionary<int, (DlsWave Wave, Sampling? Sampling)>();
        (DlsWave, Sampling?) Wave(int index)
        {
            if (!waves.TryGetValue(index, out var wave))
            {
                if (index < 0 || index >= cues.Count)
                {
                    throw new InvalidDataException("A DLS region names a missing wave.");
                }

                var list = Chunk.At(bytes, pool.Start + 12 + cues[index]);
                wave = waves[index] = ReadWave(bytes, list.Children(bytes));
            }

            return wave;
        }

        var instruments = new List<DlsInstrument>();
        foreach (var ins in root.FirstOrDefault(c => c.IsList("lins"))?.Children(bytes).Where(c => c.IsList("ins ")) ?? [])
        {
            var parts = ins.Children(bytes);
            var insh = parts.FirstOrDefault(c => c.Id == "insh");
            if (insh is null)
            {
                continue;
            }

            var h = insh.Body(bytes);
            uint bank = BinaryPrimitives.ReadUInt32LittleEndian(h[4..]);
            int program = (int)(BinaryPrimitives.ReadUInt32LittleEndian(h[8..]) & 0x7F);
            var global = ReadArticulation(bytes, parts) ?? DlsArticulation.Default;
            var regions = new List<DlsRegion>();
            foreach (var rgn in parts.FirstOrDefault(c => c.IsList("lrgn"))?.Children(bytes).Where(c => c.IsList("rgn ") || c.IsList("rgn2")) ?? [])
            {
                var pieces = rgn.Children(bytes);
                var rgnh = pieces.FirstOrDefault(c => c.Id == "rgnh");
                var wlnk = pieces.FirstOrDefault(c => c.Id == "wlnk");
                if (rgnh is null || wlnk is null)
                {
                    continue;
                }

                var r = rgnh.Body(bytes);
                var (wave, waveSampling) = Wave((int)BinaryPrimitives.ReadUInt32LittleEndian(wlnk.Body(bytes)[8..]));
                var sampling = ReadSampling(bytes, pieces) ?? waveSampling ?? new Sampling(60, 0, 0, 0, 0);
                regions.Add(new DlsRegion(
                    BinaryPrimitives.ReadUInt16LittleEndian(r), BinaryPrimitives.ReadUInt16LittleEndian(r[2..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(r[4..]), BinaryPrimitives.ReadUInt16LittleEndian(r[6..]),
                    r.Length >= 12 ? BinaryPrimitives.ReadUInt16LittleEndian(r[10..]) : 0,
                    wave, sampling.UnityNote, sampling.FineTune, sampling.GainDb, sampling.LoopStart, sampling.LoopLength,
                    ReadArticulation(bytes, pieces) ?? global));
            }

            instruments.Add(new DlsInstrument((bank & 0x80000000) != 0, (int)(bank >> 8) & 0x7F, (int)bank & 0x7F, program, regions));
        }

        return new DlsBank { Instruments = instruments };
    }

    private sealed record Sampling(int UnityNote, int FineTune, double GainDb, int LoopStart, int LoopLength);

    private static (DlsWave, Sampling?) ReadWave(byte[] bytes, List<Chunk> parts)
    {
        var fmt = (parts.FirstOrDefault(c => c.Id == "fmt ") ?? throw new InvalidDataException("A DLS wave has no format.")).Body(bytes);
        var dataChunk = parts.FirstOrDefault(c => c.Id == "data");
        var data = dataChunk is null ? [] : dataChunk.Body(bytes);
        int channels = Math.Max((int)BinaryPrimitives.ReadUInt16LittleEndian(fmt[2..]), 1);
        int rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(fmt[4..]);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(fmt[14..]);
        if (BinaryPrimitives.ReadUInt16LittleEndian(fmt) != 1 || bits is not (8 or 16) || rate <= 0)
        {
            throw new InvalidDataException("A DLS wave is not 8- or 16-bit PCM.");
        }

        int step = bits / 8 * channels, frames = data.Length / step;
        var samples = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            samples[i] = bits == 8 ? (data[i * step] - 128) / 128f : BinaryPrimitives.ReadInt16LittleEndian(data[(i * step)..]) / 32768f;
        }

        return (new DlsWave(samples, rate), ReadSampling(bytes, parts));
    }

    private static Sampling? ReadSampling(byte[] bytes, List<Chunk> parts)
    {
        var chunk = parts.FirstOrDefault(c => c.Id == "wsmp");
        if (chunk is null)
        {
            return null;
        }

        var w = chunk.Body(bytes);
        int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(w);
        int unity = BinaryPrimitives.ReadUInt16LittleEndian(w[4..]);
        int fine = BinaryPrimitives.ReadInt16LittleEndian(w[6..]);
        double gain = BinaryPrimitives.ReadInt32LittleEndian(w[8..]) / 655360.0;
        int loops = (int)BinaryPrimitives.ReadUInt32LittleEndian(w[16..]);
        int start = 0, length = 0;
        if (loops > 0 && size + 16 <= w.Length)
        {
            start = (int)BinaryPrimitives.ReadUInt32LittleEndian(w[(size + 8)..]);
            length = (int)BinaryPrimitives.ReadUInt32LittleEndian(w[(size + 12)..]);
        }

        return new Sampling(unity, fine, Math.Clamp(gain, -96, 12), start, length);
    }

    private const int DestinationAttenuation = 0x0001, DestinationPan = 0x0004;
    private const int KeyNumber = 0x0003;
    private const int Eg1Attack = 0x0206, Eg1Decay = 0x0207, Eg1Release = 0x0209, Eg1Sustain = 0x020A;

    /// <summary>The unconditional (source "none") volume envelope and pan connections of an articulator list.</summary>
    private static DlsArticulation? ReadArticulation(byte[] bytes, List<Chunk> parts)
    {
        var lart = parts.FirstOrDefault(c => c.IsList("lart") || c.IsList("lar2"));
        var art = lart?.Children(bytes).FirstOrDefault(c => c.Id is "art1" or "art2");
        if (art is null)
        {
            return null;
        }

        var a = art.Body(bytes);
        int header = (int)BinaryPrimitives.ReadUInt32LittleEndian(a);
        int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(a[4..]);
        var result = DlsArticulation.Default;
        for (int i = 0; i < count && header + i * 12 + 12 <= a.Length; i++)
        {
            var c = a[(header + i * 12)..];
            int source = BinaryPrimitives.ReadUInt16LittleEndian(c), control = BinaryPrimitives.ReadUInt16LittleEndian(c[2..]);
            int destination = BinaryPrimitives.ReadUInt16LittleEndian(c[4..]);
            int scale = BinaryPrimitives.ReadInt32LittleEndian(c[8..]);
            if (source == KeyNumber && control == 0 && destination == Eg1Decay)
            {
                result = result with { DecayKeyScale = scale / (1200.0 * 65536) };
            }

            if (source != 0 || control != 0)
            {
                continue;
            }

            result = destination switch
            {
                Eg1Attack => result with { Attack = TimeCents(scale) },
                Eg1Decay => result with { Decay = TimeCents(scale) },
                Eg1Release => result with { Release = Math.Max(TimeCents(scale), 0.005) },
                Eg1Sustain => result with { Sustain = Math.Clamp(Permille(scale) / 1000.0, 0, 1) },
                DestinationPan => result with { Pan = Math.Clamp(Permille(scale) / 1000.0, -0.5, 0.5) },
                _ => result
            };
        }

        return result;
    }

    /// <summary>A level in 0.1% units. The format scales it by 65536, but some banks (macOS's among them) store the
    /// plain value; no scaled level is that small, so the two are told apart by size.</summary>
    private static double Permille(int scale) => Math.Abs(scale) <= 1000 ? scale : scale / 65536.0;

    private static double TimeCents(int scale) => scale == int.MinValue ? 0 : Math.Min(Math.Pow(2, scale / (1200.0 * 65536)), 40);

    /// <summary>A plain General MIDI stand-in for machines without a system bank: one looped waveform per instrument
    /// family and a noise burst for drums. Deterministic, so tests can rely on it.</summary>
    public static DlsBank Builtin()
    {
        const int Cycle = 64, Rate = 440 * Cycle; // One period of A4 at the unity note.
        DlsWave Tone(Func<double, double> shape) =>
            new(Enumerable.Range(0, Cycle).Select(i => (float)shape(i / (double)Cycle)).ToArray(), Rate);
        var sine = Tone(t => Math.Sin(2 * Math.PI * t));
        var soft = Tone(t => 0.8 * Math.Sin(2 * Math.PI * t) + 0.2 * Math.Sin(6 * Math.PI * t));
        var square = Tone(t => 0.5 * (t < 0.5 ? 1 : -1));
        var saw = Tone(t => 0.6 * (1 - 2 * t));
        var random = new Random(1);
        var noise = new DlsWave(Enumerable.Range(0, 22050 / 4)
            .Select(i => (float)((random.NextDouble() * 2 - 1) * Math.Exp(-i / 1500.0))).ToArray(), 22050);

        var instruments = new List<DlsInstrument>();
        for (int program = 0; program < 128; program++)
        {
            // Pianos and chromatic percussion decay; organs, strings and leads hold.
            var (wave, art) = (program / 8) switch
            {
                0 or 1 => (soft, new DlsArticulation(0.002, 1.5, 0.2, 0.3, 0)),
                2 => (square, new DlsArticulation(0.01, 0, 1, 0.1, 0)),
                3 => (saw, new DlsArticulation(0.002, 1.0, 0.3, 0.2, 0)),
                4 => (sine, new DlsArticulation(0.005, 0.8, 0.5, 0.1, 0)),
                5 or 6 or 7 => (saw, new DlsArticulation(0.03, 0, 1, 0.2, 0)),
                8 or 9 => (square, new DlsArticulation(0.01, 0, 1, 0.1, 0)),
                _ => (soft, new DlsArticulation(0.01, 0.5, 0.6, 0.2, 0))
            };
            instruments.Add(new DlsInstrument(false, 0, 0, program,
                [new DlsRegion(0, 127, 0, 127, 0, wave, 69, 0, -6, 0, Cycle, art)]));
        }

        instruments.Add(new DlsInstrument(true, 0, 0, 0,
            [new DlsRegion(0, 127, 0, 127, 0, noise, 60, 0, -6, 0, 0, new DlsArticulation(0, 0, 1, 0.05, 0))]));
        return new DlsBank { Instruments = instruments };
    }

    /// <summary>A RIFF chunk: its id, its list type for LIST chunks, and where it sits in the file.</summary>
    private sealed record Chunk(string Id, string? ListType, int Start, int Size)
    {
        public bool IsList(string type) => Id == "LIST" && ListType == type;

        public ReadOnlySpan<byte> Body(byte[] bytes) => bytes.AsSpan(Start + 8, Size);

        public List<Chunk> Children(byte[] bytes) => Children(bytes, Start + 12, Start + 8 + Size);

        public static Chunk At(byte[] bytes, int at)
        {
            if (at < 0 || at + 8 > bytes.Length)
            {
                throw new InvalidDataException("A DLS chunk lies outside the file.");
            }

            string id = System.Text.Encoding.ASCII.GetString(bytes, at, 4);
            int size = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 4)), (uint)(bytes.Length - at - 8));
            string? type = id is "LIST" or "RIFF" && size >= 4 ? System.Text.Encoding.ASCII.GetString(bytes, at + 8, 4) : null;
            return new Chunk(id, type, at, size);
        }

        public static List<Chunk> Children(byte[] bytes, int start, int end)
        {
            var result = new List<Chunk>();
            for (int at = start; at + 8 <= end;)
            {
                var chunk = At(bytes, at);
                result.Add(chunk);
                at += 8 + chunk.Size + (chunk.Size & 1);
            }

            return result;
        }
    }
}
