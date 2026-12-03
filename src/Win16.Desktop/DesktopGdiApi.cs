using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Win16_Desktop;

public sealed partial class Win32Desktop
{
    private readonly nint[] _stock = new nint[18];
    private readonly Dictionary<int, nint> _sysBrushes = new();
    private GdiBitmap _defaultBitmap = null!;
    private readonly Dictionary<DesktopWindow, Dc> _ownDcs = new();

    private void InitializeGdi()
    {
        nint Stock(GdiObject o)
        {
            o.Stock = true;
            return NewHandle(o);
        }

        _stock[0] = Stock(new GdiBrush(0xFFFFFF));
        _stock[1] = Stock(new GdiBrush(0xC0C0C0));
        _stock[2] = Stock(new GdiBrush(0x808080));
        _stock[3] = Stock(new GdiBrush(0x404040));
        _stock[4] = Stock(new GdiBrush(0x000000));
        _stock[5] = Stock(new GdiBrush(0, hollow: true));
        _stock[6] = Stock(new GdiPen(0xFFFFFF));
        _stock[7] = Stock(new GdiPen(0x000000));
        _stock[8] = Stock(new GdiPen(0, hollow: true));
        _stock[10] = Stock(new GdiFont(GdiFont.Describe("Terminal", 12, 400, 1), Fonts));
        _stock[11] = Stock(new GdiFont(GdiFont.Describe("Courier", 13, 400, 1), Fonts));
        _stock[12] = Stock(new GdiFont(GdiFont.Describe("MS Sans Serif", -11), Fonts));
        _stock[13] = Stock(new GdiFont(GdiFont.Describe("System", 16, 700), Fonts));
        _stock[14] = _stock[13];
        _stock[15] = Stock(new GdiPalette());
        _stock[16] = Stock(new GdiFont(GdiFont.Describe("Fixedsys", 15, 400, 1), Fonts));
        _stock[17] = _stock[12];
        _defaultBitmap = new GdiBitmap(new Surface(1, 1))
        {
            BitsPerPixel = 1
        };
        Stock(_defaultBitmap);
    }

    internal GdiFont DialogFont => Get<GdiFont>(_stock[12])!;
    internal GdiFont SystemFont => Get<GdiFont>(_stock[13])!;

    internal nint SystemBrush(int index)
    {
        if (!_sysBrushes.TryGetValue(index, out nint brush))
        {
            brush = NewHandle(new GdiBrush(W.SystemColor(index))
            {
                Stock = true
            });
            _sysBrushes[index] = brush;
        }

        return brush;
    }

    /// <summary>Resolves a brush handle, accepting COLOR_* + 1 values as Win32 does for classes and FillRect.</summary>
    internal GdiBrush? Brush(nint handle) => handle is > 0 and <= 32
        ? Get<GdiBrush>(SystemBrush((int)handle - 1))
        : Get<GdiBrush>(handle);

    private Dc NewDc(DcKind kind, DesktopWindow? window = null)
    {
        var dc = new Dc
        {
            Kind = kind,
            Window = window,
            Brush = Get<GdiBrush>(_stock[0])!,
            Pen = Get<GdiPen>(_stock[7])!,
            Font = SystemFont,
            Bitmap = kind == DcKind.Memory
                ? _defaultBitmap
                : null
        };
        NewHandle(dc);
        return dc;
    }

    internal nint GetDC(DesktopWindow? window)
    {
        if (window is null)
        {
            return NewDc(DcKind.Screen).Handle;
        }

        if ((window.Class.Style & 0x20) != 0)
        {
            if (!_ownDcs.TryGetValue(window, out var own))
            {
                own = NewDc(DcKind.Window, window);
                _ownDcs[window] = own;
            }

            own.PaintClip = null;
            return own.Handle;
        }

        return NewDc(DcKind.Window, window).Handle;
    }

