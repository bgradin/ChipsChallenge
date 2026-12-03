using System.Runtime.InteropServices;
using System.Text;

namespace Win16_Desktop;

internal sealed class ButtonState
{
    public bool Pressed, Tracking;
    public int Check;
}

internal sealed class StaticState
{
    public nint Icon;
    public int IconResource = -1;
}

internal sealed class EditState
{
    public int Anchor, Caret, Limit = 30000, Scroll;
    public bool Modified, ReadOnly;
}

internal sealed class ListBoxState
{
    public readonly List<(string Text, nint Data)> Items = [];
    public int Selected = -1, Top;
    public int[] Tabs = [];
    public bool Tracking;
}

internal sealed class GdiIcon(Surface image) : GdiObject
{
    public Surface Image { get; } = image;
}

internal sealed class GdiCursor : GdiObject;

public sealed partial class Win32Desktop
{
    private const int BN_CLICKED = 0, EN_CHANGE = 0x300, EN_UPDATE = 0x400, LBN_SELCHANGE = 1, LBN_DBLCLK = 2;

    private GdiFont ControlFont(DesktopWindow w) => Get<GdiFont>(w.Font) ?? DialogFont;

    private void Notify(DesktopWindow control, int code)
    {
        if (control.Parent is { } parent)
        {
            Send(parent, W.WM_COMMAND, (nint)(uint)((ushort)control.Id | code << 16), control.Handle);
        }
    }

    private nint ControlBrush(DesktopWindow control, uint message, nint hdc)
    {
        nint brush = control.Parent is { } parent
            ? Send(parent, message, hdc, control.Handle)
            : 0;
        return brush != 0 && Brush(brush) is not null
            ? brush
            : DefWindowProc(control, message, hdc, control.Handle);
    }

    private void Fill(nint hdc, RectI r, uint colorRef) => FillRect(hdc, r, new GdiBrush(colorRef));

    private void Bevel(nint hdc, RectI r, bool sunken, bool thick = true)
    {
        uint light = W.SystemColor(20), shadow = W.SystemColor(16), dark = W.SystemColor(21), face = W.SystemColor(22);
        void Frame(RectI rect, uint topLeft, uint bottomRight)
        {
            Fill(hdc, rect with
            {
                Bottom = rect.Top + 1
            }, topLeft);
            Fill(hdc, rect with
            {
                Right = rect.Left + 1
            }, topLeft);
            Fill(hdc, rect with
            {
                Top = rect.Bottom - 1
            }, bottomRight);
            Fill(hdc, rect with
            {
                Left = rect.Right - 1
            }, bottomRight);
        }

        if (sunken)
        {
            Frame(r, shadow, light);
            if (thick)
            {
                Frame(r.Inflate(-1, -1), dark, face);
            }
        }
        else
        {
            Frame(r, light, dark);
            if (thick)
            {
                Frame(r.Inflate(-1, -1), face, shadow);
            }
        }
    }

    private void FocusRect(nint hdc, RectI r)
    {
        var dc = Get<Dc>(hdc);
        if (dc is null || !Target(dc, out var surface, out var clip, out int ox, out int oy))
        {
            return;
        }

        r = r.Offset(ox, oy);
        unsafe
        {
            void Dot(int x, int y)
            {
                if (((x + y) & 1) != 0)
                {
                    return;
                }

                foreach (var c in clip.Rects)
                {
                    if (c.Contains(x, y) && surface.Bounds.Contains(x, y))
                    {
                        surface.Pixels[y * surface.Stride + x] ^= 0x00FFFFFF;
                        break;
                    }
                }
            }

            for (int x = r.Left; x < r.Right; x++)
            {
                Dot(x, r.Top);
                Dot(x, r.Bottom - 1);
            }

            for (int y = r.Top + 1; y < r.Bottom - 1; y++)
            {
                Dot(r.Left, y);
                Dot(r.Right - 1, y);
            }
        }

        surface.Dirty = true;
    }

    private int PaintText(nint hdc, GdiFont font, string text, RectI rect, uint format, uint color, bool disabled)
    {
        var dc = Get<Dc>(hdc)!;
        var oldFont = dc.Font;
        uint oldColor = dc.TextColor;
        int oldMode = dc.BkMode;
        dc.Font = font;
        dc.BkMode = 1;
        int result;
        if (disabled)
        {
            dc.TextColor = W.SystemColor(20);
            var shifted = rect.Offset(1, 1);
            DrawText(hdc, text, ref shifted, format);
            dc.TextColor = W.SystemColor(W.COLOR_GRAYTEXT);
        }
        else
        {
            dc.TextColor = color;
        }

        result = DrawText(hdc, text, ref rect, format);
        dc.Font = oldFont;
        dc.TextColor = oldColor;
        dc.BkMode = oldMode;
        return result;
    }

    // ---------------------------------------------------------------- button

