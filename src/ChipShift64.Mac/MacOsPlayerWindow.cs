using System.Runtime.InteropServices;
using ChipShift64.Mac.Native;
using Win16_Desktop;
using static ChipShift64.Mac.Native.ObjC;

namespace ChipShift64.Mac;

/// <summary>A native window for one emulated top-level window (the game window or a dialog). One
/// emulated pixel is one point, as one pixel was on the original 96 dpi display; Retina screens
/// double it without smoothing. Input goes to the emulated desktop, which decides when it closes.
/// Main thread only.</summary>
internal sealed unsafe class MacOsPlayerWindow : IWindowEvents
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const nuint Titled = 1, Closable = 2, Miniaturizable = 4;
    private const nuint ShiftFlag = 1 << 17, ControlFlag = 1 << 18, OptionFlag = 1 << 19, CommandFlag = 1 << 20;

    [DllImport(CoreGraphics)]
    private static extern nint CGColorSpaceCreateDeviceRGB();

    [DllImport(CoreGraphics)]
    private static extern nint CGBitmapContextCreate(void* data, nuint width, nuint height, nuint bitsPerComponent, nuint bytesPerRow, nint space, uint bitmapInfo);

    [DllImport(CoreGraphics)]
    private static extern void* CGBitmapContextGetData(nint context);

    [DllImport(CoreGraphics)]
    private static extern nint CGBitmapContextCreateImage(nint context);

    [DllImport(CoreGraphics)]
    private static extern void CGContextRelease(nint context);

    [DllImport(CoreGraphics)]
    private static extern void CGImageRelease(nint image);

    [DllImport(CoreGraphics)]
    private static extern void CGContextSetInterpolationQuality(nint context, int quality);

    [DllImport(CoreGraphics)]
    private static extern void CGContextSetRGBFillColor(nint context, double red, double green, double blue, double alpha);

    [DllImport(CoreGraphics)]
    private static extern void CGContextFillRect(nint context, CGRect rect);

    [DllImport(CoreGraphics)]
    private static extern void CGContextDrawImage(nint context, CGRect rect, nint image);

    private static readonly nint Rgb = CGColorSpaceCreateDeviceRGB();
    private static readonly Dictionary<nint, MacOsPlayerWindow> Views = [];
    private static nint _viewClass;

    private readonly Win32Desktop _desktop;
    private readonly HashSet<int> _keysDown = [];
    private readonly nint _window, _view;
    private nint _image;
    private int _imageWidth, _imageHeight;
    private bool _shown, _lastEnabled = true;
    private int _width, _height;

    public MacOsPlayerWindow(Win32Desktop desktop, DesktopWindowInfo info)
    {
        _desktop = desktop;
        Info = info;
        Handle = info.Handle;
        _width = Math.Max(1, info.Width);
        _height = Math.Max(1, info.Height);
        var frame = new CGRect(0, 0, _width, _height);
        _window = Msg(Msg(Class("NSWindow"), "alloc"), "initWithContentRect:styleMask:backing:defer:", frame, Titled | Closable | (info.Dialog
            ? 0
            : Miniaturizable), 2, false);
        Msg(_window, "setReleasedWhenClosed:", false);
        _view = Msg(Msg(ViewClass, "alloc"), "initWithFrame:", frame);
        Views[_view] = this;
        Msg(_window, "setContentView:", _view);
        Msg(_window, "makeFirstResponder:", _view);
        Msg(_window, "setAcceptsMouseMovedEvents:", true);
        AppKit.Observe(_window, this);
    }

    public nint Handle { get; }
    public nint NativeWindow => _window;
    public DesktopWindowInfo Info { get; private set; }
    public MacOsPlayerWindow? OwnerWindow { get; set; }
    public bool IsVisible => Bool(_window, "isVisible");

    /// <summary>Raised when the window becomes key (active).</summary>
    public Action? Activated { get; set; }

    public void Apply(DesktopWindowInfo info)
    {
        Info = info;
        Msg(_window, "setTitle:", Str(info.Dialog || info.Title.Length != 0
            ? info.Title
            : "Chip's Challenge"));
        if (Math.Max(1, info.Width) != _width || Math.Max(1, info.Height) != _height)
        {
            _width = Math.Max(1, info.Width);
            _height = Math.Max(1, info.Height);
            // Keep the top edge in place, as Windows does when a window is resized.
            var before = Rect(_window, "frame");
            Msg(_window, "setContentSize:", new CGSize(_width, _height));
            var after = Rect(_window, "frame");
            Msg(_window, "setFrameOrigin:", new CGPoint(after.X, before.Y + before.Height - after.Height));
        }

        if (_lastEnabled && !info.Enabled)
        {
            ReleaseKeys();
        }

        _lastEnabled = info.Enabled;
        bool minimized = Bool(_window, "isMiniaturized");
        if (info.Minimized && !minimized)
        {
            Msg(_window, "miniaturize:", 0);
        }
        else if (!info.Minimized && minimized)
        {
            Msg(_window, "deminiaturize:", 0);
        }

        if (info.Visible && !IsVisible)
        {
            if (!_shown)
            {
                Place();
            }

            if (OwnerWindow is { IsVisible: true } owner && info.Dialog)
            {
                Msg(owner._window, "addChildWindow:ordered:", _window, 1);
            }

            Msg(_window, "makeKeyAndOrderFront:", 0);
            _shown = true;
        }
        else if (!info.Visible && IsVisible)
        {
            Msg(_window, "orderOut:", 0);
        }
    }

    /// <summary>Centres dialogs over their owner and the main window on the screen.</summary>
    private void Place()
    {
        if (OwnerWindow is { IsVisible: true } owner)
        {
            var o = Rect(owner._window, "frame");
            var f = Rect(_window, "frame");
            Msg(_window, "setFrameOrigin:", new CGPoint(Math.Round(o.X + (o.Width - f.Width) / 2), Math.Round(o.Y + (o.Height - f.Height) / 2)));
        }
        else
        {
            Msg(_window, "center");
        }
    }

    public void Activate() => Msg(_window, "makeKeyAndOrderFront:", 0);

    /// <summary>Takes a top-down BGRA frame.</summary>
    public void SetFrame(int width, int height, uint[] pixels)
    {
        // Let Core Graphics own the image memory: the managed array may move once this returns.
        nint context = CGBitmapContextCreate(null, (nuint)width, (nuint)height, 8, (nuint)width * 4, Rgb, 0x2000 | 6);
        if (context == 0)
        {
            return;
        }

        fixed (uint* source = pixels)
        {
            Buffer.MemoryCopy(source, CGBitmapContextGetData(context), (long)width * height * 4, (long)width * height * 4);
        }

        nint image = CGBitmapContextCreateImage(context);
        CGContextRelease(context);
        if (_image != 0)
        {
            CGImageRelease(_image);
        }

        _image = image;
        _imageWidth = width;
        _imageHeight = height;
        Msg(_view, "setNeedsDisplay:", true);
    }

    private void Draw()
    {
        nint context = Msg(Msg(Class("NSGraphicsContext"), "currentContext"), "CGContext");
        CGContextSetRGBFillColor(context, 0, 0, 0, 1);
        CGContextFillRect(context, new CGRect(0, 0, _width, _height));
        if (_image != 0)
        {
            CGContextSetInterpolationQuality(context, 1);
            CGContextDrawImage(context, new CGRect(0, _height - _imageHeight, _imageWidth, _imageHeight), _image);
        }
    }

    private static nint ViewClass => _viewClass != 0
        ? _viewClass
        : _viewClass = DefineClass("ChipShiftPlayerView", "NSView",
            ("drawRect:", (nint)(delegate* unmanaged<nint, nint, CGRect, void>)&DrawRect, "v@:{CGRect={CGPoint=dd}{CGSize=dd}}"),
            ("isOpaque", (nint)(delegate* unmanaged<nint, nint, byte>)&Yes, "c@:"),
            ("acceptsFirstResponder", (nint)(delegate* unmanaged<nint, nint, byte>)&Yes, "c@:"),
            ("acceptsFirstMouse:", (nint)(delegate* unmanaged<nint, nint, nint, byte>)&YesFor, "c@:@"),
            ("keyDown:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&KeyDown, "v@:@"),
            ("keyUp:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&KeyUp, "v@:@"),
            ("flagsChanged:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&FlagsChanged, "v@:@"),
            ("mouseDown:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&LeftDown, "v@:@"),
            ("mouseUp:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&LeftUp, "v@:@"),
            ("rightMouseDown:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&RightDown, "v@:@"),
            ("rightMouseUp:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&RightUp, "v@:@"),
            ("mouseMoved:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Moved, "v@:@"),
            ("mouseDragged:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Moved, "v@:@"),
            ("rightMouseDragged:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Moved, "v@:@"),
            ("scrollWheel:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Wheel, "v@:@"));

    private static void With(nint view, Action<MacOsPlayerWindow> action) => Guard(() =>
    {
        if (Views.TryGetValue(view, out var window))
        {
            action(window);
        }
    });

    [UnmanagedCallersOnly]
    private static void DrawRect(nint self, nint selector, CGRect dirty) => With(self, w => w.Draw());

    [UnmanagedCallersOnly]
    private static byte Yes(nint self, nint selector) => 1;

    [UnmanagedCallersOnly]
    private static byte YesFor(nint self, nint selector, nint argument) => 1;

    [UnmanagedCallersOnly]
    private static void KeyDown(nint self, nint selector, nint e) => With(self, w => w.Key(e, true));

    [UnmanagedCallersOnly]
    private static void KeyUp(nint self, nint selector, nint e) => With(self, w => w.Key(e, false));

    [UnmanagedCallersOnly]
    private static void FlagsChanged(nint self, nint selector, nint e) => With(self, w => w.Modifier(e));

    [UnmanagedCallersOnly]
    private static void LeftDown(nint self, nint selector, nint e) => With(self, w => w.Mouse(e, UInt(e, "clickCount") == 2
        ? 0x203u
        : 0x201u));

    [UnmanagedCallersOnly]
    private static void LeftUp(nint self, nint selector, nint e) => With(self, w => w.Mouse(e, 0x202));

    [UnmanagedCallersOnly]
    private static void RightDown(nint self, nint selector, nint e) => With(self, w => w.Mouse(e, UInt(e, "clickCount") == 2
        ? 0x206u
        : 0x204u));

    [UnmanagedCallersOnly]
    private static void RightUp(nint self, nint selector, nint e) => With(self, w => w.Mouse(e, 0x205));

    [UnmanagedCallersOnly]
    private static void Moved(nint self, nint selector, nint e) => With(self, w => w.Mouse(e, 0x200));

    [UnmanagedCallersOnly]
    private static void Wheel(nint self, nint selector, nint e) => With(self, w =>
    {
        double delta = Double(e, "scrollingDeltaY");
        if (Bool(e, "hasPreciseScrollingDeltas"))
        {
            delta /= 10;
        }

        if (delta != 0)
        {
            w.Mouse(e, 0x20A, (int)Math.Round(delta * 120));
        }
    });

    private (int X, int Y) Position(nint e)
    {
        var point = Point(_view, "convertPoint:fromView:", Point(e, "locationInWindow"), 0);
        return ((int)Math.Floor(point.X), (int)Math.Floor(_height - point.Y));
    }

    private static int Keys(nint e)
    {
        nuint buttons = UInt(Class("NSEvent"), "pressedMouseButtons"), flags = UInt(e, "modifierFlags");
        int keys = 0;
        if ((buttons & 1) != 0)
        {
            keys |= 1;
        }

        if ((buttons & 2) != 0)
        {
            keys |= 2;
        }

        if ((flags & ShiftFlag) != 0)
        {
            keys |= 4;
        }

        if ((flags & ControlFlag) != 0)
        {
            keys |= 8;
        }

        return keys;
    }

    private void Mouse(nint e, uint message, int wheel = 0)
    {
        var (x, y) = Position(e);
        _desktop.PostMouse(Handle, message, x, y, Keys(e), wheel);
    }

    private void Key(nint e, bool down)
    {
        if ((UInt(e, "modifierFlags") & CommandFlag) != 0)
        {
            // Command shortcuts belong to macOS (Quit, Hide).
            return;
        }

        int vk = VirtualKey(UShort(e, "keyCode"));
        if (vk == 0)
        {
            return;
        }

        bool repeat = down && (Bool(e, "isARepeat") || !_keysDown.Add(vk));
        if (!down)
        {
            _keysDown.Remove(vk);
        }

        _desktop.PostKey(Handle, vk, down, repeat, (UInt(e, "modifierFlags") & OptionFlag) != 0);
    }

    private void Modifier(nint e)
    {
        int vk = VirtualKey(UShort(e, "keyCode"));
        nuint flag = vk switch
        {
            0x10 => ShiftFlag,
            0x11 => ControlFlag,
            0x12 => OptionFlag,
            _ => 0
        };
        if (flag == 0)
        {
            return;
        }

        bool down = (UInt(e, "modifierFlags") & flag) != 0;
        if (down == _keysDown.Contains(vk))
        {
            return;
        }

        if (down)
        {
            _keysDown.Add(vk);
        }
        else
        {
            _keysDown.Remove(vk);
        }

        _desktop.PostKey(Handle, vk, down, false);
    }

    private void ReleaseKeys()
    {
        foreach (int vk in _keysDown)
        {
            _desktop.PostKey(Handle, vk, false, false);
        }

        _keysDown.Clear();
    }

    bool IWindowEvents.ShouldClose()
    {
        _desktop.PostClose(Handle);
        return false;
    }

    void IWindowEvents.BecameKey()
    {
        Msg(_window, "makeFirstResponder:", _view);
        Activated?.Invoke();
        _desktop.PostActivate(Handle, true);
    }

    void IWindowEvents.ResignedKey()
    {
        ReleaseKeys();
        _desktop.PostActivate(Handle, false);
    }

    public void CloseFromProgram()
    {
        if (OwnerWindow is not null)
        {
            Msg(OwnerWindow._window, "removeChildWindow:", _window);
        }

        AppKit.Forget(_window);
        Views.Remove(_view);
        Msg(_window, "orderOut:", 0);
        Msg(_window, "close");
        Release(_view);
        Release(_window);
        if (_image != 0)
        {
            CGImageRelease(_image);
            _image = 0;
        }
    }

    /// <summary>macOS virtual key codes (kVK_*) to Windows virtual keys.</summary>
    private static int VirtualKey(ushort code) => code switch
    {
        0 => 'A', 11 => 'B', 8 => 'C', 2 => 'D', 14 => 'E', 3 => 'F', 5 => 'G', 4 => 'H', 34 => 'I',
        38 => 'J', 40 => 'K', 37 => 'L', 46 => 'M', 45 => 'N', 31 => 'O', 35 => 'P', 12 => 'Q',
        15 => 'R', 1 => 'S', 17 => 'T', 32 => 'U', 9 => 'V', 13 => 'W', 7 => 'X', 16 => 'Y', 6 => 'Z',
        29 => '0', 18 => '1', 19 => '2', 20 => '3', 21 => '4', 23 => '5', 22 => '6', 26 => '7', 28 => '8', 25 => '9',
        82 => 0x60, 83 => 0x61, 84 => 0x62, 85 => 0x63, 86 => 0x64, 87 => 0x65, 88 => 0x66, 89 => 0x67, 91 => 0x68, 92 => 0x69,
        122 => 0x70, 120 => 0x71, 99 => 0x72, 118 => 0x73, 96 => 0x74, 97 => 0x75, 98 => 0x76, 100 => 0x77,
        101 => 0x78, 109 => 0x79, 103 => 0x7A, 111 => 0x7B,
        123 => 0x25, 126 => 0x26, 124 => 0x27, 125 => 0x28,
        36 or 76 => 0x0D, 53 => 0x1B, 51 => 0x08, 48 => 0x09, 49 => 0x20, 117 => 0x2E, 114 => 0x2D,
        115 => 0x24, 119 => 0x23, 116 => 0x21, 121 => 0x22,
        56 or 60 => 0x10, 59 or 62 => 0x11, 58 or 61 => 0x12,
        67 => 0x6A, 69 => 0x6B, 78 => 0x6D, 65 => 0x6E, 75 => 0x6F,
        41 => 0xBA, 24 => 0xBB, 43 => 0xBC, 27 => 0xBD, 47 => 0xBE, 44 => 0xBF, 50 => 0xC0,
        33 => 0xDB, 42 => 0xDC, 30 => 0xDD, 39 => 0xDE,
        _ => 0
    };
}
