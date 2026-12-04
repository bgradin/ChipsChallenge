/* Standard controls: Button, Static, Edit and ListBox. A port of Win16.Desktop/DesktopControls.cs. With
 * only a controller for input, Edit controls display text but are never typed into, and list boxes are
 * driven by up and down. */

typedef struct
{
    int pressed, check;
} DkButtonState;

typedef struct
{
    int anchor, caret, limit, modified, readOnly;
} DkEditState;

typedef struct
{
    u16 *text;
    iptr data;
} DkListItem;

typedef struct
{
    DkListItem *items;
    int count, capacity, selected, top, tabCount;
    int tabs[16];
} DkListState;

#define BN_CLICKED 0
#define EN_CHANGE 0x300
#define LBN_SELCHANGE 1

static void *ctl_state(DkWindow *w, u32 bytes)
{
    if (!w->control)
    {
        w->control = dk_alloc(bytes);
    }
    return w->control;
}

static DkFont *ctl_font(DkWindow *w)
{
    DkFont *f = gdi_font(w->font);
    return f
        ? f
        : gdi_dialog_font();
}

static void ctl_notify(DkWindow *control, int code)
{
    if (dk_is_child(control))
    {
        dk_send(control->parent, WM_COMMAND, (iptr)(u32)((u16)control->id | (u32)code << 16), control->o.handle);
    }
}

/* The brush a control's parent chooses through WM_CTLCOLOR*, or the default one. */
static iptr ctl_brush(DkWindow *control, u32 message, iptr hdc)
{
    iptr brush = dk_is_child(control)
        ? dk_send(control->parent, message, hdc, control->o.handle)
        : 0;
    return brush && gdi_brush(brush)
        ? brush
        : dk_def_window_proc(control, message, hdc, control->o.handle);
}

static void ctl_bevel(iptr hdc, DkRect r, int sunken)
{
    u32 light = dk_system_color(20), shadow = dk_system_color(16), dark = dk_system_color(21), face = dk_system_color(22);
    for (int ring = 0; ring < 2; ring++)
    {
        u32 topLeft = sunken
            ? (ring
                   ? dark
                   : shadow)
            : (ring
                   ? face
                   : light);
        u32 bottomRight = sunken
            ? (ring
                   ? face
                   : light)
            : (ring
                   ? shadow
                   : dark);
        DkRect top = {r.left, r.top, r.right, r.top + 1}, left = {r.left, r.top, r.left + 1, r.bottom},
               bottom = {r.left, r.bottom - 1, r.right, r.bottom}, right = {r.right - 1, r.top, r.right, r.bottom};
        gdi_fill_rect(hdc, top, topLeft);
        gdi_fill_rect(hdc, left, topLeft);
        gdi_fill_rect(hdc, bottom, bottomRight);
        gdi_fill_rect(hdc, right, bottomRight);
        r = rect_inflate(r, -1, -1);
    }
}

/* Draws text with a temporary font and color; disabled text is embossed in gray. */
static int ctl_text(iptr hdc, DkFont *font, const u16 *text, DkRect rect, u32 format, u32 color, int disabled)
{
    DkDc *dc = (DkDc *)dk_object(hdc, DK_DC);
    if (!dc || !text)
    {
        return 0;
    }
    DkFont *oldFont = dc->font;
    u32 oldColor = dc->textColor;
    int oldMode = dc->bkMode;
    dc->font = font;
    dc->bkMode = 1;
    if (disabled)
    {
        DkRect shifted = rect_offset(rect, 1, 1);
        dc->textColor = dk_system_color(20);
        gdi_draw_text(hdc, text, -1, &shifted, format);
        dc->textColor = dk_system_color(COLOR_GRAYTEXT);
    }
    else
    {
        dc->textColor = color;
    }
    int result = gdi_draw_text(hdc, text, -1, &rect, format);
    dc->font = oldFont;
    dc->textColor = oldColor;
    dc->bkMode = oldMode;
    return result;
}

static u32 ctl_dc_text_color(iptr hdc)
{
    DkDc *dc = (DkDc *)dk_object(hdc, DK_DC);
    return dc
        ? dc->textColor
        : 0;
}

/* ---------------------------------------------------------------- button */

