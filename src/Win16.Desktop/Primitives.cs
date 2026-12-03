using System.Runtime.InteropServices;

namespace Win16_Desktop;

/// <summary>Half-open integer rectangle (Win32 RECT semantics).</summary>
public readonly record struct RectI(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public bool IsEmpty => Right <= Left || Bottom <= Top;

    public static RectI FromSize(int x, int y, int width, int height) => new(x, y, x + width, y + height);

    public RectI Offset(int dx, int dy) => new(Left + dx, Top + dy, Right + dx, Bottom + dy);

    public RectI Inflate(int dx, int dy) => new(Left - dx, Top - dy, Right + dx, Bottom + dy);

    public RectI Intersect(RectI other)
    {
        var r = new RectI(Math.Max(Left, other.Left), Math.Max(Top, other.Top), Math.Min(Right, other.Right), Math.Min(Bottom, other.Bottom));
        return r.IsEmpty
            ? default
            : r;
    }

    public RectI Union(RectI other) => IsEmpty
        ? other
        : other.IsEmpty
            ? this
            : new(Math.Min(Left, other.Left), Math.Min(Top, other.Top), Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));

    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;

    public bool Contains(RectI other) => other.IsEmpty || other.Left >= Left && other.Top >= Top && other.Right <= Right && other.Bottom <= Bottom;
}

/// <summary>A set of non-overlapping rectangles, enough for update regions and window clipping.</summary>
public sealed class Region
{
    private readonly List<RectI> _rects = [];

    public Region()
    {
    }

    public Region(RectI rect)
    {
        if (!rect.IsEmpty)
        {
            _rects.Add(rect);
        }
    }

    public IReadOnlyList<RectI> Rects => _rects;
    public bool IsEmpty => _rects.Count == 0;

    public RectI Bounds
    {
        get
        {
            RectI bounds = default;
            foreach (var r in _rects)
            {
                bounds = bounds.Union(r);
            }

            return bounds;
        }
    }

    public Region Clone()
    {
        var copy = new Region();
        copy._rects.AddRange(_rects);
        return copy;
    }

    public void Clear() => _rects.Clear();

    public void Union(RectI rect)
    {
        if (rect.IsEmpty)
        {
            return;
        }

        Subtract(rect);
        _rects.Add(rect);
        if (_rects.Count > 64)
        {
            // Keep update regions cheap: a bounding rectangle is always a valid superset.
            var bounds = Bounds;
            _rects.Clear();
            _rects.Add(bounds);
        }
    }

    public void Union(Region other)
    {
        foreach (var r in other._rects)
        {
            Union(r);
        }
    }

    public void Subtract(RectI cut)
    {
        if (cut.IsEmpty || _rects.Count == 0)
        {
            return;
        }

        var result = new List<RectI>(_rects.Count + 4);
        foreach (var r in _rects)
        {
            var i = r.Intersect(cut);
            if (i.IsEmpty)
            {
                result.Add(r);
                continue;
            }

            Add(result, new(r.Left, r.Top, r.Right, i.Top));
            Add(result, new(r.Left, i.Bottom, r.Right, r.Bottom));
            Add(result, new(r.Left, i.Top, i.Left, i.Bottom));
            Add(result, new(i.Right, i.Top, r.Right, i.Bottom));
        }

        _rects.Clear();
        _rects.AddRange(result);

        static void Add(List<RectI> list, RectI r)
        {
            if (!r.IsEmpty)
            {
                list.Add(r);
            }
        }
    }

    public void Intersect(RectI clip)
    {
        for (int i = _rects.Count - 1; i >= 0; i--)
        {
            var r = _rects[i].Intersect(clip);
            if (r.IsEmpty)
            {
                _rects.RemoveAt(i);
            }
            else
            {
                _rects[i] = r;
            }
        }
    }

    public void Intersect(Region other)
    {
        var result = new List<RectI>();
        foreach (var a in _rects)
        {
            foreach (var b in other._rects)
            {
                var r = a.Intersect(b);
                if (!r.IsEmpty)
                {
                    result.Add(r);
                }
            }
        }

        _rects.Clear();
        _rects.AddRange(result);
    }

    public void Offset(int dx, int dy)
    {
        for (int i = 0; i < _rects.Count; i++)
        {
            _rects[i] = _rects[i].Offset(dx, dy);
        }
    }
}

/// <summary>Reads and writes Win64 structures that the Win16 adapters marshal for the backend.</summary>
internal static class Native
{
    public static int I32(nint p, int offset) => Marshal.ReadInt32(p, offset);

    public static uint U32(nint p, int offset) => unchecked((uint)Marshal.ReadInt32(p, offset));

    public static ushort U16(nint p, int offset) => unchecked((ushort)Marshal.ReadInt16(p, offset));

    public static short S16(nint p, int offset) => Marshal.ReadInt16(p, offset);

    public static nint Ptr(nint p, int offset) => Marshal.ReadIntPtr(p, offset);

    public static void W32(nint p, int offset, int value) => Marshal.WriteInt32(p, offset, value);

    public static void W16(nint p, int offset, int value) => Marshal.WriteInt16(p, offset, unchecked((short)value));

    public static void WP(nint p, int offset, nint value) => Marshal.WriteIntPtr(p, offset, value);

    public static string? Wide(nint p) => p == 0
        ? null
        : Marshal.PtrToStringUni(p);

    public static RectI ReadRect(nint p) => new(I32(p, 0), I32(p, 4), I32(p, 8), I32(p, 12));

    public static void WriteRect(nint p, RectI r)
    {
        W32(p, 0, r.Left);
        W32(p, 4, r.Top);
        W32(p, 8, r.Right);
        W32(p, 12, r.Bottom);
    }

