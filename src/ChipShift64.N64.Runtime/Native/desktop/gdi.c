/* The software GDI: device contexts, brushes, pens, fonts and bitmaps, raster operations over RGBA5551
 * pixels, DIB decoding and text. A port of Win16.Desktop/DesktopGdi.cs and DesktopGdiApi.cs; window DCs
 * draw straight into the framebuffer through the window's visible region. */

/* ---------------------------------------------------------------- pixels */

static u16 gdi_pixel(u32 colorRef)
{
    u32 r = colorRef & 0xFF, g = colorRef >> 8 & 0xFF, b = colorRef >> 16 & 0xFF;
    return (u16)((r >> 3) << 11 | (g >> 3) << 6 | (b >> 3) << 1 | 1);
}

static u32 gdi_color_ref(u16 pixel)
{
    u32 r = pixel >> 11 & 31, g = pixel >> 6 & 31, b = pixel >> 1 & 31;
    r = r << 3 | r >> 2;
    g = g << 3 | g >> 2;
    b = b << 3 | b >> 2;
    return r | g << 8 | b << 16;
}

static u16 gdi_rgb(u32 r, u32 g, u32 b)
{
    return (u16)((r >> 3) << 11 | (g >> 3) << 6 | (b >> 3) << 1 | 1);
}

static int gdi_uses_source(int rop3)
{
    return ((rop3 >> 2) & 0x33) != (rop3 & 0x33);
}

static int gdi_uses_pattern(int rop3)
{
    return ((rop3 >> 4) & 0x0F) != (rop3 & 0x0F);
}

/* Any ternary raster operation, bitwise over the packed channels; the alpha bit stays set. */
static u16 gdi_rop(int rop3, u16 p, u16 s, u16 d)
{
    u32 value;
    switch (rop3)
    {
    case 0xCC:
        value = s;
        break;
    case 0xF0:
        value = p;
        break;
    case 0x00:
        value = 0;
        break;
    case 0xFF:
        value = 0xFFFF;
        break;
    case 0x88:
        value = s & d;
        break;
    case 0xEE:
        value = s | d;
        break;
    case 0x66:
        value = s ^ d;
        break;
    case 0x55:
        value = ~d;
        break;
    case 0x33:
        value = ~s;
        break;
    case 0x5A:
        value = p ^ d;
        break;
    case 0xBB:
        value = ~s | d;
        break;
    case 0x44:
        value = s & ~d;
        break;
    case 0x11:
        value = ~(s | d);
        break;
    case 0x99:
        value = ~(s ^ d);
        break;
    case 0xC0:
        value = p & s;
        break;
    case 0xFB:
        value = p | ~s | d;
        break;
    case 0xAA:
        value = d;
        break;
    case 0x22:
        value = ~s & d;
        break;
    case 0xA0:
        value = p & d;
        break;
    case 0xFA:
        value = p | d;
        break;
    default:
        value = 0;
        for (int i = 0; i < 8; i++)
        {
            if (rop3 >> i & 1)
            {
                value |= (i & 4
                              ? p
                              : ~p) &
                    (i & 2
                         ? s
                         : ~s) &
                    (i & 1
                         ? d
                         : ~d);
            }
        }
    }
    return (u16)(value | 1);
}

/* ---------------------------------------------------------------- surfaces */

/* Allocates a surface whose pixels the caller fills. */
static int gdi_surface_alloc(DkSurface *s, int width, int height)
{
    s->width = width > 0
        ? width
        : 1;
    s->height = height > 0
        ? height
        : 1;
    s->stride = s->width;
    s->pixels = n64_heap_alloc((u32)(s->width * s->height) * 2, 0);
    if (!s->pixels)
    {
        hal_log_hex("desktop: out of memory; surface pixels", (u32)(s->width * s->height) * 2);
        return 0;
    }
    return 1;
}

static int gdi_surface_init(DkSurface *s, int width, int height, u16 fill)
{
    if (!gdi_surface_alloc(s, width, height))
    {
        return 0;
    }
    hal_fill16(s->pixels, fill, (u32)(s->width * s->height));
    return 1;
}

static DkRect gdi_bounds(const DkSurface *s)
{
    return rect_make(0, 0, s->width, s->height);
}

static void gdi_surface_fill(DkSurface *s, DkRect r, u16 pixel)
{
    r = rect_intersect(r, gdi_bounds(s));
    for (int y = r.top; y < r.bottom && r.left < r.right; y++)
    {
        hal_fill16(s->pixels + y * s->stride + r.left, pixel, (u32)(r.right - r.left));
    }
    if (s == &dk.screen)
    {
        dk_mark_dirty(r);
    }
}

static void gdi_screen_fill(DkRect r, u32 colorRef)
{
    gdi_surface_fill(&dk.screen, r, gdi_pixel(colorRef));
}

/* ---------------------------------------------------------------- objects */

static DkBrush *gdi_new_brush(u8 kind, u32 color, int hollow, int stock)
{
    DkBrush *b = dk_alloc(sizeof(DkBrush));
    if (!b)
    {
        return 0;
    }
    b->color = color & 0xFFFFFF;
    b->hollow = hollow;
    if (!dk_new_handle(&b->o, kind))
    {
        dk_free(b);
        return 0;
    }
    b->o.stock = (u8)stock;
    return b;
}

static u8 gdi_face_logfont(u8 *data, const char *face, int height, int weight, u8 pitch)
{
    hal_memset(data, 0, 92);
    ui_put32(data, (u32)height);
    ui_put32(data + 16, (u32)weight);
    data[27] = pitch;
    for (u32 i = 0; face[i] && i < 31; i++)
    {
        ui_put16(data + 28 + i * 2, (u8)face[i]);
    }
    return 1;
}

static DkFont *gdi_stock_font(const char *face, int height, int weight, u8 pitch)
{
    u8 data[92];
    gdi_face_logfont(data, face, height, weight, pitch);
    DkFont *f = gdi_create_font(data);
    if (f)
    {
        f->o.stock = 1;
    }
    return f;
}

