using System.Diagnostics;
using ChipShift64.Mac.Native;
using Win16_Desktop;
using static ChipShift64.Mac.Native.ObjC;

namespace ChipShift64.Mac;

/// <summary>Shows the emulated desktop's top-level windows as native windows, with the program's
/// menu in the macOS menu bar. Called on the game thread; all AppKit work runs on the main thread.</summary>
internal sealed class MacOsDesktopPresenter : IDesktopPresenter
{
    private readonly Dictionary<nint, MacOsPlayerWindow> _windows = new();
    private readonly Dictionary<nint, (int Width, int Height, uint[] Pixels)> _frames = new();
    private readonly List<nint> _menuItems = [];
    private readonly object _gate = new();
    private IReadOnlyList<DesktopMenuItem>? _menu;
    private nint _menuWindow;
    private bool _flushPending;
    private volatile bool _exited;
    private nint _main;

    public Win32Desktop? Desktop { get; set; }

    /// <summary>Quit (Cmd+Q) asks the program to close itself, like the Windows close box.</summary>
    public bool ShouldTerminate()
    {
        if (!_exited && _main != 0 && Desktop is { } desktop)
        {
            desktop.PostClose(_main);
            return false;
        }

        return true;
    }

    /// <summary>The usable screen in points; one emulated pixel is drawn as one point.</summary>
    public static (int Width, int Height) ScreenSize() => MainThread.Invoke(() =>
    {
        nint screen = Msg(Class("NSScreen"), "mainScreen");
        if (screen == 0)
        {
            return (1280, 800);
        }

        var area = Rect(screen, "visibleFrame");
        return ((int)area.Width, (int)area.Height);
    });

    public void WindowCreated(DesktopWindowInfo window) => MainThread.Post(() =>
    {
        var view = new MacOsPlayerWindow(Desktop!, window);
        _windows[window.Handle] = view;
        if (window.Owner == 0 && _main == 0)
        {
            _main = window.Handle;
        }

        if (window.Owner != 0 && _windows.TryGetValue(window.Owner, out var owner))
        {
            view.OwnerWindow = owner;
        }

        view.Activated = () =>
        {
            // Clicking an owner that a modal dialog disabled brings the dialog forward.
            var popup = _windows.Values.LastOrDefault(w => w.OwnerWindow == view && w.IsVisible);
            if (popup is not null && !view.Info.Enabled)
            {
                MainThread.Post(popup.Activate);
            }
        };
        view.Apply(window);
    });

    public void WindowChanged(DesktopWindowInfo window) => MainThread.Post(() =>
    {
        if (_windows.TryGetValue(window.Handle, out var view))
        {
            view.Apply(window);
        }
    });

    public void WindowDestroyed(nint handle)
    {
        lock (_gate)
        {
            _frames.Remove(handle);
        }

        MainThread.Post(() =>
        {
            if (_windows.Remove(handle, out var view))
            {
                view.CloseFromProgram();
            }

            if (handle == _menuWindow)
            {
                SetMenuBar(0, null);
            }
        });
    }

    public void MenuChanged(nint handle, IReadOnlyList<DesktopMenuItem>? menu) => MainThread.Post(() => SetMenuBar(handle, menu));

    /// <summary>Shows <paramref name="menu"/> after the application menu. Rebuilt only when its
    /// structure changes, so check marks and enabled states update in place.</summary>
    private void SetMenuBar(nint handle, IReadOnlyList<DesktopMenuItem>? menu)
    {
        nint bar = AppKit.MenuBar;
        if (handle == _menuWindow && menu is not null && _menu is not null && SameShape(menu, _menu))
        {
            Update(bar, menu, 1);
            _menu = menu;
            return;
        }

        foreach (nint item in _menuItems)
        {
            AppKit.RemoveAction(item);
        }

        _menuItems.Clear();
        while ((long)Msg(bar, "numberOfItems") > 1)
        {
            Msg(bar, "removeItemAtIndex:", (nint)1);
        }

        _menuWindow = handle;
        _menu = menu;
        foreach (var top in menu ?? [])
        {
            nint submenu = AppKit.Menu(Label(top.Text));
            Fill(submenu, top.Children ?? []);
            nint item = AppKit.AddSubmenu(bar, Label(top.Text), submenu);
            Msg(item, "setEnabled:", top.Enabled);
        }
    }

    private void Fill(nint menu, IReadOnlyList<DesktopMenuItem> items)
    {
        foreach (var entry in items)
        {
            if (entry.Separator)
            {
                Msg(menu, "addItem:", Msg(Class("NSMenuItem"), "separatorItem"));
                continue;
            }

            if (entry.Children is not null)
            {
                nint submenu = AppKit.Menu(Label(entry.Text));
                Fill(submenu, entry.Children);
                Msg(AppKit.AddSubmenu(menu, Label(entry.Text), submenu), "setEnabled:", entry.Enabled);
                continue;
            }

            // Accelerators stay out of the item: the program's own accelerator table receives
            // the keys, so the menu must not trigger the command a second time.
            nint item = AppKit.Item(Label(entry.Text), null, "");
            int command = entry.Id;
            nint window = _menuWindow;
            AppKit.SetAction(item, () => Desktop?.PostCommand(window, command));
            _menuItems.Add(item);
            Msg(item, "setEnabled:", entry.Enabled);
            Msg(item, "setState:", entry.Checked
                ? (nint)1
                : 0);
            Msg(menu, "addItem:", item);
        }
    }