    private nint ButtonProc(DesktopWindow w, uint message, nint wParam, nint lParam)
    {
        var state = (ButtonState)(w.Control ??= new ButtonState());
        int kind = (int)(w.Style & 0xF);
        switch (message)
        {
            case W.WM_PAINT:
                {
                    nint hdc = BeginPaint(w, 0);
                    PaintButton(w, state, kind, hdc);
                    ReleaseDC(hdc);
                    return 0;
                }

            case W.WM_ERASEBKGND:
                return 1;
            case W.WM_LBUTTONDOWN or W.WM_LBUTTONDBLCLK:
                if (kind == 7)
                {
                    return 0;
                }

                SetFocus(w);
                _capture = w;
                state.Tracking = state.Pressed = true;
                Invalidate(w, null, false);
                return 0;
            case W.WM_MOUSEMOVE when state.Tracking:
                {
                    bool inside = w.Client.Contains((short)lParam, (short)(lParam >> 16));
                    if (inside != state.Pressed)
                    {
                        state.Pressed = inside;
                        Invalidate(w, null, false);
                    }

                    return 0;
                }

            case W.WM_LBUTTONUP when state.Tracking:
                {
                    state.Tracking = false;
                    if (_capture == w)
                    {
                        _capture = null;
                    }

                    bool click = state.Pressed;
                    state.Pressed = false;
                    Invalidate(w, null, false);
                    if (click)
                    {
                        Click(w, state, kind);
                    }

                    return 0;
                }

            case W.WM_KEYDOWN when wParam == W.VK_SPACE:
                state.Pressed = true;
                Invalidate(w, null, false);
                return 0;
            case W.WM_KEYUP when wParam == W.VK_SPACE && state.Pressed:
                state.Pressed = false;
                Invalidate(w, null, false);
                Click(w, state, kind);
                return 0;
            case W.WM_SETFOCUS or W.WM_KILLFOCUS:
                if (message == W.WM_KILLFOCUS)
                {
                    state.Pressed = state.Tracking = false;
                }

                Invalidate(w, null, false);
                return 0;
            case W.WM_GETDLGCODE:
                return kind switch
                {
                    1 => 0x2010,
                    0 => 0x2020,
                    4 or 9 => 0x2040,
                    7 => 0x2000 | 0x100,
                    _ => 0x2000
                };
            case W.WM_ENABLE:
                Invalidate(w, null, false);
                return 0;
            case 0xF0: // BM_GETCHECK
                return state.Check;
            case 0xF1: // BM_SETCHECK
                if (state.Check != (int)wParam)
                {
                    state.Check = (int)wParam;
                    if (kind is 4 or 9 && state.Check != 0)
                    {
                        w.Style |= W.WS_TABSTOP;
                    }

                    Invalidate(w, null, false);
                }

                return 0;
            case 0xF2: // BM_GETSTATE
                return state.Check | (state.Pressed
                    ? 4
                    : 0) | (_focus == w
                    ? 8
                    : 0);
            case 0xF3:
                state.Pressed = wParam != 0;
                Invalidate(w, null, false);
                return 0;
            case 0xF4: // BM_SETSTYLE
                w.Style = w.Style & ~0xFFFFu | (uint)(wParam & 0xFFFF);
                if (lParam != 0)
                {
                    Invalidate(w, null, false);
                }

                return 0;
            case 0xF5: // BM_CLICK
                Click(w, state, kind);
                return 0;
            case W.WM_SETTEXT:
                DefWindowProc(w, message, wParam, lParam);
                Invalidate(w, null, false);
                return 1;
            default:
                return DefWindowProc(w, message, wParam, lParam);
        }
    }

    private void Click(DesktopWindow w, ButtonState state, int kind)
    {
        switch (kind)
        {
            case 3:
                state.Check = state.Check == 0
                    ? 1
                    : 0;
                Invalidate(w, null, false);
                break;
            case 6:
                state.Check = (state.Check + 1) % 3;
                Invalidate(w, null, false);
                break;
            case 9:
                if (w.Parent is { } parent)
                {
                    int index = parent.Children.IndexOf(w);
                    int start = index;
                    while (start > 0 && (parent.Children[start].Style & W.WS_GROUP) == 0)
                    {
                        start--;
                    }

                    for (int i = start; i < parent.Children.Count; i++)
                    {
                        var c = parent.Children[i];
                        if (i > start && (c.Style & W.WS_GROUP) != 0)
                        {
                            break;
                        }

                        if (c != w && c.Class.Name == "Button" && (c.Style & 0xF) == 9)
                        {
                            Send(c, 0xF1, 0, 0);
                        }
                    }
                }

                Send(w, 0xF1, 1, 0);
                break;
        }

        Notify(w, BN_CLICKED);
    }

