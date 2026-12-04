using ChipShift64.N64;
using Translator.Delivery;
using Xunit;

namespace Translator.Integration.Tests;

/// <summary>The Chip's Challenge N64 ROM target as the translators offer it.</summary>
public sealed class N64TranslatorTests
{
    private static TranslationService Service => new(new N64RomTarget());

    [Fact]
    public async Task HelpListsTheN64TargetBesideTheNativeUsage()
    {
        var output = new StringWriter();
        Assert.Equal(0, await TranslationCommand.RunAsync(Service, ["--help"], output, TextWriter.Null));
        string help = output.ToString();
        Assert.Contains(TranslationCommand.Usage, help);
        Assert.Contains("--target n64 creates a Nintendo 64 ROM (default output CHIPS.z64)", help);
    }

    [Fact]
    public async Task TranslatorsWithoutTheTargetRejectIt()
    {
        var error = new StringWriter();
        Assert.Equal(2, await TranslationCommand.RunAsync(["translate", "--input", "CHIPS.EXE", "--target", "n64"], TextWriter.Null, error));
        Assert.Contains(TranslationCommand.Usage, error.ToString());
    }

    [Fact]
    public async Task MissingInputsAreReportedBeforeAnythingIsWritten()
    {
        string directory = Path.Combine(Path.GetTempPath(), "n64-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var error = new StringWriter();
            int code = await TranslationCommand.RunAsync(Service, ["translate", "--input", Path.Combine(directory, "CHIPS.EXE"), "--target", "n64"], TextWriter.Null, error);
            Assert.Equal(2, code);
            Assert.Contains("Required input is missing", error.ToString());
            Assert.Empty(Directory.GetFileSystemEntries(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RomHeaderDeclaresSramAndAnOptionalExpansionPak()
    {
        var rom = new byte[N64.Rom.RomHeader.Size];
        N64RomTarget.Header.WriteTo(rom);
        Assert.Equal("CHIPS CHALLENGE", System.Text.Encoding.ASCII.GetString(rom, 0x20, 20).TrimEnd());
        Assert.Equal(3, rom[0x3F] >> 4);
        Assert.Equal(2, (rom[0x3F] >> 2) & 3);
    }

    [SuppliedNeFact]
    public async Task OutputsWithTheWrongExtensionAreRefused()
    {
        string input = Environment.GetEnvironmentVariable("CHIPS_NE_INPUT")!;
        await Assert.ThrowsAsync<ArgumentException>(() => Service.TranslateAsync(new(input, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".exe"), TranslationTarget.N64Rom)));
    }

    [SuppliedNeFact]
    public async Task TranslationPublishesAValidRomWithoutReplacingIt()
    {
        string input = Environment.GetEnvironmentVariable("CHIPS_NE_INPUT")!;
        string directory = Path.Combine(Path.GetTempPath(), "n64-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string output = Path.Combine(directory, "CHIPS.z64");
            var result = await Service.TranslateAsync(new(input, output, TranslationTarget.N64Rom));
            Assert.Equal(output, result.Output);
            byte[] rom = File.ReadAllBytes(output);
            N64.Rom.RomBuilder.Validate(rom);
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rom)).ToLowerInvariant(), result.Sha256);
            Assert.Single(Directory.GetFileSystemEntries(directory));
            await Assert.ThrowsAsync<IOException>(() => Service.TranslateAsync(new(input, output, TranslationTarget.N64Rom)));
            Assert.Equal(rom, File.ReadAllBytes(output));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [SuppliedNeFact]
    public void TheGameDrawsAndStartTogglesTheMenu()
    {
        var machine = Boot();
        byte[] game = machine.Framebuffer(512, 352);
        Press(machine, Start);
        Assert.True(Changed(game, machine.Framebuffer(512, 352)) > 10_000, "The menu did not open.");
        Press(machine, Start);
        machine.Run(30_000_000);
        // Closing restores what the menu covered, so the game frame comes back unchanged.
        Assert.Equal(0, Changed(game, machine.Framebuffer(512, 352)));
        Assert.DoesNotContain("FATAL", machine.Log);
    }

    [SuppliedNeFact]
    public void ThePresentationProfileNamesTheGamesOwnMenuCommandsAndDialogs()
    {
        var profile = ChipsDesktopProfile.Create(File.ReadAllBytes(Environment.GetEnvironmentVariable("CHIPS_NE_INPUT")!));
        Assert.Equal([116, 106, 119], profile.HiddenCommands.Select(c => (int)c)); // Pause, Exit, Go To...
        Assert.Equal([3], profile.HiddenPopups); // Help
        Assert.Equal(["Password Entry", "Go To Level"], profile.SuppressedDialogs);
        Assert.True(profile.StickAsDpad);
    }

    [SuppliedNeFact]
    public void NextLevelWithoutItsPasswordLeavesTheGameWhereItWas()
    {
        var machine = Boot();
        byte[] game = machine.Framebuffer(512, 352);
        ChooseLevelCommand(machine, 1); // Next: level 2 has not been reached, so the game asks for its password.
        Assert.Equal(0, Changed(game, machine.Framebuffer(512, 352)));
        Assert.DoesNotContain("FATAL", machine.Log);
    }

    [SuppliedNeFact]
    public void NextLevelGoesToALevelTheSaveAlreadyKnows()
    {
        var machine = Boot(TranslationInputs.Load(Environment.GetEnvironmentVariable("CHIPS_NE_INPUT")!),
            SavedProfile("ENTPACK.INI", "[Chip's Challenge]\r\nLevel2=JXMJ,0,0\r\n"));
        byte[] game = machine.Framebuffer(512, 352);
        ChooseLevelCommand(machine, 1); // Next
        Assert.True(Changed(game, machine.Framebuffer(512, 352)) > 10_000, "Next did not change the level.");
        Assert.DoesNotContain("FATAL", machine.Log);
    }

    [SuppliedNeFact]
    public void TheShoulderButtonsTypeTheGamesPreviousAndNextShortcuts()
    {
        var profile = ChipsDesktopProfile.Create(File.ReadAllBytes(Environment.GetEnvironmentVariable("CHIPS_NE_INPUT")!));
        Assert.Equal(ChipShift64.N64.Runtime.DesktopProfile.Control | 'P', profile.Keys[N64.Rom.N64Button.L]);
        Assert.Equal(ChipShift64.N64.Runtime.DesktopProfile.Control | 'N', profile.Keys[N64.Rom.N64Button.R]);

        // Any key also hides the level's title and starts its clock, so only the LEVEL display is compared.
        var machine = Boot(TranslationInputs.Load(Environment.GetEnvironmentVariable("CHIPS_NE_INPUT")!),
            SavedProfile("ENTPACK.INI", "[Chip's Challenge]\r\nLevel2=JXMJ,0,0\r\n"));
        byte[] first = LevelDisplay(machine);
        Press(machine, L); // Previous from level 1: the game has nowhere to go.
        Assert.Equal(first, LevelDisplay(machine));
        Press(machine, R); // Next: level 2 is known.
        byte[] second = LevelDisplay(machine);
        Assert.NotEqual(first, second);
        Press(machine, R); // Next again: level 3 is not known, so the game asks for its password and stays.
        Assert.Equal(second, LevelDisplay(machine));
        Press(machine, L); // Previous: back to level 1.
        Assert.Equal(first, LevelDisplay(machine));
        Assert.DoesNotContain("FATAL", machine.Log);
    }

    [SuppliedNeFact]
    public void BackgroundMusicPlaysOnTheConsoleSynthesizerExactlyAsCompiled()
    {
        var inputs = TranslationInputs.Load(Environment.GetEnvironmentVariable("CHIPS_NE_INPUT")!);
        var machine = Boot(inputs);
        Assert.True(Silent(machine.AudioOutput, 0));
        int heard = machine.AudioOutput.Length;
        Press(machine, Start);
        Press(machine, Down); // Options
        Press(machine, A);
        Press(machine, A); // Background Music
        machine.Run(150_000_000);
        Assert.DoesNotContain("FATAL", machine.Log);
        short[] played = Stereo(machine.AudioOutput.AsSpan(heard));
        int start = Array.FindIndex(played, s => s != 0) & ~1;
        Assert.True(start >= 0, "No music after turning Background Music on.");

        // The console's synthesizer must play what the reference player renders from the same compiled song
        // (scaled by the runtime's music gain): sample for sample, for whichever song the level uses.
        var bank = N64.Rom.Audio.DlsBank.LoadSystem();
        var songs = inputs.Assets.Where(a => a.Name.EndsWith(".MID", StringComparison.OrdinalIgnoreCase))
            .Select(a => N64.Rom.Audio.SequencePlayer.Render(
                N64.Rom.Audio.MidiSequence.Compile(N64.Rom.Audio.MidiFile.Parse(a.Bytes), bank, N64.Rom.Audio.RomAudio.SampleRate)))
            .Select(pcm => pcm.Select(s => (short)(s * 160 >> 8)).ToArray()).ToList();
        int compared = Math.Min(played.Length - start, 22050);
        Assert.True(compared > 11025, $"Only {compared / 2} frames of music were played.");
        Assert.Contains(songs, song =>
        {
            int first = Array.FindIndex(song, s => s != 0) & ~1;
            return played.AsSpan(start, compared).SequenceEqual(song.AsSpan(first, compared));
        });
    }

    private static short[] Stereo(ReadOnlySpan<byte> audio)
    {
        var samples = new short[audio.Length / 2];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = (short)(audio[i * 2] << 8 | audio[i * 2 + 1]);
        }

        return samples;
    }

    private const ushort A = 0x8000, Start = 0x1000, Down = 0x0400, L = 0x0020, R = 0x0010;

    private static N64.TestSupport.N64Machine Boot() =>
        Boot(TranslationInputs.Load(Environment.GetEnvironmentVariable("CHIPS_NE_INPUT")!));

    private static N64.TestSupport.N64Machine Boot(TranslationInputs inputs, byte[]? sram = null)
    {
        var machine = new N64.TestSupport.N64Machine(N64RomTarget.CreateRom(inputs, out _));
        sram?.CopyTo(machine.Sram, 0);
        machine.Boot();
        Assert.False(machine.Run(400_000_000, m => m.Log.Contains("FATAL")), machine.Log);
        Assert.DoesNotContain("unimplemented", machine.Log);
        return machine;
    }

    private static void Press(N64.TestSupport.N64Machine machine, ushort buttons)
    {
        machine.Buttons = buttons;
        machine.Run(5_000_000);
        machine.Buttons = 0;
        machine.Run(10_000_000);
    }

    /// <summary>A save image holding one INI file, in the runtime's SRAM layout (src/N64.Runtime/Native/profiles.c).</summary>
    private static byte[] SavedProfile(string name, string text)
    {
        byte[] body = System.Text.Encoding.ASCII.GetBytes(text);
        var image = new byte[12 + 40 + body.Length];
        var span = image.AsSpan();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(span, 0x4E363450); // "N64P"
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(span[4..], 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(span[8..], 1);
        System.Text.Encoding.ASCII.GetBytes(name, span[12..]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(span[44..], (uint)body.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(span[48..], Crc32(body));
        body.CopyTo(span[52..]);
        return image;
    }

    private static uint Crc32(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1)));
            }
        }

