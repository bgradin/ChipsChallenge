using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Win16_Runtime;
using NativeWindowProcedure = Win16_Runtime.Win16TaskWindowHost.WindowProcedure;
using NativeTimerProcedure = Win16_Runtime.Win16TaskWindowHost.TimerProcedure;

namespace Win16_Desktop;

internal delegate nint BuiltinProcedure(DesktopWindow window, uint message, nint wParam, nint lParam);

internal sealed class DesktopClass
{
    public required string Name;
    public ushort Atom;
    public uint Style;
    public nint Procedure;
    public BuiltinProcedure? Builtin;
    public int WindowExtra;
    public nint Instance, Icon, Cursor, Background, MenuName;
}

internal sealed class DesktopWindow
{
    public nint Handle;
    public required DesktopClass Class;
    public uint Style, ExStyle;
    public DesktopWindow? Parent, Owner;
    public readonly List<DesktopWindow> Children = [];
    /// <summary>Child windows: parent client coordinates. Top-level windows: screen coordinates of the client area.</summary>
    public RectI Rect;
    public string Text = "";
    public nint Id;
    public nint Procedure;
    public BuiltinProcedure? Builtin;
    public byte[] Extra = [];
    public nint UserData;
    public readonly Region Update = new();
    public bool Erase;
    public bool Destroyed;
    public Surface? Surface;
    public DesktopMenu? Menu;
    public nint Font;
    public DialogState? Dialog;
    public object? Control;
    public DesktopWindow? LastFocus;
    public bool Minimized;

    public bool Visible => (Style & W.WS_VISIBLE) != 0;
    public bool Enabled => (Style & W.WS_DISABLED) == 0;
    public bool IsChild => (Style & W.WS_CHILD) != 0 && Parent is not null;
    public RectI Client => new(0, 0, Rect.Width, Rect.Height);

    public DesktopWindow Top
    {
        get
        {
            var w = this;
            while (w.IsChild)
            {
                w = w.Parent!;
            }

            return w;
        }
    }
}

internal readonly record struct Msg(nint Window, uint Message, nint WParam, nint LParam, uint Time = 0, int X = 0, int Y = 0);

internal sealed class DesktopTimer
{
    public nint Window;
    public nuint Id;
    public uint Interval;
    public nint Procedure;
    public long Due;
}

internal abstract record InputEvent(nint Window);

internal sealed record KeyInput(nint Window, int Key, bool Down, bool Repeat, bool Alt) : InputEvent(Window);

internal sealed record CharInput(nint Window, char Char) : InputEvent(Window);

internal sealed record MouseInput(nint Window, uint Message, int X, int Y, int Keys, int Delta) : InputEvent(Window);

internal sealed record CommandInput(nint Window, int Id) : InputEvent(Window);

internal sealed record CloseInput(nint Window) : InputEvent(Window);

internal sealed record ActivateInput(nint Window, bool Active) : InputEvent(Window);

internal sealed record MoveInput(nint Window, int X, int Y) : InputEvent(Window);

internal sealed record PostedInput(nint Window, uint Message, nint WParam, nint LParam) : InputEvent(Window);

/// <summary>A portable single-task Win32 desktop: windows, messages, painting, GDI, dialogs and
/// standard controls, enough for translated Win16 programs. All Win32 entry points run on the game
/// thread; the presenter feeds input through the thread-safe Post* members.</summary>
public sealed partial class Win32Desktop : IDisposable
{
    private readonly IDesktopPresenter _presenter;
    private readonly Dictionary<nint, object> _objects = new();
    private readonly Stack<nint> _freeDcHandles = new();
    private nint _nextHandle = 0x1000;
    private readonly Dictionary<string, DesktopClass> _classes = new(StringComparer.OrdinalIgnoreCase);
    private ushort _nextAtom = 0xC000;
    private readonly List<DesktopWindow> _topLevel = [];
    private readonly LinkedList<Msg> _posted = new();
    private readonly ConcurrentQueue<InputEvent> _input = new();
    private readonly Queue<Msg> _hardware = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly List<DesktopTimer> _timers = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly byte[] _keys = new byte[256];
    private readonly Dictionary<nint, NativeWindowProcedure> _procedures = new();
    private nuint _nextTimer = 0x7F00;
    private bool _quit;
    private int _quitCode;
    private long _lastPresent;
    private DesktopWindow? _focus, _capture, _active;
    private int _cursorX, _cursorY;

    public Win32Desktop(IDesktopPresenter presenter, int screenWidth = 1280, int screenHeight = 800, IFontRasterizer? fonts = null)
    {
        _presenter = presenter;
        Fonts = fonts ?? new HeadlessFonts();
        ScreenWidth = screenWidth;
        ScreenHeight = screenHeight;
        InitializeGdi();
        RegisterBuiltinClasses();
    }