    private void PaintButton(DesktopWindow w, ButtonState state, int kind, nint hdc)
    {
        var font = ControlFont(w);
        var r = w.Client;
        bool focused = _focus == w, disabled = !w.Enabled;
        string text = w.Text;
        if (kind <= 1)
        {
            Fill(hdc, r, W.SystemColor(W.COLOR_BTNFACE));
            bool isDefault = kind == 1 || focused;
            var face = r;
            if (isDefault)
            {
                FrameRect(hdc, r, new GdiBrush(0));
                face = r.Inflate(-1, -1);
            }

            if (state.Pressed)
            {
                FrameRect(hdc, face, new GdiBrush(W.SystemColor(16)));
            }
            else
            {
                Bevel(hdc, face, false);
            }

            var label = face.Inflate(-2, -2);
            if (state.Pressed)
            {
                label = label.Offset(1, 1);
            }

            PaintText(hdc, font, text, label, 0x25, W.SystemColor(18), disabled);
            if (focused)
            {
                FocusRect(hdc, face.Inflate(-3, -3));
            }

            return;
        }

        nint brush = ControlBrush(w, W.WM_CTLCOLORBTN, hdc);
        FillRect(hdc, r, Brush(brush) ?? new GdiBrush(W.SystemColor(W.COLOR_BTNFACE)));
        uint textColor = Get<Dc>(hdc)?.TextColor ?? 0;
        if (kind == 7)
        {
            int half = font.Height / 2;
            var frame = r with
            {
                Top = r.Top + half
            };
            FrameRect(hdc, frame, new GdiBrush(W.SystemColor(16)));
            FrameRect(hdc, frame.Offset(1, 1) with
            {
                Right = frame.Right,
                Bottom = frame.Bottom
            }, new GdiBrush(W.SystemColor(20)));
            if (text.Length != 0)
            {
                var measure = new RectI(r.Left + 8, r.Top, r.Right - 8, r.Top + font.Height);
                var calc = measure;
                var dc = Get<Dc>(hdc)!;
                var old = dc.Font;
                dc.Font = font;
                DrawText(hdc, text, ref calc, 0x420);
                dc.Font = old;
                FillRect(hdc, calc.Inflate(2, 0), Brush(brush) ?? new GdiBrush(W.SystemColor(W.COLOR_BTNFACE)));
                PaintText(hdc, font, text, measure, 0x20, textColor, disabled);
            }

            return;
        }

        int box = 13;
        var check = RectI.FromSize(r.Left, r.Top + (r.Height - box) / 2, box, box);
        bool radio = kind is 4 or 9;
        if (radio)
        {
            var dc = Get<Dc>(hdc)!;
            if (Target(dc, out var surface, out var clip, out int ox, out int oy))
            {
                float cx = check.Left + ox + 6.5f, cy = check.Top + oy + 6.5f;
                Raster.FillRing(surface, clip, cx, cy, 0, 6, Raster.Pixel(state.Pressed || disabled
                    ? W.SystemColor(15)
                    : 0xFFFFFF));
                Raster.FillRing(surface, clip, cx, cy, 5, 6, Raster.Pixel(W.SystemColor(16)));
                if (state.Check != 0)
                {
                    Raster.FillRing(surface, clip, cx, cy, 0, 2.5f, Raster.Pixel(disabled
                        ? W.SystemColor(16)
                        : 0));
                }

                surface.Dirty = true;
            }
        }
        else
        {
            Fill(hdc, check, state.Pressed || disabled
                ? W.SystemColor(15)
                : 0xFFFFFF);
            Bevel(hdc, check, true);
            if (state.Check != 0)
            {
                uint mark = state.Check == 2 || disabled
                    ? W.SystemColor(16)
                    : 0;
                var dc = Get<Dc>(hdc)!;
                var oldPen = dc.Pen;
                dc.Pen = new GdiPen(mark);
                for (int i = 0; i < 3; i++)
                {
                    Line(hdc, check.Left + 3, check.Top + 5 + i, check.Left + 5, check.Top + 7 + i);
                    Line(hdc, check.Left + 5, check.Top + 7 + i, check.Left + 10, check.Top + 2 + i);
                }

                dc.Pen = oldPen;
            }
        }

        var labelRect = r with
        {
            Left = r.Left + box + 4
        };
        PaintText(hdc, font, text, labelRect, 0x24, textColor, disabled);
        if (focused && text.Length != 0)
        {
            var calc = labelRect;
            var dc = Get<Dc>(hdc)!;
            var old = dc.Font;
            dc.Font = font;
            DrawText(hdc, text, ref calc, 0x424);
            dc.Font = old;
            int top = r.Top + (r.Height - calc.Height) / 2;
            FocusRect(hdc, new RectI(calc.Left - 1, top - 1, calc.Right + 1, top + calc.Height + 1));
        }
    }

    // ---------------------------------------------------------------- static

    private nint StaticProc(DesktopWindow w, uint message, nint wParam, nint lParam)
    {
        var state = (StaticState)(w.Control ??= new StaticState());
        int kind = (int)(w.Style & 0x1F);
        switch (message)
        {
            case W.WM_PAINT:
                {
                    nint hdc = BeginPaint(w, 0);
                    PaintStatic(w, state, kind, hdc);
                    ReleaseDC(hdc);
                    return 0;
                }

            case W.WM_ERASEBKGND:
                return 1;
            case 0x170: // STM_SETICON
                {
                    nint old = state.Icon;
                    state.Icon = wParam;
                    if (kind == 3 && Get<GdiIcon>(wParam) is { } icon)
                    {
                        // Icon statics size themselves to the image, as in Win32.
                        MoveWindow(w, w.Rect.Left, w.Rect.Top, icon.Image.Width, icon.Image.Height, false, true, notify: false);
                    }

                    Invalidate(w, null, true);
                    return old;
                }

            case 0x171:
                return state.Icon;
            case W.WM_SETTEXT:
                DefWindowProc(w, message, wParam, lParam);
                Invalidate(w, null, true);
                return 1;
            case W.WM_ENABLE:
                Invalidate(w, null, true);
                return 0;
            default:
                return DefWindowProc(w, message, wParam, lParam);
        }
    }

    private void PaintStatic(DesktopWindow w, StaticState state, int kind, nint hdc)
    {
        var r = w.Client;
        switch (kind)
        {
            case 4 or 5 or 6:
                Fill(hdc, r, kind switch
                {
                    4 => 0,
                    5 => W.SystemColor(16),
                    _ => 0xFFFFFF
                });
                return;
            case 7 or 8 or 9:
                FrameRect(hdc, r, new GdiBrush(kind switch
                {
                    7 => 0,
                    8 => W.SystemColor(16),
                    _ => 0xFFFFFF
                }));
                return;
            case 0x10 or 0x11 or 0x12:
                Bevel(hdc, r, true, false);
                return;
        }

        nint brush = ControlBrush(w, W.WM_CTLCOLORSTATIC, hdc);
        var fill = Brush(brush);
        if (fill is not null && !fill.Hollow)
        {
            FillRect(hdc, r, fill);
        }

        if (kind == 3)
        {
            if (Get<GdiIcon>(state.Icon) is { } icon)
            {
                DrawIcon(hdc, 0, 0, icon);
            }

            return;
        }

        uint format = kind switch
        {
            1 => 0x51u,
            2 => 0x52u,
            0xB or 0xC => 0x40u,
            _ => 0x50u
        };
        if ((w.Style & 0x80) != 0)
        {
            format |= 0x800;
        }

        uint color = Get<Dc>(hdc)?.TextColor ?? 0;
        PaintText(hdc, ControlFont(w), w.Text, r, format, color, !w.Enabled);
    }

