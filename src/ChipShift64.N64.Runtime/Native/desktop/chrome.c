/* The one window style the desktop draws itself: popups (dialogs, message boxes) and the Start menu
 * share it. A black outline, a green title bar with white text, a grey face around the content, and a
 * footer line that says what the buttons do. All of the desktop's own text in it (titles, footers, menu
 * items, message box text) is in one font, chrome_font. */

#define CHROME_BORDER 1
#define CHROME_PAD 3
#define CHROME_TITLE 26  /* chrome_font's 20-pixel cell and a margin */
#define CHROME_FOOTER 24
#define CHROME_GREEN 0x008000
#define CHROME_FACE 0xC0C0C0

/* The whole window around a content rectangle. */
static DkRect chrome_frame(DkRect content)
{
    DkRect r = content;
    r.left -= CHROME_BORDER + CHROME_PAD;
    r.right += CHROME_BORDER + CHROME_PAD;
    r.top -= CHROME_BORDER + CHROME_TITLE + CHROME_PAD;
    r.bottom += CHROME_FOOTER + CHROME_PAD + CHROME_BORDER;
    return r;
}

/* The content rectangle of a window. */
static DkRect chrome_content(DkRect frame)
{
    DkRect r = frame;
    r.left += CHROME_BORDER + CHROME_PAD;
    r.right -= CHROME_BORDER + CHROME_PAD;
    r.top += CHROME_BORDER + CHROME_TITLE + CHROME_PAD;
    r.bottom -= CHROME_FOOTER + CHROME_PAD + CHROME_BORDER;
    return r;
}

static void chrome_fill(const DkRegion *clip, DkRect r, u32 color)
{
    for (u32 c = 0; c < clip->count; c++)
    {
        gdi_screen_fill(rect_intersect(clip->r[c], r), color);
    }
}

/* The built-in face at 1.5x: between the 8pt dialog text the program uses and the double size that a
 * television needed for the menu alone. */
static DkFont *chrome_font(void)
{
    static DkFont *font;
    if (!font)
    {
        u8 logFont[92];
        gdi_face_logfont(logFont, "MS Sans Serif", -16, 400, 0);
        font = gdi_create_font(logFont);
        if (!font)
        {
            return gdi_dialog_font();
        }
        font->o.stock = 1;
        font_set_scale(font, 3);
        font->internalLeading = font->height - 16;
    }
    return font;
}

/* Centered text, clipped to clip and to area. */
static void chrome_text(const DkRegion *clip, DkRect area, const u16 *text, int length, DkFont *font, u32 color)
{
    if (!text || length <= 0)
    {
        return;
    }
    int width = font_measure(font, text, length);
    int x = area.left + (area.right - area.left - width) / 2;
    int y = area.top + (area.bottom - area.top - font->height) / 2;
    DkRegion r = *clip;
    region_intersect_rect(&r, area);
    font_draw(&dk.screen, &r, x < area.left + 2
                                  ? area.left + 2
                                  : x,
              y, font, text, length, gdi_pixel(color));
}

/* Draws the window around content (content itself excluded), clipped to clip (screen coordinates). */
static void chrome_draw(const DkRegion *clip, DkRect frame, const u16 *title, const u16 *hint)
{
    DkRect content = chrome_content(frame);
    DkRect inner = rect_inflate(frame, -CHROME_BORDER, -CHROME_BORDER);
    DkRect bar = {inner.left, inner.top, inner.right, inner.top + CHROME_TITLE};
    DkRect footer = {inner.left, content.bottom + CHROME_PAD, inner.right, inner.bottom};
    DkRegion r = *clip;
    region_subtract(&r, content);
    chrome_fill(&r, frame, 0x000000);
    chrome_fill(&r, inner, CHROME_FACE);
    chrome_fill(&r, bar, CHROME_GREEN);
    /* A light rule above the footer. */
    chrome_fill(&r, rect_make(inner.left + 4, footer.top, inner.right - inner.left - 8, 1), 0x808080);
    chrome_fill(&r, rect_make(inner.left + 4, footer.top + 1, inner.right - inner.left - 8, 1), 0xFFFFFF);
    if (title)
    {
        chrome_text(&r, bar, title, (int)dk_wide_length(title), chrome_font(), 0xFFFFFF);
    }
    if (hint)
    {
        footer.top += 2;
        chrome_text(&r, footer, hint, (int)dk_wide_length(hint), chrome_font(), 0x000000);
    }
    dk_mark_dirty(frame);
}

/* An empty window of the same style (for opening and closing animations). */
static void chrome_draw_box(DkRect frame)
{
    DkRegion clip;
    region_set(&clip, rect_intersect(frame, rect_make(0, 0, dk.screen.width, dk.screen.height)));
    DkRect inner = rect_inflate(frame, -CHROME_BORDER, -CHROME_BORDER);
    chrome_fill(&clip, frame, 0x000000);
    chrome_fill(&clip, inner, CHROME_FACE);
    int bar = inner.bottom - inner.top > CHROME_TITLE * 2
        ? CHROME_TITLE
        : (inner.bottom - inner.top) / 2;
    chrome_fill(&clip, rect_make(inner.left, inner.top, inner.right - inner.left, bar), CHROME_GREEN);
    dk_mark_dirty(frame);
}

/* Appends ASCII to a wide buffer. */
static int chrome_append(u16 *out, int at, int capacity, const char *text)
{
    while (*text && at + 1 < capacity)
    {
        out[at++] = (u8)*text++;
    }
    out[at] = 0;
    return at;
}

/* Appends a control or menu label: '&' markers and anything after a tab removed. */
static int chrome_append_label(u16 *out, int at, int capacity, const u16 *text)
{
    for (int i = 0; text && text[i] && text[i] != '\t' && at + 1 < capacity; i++)
    {
        if (text[i] == '&' && text[i + 1])
        {
            i++;
        }
        out[at++] = text[i];
    }
    out[at] = 0;
    return at;
}