    public int ScreenWidth { get; }
    public int ScreenHeight { get; }
    /// <summary>The host's text renderer.</summary>
    public IFontRasterizer Fonts { get; }
    /// <summary>Directory used to resolve help files named by the program.</summary>
    public string? HelpDirectory { get; set; }
    /// <summary>Optional diagnostic sink for unsupported calls.</summary>
    public Action<string>? Trace { get; set; }

    internal uint Now => (uint)_clock.ElapsedMilliseconds;

    // ---------------------------------------------------------------- handles

    private nint NewHandle(object value)
    {
        nint handle = value is Dc && _freeDcHandles.Count != 0
            ? _freeDcHandles.Pop()
            : _nextHandle += 4;
        _objects[handle] = value;
        if (value is GdiObject gdi)
        {
            gdi.Handle = handle;
        }

        return handle;
    }

    private void FreeHandle(nint handle)
    {
        if (_objects.Remove(handle, out var value) && value is Dc)
        {
            _freeDcHandles.Push(handle);
        }
    }

    private T? Get<T>(nint handle) where T : class => handle != 0 && _objects.TryGetValue(handle, out var value)
        ? value as T
        : null;

    internal DesktopWindow? Window(nint handle) => Get<DesktopWindow>(handle) is { Destroyed: false } w
        ? w
        : null;

    // ---------------------------------------------------------------- classes

    private DesktopClass Register(string name, uint style, nint procedure, BuiltinProcedure? builtin, int windowExtra, nint background, ushort atom = 0)
    {
        var cls = new DesktopClass
        {
            Name = name,
            Atom = atom == 0
                ? _nextAtom++
                : atom,
            Style = style,
            Procedure = procedure,
            Builtin = builtin,
            WindowExtra = windowExtra,
            Background = background
        };
        _classes[name] = cls;
        return cls;
    }

    private DesktopClass? FindClass(nint name)
    {
        if (name == 0)
        {
            return null;
        }

        if ((nuint)name <= 0xFFFF)
        {
            return _classes.Values.FirstOrDefault(c => c.Atom == (ushort)name);
        }

        return _classes.GetValueOrDefault(Native.Wide(name) ?? "");
    }

    // ---------------------------------------------------------------- window lifetime

    internal DesktopWindow? CreateWindow(uint exStyle, DesktopClass cls, string title, uint style, int x, int y, int width, int height, DesktopWindow? parent, nint menuOrId, nint param, DialogState? dialog = null)
    {
        bool child = (style & W.WS_CHILD) != 0;
        if (child && parent is null)
        {
            return null;
        }

        if (!child)
        {
            if (x == W.CW_USEDEFAULT)
            {
                x = 40 + _topLevel.Count * 24;
                y = 40 + _topLevel.Count * 24;
            }

            if (width == W.CW_USEDEFAULT)
            {
                width = 640;
                height = 480;
            }
        }
        else if (x == W.CW_USEDEFAULT)
        {
            x = y = 0;
        }

        width = Math.Max(0, width == W.CW_USEDEFAULT
            ? 100
            : width);
        height = Math.Max(0, height == W.CW_USEDEFAULT
            ? 100
            : height);
        var window = new DesktopWindow
        {
            Class = cls,
            Style = style & ~W.WS_VISIBLE,
            ExStyle = exStyle,
            Parent = child
                ? parent
                : null,
            Owner = child
                ? null
                : parent?.Top,
            Rect = RectI.FromSize(x, y, width, height),
            Text = title,
            Procedure = cls.Procedure,
            Builtin = cls.Builtin,
            Extra = new byte[Math.Max(0, cls.WindowExtra)],
            Dialog = dialog,
            Font = dialog?.Font ?? 0
        };
        if (child)
        {
            window.Id = menuOrId;
        }

        window.Handle = NewHandle(window);
        if (child)
        {
            parent!.Children.Add(window);
        }
        else
        {
            window.Surface = new Surface(width, height, Raster.Pixel(W.SystemColor(W.COLOR_BTNFACE)));
            if (menuOrId != 0)
            {
                window.Menu = Get<DesktopMenu>(menuOrId);
            }

            _topLevel.Add(window);
            _presenter.WindowCreated(Info(window));
            if (window.Menu is not null)
            {
                PublishMenu(window);
            }
        }

        if (Send(window, W.WM_NCCREATE, 0, param) == 0 || window.Destroyed)
        {
            DestroyWindow(window);
            return null;
        }

        if (Send(window, W.WM_CREATE, 0, param) == -1 || window.Destroyed)
        {
            DestroyWindow(window);
            return null;
        }

        Send(window, W.WM_SIZE, 0, Native.MakeLong(width, height));
        Send(window, W.WM_MOVE, 0, Native.MakeLong(x, y));
        if ((style & W.WS_VISIBLE) != 0)
        {
            ShowWindow(window, 5);
        }

        return window;
    }