    /// <summary>Copies text into a caller buffer of <paramref name="capacity"/> UTF-16 units, NUL terminated.</summary>
    public static int CopyText(string text, nint buffer, int capacity)
    {
        if (buffer == 0 || capacity <= 0)
        {
            return 0;
        }

        int n = Math.Min(text.Length, capacity - 1);
        for (int i = 0; i < n; i++)
        {
            Marshal.WriteInt16(buffer, i * 2, (short)text[i]);
        }

        Marshal.WriteInt16(buffer, n * 2, 0);
        return n;
    }

    public static nint MakeLong(int low, int high) => (nint)(uint)((low & 0xffff) | (high & 0xffff) << 16);
}

/// <summary>Win32 constants used by the desktop subset.</summary>
internal static class W
{
    public const uint WM_CREATE = 0x01, WM_DESTROY = 0x02, WM_MOVE = 0x03, WM_SIZE = 0x05, WM_ACTIVATE = 0x06, WM_SETFOCUS = 0x07, WM_KILLFOCUS = 0x08, WM_ENABLE = 0x0A, WM_SETTEXT = 0x0C, WM_GETTEXT = 0x0D, WM_GETTEXTLENGTH = 0x0E, WM_PAINT = 0x0F, WM_CLOSE = 0x10, WM_QUIT = 0x12, WM_ERASEBKGND = 0x14, WM_SHOWWINDOW = 0x18, WM_ACTIVATEAPP = 0x1C, WM_SETCURSOR = 0x20, WM_SETFONT = 0x30, WM_GETFONT = 0x31, WM_NCCREATE = 0x81, WM_NCDESTROY = 0x82, WM_GETDLGCODE = 0x87;
    public const uint WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_CHAR = 0x102, WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105, WM_SYSCHAR = 0x106, WM_INITDIALOG = 0x110, WM_COMMAND = 0x111, WM_SYSCOMMAND = 0x112, WM_TIMER = 0x113, WM_INITMENU = 0x116, WM_INITMENUPOPUP = 0x117;
    public const uint WM_CTLCOLORMSGBOX = 0x132, WM_CTLCOLOREDIT = 0x133, WM_CTLCOLORLISTBOX = 0x134, WM_CTLCOLORBTN = 0x135, WM_CTLCOLORDLG = 0x136, WM_CTLCOLORSCROLLBAR = 0x137, WM_CTLCOLORSTATIC = 0x138;
    public const uint WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202, WM_LBUTTONDBLCLK = 0x203, WM_RBUTTONDOWN = 0x204, WM_RBUTTONUP = 0x205, WM_RBUTTONDBLCLK = 0x206, WM_MOUSEWHEEL = 0x20A;
    public const uint MM_MCINOTIFY = 0x3B9, WM_USER = 0x400;
    public const uint WS_POPUP = 0x80000000, WS_CHILD = 0x40000000, WS_MINIMIZE = 0x20000000, WS_VISIBLE = 0x10000000, WS_DISABLED = 0x08000000, WS_CLIPSIBLINGS = 0x04000000, WS_CLIPCHILDREN = 0x02000000, WS_CAPTION = 0x00C00000, WS_BORDER = 0x00800000, WS_DLGFRAME = 0x00400000, WS_VSCROLL = 0x00200000, WS_HSCROLL = 0x00100000, WS_SYSMENU = 0x00080000, WS_THICKFRAME = 0x00040000, WS_GROUP = 0x00020000, WS_TABSTOP = 0x00010000, WS_MAXIMIZEBOX = 0x00010000;
    public const int CW_USEDEFAULT = int.MinValue;
    public const int COLOR_BTNFACE = 15, COLOR_WINDOW = 5, COLOR_WINDOWTEXT = 8, COLOR_BTNSHADOW = 16, COLOR_GRAYTEXT = 17, COLOR_HIGHLIGHT = 13, COLOR_HIGHLIGHTTEXT = 14;
    public const int VK_BACK = 0x08, VK_TAB = 0x09, VK_RETURN = 0x0D, VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_ESCAPE = 0x1B, VK_SPACE = 0x20, VK_PRIOR = 0x21, VK_NEXT = 0x22, VK_END = 0x23, VK_HOME = 0x24, VK_LEFT = 0x25, VK_UP = 0x26, VK_RIGHT = 0x27, VK_DOWN = 0x28, VK_DELETE = 0x2E;
    public const int IDOK = 1, IDCANCEL = 2;

    /// <summary>Classic Windows system colors as COLORREF (0x00BBGGRR).</summary>
    public static uint SystemColor(int index) => index switch
    {
        0 => 0xC0C0C0, // scrollbar
        1 => 0x808000, // background
        2 => 0x800000, // active caption
        3 => 0x808080, // inactive caption
        4 => 0xC0C0C0, // menu
        5 => 0xFFFFFF, // window
        6 => 0x000000, // window frame
        7 => 0x000000, // menu text
        8 => 0x000000, // window text
        9 => 0xFFFFFF, // caption text
        10 => 0xC0C0C0,
        11 => 0xC0C0C0,
        12 => 0x808080, // app workspace
        13 => 0x800000, // highlight
        14 => 0xFFFFFF, // highlight text
        15 => 0xC0C0C0, // button face
        16 => 0x808080, // button shadow
        17 => 0x808080, // gray text
        18 => 0x000000, // button text
        19 => 0xC0C0C0,
        20 => 0xFFFFFF, // button highlight
        21 => 0x000000, // 3D dark shadow
        22 => 0xDFDFDF, // 3D light
        _ => 0xC0C0C0
    };
}
