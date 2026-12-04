/* The desktop's one built-in typeface: a proportional bitmap sans serif in the spirit of MS Sans Serif
 * 8pt (13-pixel cell: ascent 10, descent 3, cap height 8), drawn at integer scales for larger fonts and
 * double-struck for bold. Every LOGFONT is realized with it. The desktop's own text (menus and popup
 * frames) also uses one half step, 1.5x: there each glyph row covers one or two pixel rows and each ink
 * column is two pixels wide, so vertical strokes keep an even weight.
 *
 * Glyphs are written as rows of '#' (ink) and '.' separated by '/', starting at the row given before the
 * colon: row 0 is the cap height, row 7 sits on the baseline, rows 8-10 are descenders. The glyph's
 * width is the length of its first row; it advances one pixel more. */

#define FONT_ROWS 11
#define FONT_CAP_TOP 2 /* cell rows above row 0 (the internal leading) */

static const char *const font_art[95] = {
    /* ' ' */ "0:...",
    /* '!' */ "0:#/#/#/#/#/#/./#",
    /* '"' */ "0:#.#/#.#/#.#",
    /* '#' */ "1:.#.#./.#.#./#####/.#.#./#####/.#.#./.#.#.",
    /* '$' */ "0:..#../.####/#.#../#.#../.###./..#.#/..#.#/####./..#..",
    /* '%' */ "0:.##...#/#..#.#./#..#.#./.##.#../...#.##/..#.#..#/..#.#..#/.#...##.",
    /* '&' */ "0:.##.../#..#../#..#../.##.../#..#.#/#...#./#..##./.##..#",
    /* ''' */ "0:#/#/#",
    /* '(' */ "0:..#/.#./.#./#../#../#../#../.#./.#./..#",
    /* ')' */ "0:#../.#./.#./..#/..#/..#/..#/.#./.#./#..",
    /* '*' */ "1:..#../#.#.#/.###./#.#.#/..#..",
    /* '+' */ "2:..#../..#../#####/..#../..#..",
    /* ',' */ "6:.#/.#/#.",
    /* '-' */ "4:####",
    /* '.' */ "7:#",
    /* '/' */ "0:...#/...#/..#./..#./.#../.#../#.../#...",
    /* '0' */ "0:.###./#...#/#...#/#...#/#...#/#...#/#...#/.###.",
    /* '1' */ "0:..#../.##../..#../..#../..#../..#../..#../.###.",
    /* '2' */ "0:.###./#...#/....#/...#./..#../.#.../#..../#####",
    /* '3' */ "0:.###./#...#/....#/..##./....#/....#/#...#/.###.",
    /* '4' */ "0:...#./..##./.#.#./#..#./#####/...#./...#./...#.",
    /* '5' */ "0:#####/#..../#..../####./....#/....#/#...#/.###.",
    /* '6' */ "0:.###./#...#/#..../####./#...#/#...#/#...#/.###.",
    /* '7' */ "0:#####/....#/...#./...#./..#../..#../.#.../.#...",
    /* '8' */ "0:.###./#...#/#...#/.###./#...#/#...#/#...#/.###.",
    /* '9' */ "0:.###./#...#/#...#/#...#/.####/....#/#...#/.###.",
    /* ':' */ "2:#/./././././#",
    /* ';' */ "2:.#/../../../../.#/.#/#.",
    /* '<' */ "1:...#/..#./.#../#.../.#../..#./...#",
    /* '=' */ "3:#####/...../#####",
    /* '>' */ "1:#.../.#../..#./...#/..#./.#../#...",
    /* '?' */ "0:.###./#...#/....#/...#./..#../..#../...../..#..",
    /* '@' */ "0:.#####./#.....#/#..##.#/#.#.#.#/#.#.#.#/#..###./#....../.#####.",
    /* 'A' */ "0:..#../.#.#./#...#/#...#/#####/#...#/#...#/#...#",
    /* 'B' */ "0:####./#...#/#...#/####./#...#/#...#/#...#/####.",
    /* 'C' */ "0:.###./#...#/#..../#..../#..../#..../#...#/.###.",
    /* 'D' */ "0:####./#...#/#...#/#...#/#...#/#...#/#...#/####.",
    /* 'E' */ "0:####/#.../#.../###./#.../#.../#.../####",
    /* 'F' */ "0:####/#.../#.../###./#.../#.../#.../#...",
    /* 'G' */ "0:.###./#...#/#..../#..../#.###/#...#/#...#/.###.",
    /* 'H' */ "0:#...#/#...#/#...#/#####/#...#/#...#/#...#/#...#",
    /* 'I' */ "0:###/.#./.#./.#./.#./.#./.#./###",
    /* 'J' */ "0:...#/...#/...#/...#/...#/#..#/#..#/.##.",
    /* 'K' */ "0:#...#/#..#./#.#../##.../#.#../#..#./#...#/#...#",
    /* 'L' */ "0:#.../#.../#.../#.../#.../#.../#.../####",
    /* 'M' */ "0:#.....#/##...##/#.#.#.#/#..#..#/#.....#/#.....#/#.....#/#.....#",
    /* 'N' */ "0:#...#/##..#/##..#/#.#.#/#.#.#/#..##/#..##/#...#",
    /* 'O' */ "0:.###./#...#/#...#/#...#/#...#/#...#/#...#/.###.",
    /* 'P' */ "0:####./#...#/#...#/####./#..../#..../#..../#....",
    /* 'Q' */ "0:.###./#...#/#...#/#...#/#...#/#.#.#/#..#./.##.#",
    /* 'R' */ "0:####./#...#/#...#/####./#.#../#..#./#...#/#...#",
    /* 'S' */ "0:.###./#...#/#..../.###./....#/....#/#...#/.###.",
    /* 'T' */ "0:#####/..#../..#../..#../..#../..#../..#../..#..",
    /* 'U' */ "0:#...#/#...#/#...#/#...#/#...#/#...#/#...#/.###.",
    /* 'V' */ "0:#...#/#...#/#...#/#...#/.#.#./.#.#./..#../..#..",
    /* 'W' */ "0:#.....#/#.....#/#.....#/#..#..#/#..#..#/#.#.#.#/##...##/#.....#",
    /* 'X' */ "0:#...#/#...#/.#.#./..#../..#../.#.#./#...#/#...#",
    /* 'Y' */ "0:#...#/#...#/.#.#./..#../..#../..#../..#../..#..",
    /* 'Z' */ "0:#####/....#/...#./..#../.#.../#..../#..../#####",
    /* '[' */ "0:##/#./#./#./#./#./#./#./#./##",
    /* '\' */ "0:#.../#.../.#../.#../..#./..#./...#/...#",
    /* ']' */ "0:##/.#/.#/.#/.#/.#/.#/.#/.#/##",
    /* '^' */ "0:..#../.#.#./#...#",
    /* '_' */ "9:#####",
    /* '`' */ "0:#./.#",
    /* 'a' */ "2:.##./...#/.###/#..#/#..#/.###",
    /* 'b' */ "0:#.../#.../###./#..#/#..#/#..#/#..#/###.",
    /* 'c' */ "2:.##./#..#/#.../#.../#..#/.##.",
    /* 'd' */ "0:...#/...#/.###/#..#/#..#/#..#/#..#/.###",
    /* 'e' */ "2:.##./#..#/####/#.../#..#/.##.",
    /* 'f' */ "0:.##/.#./###/.#./.#./.#./.#./.#.",
    /* 'g' */ "2:.###/#..#/#..#/#..#/.###/...#/#..#/.##.",
    /* 'h' */ "0:#.../#.../###./#..#/#..#/#..#/#..#/#..#",
    /* 'i' */ "0:#/./#/#/#/#/#/#",
    /* 'j' */ "0:.#/../.#/.#/.#/.#/.#/.#/.#/#.",
    /* 'k' */ "0:#.../#.../#..#/#.#./##../#.#./#..#/#..#",
    /* 'l' */ "0:#/#/#/#/#/#/#/#",
    /* 'm' */ "2:###.##./#..#..#/#..#..#/#..#..#/#..#..#/#..#..#",
    /* 'n' */ "2:###./#..#/#..#/#..#/#..#/#..#",
    /* 'o' */ "2:.##./#..#/#..#/#..#/#..#/.##.",
    /* 'p' */ "2:###./#..#/#..#/#..#/#..#/###./#.../#...",
    /* 'q' */ "2:.###/#..#/#..#/#..#/#..#/.###/...#/...#",
    /* 'r' */ "2:#.#/##./#../#../#../#..",
    /* 's' */ "2:.###/#.../.##./...#/...#/###.",
    /* 't' */ "0:.#./.#./###/.#./.#./.#./.#./..#",
    /* 'u' */ "2:#..#/#..#/#..#/#..#/#..#/.###",
    /* 'v' */ "2:#...#/#...#/.#.#./.#.#./..#../..#..",
    /* 'w' */ "2:#.....#/#..#..#/#..#..#/#.#.#.#/.#...#./.#...#.",
    /* 'x' */ "2:#..#/#..#/.##./.##./#..#/#..#",
    /* 'y' */ "2:#..#/#..#/#..#/#..#/#..#/.###/...#/.##.",
    /* 'z' */ "2:####/...#/..#./.#../#.../####",
    /* '{' */ "0:..#/.#./.#./.#./#../.#./.#./.#./.#./..#",
    /* '|' */ "0:#/#/#/#/#/#/#/#/#/#",
    /* '}' */ "0:#../.#./.#./.#./..#/.#./.#./.#./.#./#..",
    /* '~' */ "3:.##.#/#.##.",
};