static void btn_click(DkWindow *w, DkButtonState *state, int kind)
{
    if (kind == 3 || kind == 2)
    {
        state->check = !state->check;
        dk_invalidate(w, 0, 0, 1);
    }
    else if (kind == 6 || kind == 5)
    {
        state->check = (state->check + 1) % 3;
        dk_invalidate(w, 0, 0, 1);
    }
    else if (kind == 9 && dk_is_child(w))
    {
        /* Auto radio buttons clear the others in their group. */
        DkWindow *start = w->parent->children;
        for (DkWindow *c = w->parent->children; c && c != w; c = c->sibling)
        {
            if (c->style & WS_GROUP)
            {
                start = c;
            }
        }
        for (DkWindow *c = start; c; c = c->sibling)
        {
            if (c != start && (c->style & WS_GROUP))
            {
                break;
            }
            if (c != w && c->cls == w->cls && (c->style & 0xF) == 9)
            {
                dk_send(c, 0xF1, 0, 0);
            }
        }
        dk_send(w, 0xF1, 1, 0);
    }
    ctl_notify(w, BN_CLICKED);
}

static void btn_paint(DkWindow *w, DkButtonState *state, int kind, iptr hdc)
{
    DkFont *font = ctl_font(w);
    DkRect r = dk_client(w);
    int focused = dk.focus == w, disabled = !!(w->style & WS_DISABLED);
    if (kind <= 1)
    {
        gdi_fill_rect(hdc, r, dk_system_color(COLOR_BTNFACE));
        DkRect face = r;
        if (kind == 1 || focused)
        {
            gdi_frame_rect(hdc, r, 0);
            face = rect_inflate(r, -1, -1);
        }
        if (state->pressed)
        {
            gdi_frame_rect(hdc, face, dk_system_color(16));
        }
        else
        {
            ctl_bevel(hdc, face, 0);
        }
        DkRect label = rect_inflate(face, -2, -2);
        if (state->pressed)
        {
            label = rect_offset(label, 1, 1);
        }
        ctl_text(hdc, font, w->text, label, 0x25, dk_system_color(18), disabled);
        if (focused)
        {
            gdi_focus_rect(hdc, rect_inflate(face, -3, -3));
        }
        return;
    }
    iptr brushHandle = ctl_brush(w, WM_CTLCOLORBTN, hdc);
    DkBrush *brush = gdi_brush(brushHandle);
    u32 back = brush
        ? brush->color
        : dk_system_color(COLOR_BTNFACE);
    if (!brush || !brush->hollow)
    {
        gdi_fill_rect(hdc, r, back);
    }
    u32 textColor = ctl_dc_text_color(hdc);
    if (kind == 7)
    {
        /* Group box: an etched frame with the caption over its top edge. */
        DkRect frame = r;
        frame.top += font->height / 2;
        gdi_frame_rect(hdc, frame, dk_system_color(16));
        DkRect inner = {frame.left + 1, frame.top + 1, frame.right, frame.bottom};
        gdi_frame_rect(hdc, inner, dk_system_color(20));
        if (w->text && w->text[0])
        {
            DkRect measure = {r.left + 8, r.top, r.right - 8, r.top + font->height}, calc = measure;
            DkDc *dc = (DkDc *)dk_object(hdc, DK_DC);
            DkFont *old = dc->font;
            dc->font = font;
            gdi_draw_text(hdc, w->text, -1, &calc, 0x420);
            dc->font = old;
            gdi_fill_rect(hdc, rect_inflate(calc, 2, 0), back);
            ctl_text(hdc, font, w->text, measure, 0x20, textColor, disabled);
        }
        return;
    }
    int box = 13;
    DkRect check = rect_make(r.left, r.top + (r.bottom - r.top - box) / 2, box, box);
    int radio = kind == 4 || kind == 9;
    gdi_fill_rect(hdc, check, state->pressed || disabled
                                  ? dk_system_color(15)
                                  : 0xFFFFFF);
    ctl_bevel(hdc, check, 1);
    if (state->check)
    {
        u32 mark = state->check == 2 || disabled
            ? dk_system_color(16)
            : 0;
        if (radio)
        {
            gdi_fill_rect(hdc, rect_make(check.left + 4, check.top + 4, 5, 5), mark);
        }
        else
        {
            for (int i = 0; i < 3; i++)
            {
                gdi_line(hdc, check.left + 3, check.top + 5 + i, check.left + 5, check.top + 7 + i, mark);
                gdi_line(hdc, check.left + 5, check.top + 7 + i, check.left + 10, check.top + 2 + i, mark);
            }
        }
    }
    DkRect label = r;
    label.left += box + 4;
    ctl_text(hdc, font, w->text, label, 0x24, textColor, disabled);
    if (focused && w->text && w->text[0])
    {
        DkRect calc = label;
        DkDc *dc = (DkDc *)dk_object(hdc, DK_DC);
        DkFont *old = dc->font;
        dc->font = font;
        gdi_draw_text(hdc, w->text, -1, &calc, 0x424);
        dc->font = old;
        int height = calc.bottom - calc.top, top = r.top + (r.bottom - r.top - height) / 2;
        DkRect focus = {calc.left - 1, top - 1, calc.right + 1, top + height + 1};
        gdi_focus_rect(hdc, focus);
    }
}

