using System.Runtime.InteropServices;

namespace ChipShift64.Windows;

internal sealed class WindowsTranslatorHost : ITranslatorHost
{
    public int Run(string[] args)
    {
        if (args.Length > 0)
        {
            // Interactive launches need the parent's console; redirected handles are inherited.
            AttachConsole(unchecked((uint)-1));
            return new CommandLineTranslatorHost(showHelpWhenEmpty: false).Run(args);
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new TranslationForm());
        return 0;
    }

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(uint processId);
}