static struct
{
    u8 width;
    u8 rows[FONT_ROWS]; /* bit 7 is the leftmost column */
} font_glyphs[95];

static void font_init(void)
{
    for (u32 g = 0; g < 95; g++)
    {
        const char *p = font_art[g];
        int row = *p - '0', column = 0, width = 0;
        p += 2;
        for (; *p; p++)
        {
            if (*p == '/')
            {
                row++;
                column = 0;
                continue;
            }
            if (row == (font_art[g][0] - '0'))
            {
                width++;
            }
            if (*p == '#' && row < FONT_ROWS && column < 8)
            {
                font_glyphs[g].rows[row] |= (u8)(0x80 >> column);
            }
            column++;
        }
        font_glyphs[g].width = (u8)width;
    }
}

/* The glyph for a character: printable ASCII, anything else as '?' (no-break space as a space). */
static u32 font_index(u16 c)
{
    if (c == 0xA0)
    {
        c = ' ';
    }
    return c >= 32 && c < 127
        ? c - 32u
        : '?' - 32u;
}

static int font_advance(const DkFont *f, u16 c)
{
    int width = f->fixed
        ? 6
        : font_glyphs[font_index(c)].width;
    return ((width + 1) * f->halves + 1) / 2 + f->bold;
}

static int font_measure(const DkFont *f, const u16 *text, int length)
{
    int x = 0;
    for (int i = 0; i < length; i++)
    {
        x += font_advance(f, text[i]);
    }
    return x;
}

