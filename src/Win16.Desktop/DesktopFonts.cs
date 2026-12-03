namespace Win16_Desktop;

/// <summary>Generic families a Windows font face maps to on the host.</summary>
public enum FontFamilyKind
{
    SansSerif,
    Serif,
    Monospace
}

/// <summary>Host text rendering for the portable desktop. Each platform application supplies one
/// (the macOS player uses Core Text); the desktop itself does layout, clipping and compositing.
/// Called from the game thread.</summary>
public interface IFontRasterizer
{
    /// <summary>Returns a face whose em is <paramref name="pixelSize"/> pixels. Faces may be cached
    /// and shared; the rasterizer owns them.</summary>
    IFontFace Create(FontFamilyKind family, float pixelSize, bool bold, bool italic);
}

/// <summary>One realized font: metrics, advances and anti-aliased glyph coverage, in pixels.</summary>
public interface IFontFace
{
    /// <summary>Distance from the top of the line to the baseline.</summary>
    float Ascent { get; }

    /// <summary>Distance from the baseline to the bottom of the line (positive).</summary>
    float Descent { get; }

    /// <summary>The advance width of <paramref name="text"/> without kerning.</summary>
    float Measure(ReadOnlySpan<char> text);

    /// <summary>Renders <paramref name="text"/> as 8-bit coverage into a top-down
    /// <paramref name="width"/>×<paramref name="height"/> mask, with the pen starting at
    /// (<paramref name="originX"/>, <paramref name="baseline"/>). The mask starts cleared.</summary>
    void Render(ReadOnlySpan<char> text, Span<byte> coverage, int width, int height, int originX, int baseline);
}

/// <summary>Layout-only fonts for hosts without text rendering (tests, headless runs): plausible
/// proportional metrics, no visible glyphs.</summary>
public sealed class HeadlessFonts : IFontRasterizer
{
    public IFontFace Create(FontFamilyKind family, float pixelSize, bool bold, bool italic) => new Face(pixelSize, family == FontFamilyKind.Monospace
        ? 0.6f
        : bold
            ? 0.58f
            : 0.52f);

    private sealed class Face(float size, float width) : IFontFace
    {
        public float Ascent => MathF.Ceiling(size * 0.8f);

        public float Descent => MathF.Ceiling(size * 0.2f);

        public float Measure(ReadOnlySpan<char> text) => text.Length * size * width;

        public void Render(ReadOnlySpan<char> text, Span<byte> coverage, int width, int height, int originX, int baseline)
        {
        }
    }
}