static void gdi_init(void)
{
    dk.stock[0] = gdi_new_brush(DK_BRUSH, 0xFFFFFF, 0, 1)->o.handle;
    dk.stock[1] = gdi_new_brush(DK_BRUSH, 0xC0C0C0, 0, 1)->o.handle;
    dk.stock[2] = gdi_new_brush(DK_BRUSH, 0x808080, 0, 1)->o.handle;
    dk.stock[3] = gdi_new_brush(DK_BRUSH, 0x404040, 0, 1)->o.handle;
    dk.stock[4] = gdi_new_brush(DK_BRUSH, 0x000000, 0, 1)->o.handle;
    dk.stock[5] = gdi_new_brush(DK_BRUSH, 0, 1, 1)->o.handle;
    dk.stock[6] = gdi_new_brush(DK_PEN, 0xFFFFFF, 0, 1)->o.handle;
    dk.stock[7] = gdi_new_brush(DK_PEN, 0x000000, 0, 1)->o.handle;
    dk.stock[8] = gdi_new_brush(DK_PEN, 0, 1, 1)->o.handle;
    dk.stock[10] = gdi_stock_font("Terminal", 12, 400, 1)->o.handle;
    dk.stock[11] = gdi_stock_font("Courier", 13, 400, 1)->o.handle;
    dk.stock[12] = gdi_stock_font("MS Sans Serif", -11, 400, 0)->o.handle;
    dk.stock[13] = gdi_stock_font("System", 16, 700, 0)->o.handle;
    dk.stock[14] = dk.stock[13];
    DkObject *palette = dk_alloc(sizeof(DkObject));
    dk.stock[15] = dk_new_handle(palette, DK_PALETTE);
    palette->stock = 1;
    dk.stock[16] = gdi_stock_font("Fixedsys", 15, 400, 1)->o.handle;
    dk.stock[17] = dk.stock[12];
    DkBitmap *b = dk_alloc(sizeof(DkBitmap));
    gdi_surface_init(&b->surface, 1, 1, gdi_pixel(0));
    b->bitsPerPixel = 1;
    dk_new_handle(&b->o, DK_BITMAP);
    b->o.stock = 1;
    dk.defaultBitmap = b;
}

static DkFont *gdi_font(iptr handle)
{
    return (DkFont *)dk_object(handle, DK_FONT);
}

static DkFont *gdi_dialog_font(void)
{
    return gdi_font(dk.stock[12]);
}

static DkFont *gdi_system_font(void)
{
    return gdi_font(dk.stock[13]);
}

static iptr gdi_system_brush(int index)
{
    if (index < 0 || index >= 32)
    {
        return 0;
    }
    if (!dk.systemBrushes[index])
    {
        DkBrush *b = gdi_new_brush(DK_BRUSH, dk_system_color(index), 0, 1);
        dk.systemBrushes[index] = b
            ? b->o.handle
            : 0;
    }
    return dk.systemBrushes[index];
}

/* A brush handle, accepting COLOR_* + 1 values as Win32 does for classes and FillRect. */
static DkBrush *gdi_brush(iptr handle)
{
    if (handle > 0 && handle <= 32)
    {
        return (DkBrush *)dk_object(gdi_system_brush((int)handle - 1), DK_BRUSH);
    }
    return (DkBrush *)dk_object(handle, DK_BRUSH);
}

/* ---------------------------------------------------------------- device contexts */

static DkDc *gdi_new_dc(int kind, DkWindow *window)
{
    DkDc *dc = dk_alloc(sizeof(DkDc));
    if (!dc)
    {
        return 0;
    }
    dc->kind = kind;
    dc->window = window;
    dc->brush = (DkBrush *)dk_object(dk.stock[0], DK_BRUSH);
    dc->pen = (DkPen *)dk_object(dk.stock[7], DK_PEN);
    dc->font = gdi_system_font();
    dc->bitmap = kind == DK_DC_MEMORY
        ? dk.defaultBitmap
        : 0;
    dc->bkColor = 0xFFFFFF;
    dc->bkMode = 2;
    if (!dk_new_handle(&dc->o, DK_DC))
    {
        dk_free(dc);
        return 0;
    }
    return dc;
}

static iptr gdi_get_dc(DkWindow *window)
{
    if (!window)
    {
        DkDc *screen = gdi_new_dc(DK_DC_SCREEN, 0);
        return screen
            ? screen->o.handle
            : 0;
    }
    if (window->cls->style & 0x20)
    {
        /* CS_OWNDC: one DC for the window's lifetime. */
        u32 slots = sizeof(dk.ownDcs) / sizeof(dk.ownDcs[0]);
        for (u32 i = 0; i < slots; i++)
        {
            if (dk.ownDcWindows[i] == window)
            {
                dk.ownDcs[i]->hasPaintClip = 0;
                return dk.ownDcs[i]->o.handle;
            }
        }
        for (u32 i = 0; i < slots; i++)
        {
            if (!dk.ownDcWindows[i])
            {
                DkDc *own = gdi_new_dc(DK_DC_WINDOW, window);
                if (!own)
                {
                    return 0;
                }
                dk.ownDcs[i] = own;
                dk.ownDcWindows[i] = window;
                return own->o.handle;
            }
        }
    }
    DkDc *dc = gdi_new_dc(DK_DC_WINDOW, window);
    return dc
        ? dc->o.handle
        : 0;
}

static void gdi_delete_dc_object(DkDc *dc)
{
    dk_free_handle(dc->o.handle);
    dk_free(dc);
}

static int gdi_release_dc(iptr handle)
{
    DkDc *dc = (DkDc *)dk_object(handle, DK_DC);
    if (!dc || dc->kind == DK_DC_MEMORY)
    {
        return 0;
    }
    u32 slots = sizeof(dk.ownDcs) / sizeof(dk.ownDcs[0]);
    for (u32 i = 0; i < slots; i++)
    {
        if (dk.ownDcs[i] == dc && dk.ownDcWindows[i])
        {
            dc->hasPaintClip = 0;
            return 1;
        }
    }
    gdi_delete_dc_object(dc);
    return 1;
}

/* A destroyed window's DCs stop drawing; its own DC goes with it. */
static void gdi_forget_window(DkWindow *w)
{
    u32 slots = sizeof(dk.ownDcs) / sizeof(dk.ownDcs[0]);
    for (u32 i = 0; i < slots; i++)
    {
        if (dk.ownDcWindows[i] == w)
        {
            gdi_delete_dc_object(dk.ownDcs[i]);
            dk.ownDcs[i] = 0;
            dk.ownDcWindows[i] = 0;
        }
    }
    for (u32 i = 0; i < DK_HANDLES; i++)
    {
        DkObject *o = dk.handles[i];
        if (o && o->kind == DK_DC && ((DkDc *)o)->window == w)
        {
            ((DkDc *)o)->window = 0;
        }
    }
}

/* Resolves a DC to a surface, a clip region in surface coordinates and the logical-to-surface offset. */
static int gdi_target(DkDc *dc, DkSurface **surface, DkRegion *clip, int *ox, int *oy)
{
    *ox = *oy = 0;
    if (dc->kind == DK_DC_MEMORY)
    {
        *surface = &dc->bitmap->surface;
        region_set(clip, gdi_bounds(*surface));
    }
    else if (dc->kind == DK_DC_WINDOW)
    {
        DkWindow *w = dc->window;
        if (!w || w->destroyed)
        {
            return 0;
        }
        *surface = &dk.screen;
        dk_visible_region(w, !!(w->style & WS_CLIPCHILDREN), clip);
        if (dc->hasPaintClip)
        {
            region_intersect(clip, &dc->paintClip);
        }
        dk_screen_origin(w, ox, oy);
    }
    else
    {
        return 0;
    }
    if (dc->hasClipRect)
    {
        region_intersect_rect(clip, rect_offset(dc->clipRect, *ox, *oy));
    }
    return clip->count != 0;
}