        return ~crc;
    }

    /// <summary>Chooses an item of the Level menu (0 Restart, 1 Next, 2 Previous) and lets the game respond.</summary>
    private static void ChooseLevelCommand(N64.TestSupport.N64Machine machine, int item)
    {
        Press(machine, Start);
        Press(machine, Down);
        Press(machine, Down); // Level
        Press(machine, A);
        for (int i = 0; i < item; i++)
        {
            Press(machine, Down);
        }

        Press(machine, A);
        machine.Run(60_000_000);
    }

    /// <summary>The pixels of the LEVEL counter beside the game area (after the game has had time to respond).</summary>
    private static byte[] LevelDisplay(N64.TestSupport.N64Machine machine)
    {
        machine.Run(30_000_000);
        byte[] frame = machine.Framebuffer(512, 352);
        var display = new List<byte>();
        for (int y = 58; y < 92; y++)
        {
            display.AddRange(frame.AsSpan((y * 512 + 380) * 3, 66 * 3).ToArray());
        }

        return display.ToArray();
    }

    private static int Changed(byte[] a, byte[] b) => Enumerable.Range(0, a.Length / 3).Count(i =>
        a[i * 3] != b[i * 3] || a[i * 3 + 1] != b[i * 3 + 1] || a[i * 3 + 2] != b[i * 3 + 2]);

    private static bool Silent(byte[] audio, int from)
    {
        for (int i = from; i < audio.Length; i++)
        {
            if (audio[i] != 0)
            {
                return false;
            }
        }

        return true;
    }
}
