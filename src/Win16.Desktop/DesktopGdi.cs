using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Win16_Desktop;

/// <summary>A 32-bit BGRA pixel surface (window client area or GDI bitmap).</summary>
public sealed unsafe class Surface
{
    public Surface(int width, int height, uint fill = 0xFFFFFFFF)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        // Pinned, so the raster code can address it directly for the surface's lifetime.
        _data = GC.AllocateUninitializedArray<uint>(Width * Height, pinned: true);
        Fill(new(0, 0, Width, Height), fill);
    }

    private readonly uint[] _data;

    public int Width { get; }
    public int Height { get; }
    public uint* Pixels => (uint*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_data));
    public int Stride => Width;
    public RectI Bounds => new(0, 0, Width, Height);
    /// <summary>Pixels changed since the presenter last copied them.</summary>
    public bool Dirty { get; set; } = true;

    public void Fill(RectI r, uint pixel)
    {
        r = r.Intersect(Bounds);
        uint* p = Pixels;
        int stride = Stride;
        for (int y = r.Top; y < r.Bottom; y++)
        {
            new Span<uint>(p + y * stride + r.Left, r.Width).Fill(pixel);
        }

        Dirty = true;
    }

    public void CopyTo(Span<uint> destination)
    {
        uint* p = Pixels;
        int stride = Stride;
        for (int y = 0; y < Height; y++)
        {
            new ReadOnlySpan<uint>(p + y * stride, Width).CopyTo(destination.Slice(y * Width, Width));
        }
    }

    public void CopyFrom(Surface other)
    {
        int w = Math.Min(Width, other.Width), h = Math.Min(Height, other.Height);
        for (int y = 0; y < h; y++)
        {
            new ReadOnlySpan<uint>(other.Pixels + y * other.Stride, w).CopyTo(new Span<uint>(Pixels + y * Stride, w));
        }

        Dirty = true;
    }

}

internal abstract class GdiObject
{
    public nint Handle;
    public bool Stock;
}

internal sealed class GdiBitmap(Surface surface) : GdiObject
{
    public Surface Surface { get; } = surface;
    public int BitsPerPixel { get; init; } = 32;
}

internal sealed class GdiBrush(uint color, bool hollow = false) : GdiObject
{
    public uint Color { get; } = color;
    public bool Hollow { get; } = hollow;
}

internal sealed class GdiPen(uint color, bool hollow = false) : GdiObject
{
    public uint Color { get; } = color;
    public bool Hollow { get; } = hollow;
}

internal sealed class GdiPalette : GdiObject;

/// <summary>A LOGFONTW realized with a host font face.</summary>
internal sealed class GdiFont : GdiObject
{
    public GdiFont(byte[] logFont, IFontRasterizer fonts)
    {
        LogFont = logFont;
        int height = BinaryPrimitives.ReadInt32LittleEndian(logFont);
        int weight = BinaryPrimitives.ReadInt32LittleEndian(logFont.AsSpan(16));
        bool italic = logFont[20] != 0;
        Underline = logFont[21] != 0;
        string face = Encoding.Unicode.GetString(logFont, 28, 64).Split('\0')[0];
        byte pitch = logFont[27];
        bool fixedPitch = (pitch & 3) == 1 || face.Contains("Courier", StringComparison.OrdinalIgnoreCase) || face is "Fixedsys" or "Terminal";
        var family = fixedPitch
            ? FontFamilyKind.Monospace
            : face.Contains("Times", StringComparison.OrdinalIgnoreCase) || face.Contains("Tms", StringComparison.OrdinalIgnoreCase) || face.Contains("Roman", StringComparison.OrdinalIgnoreCase)
                ? FontFamilyKind.Serif
                : FontFamilyKind.SansSerif;
        // Negative heights are character (em) heights; positive are cell heights.
        float size = height < 0
            ? -height
            : height > 0
                ? height * 0.82f
                : 13f;
        Face = fonts.Create(family, size, weight >= 600, italic);
        Ascent = (int)MathF.Ceiling(Face.Ascent);
        Descent = (int)MathF.Ceiling(Face.Descent);
        Height = Ascent + Descent;
        InternalLeading = Math.Max(0, Height - (int)MathF.Round(size));
        AverageWidth = Math.Max(1, (int)MathF.Round(Face.Measure("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ") / 52f));
        MaxWidth = Math.Max(AverageWidth, (int)MathF.Ceiling(Face.Measure("W")));
        Weight = weight == 0
            ? 400
            : weight;
        Italic = italic;
        Pitch = pitch;
    }

