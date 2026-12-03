using ChipShift64.Mac.Native;

namespace ChipShift64.Mac;

/// <summary>One executable, three roles: the graphical translator, the command-line translator,
/// and (inside a generated CHIPS.app) the game player.</summary>
internal sealed class MacOsTranslatorHost : ITranslatorHost
{
    private readonly CommandLineTranslatorHost _commandLine = new(showHelpWhenEmpty: false);

    public int Run(string[] args)
    {
        if (MacOsPlayerBundle.TryLocate(out MacOsPlayerBundle? player))
        {
            if (args.SequenceEqual(["--player-info"]))
            {
                Console.WriteLine($"ChipShift64 macOS player ({player!.Architecture})");
                return 0;
            }

            var presenter = new MacOsDesktopPresenter();
            AppKit.Run("Chip's Challenge", () => MacOsGameSession.Start(player!, presenter), presenter.ShouldTerminate, terminateAfterLastWindow: false, editMenu: false);
            return 0;
        }

        if (args.Length > 0)
        {
            return _commandLine.Run(args);
        }

        MacOsTranslationWindow? window = null;
        AppKit.Run("ChipShift64", () => window = new MacOsTranslationWindow(), () => window?.ShouldTerminate() ?? true, terminateAfterLastWindow: true, editMenu: true);
        return 0;
    }
}
