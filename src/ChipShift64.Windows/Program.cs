namespace ChipShift64.Windows;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args) => new WindowsTranslatorHost().Run(args);
}