static iptr gdi_begin_paint(DkWindow *w, u8 *paint)
{
    DkRegion region = w->update;
    int erase = w->erase;
    w->update.count = 0;
    w->erase = 0;
    iptr handle = gdi_get_dc(w);
    DkDc *dc = (DkDc *)dk_object(handle, DK_DC);
    if (!dc)
    {
        return 0;
    }
    int ox, oy;
    dk_screen_origin(w, &ox, &oy);
    DkRegion screen = region;
    region_offset(&screen, ox, oy);
    dc->paintClip = screen;
    dc->hasPaintClip = 1;
    int erased = 0;
    if (erase)
    {
        erased = dk_send(w, WM_ERASEBKGND, handle, 0) != 0;
    }
    if (paint)
    {
        hal_memset(paint, 0, 64);
        *(iptr *)paint = handle;
        ui_put32(paint + 8, erase && !erased);
        DkRect bounds = region_bounds(&region);
        ui_put32(paint + 12, (u32)bounds.left);
        ui_put32(paint + 16, (u32)bounds.top);
        ui_put32(paint + 20, (u32)bounds.right);
        ui_put32(paint + 24, (u32)bounds.bottom);
    }
    return handle;
}

/* ---------------------------------------------------------------- object API */

static iptr gdi_select_object(iptr hdc, iptr handle)
{
    DkDc *dc = (DkDc *)dk_object(hdc, DK_DC);
    DkObject *o = dk_object(handle, DK_FREE);
    if (!dc || !o)
    {
        return 0;
    }
    iptr old = 0;
    switch (o->kind)
    {
    case DK_BRUSH:
        old = dc->brush->o.handle;
        dc->brush = (DkBrush *)o;
        return old;
    case DK_PEN:
        old = dc->pen->o.handle;
        dc->pen = (DkPen *)o;
        return old;
    case DK_FONT:
        old = dc->font->o.handle;
        dc->font = (DkFont *)o;
        return old;
    case DK_BITMAP:
        if (dc->kind != DK_DC_MEMORY)
        {
            return 0;
        }
        old = dc->bitmap->o.handle;
        dc->bitmap = (DkBitmap *)o;
        return old;
    case DK_PALETTE:
        return dk.stock[15];
    default:
        return 0;
    }
}

/* A deleted object still selected into a DC is swapped for the stock default there, so the DC never
 * points at freed memory. */
static void gdi_unselect(DkObject *o)
{
    for (u32 i = 0; i < DK_HANDLES; i++)
    {
        DkDc *dc = (DkDc *)dk.handles[i];
        if (!dc || dc->o.kind != DK_DC)
        {
            continue;
        }
        if ((DkObject *)dc->brush == o)
        {
            dc->brush = (DkBrush *)dk_object(dk.stock[0], DK_BRUSH);
        }
        if ((DkObject *)dc->pen == o)
        {
            dc->pen = (DkPen *)dk_object(dk.stock[7], DK_PEN);
        }
        if ((DkObject *)dc->font == o)
        {
            dc->font = gdi_system_font();
        }
        if ((DkObject *)dc->bitmap == o)
        {
            dc->bitmap = dk.defaultBitmap;
        }
    }
}

static int gdi_delete_object(iptr handle)
{
    DkObject *o = dk_object(handle, DK_FREE);
    if (!o || o->kind < DK_BITMAP || o->kind > DK_PALETTE)
    {
        return 0;
    }
    if (o->stock)
    {
        return 1;
    }
    gdi_unselect(o);
    dk_free_handle(handle);
    if (o->kind == DK_BITMAP)
    {
        dk_free(((DkBitmap *)o)->surface.pixels);
    }
    dk_free(o);
    return 1;
}

static int gdi_delete_dc(iptr handle)
{
    DkDc *dc = (DkDc *)dk_object(handle, DK_DC);
    if (!dc)
    {
        return 0;
    }
    if (dc->kind != DK_DC_MEMORY)
    {
        return gdi_release_dc(handle);
    }
    gdi_delete_dc_object(dc);
    return 1;
}

static int gdi_object_type(iptr handle)
{
    DkObject *o = dk_object(handle, DK_FREE);
    if (!o)
    {
        return 0;
    }
    switch (o->kind)
    {
    case DK_PEN:
        return 1;
    case DK_BRUSH:
        return 2;
    case DK_DC:
        return ((DkDc *)o)->kind == DK_DC_MEMORY
            ? 10
            : 3;
    case DK_PALETTE:
        return 5;
    case DK_FONT:
        return 6;
    case DK_BITMAP:
        return 7;
    default:
        return 0;
    }
}

static int gdi_get_object(iptr handle, int size, u8 *buffer)
{
    DkObject *o = dk_object(handle, DK_FREE);
    u8 data[92];
    int length = 0;
    hal_memset(data, 0, sizeof(data));
    if (!o)
    {
        return 0;
    }
    if (o->kind == DK_BITMAP)
    {
        DkBitmap *b = (DkBitmap *)o;
        length = 32;
        ui_put32(data + 4, (u32)b->surface.width);
        ui_put32(data + 8, (u32)b->surface.height);
        ui_put32(data + 12, (u32)((b->surface.width * b->bitsPerPixel + 15) / 16 * 2));
        ui_put16(data + 16, 1);
        ui_put16(data + 18, (u16)b->bitsPerPixel);
    }
    else if (o->kind == DK_FONT)
    {
        length = 92;
        hal_memcpy(data, ((DkFont *)o)->logFont, 92);
    }
    else if (o->kind == DK_BRUSH || o->kind == DK_PEN)
    {
        DkBrush *b = (DkBrush *)o;
        length = 16;
        if (o->kind == DK_BRUSH)
        {
            ui_put32(data, b->hollow
                               ? 1
                               : 0);
            ui_put32(data + 4, b->color);
        }
        else
        {
            ui_put32(data, b->hollow
                               ? 5
                               : 0);
            ui_put32(data + 4, 1);
            ui_put32(data + 12, b->color);
        }
    }
    else
    {
        return 0;
    }
    if (!buffer)
    {
        return length;
    }
    int n = size < length
        ? size
        : length;
    hal_memcpy(buffer, data, (u32)(n > 0
                                       ? n
                                       : 0));
    return n;
}

/* ---------------------------------------------------------------- DIBs */

static const u32 gdi_vga_palette[16] = {0x000000, 0x000080, 0x008000, 0x008080, 0x800000, 0x800080,
                                        0x808000, 0xC0C0C0, 0x808080, 0x0000FF, 0x00FF00, 0x00FFFF,
                                        0xFF0000, 0xFF00FF, 0xFFFF00, 0xFFFFFF};

