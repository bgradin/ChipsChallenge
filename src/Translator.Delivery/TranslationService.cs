using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Translator.ChipsChallenge;
using Translator.Linker;
using Win16_Runtime;

namespace Translator.Delivery;

public enum TranslationTarget
{
    WindowsAmd64,
    MacOsCurrentArchitecture,
    /// <summary>A Nintendo 64 ROM; supplied by a registered <see cref="ITranslationTargetBuilder"/>.</summary>
    N64Rom
}

public sealed record TranslationRequest(string Input, string? Output = null, TranslationTarget Target = TranslationTarget.WindowsAmd64);
public sealed record TranslationProgress(string Stage, string Message);
public sealed record TranslationResult(string Output, string Sha256, IReadOnlyList<string> CopiedAssets);
/// <summary>Shared user-facing workflow. No file is replaced, and no game state is supplied.</summary>
public sealed class TranslationService(params ITranslationTargetBuilder[] targets)
{
    /// <summary>Additional targets registered by the host application.</summary>
    public IReadOnlyList<ITranslationTargetBuilder> Targets { get; } = Array.AsReadOnly(targets);

    // Original external filenames, not replacement content or game rules.
    public static IReadOnlyList<string> RequiredAssets { get; } = Array.AsReadOnly(new[] { "CHIPS.DAT", "BLIP2.WAV", "BUMMER.WAV", "CLICK3.WAV", "DITTY1.WAV", "DOOR.WAV", "OOF3.WAV", "POP2.WAV", "STRIKE.WAV", "TELEPORT.WAV", "WATER2.WAV", "CHIP01.MID", "CHIP02.MID" });

    public Task<TranslationResult> TranslateAsync(TranslationRequest request, IProgress<TranslationProgress>? progress = null, CancellationToken cancellationToken = default) => Task.Run(() => Translate(request, progress, cancellationToken), cancellationToken);

