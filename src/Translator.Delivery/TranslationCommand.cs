namespace Translator.Delivery;

public static class TranslationCommand
{
    public const string Usage = "ChipShift64 translate --input <CHIPS.EXE> [--output <CHIPS64.EXE|CHIPS.app>] [--target windows|macos]";

    /// <summary>The usage line for a translator that also offers <paramref name="service"/>'s registered targets.</summary>
    public static string UsageFor(TranslationService service) => string.Join(Environment.NewLine, service.Targets
        .Select(t => $"       --target {t.Name} creates a {t.DisplayName} (default output {t.DefaultOutputName})")
        .Prepend(Usage));

    public static Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken token = default) => RunAsync(new TranslationService(), args, output, error, token);

    public static async Task<int> RunAsync(TranslationService service, string[] args, TextWriter output, TextWriter error, CancellationToken token = default)
    {
        string usage = UsageFor(service);
        try
        {
            if (args.Length == 1 && args[0] is "--help" or "-h")
            {
                await output.WriteLineAsync(usage);
                return 0;
            }

            if (args.Length == 0 || args[0] != "translate")
            {
                throw new ArgumentException(usage);
            }

            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 1; i < args.Length; i += 2)
            {
                if (args[i] is not ("--input" or "--output" or "--target") || i + 1 >= args.Length || !options.TryAdd(args[i], args[i + 1]))
                {
                    throw new ArgumentException(usage);
                }
            }

            if (!options.TryGetValue("--input", out string? input))
            {
                throw new ArgumentException(usage);
            }

            TranslationTarget target = options.GetValueOrDefault("--target")?.ToLowerInvariant() switch
            {
                null => OperatingSystem.IsMacOS() ? TranslationTarget.MacOsCurrentArchitecture : TranslationTarget.WindowsAmd64,
                "macos" => TranslationTarget.MacOsCurrentArchitecture,
                "windows" => TranslationTarget.WindowsAmd64,
                string name => service.Targets.FirstOrDefault(t => t.Name == name)?.Target ?? throw new ArgumentException(usage)
            };
            var progress = new TextProgress(output);
            var result = await service.TranslateAsync(new(input, options.GetValueOrDefault("--output"), target), progress, token);
            await output.WriteLineAsync($"Created {result.Output}");
            if (target is TranslationTarget.WindowsAmd64 or TranslationTarget.MacOsCurrentArchitecture)
            {
                await output.WriteLineAsync("Launch the application directly.");
            }
            return 0;
        }
        catch (OperationCanceledException)
        {
            await error.WriteLineAsync("Translation cancelled. Existing files were preserved.");
            return 130;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        {
            await error.WriteLineAsync(e.Message);
            return 2;
        }
    }

    private sealed class TextProgress(TextWriter writer) : IProgress<TranslationProgress>
    {
        public void Report(TranslationProgress value) => writer.WriteLine(value.Message);
    }
}