    internal void DrawIcon(nint hdc, int x, int y, GdiIcon icon)
    {
        var dc = Get<Dc>(hdc);
        if (dc is null || !Target(dc, out var surface, out var clip, out int ox, out int oy))
        {
            return;
        }

        var image = icon.Image;
        int left = x + ox, top = y + oy;
        unsafe
        {
            foreach (var c in clip.Rects)
            {
                var area = c.Intersect(RectI.FromSize(left, top, image.Width, image.Height)).Intersect(surface.Bounds);
                for (int py = area.Top; py < area.Bottom; py++)
                {
                    uint* d = surface.Pixels + py * surface.Stride;
                    uint* s = image.Pixels + (py - top) * image.Stride;
                    for (int px = area.Left; px < area.Right; px++)
                    {
                        uint p = s[px - left];
                        uint a = p >> 24;
                        if (a == 255)
                        {
                            d[px] = p;
                        }
                        else if (a != 0)
                        {
                            uint q = d[px];
                            uint Blend(int shift) => ((p >> shift & 0xFF) + (q >> shift & 0xFF) * (255 - a) / 255) << shift;
                            d[px] = 0xFF000000u | Blend(16) | Blend(8) | Blend(0);
                        }
                    }
                }
            }
        }

        surface.Dirty = true;
    }

    /// <summary>Decodes an icon resource image (DIB with doubled height: XOR then AND mask) to premultiplied BGRA.</summary>
    internal nint CreateIcon(nint bits, int size)
    {
        if (bits == 0 || size < 40)
        {
            return 0;
        }

        var data = new byte[size];
        Marshal.Copy(bits, data, 0, size);
        int headerSize = BitConverter.ToInt32(data, 0);
        int width = BitConverter.ToInt32(data, 4), height = Math.Abs(BitConverter.ToInt32(data, 8)) / 2;
        int depth = BitConverter.ToUInt16(data, 14);
        uint used = BitConverter.ToUInt32(data, 32);
        int colors = depth <= 8
            ? (int)(used != 0
                ? used
                : 1u << depth)
            : 0;
        int xorOffset = headerSize + colors * 4;
        int xorStride = (width * depth + 31) / 32 * 4, andStride = (width + 31) / 32 * 4;
        int andOffset = xorOffset + xorStride * height;
        var header = data.AsSpan(0, xorOffset).ToArray();
        BitConverter.TryWriteBytes(header.AsSpan(8), height);
        var (_, _, pixels) = Raster.DecodeDib(header, data.AsSpan(xorOffset, Math.Min(xorStride * height, data.Length - xorOffset)), 0);
        var image = new Surface(width, height, 0);
        unsafe
        {
            for (int y = 0; y < height; y++)
            {
                int row = height - 1 - y;
                for (int x = 0; x < width; x++)
                {
                    int maskAt = andOffset + row * andStride + (x >> 3);
                    bool transparent = maskAt < data.Length && (data[maskAt] >> (7 - (x & 7)) & 1) != 0;
                    image.Pixels[y * image.Stride + x] = transparent
                        ? 0
                        : pixels[y * width + x] | 0xFF000000;
                }
            }
        }

        return NewHandle(new GdiIcon(image));
    }

    // ---------------------------------------------------------------- edit