typedef struct
{
    int size, width, height, depth, topDown, colors;
    u32 compression, imageBytes;
    u16 palette[256];
} GdiDib;

/* Reads a BITMAPINFOHEADER or BITMAPCOREHEADER and its color table (little-endian, as in the file). */
static int gdi_dib_header(const u8 *info, int usage, GdiDib *d)
{
    d->size = (int)ui_get32(info);
    d->compression = 0;
    d->imageBytes = 0;
    u32 used = 0;
    if (d->size == 12)
    {
        d->width = ui_get16(info + 4);
        d->height = (short)ui_get16(info + 6);
        d->depth = ui_get16(info + 10);
    }
    else
    {
        d->width = (int)ui_get32(info + 4);
        d->height = (int)ui_get32(info + 8);
        d->depth = ui_get16(info + 14);
        d->compression = ui_get32(info + 16);
        d->imageBytes = ui_get32(info + 20);
        used = ui_get32(info + 32);
    }
    int depthOk = d->depth == 1 || d->depth == 4 || d->depth == 8 || d->depth == 16 || d->depth == 24 ||
        d->depth == 32;
    int compressionOk = d->compression == 0 || d->compression == 3 || (d->compression == 1 && d->depth == 8) ||
        (d->compression == 2 && d->depth == 4);
    if (d->width <= 0 || !d->height || !depthOk || !compressionOk)
    {
        hal_log("desktop: unsupported DIB\n");
        return 0;
    }
    d->topDown = d->height < 0;
    if (d->height < 0)
    {
        d->height = -d->height;
    }
    d->colors = d->depth <= 8
        ? (int)(used
                    ? used
                    : 1u << d->depth)
        : 0;
    if (d->colors > 256)
    {
        d->colors = 256;
    }
    int at = d->size + (d->compression == 3
                            ? 12
                            : 0);
    for (int i = 0; i < d->colors; i++)
    {
        if (usage == 1)
        {
            d->palette[i] = gdi_pixel(gdi_vga_palette[ui_get16(info + at + i * 2) & 15]);
        }
        else if (d->size == 12)
        {
            const u8 *c = info + at + i * 3;
            d->palette[i] = gdi_rgb(c[2], c[1], c[0]);
        }
        else
        {
            const u8 *c = info + at + i * 4;
            d->palette[i] = gdi_rgb(c[2], c[1], c[0]);
        }
    }
    if (!d->colors)
    {
        d->palette[0] = gdi_pixel(0);
    }
    return 1;
}

/* The palette as a lookup table, out-of-range indices resolved once: 1-bit images fall back to entry 0,
 * deeper ones to the last entry. */
static void gdi_dib_lut(const GdiDib *d, u16 *lut)
{
    int entries = 1 << (d->depth <= 8
                            ? d->depth
                            : 8);
    u16 fallback = d->depth == 1 || d->colors <= 0
        ? d->palette[0]
        : d->palette[d->colors - 1];
    for (int i = 0; i < entries; i++)
    {
        lut[i] = i < d->colors
            ? d->palette[i]
            : fallback;
    }
}

static void gdi_dib_rle(DkSurface *s, const GdiDib *d, const u8 *data, u32 length)
{
    u16 lut[256];
    gdi_dib_lut(d, lut);
    int four = d->compression == 2, x = 0, row = 0;
    int width = d->width < s->width
        ? d->width
        : s->width;
    u32 at = 0;
    while (at + 1 < length)
    {
        int count = data[at], value = data[at + 1];
        at += 2;
        int y = d->topDown
            ? row
            : d->height - 1 - row;
        u16 *out = row < d->height && y >= 0 && y < s->height
            ? s->pixels + y * s->stride
            : 0;
        if (count)
        {
            /* Encoded run: count pixels alternating between the two nibbles (or one byte value). */
            u16 a = lut[four
                            ? value >> 4
                            : value],
                b = lut[four
                            ? value & 15
                            : value];
            int end = x + count;
            if (out)
            {
                for (int i = x; i < end && i < width; i++)
                {
                    out[i] = ((i - x) & 1)
                        ? b
                        : a;
                }
            }
            x = end;
            continue;
        }
        if (value == 0)
        {
            x = 0;
            row++;
        }
        else if (value == 1)
        {
            return;
        }
        else if (value == 2)
        {
            if (at + 1 >= length)
            {
                return;
            }
            x += data[at];
            row += data[at + 1];
            at += 2;
        }
        else
        {
            /* Absolute run of value pixels, padded to a whole number of words. */
            int bytes = four
                ? (value + 1) / 2
                : value;
            for (int i = 0; i < value && at + (u32)(four
                                                        ? i / 2
                                                        : i) <
                     length;
                 i++, x++)
            {
                if (out && x < width)
                {
                    u8 v = data[at + (four
                                          ? i / 2
                                          : i)];
                    out[x] = lut[four
                                     ? (i & 1
                                            ? v & 15
                                            : v >> 4)
                                     : v];
                }
            }
            at += (u32)((bytes + 1) & ~1);
        }
    }
}

/* Decodes scan lines [start, start + lines) of a packed DIB into s (top-down, s sized width × height). */
static void gdi_dib_decode(DkSurface *s, const GdiDib *d, const u8 *bits, int start, int lines)
{
    if (d->compression == 1 || d->compression == 2)
    {
        hal_fill16(s->pixels, d->palette[0], (u32)(s->width * s->height));
        gdi_dib_rle(s, d, bits, d->imageBytes);
        return;
    }
    int stride = (d->width * d->depth + 31) / 32 * 4;
    if (lines < 0 || lines > d->height - start)
    {
        lines = d->height - start;
    }
    u16 lut[256];
    if (d->depth <= 8)
    {
        gdi_dib_lut(d, lut);
    }
    int width = d->width < s->width
        ? d->width
        : s->width;
    for (int line = 0; line < lines; line++)
    {
        int dibRow = start + line;
        int y = d->topDown
            ? dibRow
            : d->height - 1 - dibRow;
        if (y < 0 || y >= s->height)
        {
            continue;
        }
        const u8 *row = bits + line * stride;
        u16 *out = s->pixels + y * s->stride;
        int x = 0;
        switch (d->depth)
        {
        case 1:
            for (; x + 8 <= width; x += 8)
            {
                u8 b = row[x >> 3];
                out[x] = lut[b >> 7];
                out[x + 1] = lut[b >> 6 & 1];
                out[x + 2] = lut[b >> 5 & 1];
                out[x + 3] = lut[b >> 4 & 1];
                out[x + 4] = lut[b >> 3 & 1];
                out[x + 5] = lut[b >> 2 & 1];
                out[x + 6] = lut[b >> 1 & 1];
                out[x + 7] = lut[b & 1];
            }
            for (; x < width; x++)
            {
                out[x] = lut[(row[x >> 3] >> (7 - (x & 7))) & 1];
            }
            break;
        case 4:
            for (; x + 2 <= width; x += 2)
            {
                u8 b = row[x >> 1];
                out[x] = lut[b >> 4];
                out[x + 1] = lut[b & 15];
            }
            if (x < width)
            {
                out[x] = lut[row[x >> 1] >> 4];
            }
            break;
        case 8:
            for (; x < width; x++)
            {
                out[x] = lut[row[x]];
            }
            break;
        case 16:
            for (; x < width; x++)
            {
                u16 v = ui_get16(row + x * 2);
                out[x] = (u16)((v >> 10 & 31) << 11 | (v >> 5 & 31) << 6 | (v & 31) << 1 | 1);
            }
            break;
        case 24:
            for (; x < width; x++)
            {
                out[x] = gdi_rgb(row[x * 3 + 2], row[x * 3 + 1], row[x * 3]);
            }
            break;
        default:
            for (; x < width; x++)
            {
                out[x] = gdi_rgb(row[x * 4 + 2], row[x * 4 + 1], row[x * 4]);
            }
            break;
        }
    }
}

