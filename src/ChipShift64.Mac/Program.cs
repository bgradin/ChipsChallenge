namespace ChipShift64.Mac;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsMacOS())
        {
            Console.Error.WriteLine("This ChipShift64 build runs on macOS.");
            return 2;
        }

        return new MacOsTranslatorHost().Run(args);
    }
}