    private nint EditProc(DesktopWindow w, uint message, nint wParam, nint lParam)
    {
        var state = (EditState)(w.Control ??= new EditState());
        switch (message)
        {
            case W.WM_PAINT:
                {
                    nint hdc = BeginPaint(w, 0);
                    PaintEdit(w, state, hdc);
                    ReleaseDC(hdc);
                    return 0;
                }

            case W.WM_ERASEBKGND:
                return 1;
            case W.WM_SETTEXT:
                w.Text = Native.Wide(lParam) ?? "";
                if (w.Text.Length > state.Limit)
                {
                    w.Text = w.Text[..state.Limit];
                }

                state.Anchor = state.Caret = 0;
                state.Scroll = 0;
                state.Modified = false;
                Invalidate(w, null, true);
                Notify(w, EN_CHANGE);
                return 1;
            case W.WM_GETDLGCODE:
                return 0x80 | 0x08 | 0x01;
            case W.WM_SETFOCUS or W.WM_KILLFOCUS or W.WM_ENABLE:
                Invalidate(w, null, true);
                return 0;
            case W.WM_LBUTTONDOWN or W.WM_LBUTTONDBLCLK:
                {
                    SetFocus(w);
                    int index = IndexAt(w, state, (short)lParam);
                    if (message == W.WM_LBUTTONDBLCLK)
                    {
                        state.Anchor = 0;
                        state.Caret = w.Text.Length;
                    }
                    else
                    {
                        state.Anchor = state.Caret = index;
                        _capture = w;
                    }

                    Invalidate(w, null, true);
                    return 0;
                }

            case W.WM_MOUSEMOVE when _capture == w:
                state.Caret = IndexAt(w, state, (short)lParam);
                Invalidate(w, null, true);
                return 0;
            case W.WM_LBUTTONUP when _capture == w:
                _capture = null;
                return 0;
            case W.WM_KEYDOWN:
                {
                    bool shift = (_keys[W.VK_SHIFT] & 0x80) != 0;
                    int caret = state.Caret;
                    switch ((int)wParam)
                    {
                        case W.VK_LEFT:
                            caret = Math.Max(0, caret - 1);
                            break;
                        case W.VK_RIGHT:
                            caret = Math.Min(w.Text.Length, caret + 1);
                            break;
                        case W.VK_HOME:
                            caret = 0;
                            break;
                        case W.VK_END:
                            caret = w.Text.Length;
                            break;
                        case W.VK_DELETE:
                            if (!state.ReadOnly)
                            {
                                if (state.Anchor == state.Caret && state.Caret < w.Text.Length)
                                {
                                    state.Anchor = state.Caret + 1;
                                }

                                Replace(w, state, "");
                            }

                            return 0;
                        default:
                            return 0;
                    }

                    state.Caret = caret;
                    if (!shift)
                    {
                        state.Anchor = caret;
                    }

                    Invalidate(w, null, true);
                    return 0;
                }

            case W.WM_CHAR:
                {
                    char ch = (char)wParam;
                    if (state.ReadOnly)
                    {
                        return 0;
                    }

                    if (ch == '\b')
                    {
                        if (state.Anchor == state.Caret && state.Caret > 0)
                        {
                            state.Anchor = state.Caret - 1;
                        }

                        Replace(w, state, "");
                        return 0;
                    }

                    if (ch == 1)
                    {
                        state.Anchor = 0;
                        state.Caret = w.Text.Length;
                        Invalidate(w, null, true);
                        return 0;
                    }

                    if (ch < ' ')
                    {
                        return 0;
                    }

                    if ((w.Style & 8) != 0)
                    {
                        ch = char.ToUpperInvariant(ch);
                    }
                    else if ((w.Style & 0x10) != 0)
                    {
                        ch = char.ToLowerInvariant(ch);
                    }

                    if ((w.Style & 0x2000) != 0 && !char.IsDigit(ch))
                    {
                        _presenter.Beep(0);
                        return 0;
                    }

                    Replace(w, state, ch.ToString());
                    return 0;
                }

            case 0xB0: // EM_GETSEL
                {
                    int start = Math.Min(state.Anchor, state.Caret), end = Math.Max(state.Anchor, state.Caret);
                    if (wParam != 0)
                    {
                        Marshal.WriteInt32(wParam, start);
                    }

                    if (lParam != 0)
                    {
                        Marshal.WriteInt32(lParam, end);
                    }

                    return Native.MakeLong(start, end);
                }

            case 0xB1: // EM_SETSEL
                {
                    int start = (int)wParam, end = (int)lParam;
                    int length = w.Text.Length;
                    if (start < 0)
                    {
                        state.Anchor = state.Caret;
                    }
                    else
                    {
                        state.Anchor = Math.Min(start, length);
                        state.Caret = end < 0 || end > length
                            ? length
                            : end;
                    }

                    Invalidate(w, null, true);
                    return 1;
                }

            case 0xC2: // EM_REPLACESEL
                Replace(w, state, Native.Wide(lParam) ?? "");
                return 0;
            case 0xB8:
                return state.Modified
                    ? 1
                    : 0;
            case 0xB9:
                state.Modified = wParam != 0;
                return 0;
            case 0xC5 or 0x415: // EM_LIMITTEXT (Win32 and Win16 numbers)
                state.Limit = wParam == 0
                    ? 30000
                    : (int)wParam;
                return 0;
            case 0xCF:
                state.ReadOnly = wParam != 0;
                Invalidate(w, null, true);
                return 1;
            default:
                return DefWindowProc(w, message, wParam, lParam);
        }
    }

    private void Replace(DesktopWindow w, EditState state, string insert)
    {
        int start = Math.Min(state.Anchor, state.Caret), end = Math.Max(state.Anchor, state.Caret);
        start = Math.Clamp(start, 0, w.Text.Length);
        end = Math.Clamp(end, start, w.Text.Length);
        if (w.Text.Length - (end - start) + insert.Length > state.Limit)
        {
            insert = insert[..Math.Max(0, state.Limit - (w.Text.Length - (end - start)))];
            if (insert.Length == 0 && start == end)
            {
                _presenter.Beep(0);
                return;
            }
        }

        if (start == end && insert.Length == 0)
        {
            return;
        }

        w.Text = w.Text[..start] + insert + w.Text[end..];
        state.Anchor = state.Caret = start + insert.Length;
        state.Modified = true;
        Invalidate(w, null, true);
        Notify(w, EN_UPDATE);
        Notify(w, EN_CHANGE);
    }

    private string Shown(DesktopWindow w) => (w.Style & 0x20) != 0
        ? new string('*', w.Text.Length)
        : w.Text;

    private int IndexAt(DesktopWindow w, EditState state, int x)
    {
        var font = ControlFont(w);
        string shown = Shown(w);
        float target = x - 3 + state.Scroll;
        for (int i = 0; i < shown.Length; i++)
        {
            float a = font.Measure(shown.AsSpan(0, i)), b = font.Measure(shown.AsSpan(0, i + 1));
            if (target < (a + b) / 2)
            {
                return i;
            }
        }

        return shown.Length;
    }