static iptr btn_proc(DkWindow *w, u32 message, iptr wparam, iptr lparam)
{
    DkButtonState *state = ctl_state(w, sizeof(DkButtonState));
    int kind = (int)(w->style & 0xF);
    if (!state)
    {
        return dk_def_window_proc(w, message, wparam, lparam);
    }
    switch (message)
    {
    case WM_PAINT:
    {
        iptr hdc = gdi_begin_paint(w, 0);
        btn_paint(w, state, kind, hdc);
        gdi_release_dc(hdc);
        return 0;
    }
    case WM_ERASEBKGND:
        return 1;
    case WM_KEYDOWN:
        if (wparam == VK_SPACE)
        {
            state->pressed = 1;
            dk_invalidate(w, 0, 0, 1);
        }
        return 0;
    case WM_KEYUP:
        if (wparam == VK_SPACE && state->pressed)
        {
            state->pressed = 0;
            dk_invalidate(w, 0, 0, 1);
            btn_click(w, state, kind);
        }
        return 0;
    case WM_SETFOCUS:
    case WM_KILLFOCUS:
        if (message == WM_KILLFOCUS)
        {
            state->pressed = 0;
        }
        dk_invalidate(w, 0, 0, 1);
        return 0;
    case WM_GETDLGCODE:
        return kind == 1
            ? 0x2010
            : kind == 0
                ? 0x2020
                : kind == 4 || kind == 9
                    ? 0x2040
                    : kind == 7
                        ? 0x2100
                        : 0x2000;
    case WM_ENABLE:
        dk_invalidate(w, 0, 0, 1);
        return 0;
    case 0xF0: /* BM_GETCHECK */
        return state->check;
    case 0xF1: /* BM_SETCHECK */
        if (state->check != (int)wparam)
        {
            state->check = (int)wparam;
            if ((kind == 4 || kind == 9) && state->check)
            {
                w->style |= WS_TABSTOP;
            }
            dk_invalidate(w, 0, 0, 1);
        }
        return 0;
    case 0xF2: /* BM_GETSTATE */
        return state->check | (state->pressed
                                   ? 4
                                   : 0) |
            (dk.focus == w
                 ? 8
                 : 0);
    case 0xF3: /* BM_SETSTATE */
        state->pressed = wparam != 0;
        dk_invalidate(w, 0, 0, 1);
        return 0;
    case 0xF4: /* BM_SETSTYLE */
        w->style = (w->style & ~0xFFFFu) | (u32)(wparam & 0xFFFF);
        if (lparam)
        {
            dk_invalidate(w, 0, 0, 1);
        }
        return 0;
    case 0xF5: /* BM_CLICK */
        btn_click(w, state, kind);
        return 0;
    case WM_SETTEXT:
        dk_def_window_proc(w, message, wparam, lparam);
        dk_invalidate(w, 0, 0, 1);
        return 1;
    default:
        return dk_def_window_proc(w, message, wparam, lparam);
    }
}

/* ---------------------------------------------------------------- static */

static void stc_paint(DkWindow *w, int kind, iptr hdc)
{
    DkRect r = dk_client(w);
    if (kind >= 4 && kind <= 6)
    {
        gdi_fill_rect(hdc, r, kind == 4
                                  ? 0
                                  : kind == 5
                                      ? dk_system_color(16)
                                      : 0xFFFFFF);
        return;
    }
    if (kind >= 7 && kind <= 9)
    {
        gdi_frame_rect(hdc, r, kind == 7
                                   ? 0
                                   : kind == 8
                                       ? dk_system_color(16)
                                       : 0xFFFFFF);
        return;
    }
    if (kind >= 0x10 && kind <= 0x12)
    {
        gdi_frame_rect(hdc, r, dk_system_color(16));
        return;
    }
    DkBrush *fill = gdi_brush(ctl_brush(w, WM_CTLCOLORSTATIC, hdc));
    if (fill && !fill->hollow)
    {
        gdi_fill_rect(hdc, r, fill->color);
    }
    if (kind == 3)
    {
        return; /* icons are not shown */
    }
    u32 format = kind == 1
        ? 0x51u
        : kind == 2
            ? 0x52u
            : kind == 0xB || kind == 0xC
                ? 0x40u
                : 0x50u;
    if (w->style & 0x80)
    {
        format |= 0x800;
    }
    ctl_text(hdc, ctl_font(w), w->text, r, format, ctl_dc_text_color(hdc), !!(w->style & WS_DISABLED));
}