    public byte[] LogFont { get; }
    public IFontFace Face { get; }
    public int Ascent { get; }
    public int Descent { get; }
    public int Height { get; }
    public int InternalLeading { get; }
    public int AverageWidth { get; }
    public int MaxWidth { get; }
    public int Weight { get; }
    public bool Italic { get; }
    public bool Underline { get; }
    public byte Pitch { get; }

    public float Measure(ReadOnlySpan<char> text) => Face.Measure(text);

    public static byte[] Describe(string face, int height, int weight = 400, byte pitch = 0)
    {
        byte[] data = new byte[92];
        BinaryPrimitives.WriteInt32LittleEndian(data, height);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(16), weight);
        data[27] = pitch;
        Encoding.Unicode.GetBytes(face).CopyTo(data, 28);
        return data;
    }
}

internal enum DcKind
{
    Window,
    Memory,
    Screen
}

/// <summary>Device context state. Window DCs resolve their surface and clip at drawing time.</summary>
internal sealed class Dc : GdiObject
{
    public required DcKind Kind;
    public DesktopWindow? Window;
    public Region? PaintClip;
    public GdiBitmap? Bitmap;
    public required GdiBrush Brush;
    public required GdiPen Pen;
    public required GdiFont Font;
    public uint BkColor = 0xFFFFFF, TextColor;
    public int BkMode = 2;
    public RectI? ClipRect;
    public int PenX, PenY;
    public uint TextAlign;
}

/// <summary>Raster operations, DIB conversion and text over <see cref="Surface"/>.</summary>
internal static unsafe class Raster
{
    public static uint Pixel(uint colorRef) => 0xFF000000u | (colorRef & 0xFF) << 16 | (colorRef & 0xFF00) | (colorRef >> 16 & 0xFF);

    public static uint ColorRef(uint pixel) => (pixel >> 16 & 0xFF) | (pixel & 0xFF00) | (pixel & 0xFF) << 16;

    public static bool UsesSource(int rop3) => ((rop3 >> 2) & 0x33) != (rop3 & 0x33);

    public static bool UsesPattern(int rop3) => ((rop3 >> 4) & 0x0F) != (rop3 & 0x0F);

    public static uint Rop(int rop3, uint p, uint s, uint d)
    {
        uint value = rop3 switch
        {
            0xCC => s,
            0xF0 => p,
            0x00 => 0,
            0xFF => 0xFFFFFF,
            0x88 => s & d,
            0xEE => s | d,
            0x66 => s ^ d,
            0x55 => ~d,
            0x33 => ~s,
            0x5A => p ^ d,
            0xBB => ~s | d,
            0x44 => s & ~d,
            0x11 => ~(s | d),
            0x99 => ~(s ^ d),
            0xC0 => p & s,
            0xFB => p | ~s | d,
            0xAA => d,
            0x22 => ~s & d,
            0xA0 => p & d,
            0xFA => p | d,
            _ => Generic(rop3, p, s, d)
        };
        return 0xFF000000u | (value & 0xFFFFFF);

        static uint Generic(int rop, uint p, uint s, uint d)
        {
            uint result = 0;
            for (int i = 0; i < 8; i++)
            {
                if ((rop >> i & 1) != 0)
                {
                    result |= ((i & 4) != 0
                        ? p
                        : ~p) & ((i & 2) != 0
                        ? s
                        : ~s) & ((i & 1) != 0
                        ? d
                        : ~d);
                }
            }

            return result;
        }
    }

    /// <summary>Applies a ROP over <paramref name="dest"/> rectangle <paramref name="r"/> (surface coordinates),
    /// with optional source surface mapped by <paramref name="map"/>.</summary>
    public static void Blit(Surface dest, Region clip, RectI r, int rop3, uint pattern, Surface? source, Func<int, int, (int X, int Y)>? map)
    {
        uint* d = dest.Pixels;
        int ds = dest.Stride;
        foreach (var c in clip.Rects)
        {
            var area = c.Intersect(r).Intersect(dest.Bounds);
            if (area.IsEmpty)
            {
                continue;
            }

            for (int y = area.Top; y < area.Bottom; y++)
            {
                uint* row = d + y * ds;
                for (int x = area.Left; x < area.Right; x++)
                {
                    uint s = 0;
                    if (source is not null)
                    {
                        var (sx, sy) = map!(x, y);
                        if ((uint)sx >= (uint)source.Width || (uint)sy >= (uint)source.Height)
                        {
                            continue;
                        }

                        s = source.Pixels[sy * source.Stride + sx];
                    }

                    row[x] = rop3 == 0xCC
                        ? s | 0xFF000000u
                        : Rop(rop3, pattern, s, row[x]);
                }
            }
        }

        dest.Dirty = true;
    }