    internal bool ReleaseDC(nint handle)
    {
        var dc = Get<Dc>(handle);
        if (dc is null || dc.Kind == DcKind.Memory)
        {
            return false;
        }

        if (dc.Window is not null && _ownDcs.TryGetValue(dc.Window, out var own) && own == dc)
        {
            dc.PaintClip = null;
            if (dc.Window.Destroyed)
            {
                _ownDcs.Remove(dc.Window);
                FreeHandle(handle);
            }

            return true;
        }

        FreeHandle(handle);
        return true;
    }

    /// <summary>Resolves a DC to a drawing surface, a clip region and the logical-to-surface offset.</summary>
    private bool Target(Dc dc, out Surface surface, out Region clip, out int ox, out int oy)
    {
        surface = null!;
        clip = null!;
        ox = oy = 0;
        switch (dc.Kind)
        {
            case DcKind.Memory:
                surface = dc.Bitmap!.Surface;
                clip = new Region(surface.Bounds);
                break;
            case DcKind.Window:
                {
                    var w = dc.Window!;
                    if (w.Destroyed || w.Top.Surface is null)
                    {
                        return false;
                    }

                    surface = w.Top.Surface;
                    clip = VisibleRegion(w, (w.Style & W.WS_CLIPCHILDREN) != 0);
                    if (dc.PaintClip is not null)
                    {
                        clip.Intersect(dc.PaintClip);
                    }

                    (ox, oy) = ClientOrigin(w);
                    break;
                }

            default:
                return false;
        }

        if (dc.ClipRect is { } extra)
        {
            clip.Intersect(extra.Offset(ox, oy));
        }

        return !clip.IsEmpty;
    }

    internal nint BeginPaint(DesktopWindow w, nint paint)
    {
        var region = w.Update.Clone();
        bool erase = w.Erase;
        w.Update.Clear();
        w.Erase = false;
        var dcHandle = GetDC(w);
        var dc = Get<Dc>(dcHandle)!;
        var (ox, oy) = ClientOrigin(w);
        region.Offset(ox, oy);
        dc.PaintClip = region;
        bool erased = false;
        if (erase)
        {
            erased = Send(w, W.WM_ERASEBKGND, dcHandle, 0) != 0;
        }

        if (paint != 0)
        {
            Native.WP(paint, 0, dcHandle);
            Native.W32(paint, 8, erase && !erased
                ? 1
                : 0);
            var bounds = region.Bounds.Offset(-ox, -oy);
            Native.WriteRect(paint + 12, bounds);
            Native.W32(paint, 28, 0);
            Native.W32(paint, 32, 0);
        }

        return dcHandle;
    }

    internal void EraseBackground(DesktopWindow w, nint hdc, nint brushHandle)
    {
        var brush = Brush(brushHandle);
        if (brush is null || brush.Hollow)
        {
            return;
        }

        FillRect(hdc, w.Client, brush);
    }

    // ---------------------------------------------------------------- objects

    internal nint SelectObject(nint hdc, nint handle)
    {
        var dc = Get<Dc>(hdc);
        if (dc is null)
        {
            return 0;
        }

        switch (_objects.GetValueOrDefault(handle))
        {
            case GdiBrush b:
                {
                    nint old = dc.Brush.Handle;
                    dc.Brush = b;
                    return old;
                }

            case GdiPen p:
                {
                    nint old = dc.Pen.Handle;
                    dc.Pen = p;
                    return old;
                }

            case GdiFont f:
                {
                    nint old = dc.Font.Handle;
                    dc.Font = f;
                    return old;
                }

            case GdiBitmap bitmap when dc.Kind == DcKind.Memory:
                {
                    nint old = dc.Bitmap!.Handle;
                    dc.Bitmap = bitmap;
                    return old;
                }

            case GdiPalette:
                return _stock[15];
            default:
                return 0;
        }
    }

    internal bool DeleteObject(nint handle)
    {
        var value = _objects.GetValueOrDefault(handle);
        if (value is not GdiObject gdi || value is Dc)
        {
            return false;
        }

        if (gdi.Stock)
        {
            return true;
        }

        _objects.Remove(handle);

        return true;
    }