static iptr stc_proc(DkWindow *w, u32 message, iptr wparam, iptr lparam)
{
    int kind = (int)(w->style & 0x1F);
    switch (message)
    {
    case WM_PAINT:
    {
        iptr hdc = gdi_begin_paint(w, 0);
        stc_paint(w, kind, hdc);
        gdi_release_dc(hdc);
        return 0;
    }
    case WM_ERASEBKGND:
        return 1;
    case 0x170: /* STM_SETICON */
    case 0x171:
        return 0;
    case WM_SETTEXT:
        dk_def_window_proc(w, message, wparam, lparam);
        dk_invalidate(w, 0, 1, 1);
        return 1;
    case WM_ENABLE:
        dk_invalidate(w, 0, 1, 1);
        return 0;
    default:
        return dk_def_window_proc(w, message, wparam, lparam);
    }
}

/* ---------------------------------------------------------------- edit */

static void edt_paint(DkWindow *w, DkEditState *state, iptr hdc)
{
    DkRect r = dk_client(w);
    DkBrush *brush = gdi_brush(ctl_brush(w, WM_CTLCOLOREDIT, hdc));
    u32 textColor = ctl_dc_text_color(hdc);
    int disabled = !!(w->style & WS_DISABLED);
    gdi_fill_rect(hdc, r, disabled || state->readOnly
                              ? dk_system_color(COLOR_BTNFACE)
                              : brush
                                  ? brush->color
                                  : 0xFFFFFF);
    DkRect inner = r;
    if ((w->style & WS_BORDER) || (w->exStyle & 0x200))
    {
        ctl_bevel(hdc, r, 1);
        inner = rect_inflate(r, -2, -2);
    }
    DkFont *font = ctl_font(w);
    u32 length = dk_wide_length(w->text);
    u16 *shown = w->text;
    u16 *masked = 0;
    if ((w->style & 0x20) && length)
    {
        masked = dk_alloc((length + 1) * 2);
        if (masked)
        {
            for (u32 i = 0; i < length; i++)
            {
                masked[i] = '*';
            }
            masked[length] = 0;
            shown = masked;
        }
    }
    int top = inner.top + (inner.bottom - inner.top - font->height > 0
                               ? (inner.bottom - inner.top - font->height) / 2
                               : 0);
    DkDc *dc = (DkDc *)dk_object(hdc, DK_DC);
    int hadClip = dc->hasClipRect;
    DkRect oldClip = dc->clipRect;
    dc->hasClipRect = 1;
    dc->clipRect = inner;
    DkRect line = {inner.left + 1, top, inner.left + 1 + 32767, top + font->height};
    ctl_text(hdc, font, shown, line, 0x920, textColor, disabled);
    if (dk.focus == w)
    {
        int caret = state->caret < (int)length
            ? state->caret
            : (int)length;
        int x = line.left + font_measure(font, shown, caret);
        gdi_fill_rect(hdc, rect_make(x, top, 1, font->height), 0);
    }
    dc->hasClipRect = hadClip;
    dc->clipRect = oldClip;
    dk_free(masked);
}