static void font_plot(DkSurface *s, const DkRegion *clip, int x, int y, int width, int height, u16 ink)
{
    DkRect dot = rect_make(x, y, width, height);
    for (u32 c = 0; c < clip->count; c++)
    {
        DkRect a = rect_intersect(rect_intersect(clip->r[c], dot), gdi_bounds(s));
        for (int py = a.top; py < a.bottom; py++)
        {
            for (int px = a.left; px < a.right; px++)
            {
                s->pixels[py * s->stride + px] = ink;
            }
        }
    }
}

/* Draws one line of text with its cell's top-left at (x, y) in surface coordinates. */
static void font_draw(DkSurface *s, const DkRegion *clip, int x, int y, const DkFont *f, const u16 *text, int length,
                      u16 ink)
{
    int halves = f->halves, stem = (halves + 1) / 2;
    DkRect box = {x, y, x + font_measure(f, text, length) + stem, y + f->height};
    DkRegion visible = *clip;
    region_intersect_rect(&visible, box);
    if (!visible.count)
    {
        return;
    }
    for (int i = 0; i < length; i++)
    {
        u32 g = font_index(text[i]);
        int offset = f->fixed
            ? (6 - font_glyphs[g].width) / 2 * halves / 2
            : 0;
        for (int row = 0; row < FONT_ROWS; row++)
        {
            u8 bits = font_glyphs[g].rows[row];
            int top = (row + FONT_CAP_TOP) * halves / 2, bottom = (row + FONT_CAP_TOP + 1) * halves / 2;
            for (int column = 0; bits; column++, bits = (u8)(bits << 1))
            {
                if (bits & 0x80)
                {
                    int px = x + offset + column * halves / 2, py = y + top;
                    font_plot(s, &visible, px, py, stem, bottom - top, ink);
                    if (f->bold)
                    {
                        font_plot(s, &visible, px + 1, py, stem, bottom - top, ink);
                    }
                }
            }
        }
        x += font_advance(f, text[i]);
    }
    if (s == &dk.screen)
    {
        dk_mark_dirty(box);
    }
}

