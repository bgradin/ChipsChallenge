using Translator.Delivery;

namespace ChipShift64;

/// <summary>A platform's translator application. Each platform project (ChipShift64.Windows,
/// ChipShift64.Mac, ...) supplies one host and its own entry point; everything shared lives here.</summary>
public interface ITranslatorHost
{
    int Run(string[] args);
}

/// <summary>Runs the shared <see cref="TranslationCommand"/> on the console, with Ctrl+C cancellation.</summary>
public sealed class CommandLineTranslatorHost(bool showHelpWhenEmpty) : ITranslatorHost
{
    public int Run(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            string[] command = showHelpWhenEmpty && args.Length == 0 ? ["--help"] : args;
            return TranslationCommand.RunAsync(TranslationTargets.CreateService(), command, Console.Out, Console.Error, cancellation.Token).GetAwaiter().GetResult();
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }
}