static iptr gdi_create_dib_bitmap(const u8 *header, u32 init, const u8 *bits, const u8 *info, u32 usage)
{
    GdiDib d;
    if (!gdi_dib_header(info
                            ? info
                            : header,
                        (int)usage, &d))
    {
        return 0;
    }
    DkBitmap *b = dk_alloc(sizeof(DkBitmap));
    if (!b)
    {
        return 0;
    }
    int decode = (init & 4) && bits && info;
    if (decode && d.width > 0 && d.height > 0)
    {
        /* Every pixel comes from the bits (or, for RLE, the decoder's background fill). */
        if (!gdi_surface_alloc(&b->surface, d.width, d.height))
        {
            dk_free(b);
            return 0;
        }
    }
    else if (!gdi_surface_init(&b->surface, d.width, d.height, gdi_pixel(0)))
    {
        dk_free(b);
        return 0;
    }
    b->bitsPerPixel = 32;
    if (decode)
    {
        gdi_dib_decode(&b->surface, &d, bits, 0, -1);
    }
    if (!dk_new_handle(&b->o, DK_BITMAP))
    {
        dk_free(b->surface.pixels);
        dk_free(b);
        return 0;
    }
    return b->o.handle;
}

/* ---------------------------------------------------------------- raster operations */

/* Applies rop3 over dest rectangle r (surface coordinates) inside clip, the source pixel for (x, y)
 * being (x + sx, y + sy) in src. Pixels whose source falls outside src are left alone. */
static void gdi_blit(DkSurface *dest, const DkRegion *clip, DkRect r, int rop3, u16 pattern, const DkSurface *src,
                     int sx, int sy)
{
    r = rect_intersect(r, gdi_bounds(dest));
    if (src)
    {
        r = rect_intersect(r, rect_offset(gdi_bounds(src), -sx, -sy));
    }
    for (u32 c = 0; c < clip->count; c++)
    {
        DkRect a = rect_intersect(clip->r[c], r);
        if (rect_empty(a))
        {
            continue;
        }
        int width = a.right - a.left;
        for (int y = a.top; y < a.bottom; y++)
        {
            u16 *d = dest->pixels + y * dest->stride + a.left;
            const u16 *s = src
                ? src->pixels + (y + sy) * src->stride + a.left + sx
                : 0;
            switch (rop3)
            {
            case 0xCC:
                hal_memcpy(d, s, (u32)width * 2);
                break;
            case 0x88:
                for (int x = 0; x < width; x++)
                {
                    d[x] &= s[x];
                }
                break;
            case 0xEE:
                for (int x = 0; x < width; x++)
                {
                    d[x] |= s[x];
                }
                break;
            case 0x66:
                for (int x = 0; x < width; x++)
                {
                    d[x] = (u16)((d[x] ^ s[x]) | 1);
                }
                break;
            case 0xF0:
                for (int x = 0; x < width; x++)
                {
                    d[x] = pattern;
                }
                break;
            default:
                for (int x = 0; x < width; x++)
                {
                    d[x] = gdi_rop(rop3, pattern, s
                                                      ? s[x]
                                                      : 0,
                                   d[x]);
                }
            }
        }
        if (dest == &dk.screen)
        {
            dk_mark_dirty(a);
        }
    }
}

/* Nearest-neighbour stretch: destination pixel centers sample the source rectangle. */
static void gdi_stretch(DkSurface *dest, const DkRegion *clip, int dx0, int dy0, int w, int h, int rop3, u16 pattern,
                        const DkSurface *src, int sx0, int sy0, int sw, int sh)
{
    DkRect area = {w < 0
                       ? dx0 + w
                       : dx0,
                   h < 0
                       ? dy0 + h
                       : dy0,
                   w < 0
                       ? dx0
                       : dx0 + w,
                   h < 0
                       ? dy0
                       : dy0 + h};
    area = rect_intersect(area, gdi_bounds(dest));
    for (u32 c = 0; c < clip->count; c++)
    {
        DkRect a = rect_intersect(clip->r[c], area);
        for (int y = a.top; y < a.bottom; y++)
        {
            long long fy = ((long long)(y - dy0) * 2 + 1) * sh;
            int my = sy0 + (int)(fy >= 0
                                     ? fy / (2 * h)
                                     : -((-fy + 2 * h - 1) / (2 * h)));
            if ((sh < 0) != (h < 0))
            {
                my -= 1;
            }
            if (my < 0 || my >= src->height)
            {
                continue;
            }
            u16 *d = dest->pixels + y * dest->stride;
            const u16 *srow = src->pixels + my * src->stride;
            for (int x = a.left; x < a.right; x++)
            {
                long long fx = ((long long)(x - dx0) * 2 + 1) * sw;
                int mx = sx0 + (int)(fx >= 0
                                         ? fx / (2 * w)
                                         : -((-fx + 2 * w - 1) / (2 * w)));
                if ((sw < 0) != (w < 0))
                {
                    mx -= 1;
                }
                if (mx < 0 || mx >= src->width)
                {
                    continue;
                }
                d[x] = rop3 == 0xCC
                    ? srow[mx]
                    : gdi_rop(rop3, pattern, srow[mx], d[x]);
            }
        }
        if (dest == &dk.screen)
        {
            dk_mark_dirty(a);
        }
    }
}

static DkRect gdi_normalize(int x, int y, int w, int h)
{
    DkRect r = {w < 0
                    ? x + w
                    : x,
                h < 0
                    ? y + h
                    : y,
                w < 0
                    ? x
                    : x + w,
                h < 0
                    ? y
                    : y + h};
    return r;
}