static iptr edt_proc(DkWindow *w, u32 message, iptr wparam, iptr lparam)
{
    DkEditState *state = ctl_state(w, sizeof(DkEditState));
    if (!state)
    {
        return dk_def_window_proc(w, message, wparam, lparam);
    }
    if (!state->limit)
    {
        state->limit = 30000;
    }
    switch (message)
    {
    case WM_PAINT:
    {
        iptr hdc = gdi_begin_paint(w, 0);
        edt_paint(w, state, hdc);
        gdi_release_dc(hdc);
        return 0;
    }
    case WM_ERASEBKGND:
        return 1;
    case WM_SETTEXT:
        dk_set_text(w, (const u16 *)lparam);
        if ((int)dk_wide_length(w->text) > state->limit)
        {
            w->text[state->limit] = 0;
        }
        state->anchor = state->caret = 0;
        state->modified = 0;
        dk_invalidate(w, 0, 1, 1);
        ctl_notify(w, EN_CHANGE);
        return 1;
    case WM_GETDLGCODE:
        return 0x89;
    case WM_SETFOCUS:
    case WM_KILLFOCUS:
    case WM_ENABLE:
        dk_invalidate(w, 0, 1, 1);
        return 0;
    case 0xB0: /* EM_GETSEL */
    {
        int start = state->anchor < state->caret
            ? state->anchor
            : state->caret;
        int end = state->anchor < state->caret
            ? state->caret
            : state->anchor;
        if (wparam)
        {
            *(int *)wparam = start;
        }
        if (lparam)
        {
            *(int *)lparam = end;
        }
        return (iptr)(u32)((start & 0xFFFF) | (end & 0xFFFF) << 16);
    }
    case 0xB1: /* EM_SETSEL */
    {
        int start = (int)wparam, end = (int)lparam, length = (int)dk_wide_length(w->text);
        if (start < 0)
        {
            state->anchor = state->caret;
        }
        else
        {
            state->anchor = start < length
                ? start
                : length;
            state->caret = end < 0 || end > length
                ? length
                : end;
        }
        dk_invalidate(w, 0, 1, 1);
        return 1;
    }
    case 0xB8:
        return state->modified;
    case 0xB9:
        state->modified = wparam != 0;
        return 0;
    case 0xC5:
    case 0x415: /* EM_LIMITTEXT (Win32 and Win16 numbers) */
        state->limit = wparam
            ? (int)wparam
            : 30000;
        return 0;
    case 0xCF:
        state->readOnly = wparam != 0;
        dk_invalidate(w, 0, 1, 1);
        return 1;
    default:
        return dk_def_window_proc(w, message, wparam, lparam);
    }
}

/* ---------------------------------------------------------------- list box */

static int lst_item_height(DkWindow *w)
{
    return ctl_font(w)->height;
}

static DkRect lst_inner(DkWindow *w)
{
    DkRect r = dk_client(w);
    if ((w->style & WS_BORDER) || (w->exStyle & 0x200))
    {
        r = rect_inflate(r, -2, -2);
    }
    if (w->style & WS_VSCROLL)
    {
        r.right -= 16;
    }
    return r;
}

static int lst_visible(DkWindow *w)
{
    DkRect inner = lst_inner(w);
    int n = (inner.bottom - inner.top) / lst_item_height(w);
    return n > 0
        ? n
        : 1;
}

static void lst_ensure_visible(DkWindow *w, DkListState *state, int index)
{
    int visible = lst_visible(w);
    if (index < state->top)
    {
        state->top = index;
    }
    else if (index >= state->top + visible)
    {
        state->top = index - visible + 1;
    }
    int maxTop = state->count - visible > 0
        ? state->count - visible
        : 0;
    if (state->top > maxTop)
    {
        state->top = maxTop;
    }
    if (state->top < 0)
    {
        state->top = 0;
    }
}

static void lst_select(DkWindow *w, DkListState *state, int index, int notify)
{
    index = !state->count
        ? -1
        : index < 0
            ? 0
            : index >= state->count
                ? state->count - 1
                : index;
    if (index == state->selected)
    {
        return;
    }
    state->selected = index;
    if (index >= 0)
    {
        lst_ensure_visible(w, state, index);
    }
    dk_invalidate(w, 0, 1, 1);
    if (notify && (w->style & 1))
    {
        ctl_notify(w, LBN_SELCHANGE);
    }
}

static int lst_compare(const u16 *a, const u16 *b)
{
    for (u32 i = 0;; i++)
    {
        u16 x = dk_upper(a[i]), y = dk_upper(b[i]);
        if (x != y || !x)
        {
            return (int)x - (int)y;
        }
    }
}

static int lst_starts_with(const u16 *text, const u16 *prefix)
{
    for (u32 i = 0; prefix[i]; i++)
    {
        if (dk_upper(text[i]) != dk_upper(prefix[i]))
        {
            return 0;
        }
    }
    return 1;
}

