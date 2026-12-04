using ChipShift64.N64;
using Translator.Delivery;

namespace ChipShift64;

/// <summary>The translation service every platform host uses: its native target plus the console targets.</summary>
public static class TranslationTargets
{
    public static TranslationService CreateService() => new(new N64RomTarget());
}