static int gdi_pat_blt(iptr hdc, int x, int y, int w, int h, u32 rop)
{
    DkDc *dc = (DkDc *)dk_object(hdc, DK_DC);
    if (!dc)
    {
        return 0;
    }
    int rop3 = (int)(rop >> 16 & 0xFF), ox, oy;
    DkSurface *surface;
    DkRegion clip;
    if (!gdi_target(dc, &surface, &clip, &ox, &oy))
    {
        return 1;
    }
    if (gdi_uses_pattern(rop3) && dc->brush->hollow)
    {
        return 1;
    }
    gdi_blit(surface, &clip, rect_offset(gdi_normalize(x, y, w, h), ox, oy), rop3, gdi_pixel(dc->brush->color), 0, 0,
             0);
    return 1;
}

static int gdi_stretch_blt(iptr hdc, int x, int y, int w, int h, iptr source, int sx, int sy, int sw, int sh, u32 rop)
{
    DkDc *dc = (DkDc *)dk_object(hdc, DK_DC);
    if (!dc)
    {
        return 0;
    }
    int rop3 = (int)(rop >> 16 & 0xFF);
    if (!gdi_uses_source(rop3))
    {
        return gdi_pat_blt(hdc, x, y, w, h, rop);
    }
    DkDc *src = (DkDc *)dk_object(source, DK_DC);
    if (!src || !w || !h || !sw || !sh)
    {
        return 0;
    }
    DkSurface *surface, *sourceSurface;
    DkRegion clip, sourceClip;
    int ox, oy, sox, soy;
    if (!gdi_target(dc, &surface, &clip, &ox, &oy) || !gdi_target(src, &sourceSurface, &sourceClip, &sox, &soy))
    {
        return 1;
    }
    u16 pattern = gdi_uses_pattern(rop3)
        ? gdi_pixel(dc->brush->color)
        : 0;
    DkSurface copy = {0, 0, 0, 0};
    const DkSurface *input = sourceSurface;
    if (sourceSurface == surface)
    {
        /* Screen to screen: read from a snapshot so overlapping areas copy correctly. */
        DkRect needed = rect_intersect(rect_offset(gdi_normalize(sx, sy, sw, sh), sox, soy), gdi_bounds(sourceSurface));
        if (rect_empty(needed) ||
            !gdi_surface_alloc(&copy, needed.right - needed.left, needed.bottom - needed.top))
        {
            return 1;
        }
        for (int row = needed.top; row < needed.bottom; row++)
        {
            hal_memcpy(copy.pixels + (row - needed.top) * copy.stride,
                       sourceSurface->pixels + row * sourceSurface->stride + needed.left,
                       (u32)(needed.right - needed.left) * 2);
        }
        input = &copy;
        sox -= needed.left;
        soy -= needed.top;
    }
    if (w == sw && h == sh && w > 0 && h > 0)
    {
        DkRect area = rect_offset(rect_make(x, y, w, h), ox, oy);
        gdi_blit(surface, &clip, area, rop3, pattern, input, sx + sox - (x + ox), sy + soy - (y + oy));
    }
    else
    {
        gdi_stretch(surface, &clip, x + ox, y + oy, w, h, rop3, pattern, input, sx + sox, sy + soy, sw, sh);
    }
    dk_free(copy.pixels);
    return 1;
}

static int gdi_set_dib_bits(iptr hdc, int x, int y, int w, int h, int sx, int sy, int start, int lines, const u8 *bits,
                            const u8 *info, int usage)
{
    DkDc *dc = (DkDc *)dk_object(hdc, DK_DC);
    GdiDib d;
    if (!dc || !info || !bits || !gdi_dib_header(info, usage, &d))
    {
        return 0;
    }
    DkSurface *surface;
    DkRegion clip;
    int ox, oy;
    if (!gdi_target(dc, &surface, &clip, &ox, &oy))
    {
        return lines;
    }
    DkSurface source;
    if (!gdi_surface_init(&source, d.width, d.height, gdi_pixel(0)))
    {
        return 0;
    }
    gdi_dib_decode(&source, &d, bits, start, lines);
    /* The source origin is the lower-left corner for bottom-up DIBs. */
    int top = d.topDown
        ? sy
        : d.height - sy - h;
    int dx0 = x + ox, dy0 = y + oy;
    gdi_blit(surface, &clip, rect_make(dx0, dy0, w, h), 0xCC, 0, &source, sx - dx0, top - dy0);
    dk_free(source.pixels);
    return lines;
}

static void gdi_fill_brush(iptr hdc, DkRect rect, const DkBrush *brush)
{
    DkDc *dc = (DkDc *)dk_object(hdc, DK_DC);
    DkSurface *surface;
    DkRegion clip;
    int ox, oy;
    if (!dc || !brush || brush->hollow || !gdi_target(dc, &surface, &clip, &ox, &oy))
    {
        return;
    }
    u16 pixel = gdi_pixel(brush->color);
    for (u32 c = 0; c < clip.count; c++)
    {
        gdi_surface_fill(surface, rect_intersect(clip.r[c], rect_offset(rect, ox, oy)), pixel);
    }
}

static void gdi_fill_rect(iptr hdc, DkRect rect, u32 colorRef)
{
    DkBrush brush;
    brush.color = colorRef;
    brush.hollow = 0;
    gdi_fill_brush(hdc, rect, &brush);
}

static void gdi_frame_rect(iptr hdc, DkRect r, u32 colorRef)
{
    if (rect_empty(r))
    {
        return;
    }
    DkRect top = {r.left, r.top, r.right, r.top + 1}, bottom = {r.left, r.bottom - 1, r.right, r.bottom},
           left = {r.left, r.top, r.left + 1, r.bottom}, right = {r.right - 1, r.top, r.right, r.bottom};
    gdi_fill_rect(hdc, top, colorRef);
    gdi_fill_rect(hdc, bottom, colorRef);
    gdi_fill_rect(hdc, left, colorRef);
    gdi_fill_rect(hdc, right, colorRef);
}

static void gdi_erase(DkWindow *w, iptr hdc, iptr brushHandle)
{
    DkBrush *brush = gdi_brush(brushHandle);
    if (brush && !brush->hollow)
    {
        gdi_fill_brush(hdc, dk_client(w), brush);
    }
}

/* Inverts every other pixel of a rectangle's outline, as DrawFocusRect does. */
static void gdi_focus_rect(iptr hdc, DkRect r)
{
    DkDc *dc = (DkDc *)dk_object(hdc, DK_DC);
    DkSurface *surface;
    DkRegion clip;
    int ox, oy;
    if (!dc || !gdi_target(dc, &surface, &clip, &ox, &oy))
    {
        return;
    }
    r = rect_offset(r, ox, oy);
    for (int i = 0; i < 2; i++)
    {
        int y = i
            ? r.bottom - 1
            : r.top;
        for (int x = r.left; x < r.right; x++)
        {
            for (u32 c = 0; c < clip.count; c++)
            {
                if (!((x + y) & 1) && rect_contains(clip.r[c], x, y) && rect_contains(gdi_bounds(surface), x, y))
                {
                    surface->pixels[y * surface->stride + x] ^= 0xFFFE;
                    break;
                }
            }
        }
        int x = i
            ? r.right - 1
            : r.left;
        for (int y2 = r.top + 1; y2 < r.bottom - 1; y2++)
        {
            for (u32 c = 0; c < clip.count; c++)
            {
                if (!((x + y2) & 1) && rect_contains(clip.r[c], x, y2) && rect_contains(gdi_bounds(surface), x, y2))
                {
                    surface->pixels[y2 * surface->stride + x] ^= 0xFFFE;
                    break;
                }
            }
        }
    }
    if (surface == &dk.screen)
    {
        dk_mark_dirty(r);
    }
}

