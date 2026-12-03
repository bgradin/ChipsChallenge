using System.Collections.Concurrent;
using Translator.Linker;
using Win16_Desktop;
using Win16_Runtime;
using Xunit;
using Xunit.Abstractions;

namespace Translator.Integration.Tests;

/// <summary>Plays the original program, statically translated to IL, against the portable Win32
/// desktop used by the macOS player: windows, painting, menus, dialogs, input and shutdown.</summary>
[Collection("Native modal desktop")]
public sealed class PortableDesktopGameTests(ITestOutputHelper output)
{
    private sealed class Presenter : IDesktopPresenter
    {
        public readonly ConcurrentDictionary<nint, DesktopWindowInfo> Windows = new();
        public readonly ConcurrentQueue<string> Titles = new();
        public readonly ConcurrentDictionary<nint, uint[]> Frames = new();
        public volatile IReadOnlyList<DesktopMenuItem>? Menu;
        public nint Main;
        public int Exits;

        public void WindowCreated(DesktopWindowInfo window)
        {
            Windows[window.Handle] = window;
            Titles.Enqueue(window.Title);
            if (window.Owner == 0 && Main == 0)
            {
                Main = window.Handle;
            }
        }

        public void WindowChanged(DesktopWindowInfo window) => Windows[window.Handle] = window;

        public void WindowDestroyed(nint handle) => Windows.TryRemove(handle, out _);

        public void MenuChanged(nint handle, IReadOnlyList<DesktopMenuItem>? menu) => Menu = menu;

        public void Present(nint handle, int width, int height, uint[] pixels) => Frames[handle] = pixels;

        public readonly ConcurrentQueue<string> Messages = new();

        public int MessageBox(nint owner, string text, string caption, uint style)
        {
            Messages.Enqueue(caption + ": " + text);
            return 1;
        }

        public void OpenHelp(string path, string? topic)
        {
        }

        public void Beep(uint type)
        {
        }

        public void Exited(int code) => Exits++;

        public nint Dialog => Windows.Values.Where(w => w.Dialog && w.Visible).Select(w => w.Handle).LastOrDefault();
    }

    private static bool WaitFor(Func<bool> condition, int milliseconds = 15000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            Thread.Sleep(20);
        }