    /// <summary>Decodes a packed DIB (BITMAPINFOHEADER, colors, bits) to top-down BGRA pixels.</summary>
    public static (int Width, int Height, uint[] Pixels) DecodeDib(ReadOnlySpan<byte> info, ReadOnlySpan<byte> bits, int usage, int startScan = 0, int scanLines = -1)
    {
        int size = BinaryPrimitives.ReadInt32LittleEndian(info);
        int width, height, depth;
        uint compression = 0, used = 0;
        if (size == 12)
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(info.Slice(4));
            height = BinaryPrimitives.ReadInt16LittleEndian(info.Slice(6));
            depth = BinaryPrimitives.ReadUInt16LittleEndian(info.Slice(10));
        }
        else
        {
            width = BinaryPrimitives.ReadInt32LittleEndian(info.Slice(4));
            height = BinaryPrimitives.ReadInt32LittleEndian(info.Slice(8));
            depth = BinaryPrimitives.ReadUInt16LittleEndian(info.Slice(14));
            compression = BinaryPrimitives.ReadUInt32LittleEndian(info.Slice(16));
            used = BinaryPrimitives.ReadUInt32LittleEndian(info.Slice(32));
        }

        if (width <= 0 || height == 0 || depth is not (1 or 4 or 8 or 16 or 24 or 32) || compression is not (0 or 3) && !(compression == 1 && depth == 8 || compression == 2 && depth == 4))
        {
            throw new NotSupportedException("Unsupported DIB format.");
        }

        bool topDown = height < 0;
        height = Math.Abs(height);
        int colors = depth <= 8
            ? (int)(used != 0
                ? used
                : 1u << depth)
            : 0;
        var palette = new uint[Math.Max(colors, 1)];
        int at = size + (compression == 3
            ? 12
            : 0);
        for (int i = 0; i < colors; i++)
        {
            if (usage == 1)
            {
                // DIB_PAL_COLORS: indices into the default 16-color palette.
                int index = BinaryPrimitives.ReadUInt16LittleEndian(info.Slice(at + i * 2));
                palette[i] = Pixel(DefaultPalette[index & 15]);
            }
            else if (size == 12)
            {
                palette[i] = 0xFF000000u | (uint)info[at + i * 3 + 2] << 16 | (uint)info[at + i * 3 + 1] << 8 | info[at + i * 3];
            }
            else
            {
                palette[i] = 0xFF000000u | (uint)info[at + i * 4 + 2] << 16 | (uint)info[at + i * 4 + 1] << 8 | info[at + i * 4];
            }
        }

        if (compression is 1 or 2)
        {
            return (width, height, DecodeRle(bits, width, height, compression == 2, palette, topDown));
        }