/* Bresenham, excluding the end point like GDI. */
static void gdi_line(iptr hdc, int x0, int y0, int x1, int y1, u32 colorRef)
{
    DkDc *dc = (DkDc *)dk_object(hdc, DK_DC);
    DkSurface *surface;
    DkRegion clip;
    int ox, oy;
    if (!dc || !gdi_target(dc, &surface, &clip, &ox, &oy))
    {
        return;
    }
    u16 pixel = gdi_pixel(colorRef);
    int dx = x1 > x0
        ? x1 - x0
        : x0 - x1;
    int dy = -(y1 > y0
                   ? y1 - y0
                   : y0 - y1);
    int stepX = x0 < x1
        ? 1
        : -1,
        stepY = y0 < y1
        ? 1
        : -1,
        error = dx + dy, x = x0, y = y0;
    while (x != x1 || y != y1)
    {
        int px = x + ox, py = y + oy;
        for (u32 c = 0; c < clip.count; c++)
        {
            if (rect_contains(clip.r[c], px, py) && rect_contains(gdi_bounds(surface), px, py))
            {
                surface->pixels[py * surface->stride + px] = pixel;
                if (surface == &dk.screen)
                {
                    dk_mark_dirty(rect_make(px, py, 1, 1));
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
}

/* ---------------------------------------------------------------- text */

#define DT_CENTER 0x1u
#define DT_RIGHT 0x2u
#define DT_VCENTER 0x4u
#define DT_BOTTOM 0x8u
#define DT_WORDBREAK 0x10u
#define DT_SINGLELINE 0x20u
#define DT_EXPANDTABS 0x40u
#define DT_NOCLIP 0x100u
#define DT_CALCRECT 0x400u
#define DT_NOPREFIX 0x800u

/* Splits DrawText input into display lines: paragraphs at line feeds, '&' prefixes removed (and the
 * underlined position kept), and words wrapped to the rectangle with DT_WORDBREAK. */
typedef struct
{
    const u16 *text;
    int length, at, width;
    u32 format;
    const DkFont *font;
    u16 *paragraph; /* the current paragraph after prefix processing */
    int paragraphLength, paragraphAt, paragraphUnderline, wrapping;
} GdiLines;

static int gdi_measure(const GdiLines *it, const u16 *text, int length)
{
    if (!(it->format & DT_EXPANDTABS))
    {
        return font_measure(it->font, text, length);
    }
    int tab = it->font->averageWidth * 8, x = 0, start = 0;
    for (int i = 0; i <= length; i++)
    {
        if (i == length || text[i] == '\t')
        {
            x += font_measure(it->font, text + start, i - start);
            if (i < length)
            {
                x = (x / tab + 1) * tab;
            }
            start = i + 1;
        }
    }
    return x;
}

static int gdi_next_paragraph(GdiLines *it)
{
    if (it->at > it->length)
    {
        return 0;
    }
    int start = it->at, end = start;
    if (it->format & DT_SINGLELINE)
    {
        end = it->length;
    }
    else
    {
        while (end < it->length && it->text[end] != '\n')
        {
            end++;
        }
    }
    it->at = end + 1;
    int n = 0;
    it->paragraphUnderline = -1;
    for (int i = start; i < end; i++)
    {
        u16 c = it->text[i];
        if (c == '\r')
        {
            continue;
        }
        if (c == '\n')
        {
            c = ' ';
        }
        if (c == '&' && !(it->format & DT_NOPREFIX) && i + 1 < end)
        {
            c = it->text[++i];
            if (c != '&' && it->paragraphUnderline < 0)
            {
                it->paragraphUnderline = n;
            }
        }
        it->paragraph[n++] = c;
    }
    it->paragraphLength = n;
    it->paragraphAt = 0;
    it->wrapping = (it->format & DT_WORDBREAK) && !(it->format & DT_SINGLELINE) && it->width > 0 &&
        gdi_measure(it, it->paragraph, n) > it->width;
    if (it->wrapping)
    {
        it->paragraphUnderline = -1;
    }
    return 1;
}

/* The next display line as a span of the current paragraph; returns 0 at the end of the text. */
static int gdi_next_line(GdiLines *it, const u16 **line, int *length, int *underline)
{
    if (it->paragraphAt > it->paragraphLength)
    {
        if (!gdi_next_paragraph(it))
        {
            return 0;
        }
        if (!it->wrapping)
        {
            *line = it->paragraph;
            *length = it->paragraphLength;
            *underline = it->paragraphUnderline;
            it->paragraphAt = it->paragraphLength + 1;
            return 1;
        }
    }
    /* Greedy word wrap: take words while the line fits; a single long word stands alone. */
    const u16 *p = it->paragraph;
    int begin = it->paragraphAt, fitted = -1;
    for (int end = begin; end <= it->paragraphLength; end++)
    {
        if ((end == it->paragraphLength || p[end] == ' ') && end > begin)
        {
            if (fitted >= 0 && gdi_measure(it, p + begin, end - begin) > it->width)
            {
                break;
            }
            fitted = end;
        }
    }
    if (fitted < 0)
    {
        fitted = it->paragraphLength;
    }
    *line = p + begin;
    *length = fitted - begin;
    *underline = -1;
    it->paragraphAt = fitted + 1;
    return 1;
}

static void gdi_lines_begin(GdiLines *it, const DkFont *font, const u16 *text, int length, u32 format, int width,
                            u16 *buffer)
{
    it->text = text;
    it->length = length;
    it->at = 0;
    it->width = width;
    it->format = format;
    it->font = font;
    it->paragraph = buffer;
    it->paragraphLength = 0;
    it->paragraphAt = 1; /* past the (empty) current paragraph: the first call starts paragraph one */
    it->wrapping = 0;
}

static void gdi_text_run(DkSurface *surface, const DkRegion *region, GdiLines *it, int left, int y, const u16 *line,
                         int length, u16 ink)
{
    if (!(it->format & DT_EXPANDTABS))
    {
        font_draw(surface, region, left, y, it->font, line, length, ink);
        return;
    }
    int tab = it->font->averageWidth * 8, cursor = 0, start = 0;
    for (int i = 0; i <= length; i++)
    {
        if (i == length || line[i] == '\t')
        {
            font_draw(surface, region, left + cursor, y, it->font, line + start, i - start, ink);
            cursor += font_measure(it->font, line + start, i - start);
            if (i < length)
            {
                cursor = (cursor / tab + 1) * tab;
            }
            start = i + 1;
        }
    }
}

/* Win32 DrawText. Returns the text height; rect is updated for DT_CALCRECT. */
static int gdi_text(DkSurface *surface, const DkRegion *clip, int ox, int oy, const DkFont *font, const u16 *text,
                    int length, DkRect *rect, u32 format, u32 textColor, u32 bkColor, int opaque)
{
    u16 *buffer = dk_alloc((u32)(length + 1) * 2);
    if (!buffer)
    {
        return 0;
    }
    GdiLines it;
    const u16 *line;
    int lineLength, underline, count = 0, widest = 0;
    int width = rect->right - rect->left;
    gdi_lines_begin(&it, font, text, length, format, width, buffer);
    while (gdi_next_line(&it, &line, &lineLength, &underline))
    {
        int w = gdi_measure(&it, line, lineLength);
        if (w > widest)
        {
            widest = w;
        }
        count++;
    }
    int lineHeight = font->height, total = count * lineHeight;
    if (format & DT_CALCRECT)
    {
        if ((format & DT_SINGLELINE) || !(format & DT_WORDBREAK) || widest < width)
        {
            rect->right = rect->left + widest;
        }
        rect->bottom = rect->top + total;
        dk_free(buffer);
        return total;
    }
    if (!surface || !clip)
    {
        dk_free(buffer);
        return total;
    }
    int top = rect->top;
    if (format & DT_SINGLELINE)
    {
        if (format & DT_VCENTER)
        {
            top = rect->top + (rect->bottom - rect->top - lineHeight) / 2;
        }
        else if (format & DT_BOTTOM)
        {
            top = rect->bottom - lineHeight;
        }
    }
    DkRegion region = *clip;
    if (!(format & DT_NOCLIP))
    {
        region_intersect_rect(&region, rect_offset(*rect, ox, oy));
    }
    if (region.count)
    {
        u16 ink = gdi_pixel(textColor);
        gdi_lines_begin(&it, font, text, length, format, width, buffer);
        while (gdi_next_line(&it, &line, &lineLength, &underline))
        {
            int w = gdi_measure(&it, line, lineLength);
            int x = (format & DT_CENTER)
                ? rect->left + (width - w) / 2
                : (format & DT_RIGHT)
                    ? rect->right - w
                    : rect->left;
            int left = x + ox, y = top + oy;
            if (opaque)
            {
                for (u32 c = 0; c < region.count; c++)
                {
                    gdi_surface_fill(surface, rect_intersect(region.r[c], rect_make(left, y, w, lineHeight)),
                                     gdi_pixel(bkColor));
                }
            }
            gdi_text_run(surface, &region, &it, left, y, line, lineLength, ink);
            if ((underline >= 0 && underline < lineLength) || font->underline)
            {
                int from = font->underline
                    ? 0
                    : font_measure(font, line, underline);
                int to = font->underline
                    ? w
                    : from + font_measure(font, line + underline, 1);
                DkRect bar = {left + from, y + font->ascent + 1, left + to, y + font->ascent + 2};
                for (u32 c = 0; c < region.count; c++)
                {
                    gdi_surface_fill(surface, rect_intersect(region.r[c], bar), ink);
                }
            }
            top += lineHeight;
        }
    }
    dk_free(buffer);
    return total;
}

static int gdi_draw_text(iptr hdc, const u16 *text, int length, DkRect *rect, u32 format)
{
    DkDc *dc = (DkDc *)dk_object(hdc, DK_DC);
    if (!dc)
    {
        return 0;
    }
    if (length < 0)
    {
        length = (int)dk_wide_length(text);
    }
    DkSurface *surface;
    DkRegion clip;
    int ox, oy;
    if ((format & DT_CALCRECT) || !gdi_target(dc, &surface, &clip, &ox, &oy))
    {
        return gdi_text(0, 0, 0, 0, dc->font, text, length, rect, format, dc->textColor, dc->bkColor, 0);
    }
    return gdi_text(surface, &clip, ox, oy, dc->font, text, length, rect, format, dc->textColor, dc->bkColor,
                    dc->bkMode == 2);
}

static void gdi_screen_text(const u16 *text, int length, int x, int y, u32 colorRef, DkFont *font)
{
    DkRegion clip;
    region_set(&clip, gdi_bounds(&dk.screen));
    font_draw(&dk.screen, &clip, x, y, font, text, length, gdi_pixel(colorRef));
}

static int gdi_text_metrics(iptr hdc, u8 *buffer)
{
    DkDc *dc = (DkDc *)dk_object(hdc, DK_DC);
    if (!dc || !buffer)
    {
        return 0;
    }
    DkFont *f = dc->font;
    hal_memset(buffer, 0, 56);
    ui_put32(buffer, (u32)f->height);
    ui_put32(buffer + 4, (u32)f->ascent);
    ui_put32(buffer + 8, (u32)f->descent);
    ui_put32(buffer + 12, (u32)f->internalLeading);
    ui_put32(buffer + 20, (u32)f->averageWidth);
    ui_put32(buffer + 24, (u32)f->maxWidth);
    ui_put32(buffer + 28, (u32)f->weight);
    ui_put32(buffer + 36, 96);
    ui_put32(buffer + 40, 96);
    buffer[44] = 0x20;
    buffer[45] = 0xFF;
    buffer[46] = 0x1F;
    buffer[47] = 0x20;
    buffer[48] = (u8)f->italic;
    buffer[49] = (u8)f->underline;
    /* TMPF_FIXED_PITCH is set for variable pitch fonts (sic), plus TMPF_VECTOR | TMPF_TRUETYPE. */
    buffer[51] = (u8)(((f->pitch & 3) == 1
                           ? 0
                           : 1) |
                      6 | (f->pitch & 0xF0));
    return 1;
}

static int gdi_device_caps(int index)
{
    switch (index)
    {
    case 0:
        return 0x400;
    case 2:
        return 1;
    case 4:
        return dk.screen.width * 254 / 960;
    case 6:
        return dk.screen.height * 254 / 960;
    case 8:
        return dk.screen.width;
    case 10:
        return dk.screen.height;
    case 12:
        return 32;
    case 14:
        return 1;
    case 16:
    case 18:
    case 20:
    case 22:
    case 24:
        return -1;
    case 34:
        return 7;
    case 36:
    case 38:
        return 0x7E99;
    case 40:
    case 42:
        return 36;
    case 44:
        return 51;
    case 88:
    case 90:
        return 96;
    case 108:
        return 24;
    default:
        return 0;
    }
}