/* Draws one row, its tab-separated cells aligned to the tab stops. */
static void lst_draw_tabbed(iptr hdc, DkFont *font, const u16 *text, DkRect row, const DkListState *state, u32 color,
                            int disabled)
{
    int x = row.left, defaultTab = font->averageWidth * 8, start = 0;
    for (int i = 0;; i++)
    {
        if (text[i] && text[i] != '\t')
        {
            continue;
        }
        u16 *part = dk_wide_copy(text + start, i - start);
        if (part)
        {
            DkRect cell = {x, row.top, row.right, row.bottom};
            ctl_text(hdc, font, part, cell, 0x24 | 0x800, color, disabled);
            x += font_measure(font, part, i - start);
            dk_free(part);
        }
        if (!text[i])
        {
            break;
        }
        int offset = x - row.left, stop = (offset / defaultTab + 1) * defaultTab;
        if (state->tabCount == 1 && state->tabs[0] > 0)
        {
            stop = (offset / state->tabs[0] + 1) * state->tabs[0];
        }
        else if (state->tabCount > 1)
        {
            stop = offset + defaultTab;
            for (int t = 0; t < state->tabCount; t++)
            {
                if (state->tabs[t] > offset)
                {
                    stop = state->tabs[t];
                    break;
                }
            }
        }
        x = row.left + stop;
        start = i + 1;
    }
}

static void lst_paint(DkWindow *w, DkListState *state, iptr hdc)
{
    DkRect r = dk_client(w);
    DkBrush *brush = gdi_brush(ctl_brush(w, WM_CTLCOLORLISTBOX, hdc));
    u32 textColor = ctl_dc_text_color(hdc);
    gdi_fill_rect(hdc, r, brush
                              ? brush->color
                              : 0xFFFFFF);
    if ((w->style & WS_BORDER) || (w->exStyle & 0x200))
    {
        ctl_bevel(hdc, r, 1);
    }
    DkRect inner = lst_inner(w);
    DkFont *font = ctl_font(w);
    int height = lst_item_height(w), focused = dk.focus == w;
    DkDc *dc = (DkDc *)dk_object(hdc, DK_DC);
    int hadClip = dc->hasClipRect;
    DkRect oldClip = dc->clipRect;
    dc->hasClipRect = 1;
    dc->clipRect = inner;
    for (int i = state->top, y = inner.top; i < state->count && y < inner.bottom; i++, y += height)
    {
        DkRect row = {inner.left, y, inner.right, y + height};
        int selected = i == state->selected;
        if (selected)
        {
            gdi_fill_rect(hdc, row, dk_system_color(COLOR_HIGHLIGHT));
        }
        lst_draw_tabbed(hdc, font, state->items[i].text, rect_inflate(row, -2, 0), state,
                        selected
                            ? dk_system_color(COLOR_HIGHLIGHTTEXT)
                            : textColor,
                        !!(w->style & WS_DISABLED));
        if (selected && focused)
        {
            gdi_focus_rect(hdc, row);
        }
    }
    dc->hasClipRect = hadClip;
    dc->clipRect = oldClip;
    if (w->style & WS_VSCROLL)
    {
        DkRect bar = {inner.right, inner.top, inner.right + 16, inner.bottom};
        gdi_fill_rect(hdc, bar, 0xE0E0E0);
        DkRect up = {bar.left, bar.top, bar.right, bar.top + 16}, down = {bar.left, bar.bottom - 16, bar.right, bar.bottom};
        int visible = lst_visible(w), scrollable = state->count > visible;
        u32 arrow = scrollable
            ? 0
            : dk_system_color(16);
        for (int b = 0; b < 2; b++)
        {
            DkRect button = b
                ? down
                : up;
            gdi_fill_rect(hdc, button, dk_system_color(COLOR_BTNFACE));
            ctl_bevel(hdc, button, 0);
        }
        for (int i = 0; i < 4; i++)
        {
            DkRect a = {up.left + 8 - i, up.top + 6 + i, up.left + 9 + i, up.top + 7 + i};
            DkRect b = {down.left + 8 - i, down.bottom - 7 - i, down.left + 9 + i, down.bottom - 6 - i};
            gdi_fill_rect(hdc, a, arrow);
            gdi_fill_rect(hdc, b, arrow);
        }
        if (scrollable)
        {
            int track = bar.bottom - bar.top - 32, thumb = track * visible / state->count;
            if (thumb < 8)
            {
                thumb = 8;
            }
            int max = state->count - visible, at = bar.top + 16 + (track - thumb) * state->top / (max > 0
                                                                                                     ? max
                                                                                                     : 1);
            DkRect thumbRect = {bar.left, at, bar.right, at + thumb};
            gdi_fill_rect(hdc, thumbRect, dk_system_color(COLOR_BTNFACE));
            ctl_bevel(hdc, thumbRect, 0);
        }
    }
}

