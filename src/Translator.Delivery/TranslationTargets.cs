using Translator.ChipsChallenge;
using Win16_Runtime;

namespace Translator.Delivery;

/// <summary>An output kind supplied outside Translator.Delivery (for example an N64 ROM). Built-in
/// targets (Windows, macOS) stay in <see cref="TranslationService"/>; additional targets are
/// registered by the host application through <see cref="TranslationService(ITranslationTargetBuilder[])"/>.</summary>
public interface ITranslationTargetBuilder
{
    TranslationTarget Target { get; }

    /// <summary>Command-line name accepted by <c>--target</c>.</summary>
    string Name { get; }

    /// <summary>Short user-facing description, e.g. "Nintendo 64 ROM".</summary>
    string DisplayName { get; }

    /// <summary>Output filename used beside the original when none is chosen, e.g. CHIPS.z64.</summary>
    string DefaultOutputName { get; }

    /// <summary>Builds and publishes the output. <paramref name="output"/> is a full path that does not exist
    /// yet, inside an existing folder, with the target's extension.</summary>
    TranslationResult Build(TranslationInputs inputs, string output, Action<string, string> report, CancellationToken token);
}

/// <summary>The validated original files every target starts from.</summary>
public sealed record TranslationInputs(string Input, string SourceDirectory, byte[] Original, byte[] Utility, IReadOnlyList<(string Name, byte[] Bytes)> Assets)
{
    /// <summary>Reads and validates CHIPS.EXE, WEP4UTIL.DLL and the required companion assets.</summary>
    public static TranslationInputs Load(string input)
    {
        input = Path.GetFullPath(input);
        string sourceDirectory = Path.GetDirectoryName(input)!;
        byte[] original = TranslationFiles.ReadRequired(input);
        SupportedChipsSource.Validate(original);
        byte[] utility = TranslationFiles.ReadRequired(Path.Combine(sourceDirectory, "WEP4UTIL.DLL"));
        Win16ExportContracts.VerifyWepImage(utility);
        var assets = TranslationService.RequiredAssets.Select(name => (Name: name, Bytes: TranslationFiles.ReadRequired(Path.Combine(sourceDirectory, name)))).ToArray();
        if (assets.Any(a => a.Bytes.Length == 0))
        {
            throw new InvalidDataException("A required game asset is empty. Restore the original companion files and retry.");
        }

        return new(input, sourceDirectory, original, utility, assets);
    }

    public byte[] Asset(string name) => Assets.First(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Bytes;
}

/// <summary>File rules shared by every target: nothing is ever replaced, and partial output is never published.</summary>
public static class TranslationFiles
{
    public static byte[] ReadRequired(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Required input is missing: {path}. Restore it beside the original CHIPS.EXE and retry.", path);
        }

        return File.ReadAllBytes(path);
    }

    /// <summary>Checks that <paramref name="output"/> is new, has <paramref name="extension"/>, and is in an existing folder.</summary>
    public static void RequireNewOutput(string output, string extension)
    {
        if (!Path.GetExtension(output).Equals(extension, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Choose an output filename ending in {extension}.");
        }

        if (File.Exists(output) || Directory.Exists(output))
        {
            throw new IOException($"Output already exists: {output}. Choose another filename or move it yourself before retrying. Nothing was replaced.");
        }

        string directory = Path.GetDirectoryName(output)!;
        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException($"Output folder does not exist: {directory}. Choose an existing writable folder.");
        }
    }

    public static void CheckSpace(string directory, long required)
    {
        long available = new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace;
        if (available < required)
        {
            throw new IOException($"Not enough free space in {directory}. Free at least {required / (1024 * 1024) + 1} MiB and retry.");
        }
    }

    /// <summary>Writes <paramref name="bytes"/> to a private staging file beside <paramref name="output"/>, flushes it,
    /// then moves it into place without overwriting. The staging file is removed on any failure.</summary>
    public static void PublishNew(string output, byte[] bytes, CancellationToken token)
    {
        string directory = Path.GetDirectoryName(output)!;
        CheckSpace(directory, bytes.LongLength + 1024 * 1024);
        string temporary = Path.Combine(directory, ".chipshift64-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }

            token.ThrowIfCancellationRequested();
            File.Move(temporary, output, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