    internal bool DeleteDC(nint handle)
    {
        var dc = Get<Dc>(handle);
        if (dc is null)
        {
            return false;
        }

        if (dc.Kind != DcKind.Memory)
        {
            return ReleaseDC(handle);
        }

        FreeHandle(handle);
        return true;
    }

    internal int ObjectType(nint handle) => _objects.GetValueOrDefault(handle) switch
    {
        GdiPen => 1,
        GdiBrush => 2,
        Dc { Kind: DcKind.Memory } => 10,
        Dc => 3,
        GdiPalette => 5,
        GdiFont => 6,
        GdiBitmap => 7,
        _ => 0
    };

    internal int GetObject(nint handle, int size, nint buffer)
    {
        switch (_objects.GetValueOrDefault(handle))
        {
            case GdiBitmap b:
                {
                    if (buffer == 0)
                    {
                        return 32;
                    }

                    var data = new byte[32];
                    BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), b.Surface.Width);
                    BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), b.Surface.Height);
                    BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(12), (b.Surface.Width * b.BitsPerPixel + 15) / 16 * 2);
                    BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(16), 1);
                    BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(18), (ushort)b.BitsPerPixel);
                    int n = Math.Min(size, 32);
                    Marshal.Copy(data, 0, buffer, n);
                    return n;
                }

            case GdiFont f:
                {
                    if (buffer == 0)
                    {
                        return 92;
                    }

                    int n = Math.Min(size, 92);
                    Marshal.Copy(f.LogFont, 0, buffer, n);
                    return n;
                }

            case GdiBrush br:
                {
                    if (buffer == 0)
                    {
                        return 16;
                    }

                    var data = new byte[16];
                    BinaryPrimitives.WriteInt32LittleEndian(data, br.Hollow
                        ? 1
                        : 0);
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), br.Color);
                    int n = Math.Min(size, 16);
                    Marshal.Copy(data, 0, buffer, n);
                    return n;
                }

            case GdiPen p:
                {
                    if (buffer == 0)
                    {
                        return 16;
                    }

                    var data = new byte[16];
                    BinaryPrimitives.WriteInt32LittleEndian(data, p.Hollow
                        ? 5
                        : 0);
                    BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), 1);
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), p.Color);
                    int n = Math.Min(size, 16);
                    Marshal.Copy(data, 0, buffer, n);
                    return n;
                }

            default:
                return 0;
        }
    }

    internal nint CreateBitmap(int width, int height, int planes, int bits, nint data)
    {
        if (width <= 0 || height <= 0)
        {
            return 0;
        }

        bool mono = planes * bits == 1;
        var surface = new Surface(width, height, mono
            ? 0xFF000000
            : 0xFF000000);
        if (mono && data != 0)
        {
            int stride = (width + 15) / 16 * 2;
            unsafe
            {
                byte* source = (byte*)data;
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        bool white = (source[y * stride + (x >> 3)] >> (7 - (x & 7)) & 1) != 0;
                        surface.Pixels[y * surface.Stride + x] = white
                            ? 0xFFFFFFFF
                            : 0xFF000000;
                    }
                }
            }
        }

        return NewHandle(new GdiBitmap(surface)
        {
            BitsPerPixel = mono
                ? 1
                : 32
        });
    }

    internal nint CreateCompatibleBitmap(nint hdc, int width, int height)
    {
        var dc = Get<Dc>(hdc);
        bool mono = dc is { Kind: DcKind.Memory, Bitmap.BitsPerPixel: 1 };
        return CreateBitmap(Math.Max(1, width), Math.Max(1, height), 1, mono
            ? 1
            : 32, 0);
    }

    internal nint CreateDIBitmap(nint header, uint init, nint bits, nint info, uint usage)
    {
        int width = Native.I32(header, 4), height = Math.Abs(Native.I32(header, 8));
        if (Native.I32(header, 0) == 12)
        {
            width = Native.U16(header, 4);
            height = Math.Abs(Native.S16(header, 6));
        }

        var surface = new Surface(width, height, 0xFF000000);
        if ((init & 4) != 0 && bits != 0 && info != 0)
        {
            var (w, h, pixels) = DecodeDib(info, bits, (int)usage, 0, -1);
            unsafe
            {
                for (int y = 0; y < Math.Min(h, height); y++)
                {
                    pixels.AsSpan(y * w, Math.Min(w, width)).CopyTo(new Span<uint>(surface.Pixels + y * surface.Stride, Math.Min(w, width)));
                }
            }
        }

        return NewHandle(new GdiBitmap(surface));
    }

    private static (int Width, int Height, uint[] Pixels) DecodeDib(nint info, nint bits, int usage, int start, int lines)
    {
        int size = Native.I32(info, 0);
        int width, height, depth;
        uint compression = 0, used = 0;
        if (size == 12)
        {
            width = Native.U16(info, 4);
            height = Math.Abs(Native.S16(info, 6));
            depth = Native.U16(info, 10);
        }
        else
        {
            width = Native.I32(info, 4);
            height = Math.Abs(Native.I32(info, 8));
            depth = Native.U16(info, 14);
            compression = Native.U32(info, 16);
            used = Native.U32(info, 32);
        }

        int colors = depth <= 8
            ? (int)(used != 0
                ? used
                : 1u << depth)
            : 0;
        int infoBytes = size + (compression == 3
            ? 12
            : 0) + colors * (usage == 1
            ? 2
            : size == 12
                ? 3
                : 4);
        int stride = (width * depth + 31) / 32 * 4;
        int rows = lines < 0
            ? height
            : Math.Min(lines, height);
        var infoSpan = new byte[infoBytes];
        Marshal.Copy(info, infoSpan, 0, infoBytes);
        var bitsSpan = new byte[compression is 1 or 2
            ? (int)Native.U32(info, 20)
            : stride * rows];
        Marshal.Copy(bits, bitsSpan, 0, bitsSpan.Length);
        return Raster.DecodeDib(infoSpan, bitsSpan, usage, lines < 0
            ? 0
            : start, lines);
    }

    // ---------------------------------------------------------------- drawing

    private static RectI Normalize(int x, int y, int w, int h) => new(Math.Min(x, x + w), Math.Min(y, y + h), Math.Max(x, x + w), Math.Max(y, y + h));

    internal bool PatBlt(nint hdc, int x, int y, int w, int h, int rop)
    {
        var dc = Get<Dc>(hdc);
        if (dc is null)
        {
            return false;
        }

        int rop3 = rop >> 16 & 0xFF;
        if (!Target(dc, out var surface, out var clip, out int ox, out int oy))
        {
            return true;
        }

        if (Raster.UsesPattern(rop3) && dc.Brush.Hollow)
        {
            return true;
        }

        uint pattern = PatternPixel(dc);
        Raster.Blit(surface, clip, Normalize(x, y, w, h).Offset(ox, oy), rop3, pattern, null, null);
        Threshold(dc, surface);
        return true;
    }

    private static uint PatternPixel(Dc dc)
    {
        uint pixel = Raster.Pixel(dc.Brush.Color);
        if (dc.Bitmap is { BitsPerPixel: 1 })
        {
            pixel = Luma(pixel) > 127
                ? 0xFFFFFFFF
                : 0xFF000000;
        }

        return pixel;
    }

    private static int Luma(uint p) => (int)(((p >> 16 & 0xFF) * 30 + (p >> 8 & 0xFF) * 59 + (p & 0xFF) * 11) / 100);

    private static void Threshold(Dc dc, Surface surface)
    {
        // Monochrome bitmaps stay strictly black and white.
        if (dc.Bitmap is not { BitsPerPixel: 1 })
        {
            return;
        }

        unsafe
        {
            uint* p = surface.Pixels;
            int count = surface.Stride * surface.Height;
            for (int i = 0; i < count; i++)
            {
                p[i] = Luma(p[i]) > 127
                    ? 0xFFFFFFFF
                    : 0xFF000000;
            }
        }
    }

    /// <summary>Gets a source surface for a blit, converting between monochrome and color as GDI does.</summary>
    private unsafe Surface? SourceFor(Dc destination, Dc source, Surface sourceSurface, Surface destinationSurface, RectI needed)
    {
        bool sourceMono = source.Bitmap is { BitsPerPixel: 1 };
        bool destinationMono = destination.Bitmap is { BitsPerPixel: 1 };
        bool same = sourceSurface == destinationSurface;
        if (sourceMono == destinationMono && !same)
        {
            return sourceSurface;
        }

        var copy = new Surface(sourceSurface.Width, sourceSurface.Height, 0xFF000000);
        uint fore = Raster.Pixel(destination.TextColor), back = Raster.Pixel(destination.BkColor);
        uint key = Raster.Pixel(source.BkColor) & 0xFFFFFF;
        var area = needed.Intersect(sourceSurface.Bounds);
        for (int y = area.Top; y < area.Bottom; y++)
        {
            uint* s = sourceSurface.Pixels + y * sourceSurface.Stride;
            uint* d = copy.Pixels + y * copy.Stride;
            for (int x = area.Left; x < area.Right; x++)
            {
                uint p = s[x];
                if (sourceMono && !destinationMono)
                {
                    p = (p & 0xFFFFFF) != 0
                        ? back
                        : fore;
                }
                else if (!sourceMono && destinationMono)
                {
                    p = (p & 0xFFFFFF) == key
                        ? 0xFFFFFFFF
                        : 0xFF000000;
                }

                d[x] = p;
            }
        }

        return copy;
    }

    internal bool StretchBlt(nint hdc, int x, int y, int w, int h, nint source, int sx, int sy, int sw, int sh, int rop)
    {
        var dc = Get<Dc>(hdc);
        if (dc is null)
        {
            return false;
        }

        int rop3 = rop >> 16 & 0xFF;
        if (!Raster.UsesSource(rop3))
        {
            return PatBlt(hdc, x, y, w, h, rop);
        }

        var src = Get<Dc>(source);
        if (src is null || w == 0 || h == 0 || sw == 0 || sh == 0)
        {
            return false;
        }

        if (!Target(dc, out var surface, out var clip, out int ox, out int oy))
        {
            return true;
        }

        if (!Target(src, out var sourceSurface, out _, out int sox, out int soy))
        {
            return true;
        }

        var needed = Normalize(sx, sy, sw, sh).Offset(sox, soy);
        var input = SourceFor(dc, src, sourceSurface, surface, needed);
        {
            var area = Normalize(x, y, w, h).Offset(ox, oy);
            int dx0 = x + ox, dy0 = y + oy, sx0 = sx + sox, sy0 = sy + soy;
            bool identity = w == sw && h == sh;
            (int, int) Map(int px, int py)
            {
                if (identity)
                {
                    return (px - dx0 + sx0, py - dy0 + sy0);
                }

                // Sample the source at the destination pixel center.
                int mx = sx0 + (int)Math.Floor(((px - dx0) + 0.5) * sw / w);
                int my = sy0 + (int)Math.Floor(((py - dy0) + 0.5) * sh / h);
                if (sw < 0 != w < 0)
                {
                    mx -= 1;
                }

                if (sh < 0 != h < 0)
                {
                    my -= 1;
                }

                return (mx, my);
            }

            Raster.Blit(surface, clip, area, rop3, Raster.UsesPattern(rop3)
                ? PatternPixel(dc)
                : 0, input, Map);
            Threshold(dc, surface);
        }

        return true;
    }

    internal int SetDIBitsToDevice(nint hdc, int x, int y, int w, int h, int sx, int sy, int start, int lines, nint bits, nint info, int usage)
    {
        var dc = Get<Dc>(hdc);
        if (dc is null || info == 0 || bits == 0)
        {
            return 0;
        }

        var (width, height, pixels) = DecodeDib(info, bits, usage, start, lines);
        bool topDown = Native.I32(info, 0) != 12 && Native.I32(info, 8) < 0;
        if (!Target(dc, out var surface, out var clip, out int ox, out int oy))
        {
            return lines;
        }

        var source = new Surface(width, height, 0xFF000000);
        unsafe
        {
            for (int row = 0; row < height; row++)
            {
                pixels.AsSpan(row * width, width).CopyTo(new Span<uint>(source.Pixels + row * source.Stride, width));
            }
        }

        // The source origin is the lower-left corner for bottom-up DIBs.
        int top = topDown
            ? sy
            : height - sy - h;
        int dx0 = x + ox, dy0 = y + oy;
        Raster.Blit(surface, clip, RectI.FromSize(dx0, dy0, w, h), 0xCC, 0, source, (px, py) => (px - dx0 + sx, py - dy0 + top));
        return lines;
    }

    internal void FillRect(nint hdc, RectI rect, GdiBrush brush)
    {
        var dc = Get<Dc>(hdc);
        if (dc is null || brush.Hollow || !Target(dc, out var surface, out var clip, out int ox, out int oy))
        {
            return;
        }

        uint pixel = Raster.Pixel(brush.Color);
        foreach (var c in clip.Rects)
        {
            surface.Fill(c.Intersect(rect.Offset(ox, oy)), pixel);
        }
    }

    internal void FrameRect(nint hdc, RectI r, GdiBrush brush)
    {
        if (r.IsEmpty)
        {
            return;
        }

        FillRect(hdc, r with
        {
            Bottom = r.Top + 1
        }, brush);
        FillRect(hdc, r with
        {
            Top = r.Bottom - 1
        }, brush);
        FillRect(hdc, r with
        {
            Right = r.Left + 1
        }, brush);
        FillRect(hdc, r with
        {
            Left = r.Right - 1
        }, brush);
    }

    internal void InvertRect(nint hdc, RectI r)
    {
        var dc = Get<Dc>(hdc);
        if (dc is null || !Target(dc, out var surface, out var clip, out int ox, out int oy))
        {
            return;
        }

        Raster.Blit(surface, clip, r.Offset(ox, oy), 0x55, 0, null, null);
    }

    internal void Line(nint hdc, int x0, int y0, int x1, int y1)
    {
        var dc = Get<Dc>(hdc);
        if (dc is null || dc.Pen.Hollow || !Target(dc, out var surface, out var clip, out int ox, out int oy))
        {
            return;
        }

        uint pixel = Raster.Pixel(dc.Pen.Color);
        // Bresenham, excluding the end point like GDI.
        int dx = Math.Abs(x1 - x0), dy = -Math.Abs(y1 - y0), stepX = x0 < x1
            ? 1
            : -1, stepY = y0 < y1
            ? 1
            : -1, error = dx + dy;
        int x = x0, y = y0;
        while (x != x1 || y != y1)
        {
            int px = x + ox, py = y + oy;
            foreach (var c in clip.Rects)
            {
                if (c.Contains(px, py))
                {
                    unsafe
                    {
                        surface.Pixels[py * surface.Stride + px] = pixel;
                    }

                    break;
                }
            }

            int e2 = 2 * error;
            if (e2 >= dy)
            {
                error += dy;
                x += stepX;
            }

            if (e2 <= dx)
            {
                error += dx;
                y += stepY;
            }
        }

        surface.Dirty = true;
    }

    internal void Rectangle(nint hdc, int left, int top, int right, int bottom)
    {
        var dc = Get<Dc>(hdc);
        if (dc is null)
        {
            return;
        }

        var r = new RectI(left, top, right, bottom);
        if (!dc.Brush.Hollow)
        {
            FillRect(hdc, r.Inflate(dc.Pen.Hollow
                ? 0
                : -1, dc.Pen.Hollow
                ? 0
                : -1), dc.Brush);
        }

        if (!dc.Pen.Hollow)
        {
            FrameRect(hdc, r, new GdiBrush(dc.Pen.Color));
        }
    }

    internal bool TextOut(nint hdc, int x, int y, string text)
    {
        var dc = Get<Dc>(hdc);
        if (dc is null)
        {
            return false;
        }

        float width = dc.Font.Measure(text);
        if ((dc.TextAlign & 6) == 6)
        {
            x -= (int)(width / 2);
        }
        else if ((dc.TextAlign & 2) != 0)
        {
            x -= (int)width;
        }

        if ((dc.TextAlign & 8) != 0)
        {
            y -= dc.Font.Height;
        }

        if (!Target(dc, out var surface, out var clip, out int ox, out int oy))
        {
            return true;
        }

        var rect = new RectI(x, y, x + (int)MathF.Ceiling(width), y + dc.Font.Height);
        Raster.DrawText(surface, clip, ox, oy, dc.Font, text, ref rect, 0x20 | 0x100 | 0x800, dc.TextColor, dc.BkColor, dc.BkMode == 2);
        return true;
    }

    internal int DrawText(nint hdc, string text, ref RectI rect, uint format)
    {
        var dc = Get<Dc>(hdc);
        if (dc is null)
        {
            return 0;
        }

        if ((format & 0x400) != 0 || !Target(dc, out var surface, out var clip, out int ox, out int oy))
        {
            return Raster.DrawText(null, null, 0, 0, dc.Font, text, ref rect, format, dc.TextColor, dc.BkColor, false);
        }

        return Raster.DrawText(surface, clip, ox, oy, dc.Font, text, ref rect, format, dc.TextColor, dc.BkColor, dc.BkMode == 2);
    }

    internal (int Width, int Height) TextExtent(nint hdc, string text)
    {
        var font = Get<Dc>(hdc)?.Font ?? SystemFont;
        return ((int)MathF.Ceiling(font.Measure(text)), font.Height);
    }

    internal bool TextMetrics(nint hdc, nint buffer, bool wide)
    {
        var dc = Get<Dc>(hdc);
        if (dc is null || buffer == 0)
        {
            return false;
        }

        var f = dc.Font;
        var data = new byte[wide
            ? 60
            : 56];
        BinaryPrimitives.WriteInt32LittleEndian(data, f.Height);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), f.Ascent);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), f.Descent);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(12), f.InternalLeading);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(16), 0);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(20), f.AverageWidth);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(24), f.MaxWidth);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(28), f.Weight);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(36), 96);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(40), 96);
        int at = 44;
        if (wide)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(44), 0x20);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(46), 0xFFFC);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(48), 0x1F);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(50), 0x20);
            at = 52;
        }
        else
        {
            data[44] = 0x20;
            data[45] = 0xFF;
            data[46] = 0x1F;
            data[47] = 0x20;
            at = 48;
        }

        data[at] = (byte)(f.Italic
            ? 1
            : 0);
        data[at + 1] = (byte)(f.Underline
            ? 1
            : 0);
        // TMPF_FIXED_PITCH is set for variable pitch fonts (sic), plus TMPF_VECTOR | TMPF_TRUETYPE.
        data[at + 3] = (byte)(((f.Pitch & 3) == 1
            ? 0
            : 1) | 6 | (f.Pitch & 0xF0));
        Marshal.Copy(data, 0, buffer, data.Length);
        return true;
    }

    internal int DeviceCaps(int index) => index switch
    {
        0 => 0x400, // DRIVERVERSION
        2 => 1, // TECHNOLOGY: DT_RASDISPLAY
        4 => ScreenWidth * 254 / 960,
        6 => ScreenHeight * 254 / 960,
        8 => ScreenWidth,
        10 => ScreenHeight,
        12 => 32, // BITSPIXEL
        14 => 1, // PLANES
        16 => -1,
        18 => -1,
        20 => -1,
        22 => -1,
        24 => -1, // NUMCOLORS
        26 => 0,
        28 => 0,
        30 => 0,
        32 => 0,
        34 => 7,
        36 => 0x7E99,
        38 => 0x7E99, // RASTERCAPS
        40 => 36,
        42 => 36,
        44 => 51,
        88 => 96, // LOGPIXELSX
        90 => 96, // LOGPIXELSY
        104 => 0, // SIZEPALETTE
        106 => 0,
        108 => 24, // COLORRES
        _ => 0
    };
}