static int lst_insert(DkListState *state, int index, const u16 *text)
{
    if (state->count == state->capacity)
    {
        int capacity = state->capacity
            ? state->capacity * 2
            : 16;
        DkListItem *items = dk_alloc((u32)capacity * sizeof(DkListItem));
        if (!items)
        {
            return -1;
        }
        for (int i = 0; i < state->count; i++)
        {
            items[i] = state->items[i];
        }
        dk_free(state->items);
        state->items = items;
        state->capacity = capacity;
    }
    u16 *copy = dk_wide_copy(text, -1);
    if (!copy)
    {
        return -1;
    }
    for (int i = state->count; i > index; i--)
    {
        state->items[i] = state->items[i - 1];
    }
    state->items[index].text = copy;
    state->items[index].data = 0;
    state->count++;
    if (state->selected >= index)
    {
        state->selected++;
    }
    return index;
}

static void lst_clear(DkListState *state)
{
    for (int i = 0; i < state->count; i++)
    {
        dk_free(state->items[i].text);
    }
    state->count = 0;
    state->selected = -1;
    state->top = 0;
}

static iptr lst_proc(DkWindow *w, u32 message, iptr wparam, iptr lparam)
{
    DkListState *state = w->control;
    if (!state)
    {
        state = ctl_state(w, sizeof(DkListState));
        if (!state)
        {
            return dk_def_window_proc(w, message, wparam, lparam);
        }
        state->selected = -1;
    }
    switch (message)
    {
    case WM_PAINT:
    {
        iptr hdc = gdi_begin_paint(w, 0);
        lst_paint(w, state, hdc);
        gdi_release_dc(hdc);
        return 0;
    }
    case WM_ERASEBKGND:
        return 1;
    case WM_GETDLGCODE:
        return 0x81;
    case WM_SETFOCUS:
    case WM_KILLFOCUS:
    case WM_ENABLE:
        dk_invalidate(w, 0, 1, 1);
        return 0;
    case WM_KEYDOWN:
    {
        int page = lst_visible(w), target = (int)0x80000000;
        switch ((int)wparam)
        {
        case VK_UP:
            target = state->selected - 1;
            break;
        case VK_DOWN:
            target = state->selected + 1;
            break;
        case VK_PRIOR:
            target = state->selected - page;
            break;
        case VK_NEXT:
            target = state->selected + page;
            break;
        case VK_HOME:
            target = 0;
            break;
        case VK_END:
            target = state->count - 1;
            break;
        }
        if (target != (int)0x80000000)
        {
            lst_select(w, state, target > 0
                                     ? target
                                     : 0,
                       1);
        }
        return 0;
    }
    case 0x180: /* LB_ADDSTRING */
    case 0x181: /* LB_INSERTSTRING */
    {
        static const u16 empty[1];
        const u16 *text = lparam
            ? (const u16 *)lparam
            : empty;
        int index;
        if (message == 0x180)
        {
            index = state->count;
            if (w->style & 2)
            {
                for (int i = 0; i < state->count; i++)
                {
                    if (lst_compare(state->items[i].text, text) > 0)
                    {
                        index = i;
                        break;
                    }
                }
            }
        }
        else
        {
            index = (int)wparam < 0 || (int)wparam > state->count
                ? state->count
                : (int)wparam;
        }
        index = lst_insert(state, index, text);
        dk_invalidate(w, 0, 1, 1);
        return index < 0
            ? -2
            : index;
    }
    case 0x182: /* LB_DELETESTRING */
    {
        int index = (int)wparam;
        if (index < 0 || index >= state->count)
        {
            return -1;
        }
        dk_free(state->items[index].text);
        for (int i = index; i + 1 < state->count; i++)
        {
            state->items[i] = state->items[i + 1];
        }
        state->count--;
        if (state->selected == index)
        {
            state->selected = -1;
        }
        else if (state->selected > index)
        {
            state->selected--;
        }
        dk_invalidate(w, 0, 1, 1);
        return state->count;
    }
    case 0x184: /* LB_RESETCONTENT */
        lst_clear(state);
        dk_invalidate(w, 0, 1, 1);
        return 0;
    case 0x186: /* LB_SETCURSEL */
        if ((int)wparam < 0 || (int)wparam >= state->count)
        {
            state->selected = -1;
            dk_invalidate(w, 0, 1, 1);
            return (int)wparam == -1
                ? 0
                : -1;
        }
        lst_select(w, state, (int)wparam, 0);
        return (int)wparam;
    case 0x187: /* LB_GETSEL */
        return (int)wparam == state->selected;
    case 0x188: /* LB_GETCURSEL */
        return state->selected;
    case 0x189: /* LB_GETTEXT */
    {
        int index = (int)wparam;
        if (index < 0 || index >= state->count)
        {
            return -1;
        }
        return dk_copy_text(state->items[index].text, lparam, (int)dk_wide_length(state->items[index].text) + 1);
    }
    case 0x18A: /* LB_GETTEXTLEN */
        return (int)wparam >= 0 && (int)wparam < state->count
            ? (iptr)dk_wide_length(state->items[(int)wparam].text)
            : -1;
    case 0x18B: /* LB_GETCOUNT */
        return state->count;
    case 0x18C: /* LB_SELECTSTRING */
    case 0x18F: /* LB_FINDSTRING */
    case 0x1A2: /* LB_FINDSTRINGEXACT */
    {
        static const u16 empty[1];
        const u16 *text = lparam
            ? (const u16 *)lparam
            : empty;
        int found = -1;
        for (int i = 0; i < state->count && found < 0; i++)
        {
            int index = (((int)wparam + 1 + i) % state->count + state->count) % state->count;
            int match = message == 0x1A2
                ? !lst_compare(state->items[index].text, text)
                : lst_starts_with(state->items[index].text, text);
            if (match)
            {
                found = index;
            }
        }
        if (found >= 0 && message == 0x18C)
        {
            lst_select(w, state, found, 0);
        }
        return found;
    }
    case 0x18E: /* LB_GETTOPINDEX */
        return state->top;
    case 0x192: /* LB_SETTABSTOPS */
    {
        int count = (int)wparam, baseX = dk_is_child(w) && w->parent->dialog
            ? w->parent->dialog->baseX
            : 6;
        state->tabCount = 0;
        if (count == 1 && lparam)
        {
            state->tabs[0] = *(const int *)lparam * baseX / 4;
            state->tabCount = 1;
        }
        else if (count > 1 && lparam)
        {
            for (int i = 0; i < count && i < 16; i++)
            {
                state->tabs[i] = ((const int *)lparam)[i] * baseX / 4;
            }
            state->tabCount = count < 16
                ? count
                : 16;
        }
        dk_invalidate(w, 0, 1, 1);
        return 1;
    }
    case 0x413: /* Win16 LB_SETTABSTOPS: guest pointer, keep the default stops */
        return 1;
    case 0x197: /* LB_SETTOPINDEX */
        state->top = (int)wparam < 0
            ? 0
            : (int)wparam >= state->count
                ? (state->count > 0
                       ? state->count - 1
                       : 0)
                : (int)wparam;
        dk_invalidate(w, 0, 1, 1);
        return 0;
    case 0x199: /* LB_GETITEMDATA */
        return (int)wparam >= 0 && (int)wparam < state->count
            ? state->items[(int)wparam].data
            : -1;
    case 0x19A: /* LB_SETITEMDATA */
        if ((int)wparam < 0 || (int)wparam >= state->count)
        {
            return -1;
        }
        state->items[(int)wparam].data = lparam;
        return 0;
    case 0x1A1: /* LB_GETITEMHEIGHT */
        return lst_item_height(w);
    case WM_NCDESTROY:
        lst_clear(state);
        dk_free(state->items);
        state->items = 0;
        return 0;
    default:
        return dk_def_window_proc(w, message, wparam, lparam);
    }
}

static iptr dlg_def_dialog_proc(DkWindow *w, u32 message, iptr wparam, iptr lparam);

static void controls_register(void)
{
    static const u16 dialog[] = {'#', '3', '2', '7', '7', '0', 0}, button[] = {'B', 'u', 't', 't', 'o', 'n', 0},
                     edit[] = {'E', 'd', 'i', 't', 0}, label[] = {'S', 't', 'a', 't', 'i', 'c', 0},
                     list[] = {'L', 'i', 's', 't', 'B', 'o', 'x', 0},
                     scroll[] = {'S', 'c', 'r', 'o', 'l', 'l', 'B', 'a', 'r', 0};
    dk.dialogClass = dk_register(dialog, 8, 0, dlg_def_dialog_proc, 30, 0, 0x8002);
    dk_register(button, 8, 0, btn_proc, 0, 0, 0x80);
    dk_register(edit, 8, 0, edt_proc, 0, 0, 0x81);
    dk_register(label, 0, 0, stc_proc, 0, 0, 0x82);
    dk_register(list, 8, 0, lst_proc, 0, 0, 0x83);
    dk_register(scroll, 8, 0, dk_def_window_proc, 0, 0, 0x84);
}