/* Realizes a LOGFONTW (little-endian) with the built-in face. */
static DkFont *gdi_create_font(const u8 *logFont)
{
    DkFont *f = dk_alloc(sizeof(DkFont));
    if (!f)
    {
        return 0;
    }
    hal_memcpy(f->logFont, logFont, 92);
    int height = (int)ui_get32(logFont), weight = (int)ui_get32(logFont + 16);
    f->italic = logFont[20] != 0;
    f->underline = logFont[21] != 0;
    f->pitch = logFont[27];
    static const char *const fixedFaces[] = {"COURIER", "FIXEDSYS", "TERMINAL"};
    int fixed = (f->pitch & 3) == 1;
    for (u32 n = 0; n < 3 && !fixed; n++)
    {
        /* Case-insensitive substring match of the face name. */
        for (u32 at = 0; at < 31 && !fixed; at++)
        {
            u32 i = 0;
            while (fixedFaces[n][i] && dk_upper(ui_get16(logFont + 28 + (at + i) * 2)) == (u8)fixedFaces[n][i])
            {
                i++;
            }
            fixed = !fixedFaces[n][i];
        }
    }
    f->fixed = fixed;
    /* Negative heights are character (em) heights; positive are cell heights. */
    int em = height < 0
        ? -height
        : height > 0
            ? height * 82 / 100
            : 13;
    f->bold = weight >= 600;
    f->weight = weight
        ? weight
        : 400;
    font_set_scale(f, em >= 30
                          ? 6
                          : em >= 18
                              ? 4
                              : 2);
    f->internalLeading = f->height > em
        ? f->height - em
        : 0;
    if (!dk_new_handle(&f->o, DK_FONT))
    {
        dk_free(f);
        return 0;
    }
    return f;
}

/* Sets a font's size, in half steps of the 13-pixel cell (2 is 1x), and the metrics that follow from it. */
static void font_set_scale(DkFont *f, int halves)
{
    f->halves = halves;
    f->ascent = 10 * halves / 2;
    f->height = (13 * halves + 1) / 2;
    f->descent = f->height - f->ascent;
    static const u16 alphabet[] = {'a', 'b', 'c', 'd', 'e', 'f', 'g', 'h', 'i', 'j', 'k', 'l', 'm',
                                   'n', 'o', 'p', 'q', 'r', 's', 't', 'u', 'v', 'w', 'x', 'y', 'z',
                                   'A', 'B', 'C', 'D', 'E', 'F', 'G', 'H', 'I', 'J', 'K', 'L', 'M',
                                   'N', 'O', 'P', 'Q', 'R', 'S', 'T', 'U', 'V', 'W', 'X', 'Y', 'Z'};
    f->averageWidth = (font_measure(f, alphabet, 52) + 26) / 52;
    if (f->averageWidth < 1)
    {
        f->averageWidth = 1;
    }
    static const u16 widest[] = {'W'};
    f->maxWidth = font_measure(f, widest, 1);
    if (f->maxWidth < f->averageWidth)
    {
        f->maxWidth = f->averageWidth;
    }
}