    private void PaintEdit(DesktopWindow w, EditState state, nint hdc)
    {
        var r = w.Client;
        nint brush = ControlBrush(w, W.WM_CTLCOLOREDIT, hdc);
        var dc = Get<Dc>(hdc)!;
        uint textColor = dc.TextColor;
        bool disabled = !w.Enabled;
        FillRect(hdc, r, disabled || state.ReadOnly
            ? new GdiBrush(W.SystemColor(W.COLOR_BTNFACE))
            : Brush(brush) ?? new GdiBrush(0xFFFFFF));
        var inner = r;
        if ((w.Style & W.WS_BORDER) != 0 || (w.ExStyle & 0x200) != 0)
        {
            Bevel(hdc, r, true);
            inner = r.Inflate(-2, -2);
        }

        var font = ControlFont(w);
        string shown = Shown(w);
        float caretX = font.Measure(shown.AsSpan(0, Math.Min(state.Caret, shown.Length)));
        int visible = inner.Width - 4;
        if (caretX - state.Scroll > visible)
        {
            state.Scroll = (int)caretX - visible + visible / 3;
        }
        else if (caretX < state.Scroll)
        {
            state.Scroll = Math.Max(0, (int)caretX - visible / 3);
        }

        int textTop = inner.Top + Math.Max(0, (inner.Height - font.Height) / 2);
        int textLeft = inner.Left + 1 - state.Scroll;
        var oldClip = dc.ClipRect;
        dc.ClipRect = inner;
        var line = new RectI(textLeft, textTop, textLeft + 32767, textTop + font.Height);
        PaintText(hdc, font, shown, line, 0x920, textColor, disabled);
        bool focused = _focus == w;
        if (focused)
        {
            int start = Math.Min(state.Anchor, state.Caret), end = Math.Max(state.Anchor, state.Caret);
            if (start != end)
            {
                int x0 = textLeft + (int)font.Measure(shown.AsSpan(0, start));
                int x1 = textLeft + (int)font.Measure(shown.AsSpan(0, end));
                Fill(hdc, new RectI(x0, textTop, x1, textTop + font.Height), W.SystemColor(W.COLOR_HIGHLIGHT));
                PaintText(hdc, font, shown[start..end], new RectI(x0, textTop, x1 + 4, textTop + font.Height), 0x920, W.SystemColor(W.COLOR_HIGHLIGHTTEXT), false);
            }
            else
            {
                int x = textLeft + (int)caretX;
                Fill(hdc, new RectI(x, textTop, x + 1, textTop + font.Height), 0);
            }
        }

        dc.ClipRect = oldClip;
    }

    // ---------------------------------------------------------------- list box

    private int ItemHeight(DesktopWindow w) => ControlFont(w).Height;

    private RectI ListInner(DesktopWindow w)
    {
        var r = w.Client;
        if ((w.Style & W.WS_BORDER) != 0 || (w.ExStyle & 0x200) != 0)
        {
            r = r.Inflate(-2, -2);
        }

        if ((w.Style & W.WS_VSCROLL) != 0)
        {
            r = r with
            {
                Right = r.Right - 16
            };
        }

        return r;
    }

    private int VisibleItems(DesktopWindow w) => Math.Max(1, ListInner(w).Height / Math.Max(1, ItemHeight(w)));

    private void EnsureVisible(DesktopWindow w, ListBoxState state, int index)
    {
        int visible = VisibleItems(w);
        if (index < state.Top)
        {
            state.Top = index;
        }
        else if (index >= state.Top + visible)
        {
            state.Top = index - visible + 1;
        }

        state.Top = Math.Clamp(state.Top, 0, Math.Max(0, state.Items.Count - visible));
    }

    private void SelectItem(DesktopWindow w, ListBoxState state, int index, bool notify)
    {
        index = state.Items.Count == 0
            ? -1
            : Math.Clamp(index, 0, state.Items.Count - 1);
        if (index == state.Selected)
        {
            return;
        }

        state.Selected = index;
        if (index >= 0)
        {
            EnsureVisible(w, state, index);
        }

        Invalidate(w, null, true);
        if (notify && (w.Style & 1) != 0)
        {
            Notify(w, LBN_SELCHANGE);
        }
    }

