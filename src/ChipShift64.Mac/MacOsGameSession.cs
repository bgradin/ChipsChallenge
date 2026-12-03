using ChipShift64.Mac.Native;
using Translator.Linker;
using Win16_Desktop;
using Win16_Runtime;

namespace ChipShift64.Mac;

/// <summary>Runs the translated program on its own thread against the portable Win32 desktop,
/// presented through native windows, Core Text and macOS audio.</summary>
internal sealed class MacOsGameSession
{
    public const string ProgramFile = "CHIPS.program";
    public const string ManifestFile = "CHIPS.program.json";

    private readonly MacOsPlayerBundle _bundle;
    private readonly MacOsDesktopPresenter _presenter;
    private readonly Win32Desktop _desktop;
    private readonly DesktopMultimedia _multimedia;
    private readonly string _dataDirectory;

    private MacOsGameSession(MacOsPlayerBundle bundle, MacOsDesktopPresenter presenter)
    {
        _bundle = bundle;
        _dataDirectory = PrepareDataDirectory(bundle);
        _presenter = presenter;
        var (width, height) = MacOsDesktopPresenter.ScreenSize();
        _desktop = new Win32Desktop(_presenter, width, height, new CoreTextFonts())
        {
            HelpDirectory = bundle.GameDirectory
        };
        _presenter.Desktop = _desktop;
        _multimedia = new DesktopMultimedia(MacAudio.IsSupported
            ? new MacAudio()
            : new SilentAudio(), _desktop);
    }

    /// <summary>Starts the program on its own thread. Call on the main thread once AppKit runs.</summary>
    public static void Start(MacOsPlayerBundle bundle, MacOsDesktopPresenter presenter)
    {
        MacOsGameSession session;
        try
        {
            session = new MacOsGameSession(bundle, presenter);
        }
        catch (Exception error)
        {
            MacOsDesktopPresenter.Fail("Chip's Challenge could not start", error.Message);
            return;
        }

        var thread = new Thread(session.Run, 256 * 1024 * 1024)
        {
            Name = "Win16 task",
            IsBackground = true
        };
        thread.Start();
    }

    private void Run()
    {
        int code = 0;
        try
        {
            string game = _bundle.GameDirectory;
            byte[] executable = File.ReadAllBytes(Path.Combine(game, "CHIPS.EXE"));
            byte[] utility = File.ReadAllBytes(Path.Combine(game, "WEP4UTIL.bin"));
            var package = new NeManagedProgramPackage(File.ReadAllBytes(Path.Combine(game, ProgramFile)), File.ReadAllBytes(Path.Combine(game, ManifestFile)));
            var (artifact, managed) = package.Load(executable);
            using var program = new NeWholeProgramControlProgram(executable, maximumTransfers: long.MaxValue, initializeKernelServices: true, workingDirectory: _dataDirectory, guiBackend: _desktop, taskServicesOptions: new(utility, Path.Combine(_dataDirectory, "CHIPS.EXE"), _multimedia, _dataDirectory), artifact: artifact, managedCode: managed);
            var state = program.InitialState;
            try
            {
                program.EnterStartup(ref state);
            }
            catch (Exception error) when (error.GetBaseException() is Win16TaskExitException exit)
            {
                code = exit.ExitCode;
            }
        }
        catch (Exception error)
        {
            code = 1;
            _presenter.ShowError("Chip's Challenge stopped unexpectedly", (error.GetBaseException().Message + "\n\n" + error).Trim());
        }
        finally
        {
            try
            {
                _multimedia.Dispose();
            }
            catch
            {
                // Audio teardown must never keep the player open.
            }

            _presenter.Exited(code);
        }
    }

    /// <summary>The bundle is read-only once installed; the task's working and Windows
    /// directory (profile, saves) lives in Application Support.</summary>
    private static string PrepareDataDirectory(MacOsPlayerBundle bundle)
    {
        string support = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support");

        string directory = Path.Combine(support, "ChipShift64", "Chips");
        Directory.CreateDirectory(directory);
        foreach (string file in Directory.EnumerateFiles(bundle.GameDirectory))
        {
            string name = Path.GetFileName(file);
            string extension = Path.GetExtension(name).ToUpperInvariant();
            if (extension is ".EXE" or ".BIN" or ".PROGRAM" or ".JSON")
            {
                continue;
            }

            string destination = Path.Combine(directory, name);
            if (!File.Exists(destination) || extension != ".DAT" && new FileInfo(destination).Length != new FileInfo(file).Length)
            {
                File.Copy(file, destination, overwrite: true);
            }
        }

        return directory;
    }
}