        int stride = (width * depth + 31) / 32 * 4;
        int lines = scanLines < 0
            ? height
            : Math.Min(scanLines, height - startScan);
        var pixels = new uint[width * height];
        for (int line = 0; line < lines; line++)
        {
            int sourceRow = line;
            int dibRow = startScan + line;
            int y = topDown
                ? dibRow
                : height - 1 - dibRow;
            if (y < 0 || y >= height || (sourceRow + 1) * stride > bits.Length)
            {
                continue;
            }

            var row = bits.Slice(sourceRow * stride, stride);
            for (int x = 0; x < width; x++)
            {
                uint value = depth switch
                {
                    1 => palette[(row[x >> 3] >> (7 - (x & 7))) & 1],
                    4 => palette[Math.Min((row[x >> 1] >> ((x & 1) == 0
                        ? 4
                        : 0)) & 15, palette.Length - 1)],
                    8 => palette[Math.Min(row[x], palette.Length - 1)],
                    16 => Rgb555(BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(x * 2))),
                    24 => 0xFF000000u | (uint)row[x * 3 + 2] << 16 | (uint)row[x * 3 + 1] << 8 | row[x * 3],
                    _ => 0xFF000000u | (uint)row[x * 4 + 2] << 16 | (uint)row[x * 4 + 1] << 8 | row[x * 4]
                };
                pixels[y * width + x] = value;
            }
        }

        return (width, height, pixels);

        static uint Rgb555(ushort v) => 0xFF000000u | (uint)((v >> 10 & 31) * 255 / 31) << 16 | (uint)((v >> 5 & 31) * 255 / 31) << 8 | (uint)((v & 31) * 255 / 31);
    }

    private static uint[] DecodeRle(ReadOnlySpan<byte> data, int width, int height, bool four, uint[] palette, bool topDown)
    {
        var pixels = new uint[width * height];
        if (palette.Length > 0)
        {
            pixels.AsSpan().Fill(palette[0]);
        }

        int x = 0, row = 0, at = 0;

        void Put(int index)
        {
            if (x < width && row < height)
            {
                int y = topDown
                    ? row
                    : height - 1 - row;
                pixels[y * width + x] = palette[Math.Min(index, palette.Length - 1)];
            }

            x++;
        }

        while (at + 1 < data.Length)
        {
            int count = data[at], value = data[at + 1];
            at += 2;
            if (count > 0)
            {
                for (int i = 0; i < count; i++)
                {
                    Put(four
                        ? (i & 1) == 0
                            ? value >> 4
                            : value & 15
                        : value);
                }

                continue;
            }

            switch (value)
            {
                case 0:
                    x = 0;
                    row++;
                    break;
                case 1:
                    return pixels;
                case 2:
                    if (at + 1 >= data.Length)
                    {
                        return pixels;
                    }

                    x += data[at];
                    row += data[at + 1];
                    at += 2;
                    break;
                default:
                    {
                        int bytes = four
                            ? (value + 1) / 2
                            : value;
                        for (int i = 0; i < value && at + (four
                            ? i / 2
                            : i) < data.Length; i++)
                        {
                            byte b = data[at + (four
                                ? i / 2
                                : i)];
                            Put(four
                                ? (i & 1) == 0
                                    ? b >> 4
                                    : b & 15
                                : b);
                        }

                        at += (bytes + 1) & ~1;
                        break;
                    }
            }
        }

        return pixels;
    }

    /// <summary>The standard VGA palette (COLORREF).</summary>
    public static readonly uint[] DefaultPalette =
    [
        0x000000, 0x000080, 0x008000, 0x008080, 0x800000, 0x800080, 0x808000, 0xC0C0C0,
        0x808080, 0x0000FF, 0x00FF00, 0x00FFFF, 0xFF0000, 0xFF00FF, 0xFFFF00, 0xFFFFFF
    ];

    /// <summary>Win32 DrawText over a surface. Returns the text height; <paramref name="rect"/> is updated for DT_CALCRECT.</summary>
    public static int DrawText(Surface? surface, Region? clip, int ox, int oy, GdiFont font, string text, ref RectI rect, uint format, uint textColor, uint bkColor, bool opaque)
    {
        const uint DT_CENTER = 1, DT_RIGHT = 2, DT_VCENTER = 4, DT_BOTTOM = 8, DT_WORDBREAK = 0x10, DT_SINGLELINE = 0x20, DT_EXPANDTABS = 0x40, DT_NOCLIP = 0x100, DT_CALCRECT = 0x400, DT_NOPREFIX = 0x800;
        var lines = new List<(string Text, int Underline)>();
        float tab = font.AverageWidth * 8;
        float Measure(string s) => (format & DT_EXPANDTABS) != 0 && s.Contains('\t')
            ? MeasureTabs(s)
            : font.Measure(s);

        float MeasureTabs(string s)
        {
            float x = 0;
            foreach (var part in s.Split('\t').Select((p, i) => (p, i)))
            {
                if (part.i > 0)
                {
                    x = (MathF.Floor(x / tab) + 1) * tab;
                }

                x += font.Measure(part.p);
            }

            return x;
        }

        string Prefix(string s, out int underline)
        {
            underline = -1;
            if ((format & DT_NOPREFIX) != 0 || !s.Contains('&'))
            {
                return s;
            }

            var b = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '&' && i + 1 < s.Length)
                {
                    i++;
                    if (s[i] != '&' && underline < 0)
                    {
                        underline = b.Length;
                    }
                }

                b.Append(s[i]);
            }

            return b.ToString();
        }

        var paragraphs = (format & DT_SINGLELINE) != 0
            ? [text.Replace("\r", "").Replace('\n', ' ')]
            : text.Replace("\r\n", "\n").Split('\n');
        int width = rect.Width;
        foreach (var raw in paragraphs)
        {
            string line = Prefix(raw, out int underline);
            if ((format & DT_WORDBREAK) != 0 && (format & DT_SINGLELINE) == 0 && width > 0 && Measure(line) > width)
            {
                var words = line.Split(' ');
                string current = "";
                foreach (var word in words)
                {
                    string candidate = current.Length == 0
                        ? word
                        : current + " " + word;
                    if (current.Length != 0 && Measure(candidate) > width)
                    {
                        lines.Add((current, -1));
                        current = word;
                    }
                    else
                    {
                        current = candidate;
                    }
                }

                lines.Add((current, -1));
            }
            else
            {
                lines.Add((line, underline));
            }
        }

        int lineHeight = font.Height;
        int total = lines.Count * lineHeight;
        if ((format & DT_CALCRECT) != 0)
        {
            int widest = lines.Count == 0
                ? 0
                : (int)MathF.Ceiling(lines.Max(l => Measure(l.Text)));
            if ((format & DT_SINGLELINE) != 0 || (format & DT_WORDBREAK) == 0 || widest < width)
            {
                rect = rect with
                {
                    Right = rect.Left + widest
                };
            }

            rect = rect with
            {
                Bottom = rect.Top + total
            };
            return total;
        }

        if (surface is null || clip is null)
        {
            return total;
        }

        int top = rect.Top;
        if ((format & DT_SINGLELINE) != 0)
        {
            if ((format & DT_VCENTER) != 0)
            {
                top = rect.Top + (rect.Height - lineHeight) / 2;
            }
            else if ((format & DT_BOTTOM) != 0)
            {
                top = rect.Bottom - lineHeight;
            }
        }

        var region = clip.Clone();
        if ((format & DT_NOCLIP) == 0)
        {
            region.Intersect(rect.Offset(ox, oy));
        }

        if (region.IsEmpty)
        {
            return total;
        }

        uint ink = Pixel(textColor);
        foreach (var (line, underline) in lines)
        {
            float w = Measure(line);
            float x = (format & DT_CENTER) != 0
                ? rect.Left + (rect.Width - w) / 2f
                : (format & DT_RIGHT) != 0
                    ? rect.Right - w
                    : rect.Left;
            int left = (int)MathF.Floor(x) + ox;
            int y = top + oy;
            if (opaque)
            {
                FillClipped(surface, region, new RectI(left, y, left + (int)MathF.Ceiling(w), y + lineHeight), Pixel(bkColor));
            }

            if ((format & DT_EXPANDTABS) != 0 && line.Contains('\t'))
            {
                float cursor = 0;
                foreach (var part in line.Split('\t').Select((p, i) => (p, i)))
                {
                    if (part.i > 0)
                    {
                        cursor = (MathF.Floor(cursor / tab) + 1) * tab;
                    }

                    DrawGlyphs(surface, region, left + (int)MathF.Round(cursor), y, font, part.p, ink);
                    cursor += font.Measure(part.p);
                }
            }
            else
            {
                DrawGlyphs(surface, region, left, y, font, line, ink);
            }

            if (underline >= 0 && underline < line.Length || font.Underline)
            {
                float from = font.Underline
                    ? 0
                    : font.Measure(line.AsSpan(0, underline));
                float to = font.Underline
                    ? w
                    : from + font.Measure(line.AsSpan(underline, 1));
                FillClipped(surface, region, new RectI(left + (int)MathF.Round(from), y + font.Ascent + 1, left + (int)MathF.Round(to), y + font.Ascent + 2), ink);
            }

            top += lineHeight;
        }

        surface.Dirty = true;
        return total;
    }

    /// <summary>Fills <paramref name="r"/> (surface coordinates) inside <paramref name="clip"/>.</summary>
    public static void FillClipped(Surface surface, Region clip, RectI r, uint pixel)
    {
        foreach (var c in clip.Rects)
        {
            var area = c.Intersect(r);
            if (!area.IsEmpty)
            {
                surface.Fill(area, pixel);
            }
        }
    }

    /// <summary>Composites one line of text, its cell's top-left at (<paramref name="x"/>,
    /// <paramref name="y"/>) in surface coordinates, through <paramref name="clip"/>.</summary>
    private static void DrawGlyphs(Surface surface, Region clip, int x, int y, GdiFont font, string text, uint ink)
    {
        if (text.Length == 0)
        {
            return;
        }

        // Padding covers glyphs that overhang their advance (italics, j, f).
        int pad = font.Height / 2 + 1;
        int width = (int)MathF.Ceiling(font.Measure(text)) + pad * 2, height = font.Height;
        var cell = RectI.FromSize(x - pad, y, width, height);
        if (!clip.Rects.Any(c => !c.Intersect(cell).Intersect(surface.Bounds).IsEmpty))
        {
            return;
        }

        byte[] coverage = new byte[width * height];
        font.Face.Render(text, coverage, width, height, pad, font.Ascent);
        uint* pixels = surface.Pixels;
        int stride = surface.Stride;
        uint inkR = ink >> 16 & 0xFF, inkG = ink >> 8 & 0xFF, inkB = ink & 0xFF;
        foreach (var c in clip.Rects)
        {
            var area = c.Intersect(cell).Intersect(surface.Bounds);
            for (int py = area.Top; py < area.Bottom; py++)
            {
                uint* row = pixels + py * stride;
                int maskRow = (py - cell.Top) * width - cell.Left;
                for (int px = area.Left; px < area.Right; px++)
                {
                    uint a = coverage[maskRow + px];
                    if (a == 0)
                    {
                        continue;
                    }

                    if (a == 255)
                    {
                        row[px] = ink;
                        continue;
                    }

                    uint d = row[px], inv = 255 - a;
                    uint r = (inkR * a + (d >> 16 & 0xFF) * inv + 127) / 255;
                    uint g = (inkG * a + (d >> 8 & 0xFF) * inv + 127) / 255;
                    uint b = (inkB * a + (d & 0xFF) * inv + 127) / 255;
                    row[px] = 0xFF000000u | r << 16 | g << 8 | b;
                }
            }
        }

        surface.Dirty = true;
    }

    /// <summary>Paints an anti-aliased disc or ring (inner radius &gt; 0) centred at
    /// (<paramref name="cx"/>, <paramref name="cy"/>) in surface coordinates.</summary>
    public static void FillRing(Surface surface, Region clip, float cx, float cy, float inner, float outer, uint pixel)
    {
        var bounds = new RectI((int)MathF.Floor(cx - outer), (int)MathF.Floor(cy - outer), (int)MathF.Ceiling(cx + outer) + 1, (int)MathF.Ceiling(cy + outer) + 1);
        uint* pixels = surface.Pixels;
        int stride = surface.Stride;
        uint cr = pixel >> 16 & 0xFF, cg = pixel >> 8 & 0xFF, cb = pixel & 0xFF;
        foreach (var c in clip.Rects)
        {
            var area = c.Intersect(bounds).Intersect(surface.Bounds);
            for (int py = area.Top; py < area.Bottom; py++)
            {
                for (int px = area.Left; px < area.Right; px++)
                {
                    // 4x4 supersampling of the pixel square.
                    int hits = 0;
                    for (int sy = 0; sy < 4; sy++)
                    {
                        for (int sx = 0; sx < 4; sx++)
                        {
                            float dx = px + (sx + 0.5f) / 4 - cx, dy = py + (sy + 0.5f) / 4 - cy;
                            float d2 = dx * dx + dy * dy;
                            if (d2 <= outer * outer && d2 >= inner * inner)
                            {
                                hits++;
                            }
                        }
                    }

                    if (hits == 0)
                    {
                        continue;
                    }

                    uint a = (uint)(hits * 255 / 16), inv = 255 - a, d = pixels[py * stride + px];
                    pixels[py * stride + px] = 0xFF000000u | (cr * a + (d >> 16 & 0xFF) * inv) / 255 << 16 | (cg * a + (d >> 8 & 0xFF) * inv) / 255 << 8 | (cb * a + (d & 0xFF) * inv) / 255;
                }
            }
        }

        surface.Dirty = true;
    }
}
