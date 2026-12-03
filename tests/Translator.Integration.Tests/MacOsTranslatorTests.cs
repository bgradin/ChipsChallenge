using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Translator.Delivery;
using Xunit;

namespace Translator.Integration.Tests;

public sealed class MacOsFactAttribute : FactAttribute
{
    public MacOsFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip = "Requires macOS.";
        }
    }
}

public sealed class MacOsSuppliedNeFactAttribute : FactAttribute
{
    public MacOsSuppliedNeFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip = "Requires macOS.";
        }
        else if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CHIPS_NE_INPUT")))
        {
            Skip = "Set CHIPS_NE_INPUT to the locally supplied original CHIPS.EXE and companion files.";
        }
    }
}

public sealed class MacOsTranslatorTests
{
    private static string TranslatorPath
    {
        get
        {
            string configuration = typeof(MacOsTranslatorTests).Assembly
                .GetCustomAttributes(typeof(System.Reflection.AssemblyConfigurationAttribute), false)
                .Cast<System.Reflection.AssemblyConfigurationAttribute>()
                .Single().Configuration;
            string architecture = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
            string published = Path.GetFullPath($"../../../../../bin/delivery/ChipShift64-osx-{architecture}/ChipShift64.app/Contents/MacOS/ChipShift64", AppContext.BaseDirectory);
            return File.Exists(published)
                ? published
                : Path.GetFullPath($"../../../../../src/ChipShift64.Mac/bin/{configuration}/net10.0/ChipShift64", AppContext.BaseDirectory);
        }
    }

    [MacOsFact]
    public void MacTranslatorIsAnExecutableMachOAndExposesTheSharedCommandLine()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        byte[] header = File.ReadAllBytes(TranslatorPath).Take(4).ToArray();
        Assert.Contains(Convert.ToHexString(header), new[] { "CFFAEDFE", "FEEDFACF", "CAFEBABE", "BEBAFECA" });
        Assert.NotEqual(UnixFileMode.None, File.GetUnixFileMode(TranslatorPath) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute));

        var help = Run("--help");
        Assert.Equal(0, help.Code);
        Assert.Contains(TranslationCommand.Usage, help.Output);
    }

    [MacOsSuppliedNeFact]
    public void MacTranslatorProducesAHostArchitectureApplicationWithoutLooseDlls()
    {
        string directory = Path.Combine(Path.GetTempPath(), "chips64-macos-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string suppliedInput = Environment.GetEnvironmentVariable("CHIPS_NE_INPUT")!;
            string suppliedDirectory = Path.GetDirectoryName(suppliedInput)!;
            foreach (string name in TranslationService.RequiredAssets.Concat(["CHIPS.EXE", "CHIPS.HLP", "WEP4UTIL.DLL"]))
            {
                File.Copy(Path.Combine(suppliedDirectory, name), Path.Combine(directory, name));
            }

            string output = Path.Combine(directory, "CHIPS.app");
            var result = Run("translate", "--input", Path.Combine(directory, "CHIPS.EXE"));
            Assert.True(result.Code == 0, result.Output);
            Assert.True(Directory.Exists(output));
            string executable = Path.Combine(output, "Contents", "MacOS", "ChipShift64");
            Assert.True(File.Exists(executable));
            TranslationService.ValidateMacOsExecutable(File.ReadAllBytes(executable), RuntimeInformation.ProcessArchitecture);
            Assert.True(File.Exists(Path.Combine(output, "Contents", "Info.plist")));
            Assert.True(File.Exists(Path.Combine(output, "Contents", "Resources", "ChipShift64.player.json")));
            Assert.True(File.Exists(Path.Combine(output, "Contents", "Resources", "Game", "CHIPS.EXE")));
            Assert.True(File.Exists(Path.Combine(output, "Contents", "Resources", "Game", "WEP4UTIL.bin")));
            // The statically translated program, bound to this executable, and browsable help.
            string game = Path.Combine(output, "Contents", "Resources", "Game");
            var package = new Translator.Linker.NeManagedProgramPackage(File.ReadAllBytes(Path.Combine(game, "CHIPS.program")), File.ReadAllBytes(Path.Combine(game, "CHIPS.program.json")));
            var (artifact, _) = package.Load(File.ReadAllBytes(Path.Combine(game, "CHIPS.EXE")));
            Assert.NotEmpty(artifact.Report.Entries);
            Assert.True(File.Exists(Path.Combine(game, "CHIPS.help", "index.html")));
            Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(game, "CHIPS.help", "html"), "*.htm"));
            Assert.True(File.Exists(Path.Combine(output, "Contents", "Resources", "CHIPS.ico")));
            Assert.True(File.Exists(Path.Combine(output, "Contents", "Resources", "CHIPS.icns")));
            Assert.True(File.Exists(Path.Combine(output, "Contents", "Resources", "Embedded", "manifest.json")));
            Assert.Equal(20, Directory.EnumerateFiles(Path.Combine(output, "Contents", "Resources", "Embedded", "CHIPS"), "*.bin").Count());
            Assert.Contains("<string>CHIPS.icns</string>", File.ReadAllText(Path.Combine(output, "Contents", "Info.plist")));
            Assert.Empty(Directory.EnumerateFiles(output, "*.dll", SearchOption.AllDirectories));

            var player = RunExecutable(executable, "--player-info");
            Assert.Equal(0, player.Code);
            Assert.Contains(RuntimeInformation.ProcessArchitecture.ToString(), player.Output, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            NeApplicationTests.DeleteProcessDirectory(directory);
        }
    }

    private static (int Code, string Output) Run(params string[] arguments)
        => RunExecutable(TranslatorPath, arguments);

    private static (int Code, string Output) RunExecutable(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("macOS translator timed out.");
        }

        Task.WaitAll(stdout, stderr);
        return (process.ExitCode, stdout.Result + stderr.Result);
    }
}