    internal bool DestroyWindow(DesktopWindow window)
    {
        if (window.Destroyed)
        {
            return false;
        }

        if (window.Visible)
        {
            SetVisible(window, false);
        }

        foreach (var owned in _topLevel.Where(t => t.Owner == window && !t.Destroyed).ToArray())
        {
            DestroyWindow(owned);
        }

        Send(window, W.WM_DESTROY, 0, 0);
        foreach (var c in window.Children.ToArray())
        {
            DestroyWindow(c);
        }

        if (IsWithin(_focus, window))
        {
            _focus = null;
        }

        if (IsWithin(_capture, window))
        {
            _capture = null;
        }

        _timers.RemoveAll(t => t.Window == window.Handle);
        Send(window, W.WM_NCDESTROY, 0, 0);
        window.Destroyed = true;
        window.Parent?.Children.Remove(window);
        if (_topLevel.Remove(window))
        {
            _presenter.WindowDestroyed(window.Handle);
            if (_active == window)
            {
                _active = null;
                var next = window.Owner is { Destroyed: false } owner
                    ? owner
                    : _topLevel.LastOrDefault(t => t.Visible);
                if (next is not null)
                {
                    Activate(next);
                }
            }
        }

        // Drop pending messages for the window; the handle value is never reused.
        for (var node = _posted.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.Window == window.Handle)
            {
                _posted.Remove(node);
            }

            node = next;
        }