    private nint ListBoxProc(DesktopWindow w, uint message, nint wParam, nint lParam)
    {
        var state = (ListBoxState)(w.Control ??= new ListBoxState());
        switch (message)
        {
            case W.WM_PAINT:
                {
                    nint hdc = BeginPaint(w, 0);
                    PaintListBox(w, state, hdc);
                    ReleaseDC(hdc);
                    return 0;
                }

            case W.WM_ERASEBKGND:
                return 1;
            case W.WM_GETDLGCODE:
                return 0x80 | 0x01;
            case W.WM_SETFOCUS or W.WM_KILLFOCUS or W.WM_ENABLE:
                Invalidate(w, null, true);
                return 0;
            case W.WM_LBUTTONDOWN or W.WM_LBUTTONDBLCLK:
                {
                    SetFocus(w);
                    int x = (short)lParam, y = (short)(lParam >> 16);
                    var inner = ListInner(w);
                    if ((w.Style & W.WS_VSCROLL) != 0 && x >= inner.Right)
                    {
                        int maxTop = Math.Max(0, state.Items.Count - VisibleItems(w));
                        if (y < inner.Top + 16)
                        {
                            state.Top = Math.Max(0, state.Top - 1);
                        }
                        else if (y >= inner.Bottom - 16)
                        {
                            state.Top = Math.Min(maxTop, state.Top + 1);
                        }
                        else
                        {
                            state.Top = Math.Clamp(y < inner.Top + inner.Height / 2
                                ? state.Top - VisibleItems(w)
                                : state.Top + VisibleItems(w), 0, maxTop);
                        }

                        Invalidate(w, null, true);
                        return 0;
                    }

                    int index = state.Top + (y - inner.Top) / Math.Max(1, ItemHeight(w));
                    if (index >= 0 && index < state.Items.Count)
                    {
                        SelectItem(w, state, index, true);
                        if (message == W.WM_LBUTTONDBLCLK && (w.Style & 1) != 0)
                        {
                            Notify(w, LBN_DBLCLK);
                        }
                        else
                        {
                            state.Tracking = true;
                            _capture = w;
                        }
                    }

                    return 0;
                }

            case W.WM_MOUSEMOVE when state.Tracking:
                {
                    int y = (short)(lParam >> 16);
                    var inner = ListInner(w);
                    int index = state.Top + (int)Math.Floor((y - inner.Top) / (double)Math.Max(1, ItemHeight(w)));
                    SelectItem(w, state, index, true);
                    return 0;
                }

            case W.WM_LBUTTONUP when state.Tracking:
                state.Tracking = false;
                if (_capture == w)
                {
                    _capture = null;
                }

                return 0;
            case W.WM_MOUSEWHEEL:
                {
                    int delta = (short)(wParam >> 16);
                    state.Top = Math.Clamp(state.Top - delta / 40, 0, Math.Max(0, state.Items.Count - VisibleItems(w)));
                    Invalidate(w, null, true);
                    return 0;
                }

            case W.WM_KEYDOWN:
                {
                    int page = VisibleItems(w);
                    int target = (int)wParam switch
                    {
                        W.VK_UP => state.Selected - 1,
                        W.VK_DOWN => state.Selected + 1,
                        W.VK_PRIOR => state.Selected - page,
                        W.VK_NEXT => state.Selected + page,
                        W.VK_HOME => 0,
                        W.VK_END => state.Items.Count - 1,
                        _ => int.MinValue
                    };
                    if (target != int.MinValue)
                    {
                        SelectItem(w, state, Math.Max(0, target), true);
                    }

                    return 0;
                }

            case 0x180 or 0x181: // LB_ADDSTRING / LB_INSERTSTRING
                {
                    string text = Native.Wide(lParam) ?? "";
                    int index;
                    if (message == 0x180)
                    {
                        index = state.Items.Count;
                        if ((w.Style & 2) != 0)
                        {
                            index = state.Items.FindIndex(i => string.Compare(i.Text, text, StringComparison.CurrentCultureIgnoreCase) > 0);
                            if (index < 0)
                            {
                                index = state.Items.Count;
                            }
                        }
                    }
                    else
                    {
                        index = (int)wParam < 0 || (int)wParam > state.Items.Count
                            ? state.Items.Count
                            : (int)wParam;
                    }

                    state.Items.Insert(index, (text, 0));
                    if (state.Selected >= index)
                    {
                        state.Selected++;
                    }

                    Invalidate(w, null, true);
                    return index;
                }

            case 0x182: // LB_DELETESTRING
                {
                    int index = (int)wParam;
                    if (index < 0 || index >= state.Items.Count)
                    {
                        return -1;
                    }

                    state.Items.RemoveAt(index);
                    if (state.Selected == index)
                    {
                        state.Selected = -1;
                    }
                    else if (state.Selected > index)
                    {
                        state.Selected--;
                    }

                    Invalidate(w, null, true);
                    return state.Items.Count;
                }

            case 0x184: // LB_RESETCONTENT
                state.Items.Clear();
                state.Selected = -1;
                state.Top = 0;
                Invalidate(w, null, true);
                return 0;
            case 0x186: // LB_SETCURSEL
                if ((int)wParam < 0 || (int)wParam >= state.Items.Count)
                {
                    state.Selected = -1;
                    Invalidate(w, null, true);
                    return (int)wParam == -1
                        ? 0
                        : -1;
                }

                SelectItem(w, state, (int)wParam, false);
                return (int)wParam;
            case 0x187: // LB_GETSEL
                return (int)wParam == state.Selected
                    ? 1
                    : 0;
            case 0x188:
                return state.Selected;
            case 0x189: // LB_GETTEXT
                {
                    int index = (int)wParam;
                    if (index < 0 || index >= state.Items.Count)
                    {
                        return -1;
                    }

                    return Native.CopyText(state.Items[index].Text, lParam, state.Items[index].Text.Length + 1);
                }

            case 0x18A:
                return (int)wParam >= 0 && (int)wParam < state.Items.Count
                    ? state.Items[(int)wParam].Text.Length
                    : -1;
            case 0x18B:
                return state.Items.Count;
            case 0x18C or 0x18F or 0x1A2: // LB_SELECTSTRING / LB_FINDSTRING / LB_FINDSTRINGEXACT
                {
                    string text = Native.Wide(lParam) ?? "";
                    int start = (int)wParam;
                    int found = -1;
                    for (int i = 0; i < state.Items.Count; i++)
                    {
                        int index = (start + 1 + i) % state.Items.Count;
                        if (index < 0)
                        {
                            index += state.Items.Count;
                        }

                        bool match = message == 0x1A2
                            ? string.Equals(state.Items[index].Text, text, StringComparison.CurrentCultureIgnoreCase)
                            : state.Items[index].Text.StartsWith(text, StringComparison.CurrentCultureIgnoreCase);
                        if (match)
                        {
                            found = index;
                            break;
                        }
                    }

                    if (found >= 0 && message == 0x18C)
                    {
                        SelectItem(w, state, found, false);
                    }

                    return found;
                }

            case 0x18E:
                return state.Top;
            case 0x192: // LB_SETTABSTOPS
                {
                    int count = (int)wParam;
                    var dialog = w.Parent?.Dialog;
                    int baseX = dialog?.BaseX ?? 6;
                    if (count == 0)
                    {
                        state.Tabs = [];
                    }
                    else if (count == 1 && lParam != 0)
                    {
                        state.Tabs = [Marshal.ReadInt32(lParam) * baseX / 4];
                    }
                    else if (lParam != 0)
                    {
                        state.Tabs = Enumerable.Range(0, count).Select(i => Marshal.ReadInt32(lParam, i * 4) * baseX / 4).ToArray();
                    }

                    Invalidate(w, null, true);
                    return 1;
                }

            case 0x413: // Win16 LB_SETTABSTOPS: guest pointer, keep the default stops
                return 1;
            case 0x197: // LB_SETTOPINDEX
                state.Top = Math.Clamp((int)wParam, 0, Math.Max(0, state.Items.Count - 1));
                Invalidate(w, null, true);
                return 0;
            case 0x199:
                return (int)wParam >= 0 && (int)wParam < state.Items.Count
                    ? state.Items[(int)wParam].Data
                    : -1;
            case 0x19A:
                if ((int)wParam < 0 || (int)wParam >= state.Items.Count)
                {
                    return -1;
                }

                state.Items[(int)wParam] = (state.Items[(int)wParam].Text, lParam);
                return 0;
            case 0x1A1:
                return ItemHeight(w);
            default:
                return DefWindowProc(w, message, wParam, lParam);
        }
    }

