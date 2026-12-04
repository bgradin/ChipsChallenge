using ChipShift64.N64.Runtime;
using N64.Rom;
using N64.Rom.Audio;
using Translator.Delivery;

namespace ChipShift64.N64;

/// <summary>Translates Chip's Challenge into a Nintendo 64 ROM (CHIPS.z64).</summary>
public sealed class N64RomTarget : ITranslationTargetBuilder
{
    public const string RomTitle = "CHIPS CHALLENGE";

    public TranslationTarget Target => TranslationTarget.N64Rom;

    public string Name => "n64";

    public string DisplayName => "Nintendo 64 ROM";

    public string DefaultOutputName => "CHIPS.z64";

    public TranslationResult Build(TranslationInputs inputs, string output, Action<string, string> report, CancellationToken token)
    {
        TranslationFiles.RequireNewOutput(output, ".z64");
        report("Translating", "Building a Nintendo 64 ROM…");
        byte[] rom = CreateRom(inputs, out _);
        token.ThrowIfCancellationRequested();
        report("ValidatingOutput", "Checking the ROM before publishing…");
        RomBuilder.Validate(rom);
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rom)).ToLowerInvariant();
        report("Publishing", "Publishing the validated ROM…");
        TranslationFiles.PublishNew(output, rom, token);
        return new(output, hash, []);
    }

    /// <summary>The game area shown on the console, presented 1:1 inside the 640x480 picture.</summary>
    public const int ScreenWidth = 512, ScreenHeight = 352;

    /// <summary>Builds the ROM image without publishing it.</summary>
    public static byte[] CreateRom(TranslationInputs inputs, out N64LinkedProgram program)
    {
        program = N64ProgramLinker.Link(inputs.Original, inputs.Utility, ScreenWidth, ScreenHeight);
        var files = new RomFileSystem();
        foreach (var (name, bytes) in inputs.Assets)
        {
            files.Add(name, bytes);
        }

        // The sound effects and music, converted for the console's mixer; music is rendered with this machine's
        // General MIDI bank when it has one.
        RomAudio.AddConverted(files, DlsBank.LoadSystem());
        files.Add(DesktopProfile.FileName, ChipsDesktopProfile.Create(inputs.Original).Encode());
        return RomBuilder.Build(Header, program.Elf, files.Build());
    }

    /// <summary>The header every Chip's Challenge ROM carries: progress is saved to 256 Kbit SRAM, and the Expansion
    /// Pak's extra memory is used when present but is not required.</summary>
    public static RomHeader Header => new(RomTitle, RomSaveType.Sram256K, ExpansionPakUse.Recommended);
}