    private static void Update(nint menu, IReadOnlyList<DesktopMenuItem> items, int first)
    {
        for (int i = 0; i < items.Count; i++)
        {
            var entry = items[i];
            if (entry.Separator)
            {
                continue;
            }

            nint item = Msg(menu, "itemAtIndex:", (nint)(first + i));
            Msg(item, "setTitle:", Str(Label(entry.Text)));
            Msg(item, "setEnabled:", entry.Enabled);
            if (entry.Children is not null)
            {
                nint submenu = Msg(item, "submenu");
                Msg(submenu, "setTitle:", Str(Label(entry.Text)));
                Update(submenu, entry.Children, 0);
            }
            else
            {
                Msg(item, "setState:", entry.Checked
                    ? (nint)1
                    : 0);
            }
        }
    }

    private static bool SameShape(IReadOnlyList<DesktopMenuItem> a, IReadOnlyList<DesktopMenuItem> b) => a.Count == b.Count && a.Zip(b).All(p => p.First.Separator == p.Second.Separator && p.First.Id == p.Second.Id && (p.First.Children is null) == (p.Second.Children is null) && (p.First.Children is null || SameShape(p.First.Children, p.Second.Children!)));

    /// <summary>Menu text without its accelerator column or mnemonic markers.</summary>
    private static string Label(string text)
    {
        text = text.Split('\t')[0];
        var result = new System.Text.StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '&' && i + 1 < text.Length)
            {
                i++;
            }

            result.Append(text[i]);
        }

        return result.ToString();
    }

    public void Present(nint handle, int width, int height, uint[] pixels)
    {
        lock (_gate)
        {
            _frames[handle] = (width, height, pixels);
            if (_flushPending)
            {
                return;
            }

            _flushPending = true;
        }

        MainThread.Post(Flush);
    }

    private void Flush()
    {
        KeyValuePair<nint, (int Width, int Height, uint[] Pixels)>[] frames;
        lock (_gate)
        {
            frames = _frames.ToArray();
            _frames.Clear();
            _flushPending = false;
        }

        foreach (var (handle, frame) in frames)
        {
            if (_windows.TryGetValue(handle, out var view))
            {
                view.SetFrame(frame.Width, frame.Height, frame.Pixels);
            }
        }
    }

    public int MessageBox(nint owner, string text, string caption, uint style) => MainThread.Invoke(() => ShowMessage(text, caption, style));

    private static int ShowMessage(string text, string caption, uint style)
    {
        (string Label, int Result)[] buttons = (style & 0xF) switch
        {
            1 => [("OK", 1), ("Cancel", 2)],
            2 => [("Abort", 3), ("Retry", 4), ("Ignore", 5)],
            3 => [("Yes", 6), ("No", 7), ("Cancel", 2)],
            4 => [("Yes", 6), ("No", 7)],
            5 => [("Retry", 4), ("Cancel", 2)],
            _ => [("OK", 1)]
        };
        int defaultIndex = (int)((style >> 8) & 0xF) switch
        {
            1 => 1,
            2 => 2,
            _ => 0
        } % buttons.Length;
        int cancel = buttons.Any(b => b.Result == 2)
            ? 2
            : buttons.Length == 1
                ? buttons[0].Result
                : buttons.Any(b => b.Result == 7)
                    ? 7
                    : buttons[^1].Result;
        return AppKit.Alert(caption, text, buttons, defaultIndex, cancel, (style & 0xF0) == 0x10);
    }

    public void OpenHelp(string path, string? topic)
    {
        string site = Path.ChangeExtension(path, ".help");
        string page = Path.Combine(site, "index.html");
        if (topic is not null)
        {
            string candidate = Path.GetFullPath(Path.Combine(site, topic.Replace('\\', '/')));
            if (candidate.StartsWith(Path.GetFullPath(site) + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(candidate))
            {
                page = candidate;
            }
        }

        if (!File.Exists(page))
        {
            Beep(0);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("/usr/bin/open")
            {
                ArgumentList = { page },
                UseShellExecute = false
            });
        }
        catch
        {
            Beep(0);
        }
    }

    public void Beep(uint type) => MainThread.Post(AppKit.NSBeep);

    public void ShowError(string caption, string text)
    {
        try
        {
            MessageBox(_main, text, caption, 0x10);
        }
        catch
        {
            Console.Error.WriteLine(caption + ": " + text);
        }
    }

    public void Exited(int code)
    {
        _exited = true;
        MainThread.Post(() =>
        {
            foreach (var view in _windows.Values.ToArray())
            {
                view.CloseFromProgram();
            }

            _windows.Clear();
            Environment.Exit(code);
        });
    }

    /// <summary>Reports a failure before the game thread exists, then quits.</summary>
    public static void Fail(string caption, string text) => MainThread.Post(() =>
    {
        ShowMessage(text, caption, 0x10);
        Environment.Exit(1);
    });
}