    private TranslationResult Translate(TranslationRequest request, IProgress<TranslationProgress>? progress, CancellationToken token)
    {
        void Report(string stage, string message)
        {
            progress?.Report(new(stage, message));
            token.ThrowIfCancellationRequested();
        }

        if (request.Target == TranslationTarget.MacOsCurrentArchitecture)
        {
            return TranslateMacOs(request, Report, token);
        }

        if (request.Target != TranslationTarget.WindowsAmd64)
        {
            var builder = Targets.FirstOrDefault(t => t.Target == request.Target) ?? throw new NotSupportedException($"The {request.Target} target is not available in this translator.");
            Report("Validating", "Checking the original executable and required companion files…");
            var inputs = TranslationInputs.Load(request.Input);
            string target = Path.GetFullPath(request.Output ?? Path.Combine(inputs.SourceDirectory, builder.DefaultOutputName));
            TranslationFiles.RequireNewOutput(target, Path.GetExtension(builder.DefaultOutputName));
            return builder.Build(inputs, target, Report, token);
        }

        Report("Validating", "Checking the original executable and required companion files…");
        string input = Path.GetFullPath(request.Input);
        string sourceDirectory = Path.GetDirectoryName(input)!;
        string output = Path.GetFullPath(request.Output ?? Path.Combine(sourceDirectory, "CHIPS64.EXE"));
        string outputDirectory = Path.GetDirectoryName(output)!;
        if (!Path.GetExtension(output).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Choose an output filename ending in .exe.");
        }

        if (File.Exists(output) || Directory.Exists(output))
        {
            throw new IOException($"Output already exists: {output}. Choose another filename or move it yourself before retrying. Nothing was replaced.");
        }

        if (!Directory.Exists(outputDirectory))
        {
            throw new DirectoryNotFoundException($"Output folder does not exist: {outputDirectory}. Choose an existing writable folder.");
        }

        byte[] original = ReadRequired(input);
        SupportedChipsSource.Validate(original);
        byte[] utility = ReadRequired(Path.Combine(sourceDirectory, "WEP4UTIL.DLL"));
        Win16ExportContracts.VerifyWepImage(utility);
        var assets = RequiredAssets.Select(name => (Name: name, Bytes: ReadRequired(Path.Combine(sourceDirectory, name)))).ToArray();
        if (assets.Any(a => a.Bytes.Length == 0))
        {
            throw new InvalidDataException("A required game asset is empty. Restore the original companion files and retry.");
        }

        // DAT and saves are user data. Require presence/readability, not the pristine DAT hash.
        var help = HelpFileConversion.Plan(original, utility, input, output);
        var outputAssets = assets.Concat(help.Select(a => (Name: a.RelativePath, a.Bytes)));
        var copies = new List<(string Destination, byte[] Bytes)>();
        foreach (var asset in outputAssets)
        {
            string destination = Path.Combine(outputDirectory, asset.Name);
            for (string? parent = Path.GetDirectoryName(destination); parent is not null && !parent.Equals(outputDirectory, StringComparison.OrdinalIgnoreCase); parent = Path.GetDirectoryName(parent))
            {
                if (Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new NotSupportedException("Output help folders must not traverse symbolic links: " + asset.Name);
                }
            }

            if (File.Exists(destination))
            {
                if (!File.ReadAllBytes(destination).AsSpan().SequenceEqual(asset.Bytes))
                {
                    throw new IOException($"Companion file differs in the output folder: {destination}. Choose another folder; existing files and saves will not be replaced.");
                }
            }
            else if (Directory.Exists(destination))
            {
                throw new IOException($"A folder occupies the required companion filename: {destination}.");
            }
            else
            {
                copies.Add((destination, asset.Bytes));
            }
        }

        if (outputAssets.Any(asset => Path.GetFileName(output).Equals(asset.Name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("The output must not use a companion filename.");
        }

        long companionBytes = copies.Sum(a => (long)a.Bytes.Length);
        CheckSpace(outputDirectory, companionBytes + 64L * 1024 * 1024);
        var staged = new List<(string Temporary, string Destination)>();
        var published = new List<string>();
        var createdDirectories = new List<string>();
        try
        {
            // Probe real directory write permissions before expensive translation. This file is
            // also the eventual staging file; CreateNew never truncates a pre-existing file.
            string temporary = Path.Combine(outputDirectory, ".chips64-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }

            staged.Add((temporary, output));
            Report("Translating", "Translating the original application. Cancellation will discard the result…");
            var compilation = NeProductionCompiler.Compile(original, new(output, utility, true, true));
            token.ThrowIfCancellationRequested();
            byte[] executable = compilation.Executable ?? throw new InvalidDataException("Translation did not produce an executable.");
            Report("ValidatingOutput", "Checking the native executable before publishing…");
            ValidateExecutable(executable);
            string hash = Convert.ToHexString(SHA256.HashData(executable)).ToLowerInvariant();
            if (hash != compilation.Manifest.Package?.ExecutableSha256 || compilation.Manifest.Package.Resources.Count == 0)
            {
                throw new InvalidDataException("Generated executable identity did not match the translation result.");
            }

            CheckSpace(outputDirectory, companionBytes + executable.LongLength + 1024 * 1024);
            WriteStaged(temporary, executable);
            foreach (var copy in copies)
            {
                token.ThrowIfCancellationRequested();
                string assetTemporary = Path.Combine(outputDirectory, ".chips64-" + Guid.NewGuid().ToString("N") + ".tmp");
                // Register only after exclusive creation, so cleanup never deletes somebody else's file.
                using (new FileStream(assetTemporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                }

                staged.Add((assetTemporary, copy.Destination));
                WriteStaged(assetTemporary, copy.Bytes);
            }

            Report("Publishing", "Publishing the validated executable and companion files…");
            // Assets first, executable last. A race creating any destination fails without replacement.
            foreach (var item in staged.Skip(1).Concat(staged.Take(1)))
            {
                token.ThrowIfCancellationRequested();
                string parent = Path.GetDirectoryName(item.Destination)!;
                var missing = new Stack<string>();
                for (string? directory = parent; directory is not null && !Directory.Exists(directory); directory = Path.GetDirectoryName(directory))
                {
                    missing.Push(directory);
                }

                while (missing.TryPop(out string? directory))
                {
                    Directory.CreateDirectory(directory);
                    createdDirectories.Add(directory);
                }

                File.Move(item.Temporary, item.Destination, overwrite: false);
                published.Add(item.Destination);
            }

            // Publication is complete: cancellation arriving now must not report a cancelled result.
            return new(output, hash, copies.Select(a => a.Destination).ToArray());
        }
        catch
        {
            foreach (string path in published.AsEnumerable().Reverse())
            {
                File.Delete(path);
            }

            foreach (string directory in createdDirectories.AsEnumerable().Reverse())
            {
                try
                {
                    Directory.Delete(directory, recursive: false);
                }
                catch (IOException)
                { /* Another writer owns content now. */
                }
            }

            throw;
        }
        finally
        {
            foreach (var item in staged)
            {
                if (File.Exists(item.Temporary))
                {
                    File.Delete(item.Temporary);
                }
            }
        }
    }

    private static TranslationResult TranslateMacOs(TranslationRequest request, Action<string, string> report, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture is not (Architecture.Arm64 or Architecture.X64))
        {
            throw new PlatformNotSupportedException("The macOS target requires an arm64 or x64 macOS translator.");
        }

        report("Validating", "Checking the original executable, companion files, and native macOS host…");
        string input = Path.GetFullPath(request.Input);
        string sourceDirectory = Path.GetDirectoryName(input)!;
        string output = Path.GetFullPath(request.Output ?? Path.Combine(sourceDirectory, "CHIPS.app"));
        string outputDirectory = Path.GetDirectoryName(output)!;
        if (!output.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Choose an output application name ending in .app.");
        }

        if (File.Exists(output) || Directory.Exists(output))
        {
            throw new IOException($"Output already exists: {output}. Choose another name or move it before retrying. Nothing was replaced.");
        }

        if (!Directory.Exists(outputDirectory))
        {
            throw new DirectoryNotFoundException($"Output folder does not exist: {outputDirectory}.");
        }

        byte[] original = ReadRequired(input);
        SupportedChipsSource.Validate(original);
        byte[] utility = ReadRequired(Path.Combine(sourceDirectory, "WEP4UTIL.DLL"));
        Win16ExportContracts.VerifyWepImage(utility);
        var assets = RequiredAssets.Select(name => (Name: name, Bytes: ReadRequired(Path.Combine(sourceDirectory, name)))).ToArray();
        if (assets.Any(a => a.Bytes.Length == 0))
        {
            throw new InvalidDataException("A required game asset is empty. Restore the original companion files and retry.");
        }

        string host = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the running macOS translator executable.");
        ValidateMacOsExecutable(File.ReadAllBytes(host), RuntimeInformation.ProcessArchitecture);
        // A development apphost needs its adjacent managed DLLs. Delivery translators are
        // single-file, allowing the generated application to remain a single executable too.
        if (File.Exists(Path.ChangeExtension(host, ".dll")))
        {
            throw new InvalidOperationException("macOS applications must be created by the published single-file translator (run build-macos.sh first).");
        }

        string stage = Path.Combine(outputDirectory, ".chipshift64-" + Guid.NewGuid().ToString("N") + ".app");
        try
        {
            report("Translating", $"Building a native {RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()} macOS application…");
            string contents = Path.Combine(stage, "Contents");
            string macos = Path.Combine(contents, "MacOS");
            string resources = Path.Combine(contents, "Resources");
            string game = Path.Combine(resources, "Game");
            Directory.CreateDirectory(macos);
            Directory.CreateDirectory(game);

            string bundledHost = Path.Combine(macos, "ChipShift64");
            File.Copy(host, bundledHost, overwrite: false);
            File.SetUnixFileMode(bundledHost, File.GetUnixFileMode(host) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            File.WriteAllBytes(Path.Combine(game, "CHIPS.EXE"), original);
            File.WriteAllBytes(Path.Combine(game, "WEP4UTIL.bin"), utility);
            foreach (var asset in assets)
            {
                token.ThrowIfCancellationRequested();
                File.WriteAllBytes(Path.Combine(game, asset.Name), asset.Bytes);
            }

            var help = HelpFileConversion.Plan(original, utility, input, Path.Combine(game, "CHIPS64.EXE"));
            foreach (var asset in help)
            {
                string destination = Path.Combine(game, asset.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.WriteAllBytes(destination, asset.Bytes);
                if (Path.GetExtension(asset.RelativePath).Equals(".HLP", StringComparison.OrdinalIgnoreCase))
                {
                    // macOS has no HTML Help viewer: the same conversion is published as a static site.
                    string site = Path.ChangeExtension(destination, ".help");
                    foreach (var (name, bytes) in SupportedChipsHelp.ConvertToSite(asset.Bytes))
                    {
                        string page = Path.Combine(site, name.Replace('/', Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(Path.GetDirectoryName(page)!);
                        File.WriteAllBytes(page, bytes);
                    }
                }
            }

            // Static translation: original code becomes IL that the player's .NET runtime compiles
            // to native arm64 or x64 code. The manifest binds it to this exact executable.
            token.ThrowIfCancellationRequested();
            var program = NeManagedProgramPackage.Build(original);
            File.WriteAllBytes(Path.Combine(game, "CHIPS.program"), program.Assembly);
            File.WriteAllBytes(Path.Combine(game, "CHIPS.program.json"), program.Manifest);
            program.Load(original);

            MacOsEmbeddedResources.Write(resources, original, utility, token);

            File.WriteAllText(Path.Combine(resources, "ChipShift64.player.json"), JsonSerializer.Serialize(new
            {
                Format = "ChipShift64.MacPlayer/1",
                Architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                GameDirectory = "Game",
                UtilityResource = "WEP4UTIL.bin"
            }));
            File.WriteAllText(Path.Combine(contents, "Info.plist"), MacOsInfoPlist());
            token.ThrowIfCancellationRequested();
            report("ValidatingOutput", "Checking the native macOS application before publishing…");
            byte[] executable = File.ReadAllBytes(bundledHost);
            ValidateMacOsExecutable(executable, RuntimeInformation.ProcessArchitecture);
            if (Directory.EnumerateFiles(stage, "*.dll", SearchOption.AllDirectories).Any())
            {
                throw new InvalidDataException("Generated macOS application contains loose managed libraries.");
            }

            string hash = Convert.ToHexString(SHA256.HashData(executable)).ToLowerInvariant();
            report("Publishing", "Publishing the validated macOS application…");
            Directory.Move(stage, output);
            return new(output, hash, assets.Select(a => Path.Combine(output, "Contents", "Resources", "Game", a.Name)).ToArray());
        }
        catch
        {
            if (Directory.Exists(stage))
            {
                Directory.Delete(stage, recursive: true);
            }

            throw;
        }
    }

    private static string MacOsInfoPlist() => """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "https://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0"><dict>
          <key>CFBundleExecutable</key><string>ChipShift64</string>
          <key>CFBundleIdentifier</key><string>com.chipshift64.player</string>
          <key>CFBundleName</key><string>ChipShift64</string>
          <key>CFBundleDisplayName</key><string>Chip's Challenge</string>
          <key>CFBundlePackageType</key><string>APPL</string>
          <key>CFBundleIconFile</key><string>CHIPS.icns</string>
          <key>NSHighResolutionCapable</key><true/>
        </dict></plist>
        """;

    public static void ValidateMacOsExecutable(byte[] executable, Architecture expectedArchitecture)
    {
        if (executable.Length < 8)
        {
            throw new InvalidDataException("Output has no Mach-O header.");
        }

        uint magic = BitConverter.ToUInt32(executable, 0);
        bool littleEndian = magic is 0xfeedfacf or 0xfeedface;
        if (!littleEndian)
        {
            throw new InvalidDataException("Output is not a thin native Mach-O executable.");
        }

        uint cpu = BitConverter.ToUInt32(executable, 4);
        uint expected = expectedArchitecture switch
        {
            Architecture.Arm64 => 0x0100000c,
            Architecture.X64 => 0x01000007,
            _ => throw new PlatformNotSupportedException("Only arm64 and x64 macOS applications are supported.")
        };
        if (cpu != expected)
        {
            throw new InvalidDataException($"Mach-O architecture 0x{cpu:x8} does not match translator architecture {expectedArchitecture}.");
        }
    }

    private static byte[] ReadRequired(string path) => TranslationFiles.ReadRequired(path);

    private static void WriteStaged(string path, byte[] bytes)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }

    private static void CheckSpace(string directory, long required) => TranslationFiles.CheckSpace(directory, required);

    public static void ValidateExecutable(byte[] executable)
    {
        using var pe = new PEReader(new MemoryStream(executable, writable: false));
        var h = pe.PEHeaders;
        var image = h.PEHeader ?? throw new InvalidDataException("Output has no PE header.");
        if (h.CoffHeader.Machine != Machine.Amd64 || image.Magic != PEMagic.PE32Plus || image.Subsystem != Subsystem.WindowsGui || image.CorHeaderTableDirectory.Size != 0 || image.ImportTableDirectory.Size == 0 || image.ExceptionTableDirectory.Size == 0 || image.BaseRelocationTableDirectory.Size == 0)
        {
            throw new InvalidDataException("Output is not the expected CLR-free native AMD64 GUI executable.");
        }

        foreach (var section in h.SectionHeaders)
        {
            if (section.PointerToRawData < 0 || section.SizeOfRawData < 0 || (long)section.PointerToRawData + section.SizeOfRawData > executable.LongLength || (section.SectionCharacteristics & (SectionCharacteristics.MemWrite | SectionCharacteristics.MemExecute)) == (SectionCharacteristics.MemWrite | SectionCharacteristics.MemExecute))
            {
                throw new InvalidDataException("Output contains invalid or writable executable sections.");
            }
        }

        if (!h.SectionHeaders.Any(s => image.AddressOfEntryPoint >= s.VirtualAddress && image.AddressOfEntryPoint < (long)s.VirtualAddress + s.VirtualSize && (s.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0))
        {
            throw new InvalidDataException("Output entry point is outside executable code.");
        }
    }
}
