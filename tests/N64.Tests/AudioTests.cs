using System.Buffers.Binary;
using System.Text;
using N64.Rom;
using N64.Rom.Audio;
using Xunit;

namespace N64.Tests;

public sealed class AudioTests
{
    [Fact]
    public void WavesAreConvertedToMonoAtTheMixerRate()
    {
        // 8-bit stereo at 11025 Hz: a ramp on the left, silence on the right.
        var frames = Enumerable.Range(0, 100).SelectMany(i => new[] { (byte)(128 + i), (byte)128 }).ToArray();
        byte[] pcm = RomAudio.Convert("SOUND.WAV", Wave(11025, 2, 8, frames), null)!.Value.Bytes;
        var (rate, channels, samples) = RomAudio.Decode(pcm);
        Assert.Equal((RomAudio.SampleRate, 1, 200), (rate, channels, samples.Length));
        Assert.Equal(0, samples[0]);
        Assert.Equal((short)Math.Round(10 / 128.0 / 2 * 32767), samples[20]);
        // Interpolated halfway between source frames 10 and 11.
        Assert.Equal((short)Math.Round(10.5 / 128.0 / 2 * 32767), samples[21]);
    }

    [Fact]
    public void ConvertedFilesHaveTheRuntimeHeader()
    {
        byte[] pcm = RomAudio.Encode([1, -2, 3, -4], 2);
        Assert.Equal("N64A"u8.ToArray(), pcm[..4]);
        Assert.Equal(22050u, BinaryPrimitives.ReadUInt32BigEndian(pcm.AsSpan(4)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(pcm.AsSpan(8)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(pcm.AsSpan(12)));
        Assert.Equal(-2, BinaryPrimitives.ReadInt16BigEndian(pcm.AsSpan(18)));
        Assert.Null(RomAudio.Convert("LEVELS.DAT", [1, 2, 3], null));
    }

    [Fact]
    public void MidiTimesFollowTheTempoMapAcrossTracks()
    {
        // 96 ticks per quarter. Track 0: 120 bpm, then 60 bpm from tick 192. Track 1: notes with running status.
        var tempo = Track(
            [0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20],
            [0x81, 0x40, 0xFF, 0x51, 0x03, 0x0F, 0x42, 0x40],
            [0x00, 0xFF, 0x2F, 0x00]);
        var notes = Track(
            [0x00, 0x90, 60, 100],
            [0x60, 60, 0], // Running status: a note-on with velocity 0 at tick 96.
            [0x82, 0x00, 0x91, 64, 90], // Tick 352.
            [0x60, 0x81, 64, 0], // Tick 448.
            [0x00, 0xFF, 0x2F, 0x00]);
        var song = MidiFile.Parse(Midi(1, 96, tempo, notes));
        Assert.Equal(new[] { 0.0, 0.5, 1.0 + 160 / 96.0, 1.0 + 256 / 96.0 }.Select(t => Math.Round(t, 9)), song.Events.Select(e => Math.Round(e.Time, 9)));
        Assert.Equal([0x90, 0x90, 0x91, 0x81], song.Events.Select(e => (int)e.Status));
        Assert.Equal(1.0 + 256 / 96.0, song.Length, 9);
        Assert.False(song.MicrosoftAuthored);
    }

    [Fact]
    public void SequencesLastAsLongAsTheSongAndPlayInTune()
    {
        var song = MidiFile.Parse(Midi(0, 96, Track(
            [0x00, 0xC0, 0],
            [0x60, 0x90, 69, 127], // A4 from 0.5 s.
            [0x60, 0x80, 69, 0], // Until 1 s.
            [0x60, 0xFF, 0x2F, 0x00]))); // End at 1.5 s.
        byte[] sequence = MidiSequence.Compile(song, null, 22050);
        Assert.Equal(sequence, MidiSequence.Compile(song, null, 22050));
        short[] samples = SequencePlayer.Render(sequence);
        int blocks = (int)Math.Ceiling(1.5 * 22050 / MidiSequence.BlockFrames);
        Assert.Equal(blocks * MidiSequence.BlockFrames * 2, samples.Length);
        // The note starts at the block nearest 0.5 s.
        int start = (int)Math.Round(0.5 * 22050 / MidiSequence.BlockFrames) * MidiSequence.BlockFrames;
        Assert.All(samples[..(start * 2)], s => Assert.Equal(0, s));
        Assert.NotEqual(0, samples[start * 2 + 64]);
        // The master gain puts the loudest sample at the headroom.
        Assert.InRange(samples.Max(s => Math.Abs((int)s)), 29400, 29600);
        // A4 is 440 Hz: 132 rising zero crossings of the left channel in 0.3 s while the note holds.
        int crossings = 0;
        for (int i = 11025 + 2205; i < 22050 - 2205; i++)
        {
            if (samples[i * 2 - 2] < 0 && samples[i * 2] >= 0)
            {
                crossings++;
            }
        }

        Assert.InRange(crossings, 131, 133);
    }

    [Fact]
    public void TheSustainPedalHoldsNotesUntilItIsReleased()
    {
        var song = MidiFile.Parse(Midi(0, 96, Track(
            [0x00, 0x90, 60, 100],
            [0x00, 0xB0, 64, 127], // Pedal down.
            [0x30, 0x80, 60, 0], // Released at 0.25 s, but held by the pedal...
            [0x60, 0xB0, 64, 0], // ...until 0.75 s.
            [0x60, 0xFF, 0x2F, 0x00])));
        byte[] sequence = MidiSequence.Compile(song, null, 22050);
        var offs = Events(sequence).Where(e => e.Kind == MidiSequence.NoteOff).ToList();
        int pedalUp = (int)Math.Round(0.75 * 22050 / MidiSequence.BlockFrames);
        Assert.Equal([(pedalUp, 60)], offs.Select(e => (e.Block, e.Key)));
    }

    [Fact]
    public void BaseLevelCopiesOfTheMusicAreNotPlayedTwice()
    {
        byte[] Song(bool copy, bool marker) => Midi(0, 96, Track(
            marker ? [0x00, 0xFF, 0x7F, 0x03, 0x00, 0x00, 0x41] : [0x00, 0xFF, 0x01, 0x00],
            [0x00, 0x90, 60, 100],
            copy ? [0x00, 0x9C, 60, 100] : [0x00, 0xFF, 0x01, 0x00],
            [0x60, 0x80, 60, 0],
            copy ? [0x00, 0x8C, 60, 0] : [0x00, 0xFF, 0x01, 0x00],
            [0x00, 0xFF, 0x2F, 0x00]));

        byte[] single = MidiSequence.Compile(MidiFile.Parse(Song(false, false)), null, 22050);
        Assert.Equal(single, MidiSequence.Compile(MidiFile.Parse(Song(true, false)), null, 22050));
        Assert.Equal(single, MidiSequence.Compile(MidiFile.Parse(Song(true, true)), null, 22050));
        Assert.True(MidiFile.Parse(Song(false, true)).MicrosoftAuthored);
    }

    [Fact]
    public void SoundFilesAreConvertedForTheirPlayers()
    {
        var song = Midi(0, 96, Track([0x00, 0x90, 60, 100], [0x60, 0x80, 60, 0], [0x00, 0xFF, 0x2F, 0x00]));
        var files = new RomFileSystem().Add("A.WAV", Wave(22050, 1, 16, new byte[8])).Add("TUNE.MID", song).Add("CHIPS.DAT", [1, 2]);
        RomAudio.AddConverted(files, null);
        Assert.Equal(["A.WAV", "TUNE.MID", "CHIPS.DAT", "A.WAV.PCM", "TUNE.MID.SEQ"], files.Files.Select(f => f.Name));
        Assert.Equal("N64S"u8.ToArray(), files.Files.Single(f => f.Name == "TUNE.MID.SEQ").Bytes[..4]);
    }

    private static IEnumerable<(int Block, int Kind, int Channel, int Key)> Events(byte[] sequence)
    {
        int count = (int)BinaryPrimitives.ReadUInt32BigEndian(sequence.AsSpan(28));
        int at = (int)BinaryPrimitives.ReadUInt32BigEndian(sequence.AsSpan(32));
        for (int i = 0; i < count; i++, at += MidiSequence.EventSize)
        {
            yield return ((int)BinaryPrimitives.ReadUInt32BigEndian(sequence.AsSpan(at)), sequence[at + 4], sequence[at + 5], sequence[at + 6]);
        }
    }

    [Fact]
    public void DlsBanksAreReadWithEitherSustainEncoding()
    {
        var bank = DlsBank.Parse(Dls());
        var piano = Assert.Single(bank.Instruments, i => !i.Drums);
        var region = Assert.Single(piano.Regions);
        Assert.Equal((5, 40, 80, 0), (piano.Program, region.LowKey, region.HighKey, region.KeyGroup));
        Assert.Equal((62, -7, -6.0, 2, 4), (region.UnityNote, region.FineTune, region.GainDb, region.LoopStart, region.LoopLength));
        Assert.Equal(16000, region.Wave.Rate);
        Assert.Equal([0f, 0.5f, -0.5f, 0.25f, -0.25f, 0f], region.Wave.Samples);
        Assert.Equal(1.0, region.Articulation.Decay, 9);
        Assert.Equal(0.5, region.Articulation.Sustain, 9);
        Assert.Equal(2.0, region.Articulation.DecayFor(128), 9);

        var drums = Assert.Single(bank.Instruments, i => i.Drums);
        Assert.Equal(0.5, Assert.Single(drums.Regions).Articulation.Sustain, 9);
        Assert.Same(drums, bank.Find(true, 0, 0, 25));
        Assert.Same(piano, bank.Find(false, 3, 0, 5));
        Assert.Null(bank.Find(false, 0, 0, 6));
    }

    private static byte[] Dls()
    {
        byte[] wave = List("wave",
            Chunk("fmt ", Bytes(w => { w.Write((short)1); w.Write((short)1); w.Write(16000); w.Write(32000); w.Write((short)2); w.Write((short)16); })),
            Chunk("data", Bytes(w => { foreach (short s in new short[] { 0, 16384, -16384, 8192, -8192, 0 }) w.Write(s); })));
        byte[] Wsmp() => Chunk("wsmp", Bytes(w =>
        {
            w.Write(20); w.Write((short)62); w.Write((short)-7); w.Write(-6 * 655360); w.Write(0); w.Write(1);
            w.Write(16); w.Write(0); w.Write(2); w.Write(4);
        }));
        byte[] Art(int sustain) => List("lart", Chunk("art1", Bytes(w =>
        {
            w.Write(8); w.Write(3);
            w.Write((short)0); w.Write((short)0); w.Write((short)0x207); w.Write((short)0); w.Write(0);
            w.Write((short)0); w.Write((short)0); w.Write((short)0x20A); w.Write((short)0); w.Write(sustain);
            w.Write((short)3); w.Write((short)0); w.Write((short)0x207); w.Write((short)0); w.Write(1200 * 65536);
        })));
        byte[] Instrument(uint bank, int program, int low, int high, int sustain) => List("ins ",
            Chunk("insh", Bytes(w => { w.Write(1); w.Write(bank); w.Write(program); })),
            List("lrgn", List("rgn ",
                Chunk("rgnh", Bytes(w => { w.Write((short)low); w.Write((short)high); w.Write((short)0); w.Write((short)127); w.Write((short)0); w.Write((short)0); })),
                Wsmp(),
                Chunk("wlnk", Bytes(w => { w.Write((short)0); w.Write((short)0); w.Write(1); w.Write(0); })))),
            Art(sustain));
        byte[] body = Concat(
            "DLS "u8.ToArray(),
            Chunk("colh", BitConverter.GetBytes(2)),
            List("lins", Instrument(0, 5, 40, 80, 500 * 65536), Instrument(0x80000000, 0, 0, 127, 500)),
            Chunk("ptbl", Bytes(w => { w.Write(8); w.Write(1); w.Write(0); })),
            List("wvpl", wave));
        return Concat("RIFF"u8.ToArray(), BitConverter.GetBytes(body.Length), body);
    }

    private static byte[] Wave(int rate, int channels, int bits, byte[] data)
    {
        byte[] body = Concat("WAVE"u8.ToArray(), Chunk("fmt ", Bytes(w =>
        {
            w.Write((short)1); w.Write((short)channels); w.Write(rate); w.Write(rate * channels * bits / 8);
            w.Write((short)(channels * bits / 8)); w.Write((short)bits);
        })), Chunk("data", data));
        return Concat("RIFF"u8.ToArray(), BitConverter.GetBytes(body.Length), body);
    }

    private static byte[] Midi(int format, int division, params byte[][] tracks)
    {
        var header = new byte[14];
        "MThd"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), 6);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(8), (ushort)format);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(10), (ushort)tracks.Length);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(12), (ushort)division);
        return Concat([header, .. tracks]);
    }

    private static byte[] Track(params byte[][] events)
    {
        byte[] body = Concat(events);
        var header = new byte[8];
        "MTrk"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)body.Length);
        return Concat(header, body);
    }

    private static byte[] Chunk(string id, byte[] body) =>
        Concat(Encoding.ASCII.GetBytes(id), BitConverter.GetBytes(body.Length), body, body.Length % 2 == 1 ? [0] : []);

    private static byte[] List(string type, params byte[][] children) => Chunk("LIST", Concat([Encoding.ASCII.GetBytes(type), .. children]));

    private static byte[] Bytes(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream))
        {
            write(writer);
        }

        return stream.ToArray();
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
}
