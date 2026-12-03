using System.Runtime.InteropServices;
using Win16_Desktop;

namespace ChipShift64.Mac.Native;

/// <summary>Text for the portable desktop through Core Text, drawn into 8-bit coverage masks with
/// Core Graphics. Glyphs are placed on whole pixels, without kerning, as Windows 3.x GDI did.</summary>
internal sealed unsafe class CoreTextFonts : IFontRasterizer
{
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string CoreText = "/System/Library/Frameworks/CoreText.framework/CoreText";
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const uint ItalicTrait = 1, BoldTrait = 2;

    [DllImport(CoreFoundation)]
    private static extern nint CFStringCreateWithCharacters(nint allocator, char* characters, nint length);

    [DllImport(CoreFoundation)]
    private static extern void CFRelease(nint value);

    [DllImport(CoreText)]
    private static extern nint CTFontCreateWithName(nint name, double size, nint matrix);

    [DllImport(CoreText)]
    private static extern nint CTFontCreateCopyWithSymbolicTraits(nint font, double size, nint matrix, uint value, uint mask);

    [DllImport(CoreText)]
    private static extern double CTFontGetAscent(nint font);

    [DllImport(CoreText)]
    private static extern double CTFontGetDescent(nint font);

    [DllImport(CoreText)]
    private static extern byte CTFontGetGlyphsForCharacters(nint font, char* characters, ushort* glyphs, nint count);

    [DllImport(CoreText)]
    private static extern double CTFontGetAdvancesForGlyphs(nint font, uint orientation, ushort* glyphs, CGSize* advances, nint count);

    [DllImport(CoreText)]
    private static extern void CTFontDrawGlyphs(nint font, ushort* glyphs, CGPoint* positions, nint count, nint context);

    [DllImport(CoreGraphics)]
    private static extern nint CGColorSpaceCreateDeviceGray();

    [DllImport(CoreGraphics)]
    private static extern nint CGBitmapContextCreate(void* data, nuint width, nuint height, nuint bitsPerComponent, nuint bytesPerRow, nint space, uint bitmapInfo);

    [DllImport(CoreGraphics)]
    private static extern void CGContextRelease(nint context);

    [DllImport(CoreGraphics)]
    private static extern void CGContextSetGrayFillColor(nint context, double gray, double alpha);

    [DllImport(CoreGraphics)]
    private static extern void CGContextSetShouldAntialias(nint context, byte value);

    [DllImport(CoreGraphics)]
    private static extern void CGContextSetShouldSmoothFonts(nint context, byte value);

    private static readonly nint Gray = CGColorSpaceCreateDeviceGray();
    private readonly Dictionary<(FontFamilyKind, float, bool, bool), Face> _faces = [];

    public IFontFace Create(FontFamilyKind family, float pixelSize, bool bold, bool italic)
    {
        lock (_faces)
        {
            var key = (family, pixelSize, bold, italic);
            if (!_faces.TryGetValue(key, out var face))
            {
                _faces[key] = face = new Face(CreateFont(family switch
                {
                    FontFamilyKind.Serif => "Times New Roman",
                    FontFamilyKind.Monospace => "Menlo",
                    _ => "Helvetica"
                }, pixelSize, (bold
                    ? BoldTrait
                    : 0) | (italic
                    ? ItalicTrait
                    : 0)));
            }

            return face;
        }
    }

    private static nint CreateFont(string family, float size, uint traits)
    {
        nint name;
        fixed (char* chars = family)
        {
            name = CFStringCreateWithCharacters(0, chars, family.Length);
        }

        nint font = CTFontCreateWithName(name, size, 0);
        CFRelease(name);
        if (traits != 0)
        {
            nint styled = CTFontCreateCopyWithSymbolicTraits(font, 0, 0, traits, traits);
            if (styled != 0)
            {
                CFRelease(font);
                font = styled;
            }
        }

        return font;
    }

    private sealed class Face(nint font) : IFontFace
    {
        private readonly Dictionary<char, (ushort Glyph, float Advance)> _glyphs = [];

        public float Ascent { get; } = (float)CTFontGetAscent(font);

        public float Descent { get; } = (float)CTFontGetDescent(font);

        private (ushort Glyph, float Advance) Glyph(char c)
        {
            lock (_glyphs)
            {
                if (!_glyphs.TryGetValue(c, out var glyph))
                {
                    ushort id = 0;
                    CTFontGetGlyphsForCharacters(font, &c, &id, 1);
                    glyph = (id, (float)CTFontGetAdvancesForGlyphs(font, 0, &id, null, 1));
                    _glyphs[c] = glyph;
                }

                return glyph;
            }
        }

        public float Measure(ReadOnlySpan<char> text)
        {
            float width = 0;
            foreach (char c in text)
            {
                width += Glyph(c).Advance;
            }

            return width;
        }

        public void Render(ReadOnlySpan<char> text, Span<byte> coverage, int width, int height, int originX, int baseline)
        {
            if (text.Length == 0 || width <= 0 || height <= 0)
            {
                return;
            }

            var glyphs = new ushort[text.Length];
            var positions = new CGPoint[text.Length];
            float pen = 0;
            for (int i = 0; i < text.Length; i++)
            {
                var (glyph, advance) = Glyph(text[i]);
                glyphs[i] = glyph;
                // Core Graphics' origin is the bottom-left corner of the mask.
                positions[i] = new CGPoint(originX + MathF.Round(pen), height - baseline);
                pen += advance;
            }

            fixed (byte* data = coverage)
            fixed (ushort* g = glyphs)
            fixed (CGPoint* p = positions)
            {
                nint context = CGBitmapContextCreate(data, (nuint)width, (nuint)height, 8, (nuint)width, Gray, 0);
                if (context == 0)
                {
                    return;
                }

                CGContextSetGrayFillColor(context, 1, 1);
                CGContextSetShouldAntialias(context, 1);
                CGContextSetShouldSmoothFonts(context, 0);
                CTFontDrawGlyphs(font, g, p, text.Length, context);
                CGContextRelease(context);
            }
        }
    }
}