    private void PaintListBox(DesktopWindow w, ListBoxState state, nint hdc)
    {
        var r = w.Client;
        nint brush = ControlBrush(w, W.WM_CTLCOLORLISTBOX, hdc);
        var dc = Get<Dc>(hdc)!;
        uint textColor = dc.TextColor;
        FillRect(hdc, r, Brush(brush) ?? new GdiBrush(0xFFFFFF));
        if ((w.Style & W.WS_BORDER) != 0 || (w.ExStyle & 0x200) != 0)
        {
            Bevel(hdc, r, true);
        }

        var inner = ListInner(w);
        var font = ControlFont(w);
        int height = Math.Max(1, ItemHeight(w));
        var oldClip = dc.ClipRect;
        dc.ClipRect = inner;
        bool focused = _focus == w;
        for (int i = state.Top, y = inner.Top; i < state.Items.Count && y < inner.Bottom; i++, y += height)
        {
            var row = new RectI(inner.Left, y, inner.Right, y + height);
            bool selected = i == state.Selected;
            if (selected)
            {
                Fill(hdc, row, W.SystemColor(W.COLOR_HIGHLIGHT));
            }

            DrawTabbed(hdc, font, state.Items[i].Text, row.Inflate(-2, 0), state.Tabs, selected
                ? W.SystemColor(W.COLOR_HIGHLIGHTTEXT)
                : textColor, !w.Enabled);
            if (selected && focused)
            {
                FocusRect(hdc, row);
            }
        }

        dc.ClipRect = oldClip;
        if ((w.Style & W.WS_VSCROLL) != 0)
        {
            var bar = new RectI(inner.Right, inner.Top, inner.Right + 16, inner.Bottom);
            Fill(hdc, bar, 0xE0E0E0);
            var up = bar with
            {
                Bottom = bar.Top + 16
            };
            var down = bar with
            {
                Top = bar.Bottom - 16
            };
            foreach (var button in new[] { up, down })
            {
                Fill(hdc, button, W.SystemColor(W.COLOR_BTNFACE));
                Bevel(hdc, button, false);
            }

            int visible = VisibleItems(w);
            bool scrollable = state.Items.Count > visible;
            uint arrow = scrollable
                ? 0
                : W.SystemColor(16);
            for (int i = 0; i < 4; i++)
            {
                Fill(hdc, new RectI(up.Left + 8 - i, up.Top + 6 + i, up.Left + 9 + i, up.Top + 7 + i), arrow);
                Fill(hdc, new RectI(down.Left + 8 - i, down.Bottom - 7 - i, down.Left + 9 + i, down.Bottom - 6 - i), arrow);
            }

            if (scrollable)
            {
                int track = bar.Height - 32;
                int thumb = Math.Max(8, track * visible / state.Items.Count);
                int max = Math.Max(1, state.Items.Count - visible);
                int at = bar.Top + 16 + (track - thumb) * state.Top / max;
                var thumbRect = new RectI(bar.Left, at, bar.Right, at + thumb);
                Fill(hdc, thumbRect, W.SystemColor(W.COLOR_BTNFACE));
                Bevel(hdc, thumbRect, false);
            }
        }
    }

    private void DrawTabbed(nint hdc, GdiFont font, string text, RectI row, int[] tabs, uint color, bool disabled)
    {
        var parts = text.Split('\t');
        int x = row.Left;
        int defaultTab = font.AverageWidth * 8;
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                int offset = x - row.Left;
                int stop = tabs.Length == 0
                    ? (offset / defaultTab + 1) * defaultTab
                    : tabs.Length == 1
                        ? (offset / Math.Max(1, tabs[0]) + 1) * Math.Max(1, tabs[0])
                        : tabs.FirstOrDefault(t => t > offset, offset + defaultTab);
                x = row.Left + stop;
            }

            var cell = new RectI(x, row.Top, row.Right, row.Bottom);
            PaintText(hdc, font, parts[i], cell, 0x24 | 0x800, color, disabled);
            x += (int)MathF.Ceiling(font.Measure(parts[i]));
        }
    }
}