        _objects.Remove(window.Handle);
        return true;
    }

    private static bool IsWithin(DesktopWindow? candidate, DesktopWindow ancestor)
    {
        for (var w = candidate; w is not null; w = w.Parent)
        {
            if (w == ancestor)
            {
                return true;
            }
        }

        return false;
    }

    internal DesktopWindowInfo Info(DesktopWindow w) => new(w.Handle, w.Owner?.Handle ?? 0, w.Text, w.Rect.Left, w.Rect.Top, w.Rect.Width, w.Rect.Height, w.Visible, w.Enabled, w.Dialog is not null, w.Minimized);

    private void Changed(DesktopWindow w)
    {
        if (!w.IsChild && !w.Destroyed)
        {
            _presenter.WindowChanged(Info(w));
        }
    }

    internal bool ShowWindow(DesktopWindow w, int command)
    {
        bool was = w.Visible;
        bool show = command != 0;
        if (command is 2 or 6 or 7 && !w.IsChild)
        {
            w.Minimized = true;
            Changed(w);
            return was;
        }

        if (show && w.Minimized && command is 1 or 3 or 9)
        {
            w.Minimized = false;
            Changed(w);
        }

        if (show != was)
        {
            Send(w, W.WM_SHOWWINDOW, show
                ? 1
                : 0, 0);
            SetVisible(w, show);
            if (show && !w.IsChild && command is not (4 or 8))
            {
                Activate(w);
            }
        }

        return was;
    }

    private void SetVisible(DesktopWindow w, bool visible)
    {
        if (visible)
        {
            w.Style |= W.WS_VISIBLE;
            Invalidate(w, null, true);
        }
        else
        {
            if (w.IsChild)
            {
                InvalidateInParent(w);
            }

            w.Style &= ~W.WS_VISIBLE;
            if (IsWithin(_focus, w))
            {
                SetFocus(w.Parent);
            }
        }

        Changed(w);
    }

    private void InvalidateInParent(DesktopWindow child)
    {
        if (child.Parent is { } parent)
        {
            Invalidate(parent, child.Rect, true, includeChildren: false);
        }
    }

    internal void MoveWindow(DesktopWindow w, int x, int y, int width, int height, bool move, bool size, bool notify = true)
    {
        var old = w.Rect;
        var rect = RectI.FromSize(move
            ? x
            : old.Left, move
            ? y
            : old.Top, size
            ? Math.Max(0, width)
            : old.Width, size
            ? Math.Max(0, height)
            : old.Height);
        if (rect == old)
        {
            return;
        }

        if (w.IsChild && w.Visible)
        {
            InvalidateInParent(w);
        }

        w.Rect = rect;
        if (!w.IsChild && (rect.Width != old.Width || rect.Height != old.Height))
        {
            var surface = new Surface(rect.Width, rect.Height, Raster.Pixel(W.SystemColor(W.COLOR_BTNFACE)));
            if (w.Surface is not null)
            {
                surface.CopyFrom(w.Surface);
            }

            w.Surface = surface;
        }

        if (w.Visible)
        {
            Invalidate(w, null, true);
        }

        Changed(w);
        if (notify)
        {
            if (rect.Left != old.Left || rect.Top != old.Top)
            {
                Send(w, W.WM_MOVE, 0, Native.MakeLong(rect.Left, rect.Top));
            }

            if (rect.Width != old.Width || rect.Height != old.Height)
            {
                Send(w, W.WM_SIZE, 0, Native.MakeLong(rect.Width, rect.Height));
            }
        }
    }

    internal void EnableWindow(DesktopWindow w, bool enable)
    {
        if (w.Enabled == enable)
        {
            return;
        }

        if (enable)
        {
            w.Style &= ~W.WS_DISABLED;
        }
        else
        {
            w.Style |= W.WS_DISABLED;
            if (IsWithin(_focus, w))
            {
                SetFocus(null);
            }

            if (IsWithin(_capture, w))
            {
                _capture = null;
            }
        }

        Send(w, W.WM_ENABLE, enable
            ? 1
            : 0, 0);
        if (w.IsChild)
        {
            Invalidate(w, null, true);
        }

        Changed(w);
    }

    internal DesktopWindow? SetFocus(DesktopWindow? w)
    {
        var old = _focus;
        if (w == old || w is { Destroyed: true })
        {
            return old;
        }

        if (w is not null && !w.Top.Enabled && w.Top.Dialog is null)
        {
            return old;
        }

        _focus = w;
        if (old is { Destroyed: false })
        {
            Send(old, W.WM_KILLFOCUS, w?.Handle ?? 0, 0);
        }

        if (w is not null && _focus == w)
        {
            w.Top.LastFocus = w;
            if (_active != w.Top)
            {
                Activate(w.Top, focus: false);
            }

            Send(w, W.WM_SETFOCUS, old?.Handle ?? 0, 0);
        }

        return old;
    }

    private void Activate(DesktopWindow top, bool focus = true)
    {
        if (_active == top || top.Destroyed)
        {
            return;
        }

        var old = _active;
        _active = top;
        if (old is { Destroyed: false })
        {
            Send(old, W.WM_ACTIVATE, 0, top.Handle);
        }
        else
        {
            Send(top, W.WM_ACTIVATEAPP, 1, 0);
        }

        Send(top, W.WM_ACTIVATE, 1, old?.Handle ?? 0);
        if (focus && _active == top)
        {
            var target = top.LastFocus is { Destroyed: false } last && IsWithin(last, top)
                ? last
                : top;
            if (top.Dialog is null || target != top)
            {
                SetFocus(target);
            }
        }
    }

    private void Deactivate()
    {
        _held = null;
        _keys.AsSpan().Clear();
        if (_active is { Destroyed: false } old)
        {
            _active = null;
            Send(old, W.WM_ACTIVATE, 0, 0);
            Send(old, W.WM_ACTIVATEAPP, 0, 0);
            if (_focus is not null && IsWithin(_focus, old))
            {
                var focus = _focus;
                _focus = null;
                Send(focus, W.WM_KILLFOCUS, 0, 0);
                old.LastFocus = focus;
            }
        }
    }

    // ---------------------------------------------------------------- message delivery

    internal nint Send(DesktopWindow window, uint message, nint wParam, nint lParam)
    {
        if (window.Destroyed && message != W.WM_NCDESTROY)
        {
            return 0;
        }

        if (window.Builtin is { } builtin)
        {
            return builtin(window, message, wParam, lParam);
        }

        if (window.Procedure == 0)
        {
            return DefWindowProc(window, message, wParam, lParam);
        }

        if (!_procedures.TryGetValue(window.Procedure, out var procedure))
        {
            procedure = Marshal.GetDelegateForFunctionPointer<NativeWindowProcedure>(window.Procedure);
            _procedures[window.Procedure] = procedure;
        }

        return procedure(window.Handle, message, (nuint)wParam, lParam);
    }

    internal nint Send(nint window, uint message, nint wParam, nint lParam) => Window(window) is { } w
        ? Send(w, message, wParam, lParam)
        : 0;

    internal void Post(nint window, uint message, nint wParam, nint lParam)
    {
        _posted.AddLast(new Msg(window, message, wParam, lParam, Now, _cursorX, _cursorY));
    }

    /// <summary>Keyboard input is queued against its top-level window and, as in Windows, goes to
    /// whichever of its windows has the focus when the program retrieves it, so keys typed ahead
    /// of a Tab follow the focus change.</summary>
    private Msg ResolveKeyboard(in Msg m)
    {
        if (m.Message is < W.WM_KEYDOWN or > W.WM_SYSKEYUP || Window(m.Window) is not { } top)
        {
            return m;
        }

        return _focus is not null && _focus.Top == top
            ? m with { Window = _focus.Handle }
            : m;
    }

    private static bool Matches(in Msg m, nint filter, uint min, uint max) => (filter == 0 || m.Window == filter) && (min == 0 && max == 0 || m.Message >= min && m.Message <= max);

    /// <summary>The PeekMessage core: posted, input, paint, timer, quit.</summary>
    internal bool TryGetMessage(out Msg message, nint filter, uint min, uint max, bool remove)
    {
        PumpInput();
        RepeatHeldKey();
        for (var node = _posted.First; node is not null; node = node.Next)
        {
            if (Matches(node.Value, filter, min, max))
            {
                message = node.Value;
                if (remove)
                {
                    _posted.Remove(node);
                }

                return true;
            }
        }

        if (_hardware.TryPeek(out var queued) && ResolveKeyboard(queued) is var input && Matches(input, filter, min, max))
        {
            message = input;
            if (remove)
            {
                _hardware.Dequeue();
                UpdateKeyState(input);
            }

            return true;
        }

        if (min == 0 && max == 0 || W.WM_PAINT >= min && W.WM_PAINT <= max)
        {
            var paint = FindPaint(filter);
            if (paint is not null)
            {
                message = new Msg(paint.Handle, W.WM_PAINT, 0, 0, Now, _cursorX, _cursorY);
                return true;
            }
        }

        if (min == 0 && max == 0 || W.WM_TIMER >= min && W.WM_TIMER <= max)
        {
            long now = _clock.ElapsedMilliseconds;
            foreach (var timer in _timers)
            {
                if (timer.Due <= now && (filter == 0 || timer.Window == filter))
                {
                    message = new Msg(timer.Window, W.WM_TIMER, (nint)timer.Id, timer.Procedure, Now, _cursorX, _cursorY);
                    if (remove)
                    {
                        timer.Due = now + timer.Interval;
                        // Keep timers fair: rotate the serviced timer to the end.
                        _timers.Remove(timer);
                        _timers.Add(timer);
                    }

                    return true;
                }
            }
        }

        if (_quit && filter == 0)
        {
            message = new Msg(0, W.WM_QUIT, _quitCode, 0, Now);
            if (remove)
            {
                _quit = false;
            }

            return true;
        }

        message = default;
        return false;
    }

    /// <summary>Called when the program found no message: present and wait briefly for input or the next timer.</summary>
    internal void Idle()
    {
        Present(force: true);
        long now = _clock.ElapsedMilliseconds;
        long wait = 4;
        if (_held is { } held)
        {
            wait = Math.Min(wait, Math.Max(0, held.Next - now));
        }

        foreach (var timer in _timers)
        {
            wait = Math.Min(wait, Math.Max(0, timer.Due - now));
        }

        if (wait > 0 && _input.IsEmpty)
        {
            _wake.WaitOne((int)wait);
        }
    }

    private DesktopWindow? FindPaint(nint filter)
    {
        foreach (var top in _topLevel)
        {
            if (top.Visible && !top.Destroyed && FindPaint(top, filter) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static DesktopWindow? FindPaint(DesktopWindow w, nint filter)
    {
        if (!w.Visible)
        {
            return null;
        }

        if (!w.Update.IsEmpty && (filter == 0 || filter == w.Handle))
        {
            return w;
        }

        foreach (var c in w.Children)
        {
            if (FindPaint(c, filter) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    internal nint Dispatch(in Msg m)
    {
        if (m.Message == W.WM_TIMER && m.LParam != 0)
        {
            var callback = Marshal.GetDelegateForFunctionPointer<NativeTimerProcedure>(m.LParam);
            callback(m.Window, m.Message, (nuint)m.WParam, Now);
            return 0;
        }

        var window = Window(m.Window);
        if (window is null)
        {
            return 0;
        }

        nint result = Send(window, m.Message, m.WParam, m.LParam);
        if (m.Message == W.WM_PAINT && !window.Destroyed && !window.Update.IsEmpty && window.Procedure != 0)
        {
            // A procedure that ignored WM_PAINT still validates through DefWindowProc in Win32;
            // never let an unhandled region spin the loop.
            window.Update.Clear();
        }

        return result;
    }

    internal bool Translate(in Msg m)
    {
        if (m.Message is not (W.WM_KEYDOWN or W.WM_SYSKEYDOWN))
        {
            return false;
        }

        char ch = KeyToChar((int)m.WParam);
        if (ch == 0)
        {
            return false;
        }

        _posted.AddFirst(new Msg(m.Window, m.Message == W.WM_KEYDOWN
            ? W.WM_CHAR
            : W.WM_SYSCHAR, ch, m.LParam, m.Time, m.X, m.Y));
        return true;
    }

    private char KeyToChar(int vk)
    {
        bool shift = (_keys[W.VK_SHIFT] & 0x80) != 0;
        bool control = (_keys[W.VK_CONTROL] & 0x80) != 0;
        if (vk is >= 'A' and <= 'Z')
        {
            if (control)
            {
                return (char)(vk - 'A' + 1);
            }

            return shift
                ? (char)vk
                : char.ToLowerInvariant((char)vk);
        }

        if (control)
        {
            return '\0';
        }

        if (vk is >= '0' and <= '9')
        {
            return shift
                ? ")!@#$%^&*("[vk - '0']
                : (char)vk;
        }

        if (vk is >= 0x60 and <= 0x69)
        {
            return (char)('0' + vk - 0x60);
        }

        return vk switch
        {
            W.VK_SPACE => ' ',
            W.VK_RETURN => '\r',
            W.VK_ESCAPE => '\x1b',
            W.VK_BACK => '\b',
            W.VK_TAB => '\t',
            0xBA => shift ? ':' : ';',
            0xBB => shift ? '+' : '=',
            0xBC => shift ? '<' : ',',
            0xBD => shift ? '_' : '-',
            0xBE => shift ? '>' : '.',
            0xBF => shift ? '?' : '/',
            0xC0 => shift ? '~' : '`',
            0xDB => shift ? '{' : '[',
            0xDC => shift ? '|' : '\\',
            0xDD => shift ? '}' : ']',
            0xDE => shift ? '"' : '\'',
            _ => '\0'
        };
    }

    private void UpdateKeyState(in Msg m)
    {
        switch (m.Message)
        {
            case W.WM_KEYDOWN or W.WM_SYSKEYDOWN:
                SetKey((int)m.WParam, true);
                break;
            case W.WM_KEYUP or W.WM_SYSKEYUP:
                SetKey((int)m.WParam, false);
                break;
            case W.WM_LBUTTONDOWN or W.WM_LBUTTONDBLCLK:
                _keys[1] |= 0x80;
                break;
            case W.WM_LBUTTONUP:
                _keys[1] &= 0x7F;
                break;
            case W.WM_RBUTTONDOWN or W.WM_RBUTTONDBLCLK:
                _keys[2] |= 0x80;
                break;
            case W.WM_RBUTTONUP:
                _keys[2] &= 0x7F;
                break;
        }
    }

    private void SetKey(int vk, bool down)
    {
        vk &= 0xFF;
        if (down)
        {
            if ((_keys[vk] & 0x80) == 0)
            {
                _keys[vk] ^= 1;
            }

            _keys[vk] |= 0x80;
        }
        else
        {
            _keys[vk] &= 0x7F;
        }
    }

    internal short KeyState(int vk) => (short)(((_keys[vk & 0xFF] & 0x80) != 0
        ? 0xFF80
        : 0) | (_keys[vk & 0xFF] & 1));

    // ---------------------------------------------------------------- presenter input (thread-safe)

    public void PostKey(nint window, int virtualKey, bool down, bool repeat, bool alt = false) => Enqueue(new KeyInput(window, virtualKey, down, repeat, alt));

    public void PostMouse(nint window, uint message, int x, int y, int keys, int wheelDelta = 0) => Enqueue(new MouseInput(window, message, x, y, keys, wheelDelta));

    public void PostCommand(nint window, int id) => Enqueue(new CommandInput(window, id));

    public void PostClose(nint window) => Enqueue(new CloseInput(window));

    public void PostActivate(nint window, bool active) => Enqueue(new ActivateInput(window, active));

    public void PostMoved(nint window, int x, int y) => Enqueue(new MoveInput(window, x, y));

    /// <summary>Posts a message from any thread (multimedia notifications).</summary>
    public void PostFromHost(nint window, uint message, nint wParam, nint lParam) => Enqueue(new PostedInput(window, message, wParam, lParam));

    private void Enqueue(InputEvent e)
    {
        _input.Enqueue(e);
        _wake.Set();
    }

    private void PumpInput()
    {
        while (_input.TryDequeue(out var e))
        {
            var top = Window(e.Window);
            if (top is null)
            {
                continue;
            }

            switch (e)
            {
                case KeyInput k:
                    {
                        if (k.Repeat)
                        {
                            // Host auto-repeat is replaced by the program's own keyboard delay setting.
                            break;
                        }

                        if (k.Down)
                        {
                            _held = (top.Handle, k.Key, k.Alt, _clock.ElapsedMilliseconds + (_keyboardDelay + 1) * 250);
                        }
                        else if (_held is { } held && held.Key == k.Key)
                        {
                            _held = null;
                        }

                        QueueKey(top, k.Key, k.Down, false, k.Alt);
                        break;
                    }

                case MouseInput m:
                    {
                        _cursorX = top.Rect.Left + m.X;
                        _cursorY = top.Rect.Top + m.Y;
                        DesktopWindow? target;
                        int x = m.X, y = m.Y;
                        if (_capture is not null && _capture.Top == top)
                        {
                            target = _capture;
                            var origin = ClientOrigin(_capture);
                            x -= origin.X;
                            y -= origin.Y;
                        }
                        else
                        {
                            if (!top.Enabled)
                            {
                                if (m.Message is W.WM_LBUTTONDOWN or W.WM_RBUTTONDOWN)
                                {
                                    _presenter.Beep(0);
                                }

                                break;
                            }

                            target = HitTest(top, ref x, ref y);
                            if (target is null || !target.Enabled)
                            {
                                break;
                            }
                        }

                        uint message = m.Message;
                        if (message is W.WM_LBUTTONDBLCLK or W.WM_RBUTTONDBLCLK && (target.Class.Style & 8) == 0)
                        {
                            message -= 2;
                        }

                        if (message == W.WM_MOUSEWHEEL)
                        {
                            _hardware.Enqueue(new Msg(target.Handle, message, (nint)(uint)(m.Keys | m.Delta << 16), Native.MakeLong(_cursorX, _cursorY), Now, _cursorX, _cursorY));
                            break;
                        }

                        if (message is W.WM_LBUTTONDOWN or W.WM_RBUTTONDOWN && _active != top)
                        {
                            Activate(top);
                        }

                        if (_hardware.Count > 0 && message == W.WM_MOUSEMOVE && _hardware.Last() is { Message: W.WM_MOUSEMOVE })
                        {
                            break;
                        }

                        _hardware.Enqueue(new Msg(target.Handle, message, m.Keys, Native.MakeLong(x, y), Now, _cursorX, _cursorY));
                        break;
                    }

                case CommandInput c:
                    if (top.Enabled)
                    {
                        Post(top.Handle, W.WM_COMMAND, c.Id, 0);
                    }

                    break;
                case CloseInput:
                    if (top.Enabled)
                    {
                        Post(top.Handle, W.WM_CLOSE, 0, 0);
                    }

                    break;
                case ActivateInput a:
                    if (a.Active)
                    {
                        // A disabled owner hands activation to its enabled popup (the modal dialog).
                        var target = top;
                        while (!target.Enabled && _topLevel.LastOrDefault(t => t.Owner == target && t.Visible) is { } popup)
                        {
                            target = popup;
                        }

                        Activate(target);
                    }
                    else if (_active == top)
                    {
                        Deactivate();
                    }

                    break;
                case PostedInput posted:
                    Post(posted.Window, posted.Message, posted.WParam, posted.LParam);
                    break;
                case MoveInput move:
                    if (move.X != top.Rect.Left || move.Y != top.Rect.Top)
                    {
                        top.Rect = RectI.FromSize(move.X, move.Y, top.Rect.Width, top.Rect.Height);
                        Send(top, W.WM_MOVE, 0, Native.MakeLong(move.X, move.Y));
                    }

                    break;
            }
        }
    }

    private (nint Window, int Key, bool Alt, long Next)? _held;

    private void QueueKey(DesktopWindow top, int key, bool down, bool repeat, bool alt)
    {
        if (!top.Enabled && top.Dialog is null)
        {
            return;
        }

        bool system = alt || key == 0x79;
        uint message = down
            ? system
                ? W.WM_SYSKEYDOWN
                : W.WM_KEYDOWN
            : system
                ? W.WM_SYSKEYUP
                : W.WM_KEYUP;
        nint lParam = (nint)(uint)(1 | (key & 0xFF) << 16 | (alt
            ? 1 << 29
            : 0) | (repeat || !down
            ? 1 << 30
            : 0) | (down
            ? 0
            : 1 << 31));
        _hardware.Enqueue(new Msg(top.Handle, message, key, lParam, Now, _cursorX, _cursorY));
    }

    private void RepeatHeldKey()
    {
        if (_held is not { } held || _hardware.Count != 0)
        {
            return;
        }

        long now = _clock.ElapsedMilliseconds;
        if (now < held.Next)
        {
            return;
        }

        var top = Window(held.Window);
        if (top is null || !top.Enabled || _active != top)
        {
            _held = null;
            return;
        }

        _held = held with
        {
            Next = now + 33
        };
        QueueKey(top, held.Key, true, true, held.Alt);
    }

    private static DesktopWindow? HitTest(DesktopWindow w, ref int x, ref int y)
    {
        foreach (var c in w.Children)
        {
            bool transparent = c.Class.Name == "Static" && (c.Style & 0x100) == 0 || c.Class.Name == "Button" && (c.Style & 0xF) == 7;
            if (c.Visible && !transparent && c.Rect.Contains(x, y))
            {
                int cx = x - c.Rect.Left, cy = y - c.Rect.Top;
                var hit = HitTest(c, ref cx, ref cy);
                if (hit is not null)
                {
                    x = cx;
                    y = cy;
                    return hit;
                }
            }
        }

        return w;
    }

    internal static (int X, int Y) ClientOrigin(DesktopWindow w)
    {
        int x = 0, y = 0;
        for (var c = w; c.IsChild; c = c.Parent!)
        {
            x += c.Rect.Left;
            y += c.Rect.Top;
        }

        return (x, y);
    }

    // ---------------------------------------------------------------- painting

    internal void Invalidate(DesktopWindow w, RectI? rect, bool erase, bool includeChildren = true)
    {
        if (w.Destroyed)
        {
            return;
        }

        var area = (rect ?? w.Client).Intersect(w.Client);
        if (area.IsEmpty)
        {
            return;
        }

        w.Update.Union(area);
        w.Erase |= erase;
        if (!includeChildren)
        {
            return;
        }

        foreach (var c in w.Children)
        {
            if (c.Visible)
            {
                var r = area.Intersect(c.Rect);
                if (!r.IsEmpty)
                {
                    Invalidate(c, r.Offset(-c.Rect.Left, -c.Rect.Top), erase);
                }
            }
        }
    }

    internal void Validate(DesktopWindow w, RectI? rect)
    {
        if (rect is null)
        {
            w.Update.Clear();
            w.Erase = false;
        }
        else
        {
            w.Update.Subtract(rect.Value);
        }
    }

    /// <summary>Visible client area of <paramref name="w"/> in top-level surface coordinates,
    /// excluding visible children.</summary>
    internal Region VisibleRegion(DesktopWindow w, bool clipChildren = true)
    {
        var (ox, oy) = ClientOrigin(w);
        var rect = w.Client.Offset(ox, oy);
        for (var a = w; a.IsChild; a = a.Parent!)
        {
            if (!a.Visible)
            {
                return new Region();
            }

            var (px, py) = ClientOrigin(a.Parent!);
            rect = rect.Intersect(a.Parent!.Client.Offset(px, py));
        }

        var region = new Region(rect);
        if (clipChildren)
        {
            foreach (var c in w.Children)
            {
                if (c.Visible)
                {
                    region.Subtract(c.Rect.Offset(ox, oy));
                }
            }
        }

        return region;
    }

    internal void ScrollWindow(DesktopWindow w, int dx, int dy, RectI? scroll, RectI? clip)
    {
        var surface = w.Top.Surface;
        if (surface is null)
        {
            return;
        }

        var (ox, oy) = ClientOrigin(w);
        var area = (scroll ?? w.Client).Intersect(clip ?? w.Client).Intersect(w.Client);
        if (area.IsEmpty)
        {
            return;
        }

        var visible = VisibleRegion(w, clipChildren: false);
        var target = area.Offset(ox, oy);
        var moved = target.Offset(dx, dy).Intersect(target);
        if (!moved.IsEmpty)
        {
            int width = moved.Width, height = moved.Height;
            var buffer = new uint[width * height];
            unsafe
            {
                uint* p = surface.Pixels;
                int stride = surface.Stride;
                for (int y = 0; y < height; y++)
                {
                    new ReadOnlySpan<uint>(p + (moved.Top - dy + y) * stride + moved.Left - dx, width).CopyTo(buffer.AsSpan(y * width, width));
                }

                foreach (var v in visible.Rects)
                {
                    var r = v.Intersect(moved);
                    for (int y = r.Top; y < r.Bottom; y++)
                    {
                        buffer.AsSpan((y - moved.Top) * width + r.Left - moved.Left, r.Width).CopyTo(new Span<uint>(p + y * stride + r.Left, r.Width));
                    }
                }
            }

            surface.Dirty = true;
        }

        // Exposed area and the moved part of any pending update region must be repainted.
        var exposed = new Region(area);
        exposed.Subtract(moved.Offset(-ox, -oy));
        var pending = w.Update.Clone();
        pending.Intersect(area);
        pending.Offset(dx, dy);
        foreach (var r in exposed.Rects)
        {
            Invalidate(w, r, true, includeChildren: false);
        }

        foreach (var r in pending.Rects)
        {
            Invalidate(w, r, true, includeChildren: false);
        }

        if (scroll is null)
        {
            foreach (var c in w.Children)
            {
                c.Rect = c.Rect.Offset(dx, dy);
            }
        }
    }

    /// <summary>Copies dirty top-level surfaces to the presenter, at most ~60 times a second unless forced.</summary>
    internal void Present(bool force = false)
    {
        long now = _clock.ElapsedMilliseconds;
        if (!force && now - _lastPresent < 16)
        {
            return;
        }

        _lastPresent = now;
        foreach (var top in _topLevel)
        {
            if (top.Surface is { Dirty: true } surface && top.Visible)
            {
                surface.Dirty = false;
                var pixels = new uint[surface.Width * surface.Height];
                surface.CopyTo(pixels);
                _presenter.Present(top.Handle, surface.Width, surface.Height, pixels);
            }
        }

        PublishDirtyMenus();
    }

    // ---------------------------------------------------------------- timers

    internal nuint SetTimer(nint window, nuint id, uint interval, nint procedure)
    {
        if (window != 0 && Window(window) is null)
        {
            return 0;
        }

        if (window == 0)
        {
            id = _nextTimer++;
        }

        interval = Math.Max(10u, interval);
        var timer = _timers.FirstOrDefault(t => t.Window == window && t.Id == id);
        if (timer is null)
        {
            timer = new DesktopTimer
            {
                Window = window,
                Id = id
            };
            _timers.Add(timer);
        }

        timer.Interval = interval;
        timer.Procedure = procedure;
        timer.Due = _clock.ElapsedMilliseconds + interval;
        return window == 0
            ? id
            : id == 0
                ? 1
                : id;
    }

    internal bool KillTimer(nint window, nuint id) => _timers.RemoveAll(t => t.Window == window && t.Id == id) != 0;

    internal void PostQuit(int code)
    {
        _quit = true;
        _quitCode = code;
    }

    public void Dispose() => _wake.Dispose();
}