        return condition();
    }

    [SuppliedNeFact]
    public void TranslatedProgramPlaysOnThePortableDesktop()
    {
        string source = Environment.GetEnvironmentVariable("CHIPS_NE_INPUT")!, folder = Path.GetDirectoryName(source)!;
        string directory = Path.Combine(Path.GetTempPath(), "portable-desktop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            foreach (string file in Directory.EnumerateFiles(folder).Where(p => Path.GetExtension(p).ToUpperInvariant() is ".DAT" or ".WAV" or ".MID"))
            {
                File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
            }

            byte[] executable = File.ReadAllBytes(source);
            var package = NeManagedProgramPackage.Build(executable);
            var (artifact, code) = package.Load(executable);
            var presenter = new Presenter();
            var desktop = new Win32Desktop(presenter)
            {
                Strict = true
            };
            var multimedia = new DesktopMultimedia(new SilentAudio(), desktop);
            Exception? failure = null;
            ushort exitCode = 0xFFFF;
            var thread = new Thread(() =>
            {
                try
                {
                    using var program = new NeWholeProgramControlProgram(executable, maximumTransfers: long.MaxValue, initializeKernelServices: true, workingDirectory: directory, guiBackend: desktop, taskServicesOptions: new(File.ReadAllBytes(Path.Combine(folder, "WEP4UTIL.DLL")), Path.Combine(directory, "CHIPS.EXE"), multimedia, directory), artifact: artifact, managedCode: code);
                    var state = program.InitialState;
                    try
                    {
                        program.EnterStartup(ref state);
                    }
                    catch (Exception error) when (error.GetBaseException() is Win16TaskExitException exit)
                    {
                        exitCode = exit.ExitCode;
                    }
                }
                catch (Exception error)
                {
                    failure = error;
                }
            }, 256 * 1024 * 1024);
            thread.Start();
            try
            {
                Play(presenter, desktop, thread);
            }
            finally
            {
                // The desktop's Skia objects may only be released once the program has stopped
                // drawing; a failed assertion must not dispose them under the running task.
                if (thread.IsAlive)
                {
                    desktop.PostClose(presenter.Main);
                }

                if (thread.Join(30000))
                {
                    multimedia.Dispose();
                    desktop.Dispose();
                }
            }

            output.WriteLine("Windows: " + string.Join(", ", presenter.Titles));
            Assert.Null(failure);
            Assert.Equal(0, exitCode);
            Assert.Empty(presenter.Windows);
            string profile = File.ReadAllText(Path.Combine(directory, "entpack.ini"));
            Assert.Contains("Current Level=2", profile);
        }
        finally
        {
            NeApplicationTests.DeleteProcessDirectory(directory);
        }
    }

    private static void Play(Presenter presenter, Win32Desktop desktop, Thread thread)
    {
        Assert.True(WaitFor(() => presenter.Main != 0 && presenter.Frames.ContainsKey(presenter.Main)), "The main window never painted.");
        Assert.True(WaitFor(() => presenter.Menu is { Count: 4 }), "The menu bar was not published.");
        Assert.Equal(["Game", "Options", "Level", "Help"], presenter.Menu!.Select(m => m.Text.Replace("&", "")));
        nint main = presenter.Main;
        var info = presenter.Windows[main];
        Assert.StartsWith("Chip's Challenge", info.Title);
        Assert.True(info.Visible);
        Assert.True(WaitFor(() => presenter.Frames[main].Distinct().Count() > 8), "The board was not drawn.");

        // Move, then use Level > Go To with level 2's password.
        desktop.PostKey(main, 0x27, true, false);
        desktop.PostKey(main, 0x27, false, false);
        desktop.PostCommand(main, 119);
        Assert.True(WaitFor(() => presenter.Dialog != 0), "Go To dialog did not open.");
        nint dialog = presenter.Dialog;
        Assert.True(WaitFor(() => presenter.Frames.ContainsKey(dialog)), "The dialog never painted.");
        Assert.Equal("Go To Level", presenter.Windows[dialog].Title);
        Assert.False(presenter.Windows[main].Enabled);
        foreach (int key in new[] { 0x09, 'J', 'X', 'M', 'J', 0x0D })
        {
            desktop.PostKey(dialog, key, true, false);
            desktop.PostKey(dialog, key, false, false);
        }

        Assert.True(WaitFor(() => !presenter.Windows.ContainsKey(dialog)), "Go To dialog did not close. Messages: " + string.Join(" | ", presenter.Messages) + " Windows: " + string.Join(", ", presenter.Windows.Values.Select(w => w.Title + (w.Visible ? "" : "(hidden)"))));
        Assert.True(WaitFor(() => presenter.Windows[main].Enabled));

        // Help > About (WEP4UTIL) and Game > Best Times, closed with Enter and Escape.
        desktop.PostCommand(main, 100);
        Assert.True(WaitFor(() => presenter.Dialog != 0), "About dialog did not open.");
        nint about = presenter.Dialog;
        Assert.True(WaitFor(() => presenter.Frames.ContainsKey(about)), "The dialog never painted.");
        desktop.PostKey(about, 0x0D, true, false);
        desktop.PostKey(about, 0x0D, false, false);
        Assert.True(WaitFor(() => !presenter.Windows.ContainsKey(about)));
        desktop.PostCommand(main, 115);
        Assert.True(WaitFor(() => presenter.Dialog != 0), "Best Times dialog did not open.");
        nint best = presenter.Dialog;
        Assert.True(WaitFor(() => presenter.Frames.ContainsKey(best)), "The dialog never painted.");
        Assert.Equal("Best Times", presenter.Windows[best].Title);
        desktop.PostKey(best, 0x1B, true, false);
        desktop.PostKey(best, 0x1B, false, false);
        Assert.True(WaitFor(() => !presenter.Windows.ContainsKey(best)));

        // Close as the window's close box does: the program shuts itself down.
        desktop.PostClose(main);
        Assert.True(thread.Join(30000), "The program did not exit.");
    }

    /// <summary>A host font whose glyphs are solid 4x8 blocks on the baseline.</summary>
    private sealed class BlockFonts : IFontRasterizer
    {
        public IFontFace Create(FontFamilyKind family, float pixelSize, bool bold, bool italic) => new Face();

        private sealed class Face : IFontFace
        {
            public float Ascent => 8;
            public float Descent => 2;
            public float Measure(ReadOnlySpan<char> text) => text.Length * 5;

            public void Render(ReadOnlySpan<char> text, Span<byte> coverage, int width, int height, int originX, int baseline)
            {
                for (int i = 0; i < text.Length; i++)
                {
                    for (int y = baseline - 8; y < baseline; y++)
                    {
                        coverage.Slice(y * width + originX + i * 5, 4).Fill(255);
                    }
                }
            }
        }
    }

    [Fact]
    public void TextIsCompositedFromHostCoverageThroughTheClip()
    {
        var surface = new Surface(40, 12);
        var font = new GdiFont(GdiFont.Describe("MS Sans Serif", -8), new BlockFonts());
        var rect = new RectI(2, 0, 40, 12);
        var clip = new Region(new RectI(0, 0, 9, 12));
        Raster.DrawText(surface, clip, 0, 0, font, "AB", ref rect, 0x20 | 0x800, 0x0000FF, 0xFFFFFF, opaque: false);
        uint[] pixels = new uint[40 * 12];
        surface.CopyTo(pixels);
        uint red = 0xFFFF0000, white = 0xFFFFFFFF;
        Assert.Equal(red, pixels[4 * 40 + 2]);
        Assert.Equal(red, pixels[4 * 40 + 5]);
        Assert.Equal(white, pixels[4 * 40 + 6]);
        Assert.Equal(red, pixels[4 * 40 + 7]);
        Assert.Equal(white, pixels[4 * 40 + 9]);
        Assert.Equal(white, pixels[9 * 40 + 2]);
    }

    [Fact]
    public void RingsAreAntialiasedAndClipped()
    {
        var surface = new Surface(20, 20);
        Raster.FillRing(surface, new Region(new RectI(0, 0, 10, 20)), 10, 10, 0, 6, 0xFF000000);
        uint[] pixels = new uint[20 * 20];
        surface.CopyTo(pixels);
        Assert.Equal(0xFF000000, pixels[10 * 20 + 7]);
        Assert.Equal(0xFFFFFFFF, pixels[10 * 20 + 12]);
        Assert.Equal(0xFFFFFFFF, pixels[0]);
        uint edge = pixels[5 * 20 + 5] & 0xFF;
        Assert.InRange(edge, 1u, 254u);
    }

    [Fact]
    public void Rle4BitmapsDecodeToTheirPalette()
    {
        // 4x2 RLE4 DIB: row 0 = 1,2,1,2 (encoded run), row 1 = 3,3,3,3; bottom-up.
        var info = new byte[40 + 16 * 4];
        BitConverter.TryWriteBytes(info.AsSpan(0), 40);
        BitConverter.TryWriteBytes(info.AsSpan(4), 4);
        BitConverter.TryWriteBytes(info.AsSpan(8), 2);
        BitConverter.TryWriteBytes(info.AsSpan(12), (ushort)1);
        BitConverter.TryWriteBytes(info.AsSpan(14), (ushort)4);
        BitConverter.TryWriteBytes(info.AsSpan(16), 2);
        for (int i = 0; i < 16; i++)
        {
            info[40 + i * 4] = (byte)(i * 16);
        }

        byte[] bits = [4, 0x12, 0, 0, 4, 0x33, 0, 1];
        var (width, height, pixels) = Raster.DecodeDib(info, bits, 0);
        Assert.Equal((4, 2), (width, height));
        Assert.Equal([0xFF000030u, 0xFF000030, 0xFF000030, 0xFF000030], pixels[..4]);
        Assert.Equal([0xFF000010u, 0xFF000020, 0xFF000010, 0xFF000020], pixels[4..]);
    }
}
