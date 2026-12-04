/* Windows, classes, z-order, painting, the message queue, timers and pad input. A port of
 * Win16.Desktop/DesktopWindows.cs onto one shared framebuffer: windows draw straight to the screen,
 * clipped by the top-level windows above them, and expose what they uncover for repainting. */

static DkWindow *dk_graveyard;
static u32 dk_dispatch_depth;

/* ---------------------------------------------------------------- classes */

static DkClass *dk_register(const u16 *name, u32 style, iptr procedure, DkBuiltin builtin, int extra,
                            iptr background, u16 atom)
{
    DkClass *cls = dk_alloc(sizeof(DkClass));
    if (!cls)
    {
        return 0;
    }
    u32 n = dk_wide_length(name);
    if (n > 63)
    {
        n = 63;
    }
    for (u32 i = 0; i < n; i++)
    {
        cls->name[i] = name[i];
    }
    cls->name[n] = 0;
    cls->atom = atom
        ? atom
        : dk.nextAtom++;
    cls->style = style;
    cls->procedure = procedure;
    cls->builtin = builtin;
    cls->windowExtra = extra > 0
        ? extra
        : 0;
    cls->background = background;
    cls->next = dk.classes;
    dk.classes = cls;
    return cls;
}

/* A class by atom (values up to 0xFFFF) or by name. */
static DkClass *dk_find_class(iptr name)
{
    if (!name)
    {
        return 0;
    }
    for (DkClass *c = dk.classes; c; c = c->next)
    {
        if ((u32)name <= 0xFFFF
                ? c->atom == (u16)name
                : dk_wide_iequal(c->name, (const u16 *)name))
        {
            return c;
        }
    }
    return 0;
}

/* ---------------------------------------------------------------- geometry */

static int dk_is_child(const DkWindow *w)
{
    return (w->style & WS_CHILD) && w->parent;
}

static DkWindow *dk_top(DkWindow *w)
{
    while (dk_is_child(w))
    {
        w = w->parent;
    }
    return w;
}

static int dk_is_within(const DkWindow *candidate, const DkWindow *ancestor)
{
    for (const DkWindow *w = candidate; w; w = dk_is_child(w)
                                                ? w->parent
                                                : 0)
    {
        if (w == ancestor)
        {
            return 1;
        }
    }
    return 0;
}

static DkRect dk_client(const DkWindow *w)
{
    return rect_make(0, 0, w->rect.right - w->rect.left, w->rect.bottom - w->rect.top);
}

/* Offset of w's client area from its top-level window's client area. */
static void dk_client_origin(const DkWindow *w, int *x, int *y)
{
    *x = *y = 0;
    for (const DkWindow *c = w; dk_is_child(c); c = c->parent)
    {
        *x += c->rect.left;
        *y += c->rect.top;
    }
}

/* Screen origin of w's client area. */
static void dk_screen_origin(const DkWindow *w, int *x, int *y)
{
    dk_client_origin(w, x, y);
    const DkWindow *top = w;
    while (dk_is_child(top))
    {
        top = top->parent;
    }
    *x += top->rect.left;
    *y += top->rect.top;
}

/* Owned popups (dialogs, message boxes) get a drawn frame and caption; unowned top-level windows fill
 * the screen as the program's main window and have none. */
static int dk_has_frame(const DkWindow *top)
{
    return !dk_is_child(top) && top->owner && (top->style & (WS_CAPTION | WS_DLGFRAME | WS_BORDER));
}

static DkRect dk_frame(const DkWindow *top)
{
    return dk_has_frame(top)
        ? chrome_frame(top->rect)
        : top->rect;
}

static int dk_top_index(const DkWindow *top)
{
    for (u32 i = 0; i < dk.topCount; i++)
    {
        if (dk.top[i] == top)
        {
            return (int)i;
        }
    }
    return -1;
}

static int dk_top_shown(const DkWindow *top)
{
    return (top->style & WS_VISIBLE) && !top->minimized && !top->destroyed;
}

/* Visible client area of w in screen coordinates: inside every ancestor, outside visible children
 * (when clipChildren) and outside every top-level window stacked above its own. */
static void dk_visible_region(DkWindow *w, int clipChildren, DkRegion *out)
{
    out->count = 0;
    int ox, oy;
    dk_screen_origin(w, &ox, &oy);
    DkRect rect = rect_offset(dk_client(w), ox, oy);
    for (DkWindow *a = w; dk_is_child(a); a = a->parent)
    {
        if (!(a->style & WS_VISIBLE))
        {
            return;
        }
        int px, py;
        dk_screen_origin(a->parent, &px, &py);
        rect = rect_intersect(rect, rect_offset(dk_client(a->parent), px, py));
    }
    DkWindow *top = dk_top(w);
    if (!dk_top_shown(top))
    {
        return;
    }
    DkRect screen = {0, 0, dk.screen.width, dk.screen.height};
    region_set(out, rect_intersect(rect, screen));
    if (clipChildren)
    {
        for (DkWindow *c = w->children; c; c = c->sibling)
        {
            if (c->style & WS_VISIBLE)
            {
                region_subtract(out, rect_offset(c->rect, ox, oy));
            }
        }
    }
    int index = dk_top_index(top);
    for (u32 i = index < 0
             ? dk.topCount
             : (u32)index + 1;
         i < dk.topCount; i++)
    {
        if (dk_top_shown(dk.top[i]))
        {
            region_subtract(out, dk_frame(dk.top[i]));
        }
    }
}

/* ---------------------------------------------------------------- painting */

static void dk_invalidate(DkWindow *w, const DkRect *rect, int erase, int children)
{
    if (w->destroyed)
    {
        return;
    }
    DkRect area = rect_intersect(rect
                                     ? *rect
                                     : dk_client(w),
                                 dk_client(w));
    if (rect_empty(area))
    {
        return;
    }
    region_union(&w->update, area);
    w->erase |= erase;
    if (!children)
    {
        return;
    }
    for (DkWindow *c = w->children; c; c = c->sibling)
    {
        if (c->style & WS_VISIBLE)
        {
            DkRect r = rect_intersect(area, c->rect);
            if (!rect_empty(r))
            {
                DkRect local = rect_offset(r, -c->rect.left, -c->rect.top);
                dk_invalidate(c, &local, erase, 1);
            }
        }
    }
}

static void dk_validate(DkWindow *w, const DkRect *rect)
{
    if (!rect)
    {
        w->update.count = 0;
        w->erase = 0;
    }
    else
    {
        region_subtract(&w->update, *rect);
    }
}

/* Screen pixels lost their content (a window above moved away): every window showing there repaints,
 * frames are redrawn, and bare desktop is cleared. */
static void dk_invalidate_screen(DkRect area)
{
    DkRect screen = {0, 0, dk.screen.width, dk.screen.height};
    area = rect_intersect(area, screen);
    if (rect_empty(area))
    {
        return;
    }
    DkRegion bare;
    region_set(&bare, area);
    for (u32 i = 0; i < dk.topCount; i++)
    {
        DkWindow *top = dk.top[i];
        if (!dk_top_shown(top))
        {
            continue;
        }
        DkRect frame = dk_frame(top);
        if (!rect_empty(rect_intersect(frame, area)))
        {
            region_subtract(&bare, frame);
            DkRect local = rect_offset(rect_intersect(area, top->rect), -top->rect.left, -top->rect.top);
            dk_invalidate(top, &local, 1, 1);
            if (dk_has_frame(top))
            {
                top->frameDirty = 1;
            }
        }
    }
    for (u32 i = 0; i < bare.count; i++)
    {
        gdi_screen_fill(bare.r[i], 0x000000);
    }
}

/* What A does in a popup: "A: " and the label of the button it presses. */
static void dk_popup_hint(DkWindow *top, u16 *hint, int capacity)
{
    DkDialog *state = top->dialog;
    if (state && state->buttonA)
    {
        DkWindow *a = dlg_find_control(top, state->buttonA), *b = state->buttonB
            ? dlg_find_control(top, state->buttonB)
            : 0;
        int n = chrome_append(hint, 0, capacity, "A: ");
        n = a && a->text && a->text[0]
            ? chrome_append_label(hint, n, capacity, a->text)
            : chrome_append(hint, n, capacity, "OK");
        if (b && b->text && b->text[0] && !(b->style & WS_DISABLED))
        {
            n = chrome_append(hint, n, capacity, "    B: ");
            chrome_append_label(hint, n, capacity, b->text);
        }
        return;
    }
    int n = chrome_append(hint, 0, capacity, "A: ");
    DkWindow *button = dlg_enter_button(top);
    n = button && button->text && button->text[0]
        ? chrome_append_label(hint, n, capacity, button->text)
        : chrome_append(hint, n, capacity, "OK");
}

/* Draws the frames of owned popups, which the desktop paints itself (see chrome.c). */
static void dk_draw_frames(void)
{
    for (u32 i = 0; i < dk.topCount; i++)
    {
        DkWindow *top = dk.top[i];
        if (!top->frameDirty || !dk_top_shown(top))
        {
            continue;
        }
        top->frameDirty = 0;
        if (!dk_has_frame(top))
        {
            continue;
        }
        DkRect frame = dk_frame(top);
        DkRegion clip;
        region_set(&clip, frame);
        for (u32 j = i + 1; j < dk.topCount; j++)
        {
            if (dk_top_shown(dk.top[j]))
            {
                region_subtract(&clip, dk_frame(dk.top[j]));
            }
        }
        u16 hint[64];
        dk_popup_hint(top, hint, 64);
        chrome_draw(&clip, frame, top->text, hint);
    }
}

static DkWindow *dk_find_paint_in(DkWindow *w, iptr filter)
{
    if (!(w->style & WS_VISIBLE))
    {
        return 0;
    }
    if (w->update.count && (!filter || filter == w->o.handle))
    {
        return w;
    }
    for (DkWindow *c = w->children; c; c = c->sibling)
    {
        DkWindow *found = dk_find_paint_in(c, filter);
        if (found)
        {
            return found;
        }
    }
    return 0;
}

static DkWindow *dk_find_paint(iptr filter)
{
    for (u32 i = 0; i < dk.topCount; i++)
    {
        DkWindow *top = dk.top[i];
        if (dk_top_shown(top))
        {
            DkWindow *found = dk_find_paint_in(top, filter);
            if (found)
            {
                return found;
            }
        }
    }
    return 0;
}

static void dk_update_window(DkWindow *w)
{
    if (w->update.count && (w->style & WS_VISIBLE))
    {
        dk_send(w, WM_PAINT, 0, 0);
        if (!w->destroyed && !w->procedure && !w->builtin)
        {
            w->update.count = 0;
        }
    }
    for (DkWindow *c = w->children; c; c = c->sibling)
    {
        if (!c->destroyed)
        {
            dk_update_window(c);
        }
    }
}

/* ---------------------------------------------------------------- window lifetime */

static void dk_set_text(DkWindow *w, const u16 *text)
{
    static const u16 empty[1];
    u16 *copy = dk_wide_copy(text
                                 ? text
                                 : empty,
                             -1);
    if (!copy)
    {
        return;
    }
    dk_free(w->text);
    w->text = copy;
    if (!dk_is_child(w))
    {
        w->frameDirty = 1;
    }
}

static void dk_place_top_level(DkWindow *w)
{
    /* The program's main window is centered on the screen; owned popups are placed by their creator
     * and kept on screen, frame included. */
    int width = w->rect.right - w->rect.left, height = w->rect.bottom - w->rect.top;
    if (!w->owner)
    {
        int x = (dk.screen.width - width) / 2, y = (dk.screen.height - height) / 2;
        w->rect = rect_make(x > 0
                                ? x
                                : 0,
                            y > 0
                                ? y
                                : 0,
                            width, height);
        return;
    }
    DkRect frame = dk_frame(w);
    int dx = 0, dy = 0;
    if (frame.right > dk.screen.width)
    {
        dx = dk.screen.width - frame.right;
    }
    if (frame.left + dx < 0)
    {
        dx = -frame.left;
    }
    if (frame.bottom > dk.screen.height)
    {
        dy = dk.screen.height - frame.bottom;
    }
    if (frame.top + dy < 0)
    {
        dy = -frame.top;
    }
    w->rect = rect_offset(w->rect, dx, dy);
}

static DkWindow *dk_create_window(u32 exStyle, DkClass *cls, const u16 *title, u32 style, int x, int y,
                                  int width, int height, DkWindow *parent, iptr menuOrId, iptr param,
                                  DkDialog *dialog)
{
    int child = !!(style & WS_CHILD);
    if (child && !parent)
    {
        return 0;
    }
    if (!child && dk.topCount >= DK_TOP_LEVEL)
    {
        hal_log("desktop: too many top-level windows\n");
        return 0;
    }
    if (!child)
    {
        if (x == CW_USEDEFAULT)
        {
            x = y = 0;
        }
        if (width == CW_USEDEFAULT)
        {
            width = dk.screen.width;
            height = dk.screen.height;
        }
    }
    else if (x == CW_USEDEFAULT)
    {
        x = y = 0;
    }
    if (width == CW_USEDEFAULT)
    {
        width = 100;
    }
    if (height == CW_USEDEFAULT)
    {
        height = 100;
    }
    DkWindow *w = dk_alloc(sizeof(DkWindow) + (u32)cls->windowExtra);
    if (!w)
    {
        return 0;
    }
    if (!dk_new_handle(&w->o, DK_WINDOW))
    {
        dk_free(w);
        return 0;
    }
    w->cls = cls;
    w->style = style & ~WS_VISIBLE;
    w->exStyle = exStyle;
    w->parent = child
        ? parent
        : 0;
    w->owner = child || !parent
        ? 0
        : dk_top(parent);
    w->rect = rect_make(x, y, width > 0
                                  ? width
                                  : 0,
                        height > 0
                            ? height
                            : 0);
    w->procedure = cls->procedure;
    w->builtin = cls->builtin;
    w->extra = (u8 *)(w + 1);
    w->extraBytes = cls->windowExtra;
    w->dialog = dialog;
    w->font = dialog
        ? dialog->font
        : 0;
    dk_set_text(w, title);
    if (child)
    {
        w->id = menuOrId;
        DkWindow **tail = &parent->children;
        while (*tail)
        {
            tail = &(*tail)->sibling;
        }
        *tail = w;
    }
    else
    {
        if (menuOrId)
        {
            w->menu = (DkMenu *)dk_object(menuOrId, DK_MENU);
        }
        dk_place_top_level(w);
        dk.top[dk.topCount++] = w;
    }
    /* CREATESTRUCTW (Win64 layout): lpCreateParams, hInstance, hMenu, hwndParent in pointer slots, then
     * cy, cx, y, x, style, lpszName, lpszClass, dwExStyle. */
    iptr create[80 / sizeof(iptr)] = {0};
    u8 *cs = (u8 *)create;
    *(iptr *)(cs + 0) = param;
    *(iptr *)(cs + 8) = 0x400000;
    *(iptr *)(cs + 16) = menuOrId;
    *(iptr *)(cs + 24) = parent
        ? parent->o.handle
        : 0;
    *(int *)(cs + 32) = height;
    *(int *)(cs + 36) = width;
    *(int *)(cs + 40) = y;
    *(int *)(cs + 44) = x;
    *(u32 *)(cs + 48) = style;
    *(iptr *)(cs + 56) = (iptr)w->text;
    *(iptr *)(cs + 64) = (iptr)cls->name;
    *(u32 *)(cs + 72) = exStyle;
    if (!dk_send(w, WM_NCCREATE, 0, (iptr)cs) || w->destroyed)
    {
        dk_destroy_window(w);
        return 0;
    }
    if (dk_send(w, WM_CREATE, 0, (iptr)cs) == -1 || w->destroyed)
    {
        dk_destroy_window(w);
        return 0;
    }
    int cx = w->rect.right - w->rect.left, cy = w->rect.bottom - w->rect.top;
    dk_send(w, WM_SIZE, 0, (iptr)(u32)((cx & 0xFFFF) | (cy & 0xFFFF) << 16));
    dk_send(w, WM_MOVE, 0, (iptr)(u32)((w->rect.left & 0xFFFF) | (w->rect.top & 0xFFFF) << 16));
    if (style & WS_VISIBLE)
    {
        dk_show_window(w, 5);
    }
    return w;
}

static void dk_drop_posted(iptr window)
{
    u32 kept = 0;
    for (u32 i = 0; i < dk.postedCount; i++)
    {
        if (dk.posted[i].window != window)
        {
            dk.posted[kept++] = dk.posted[i];
        }
    }
    dk.postedCount = kept;
    kept = 0;
    for (u32 i = 0; i < dk.hardwareCount; i++)
    {
        if (dk.hardware[i].window != window)
        {
            dk.hardware[kept++] = dk.hardware[i];
        }
    }
    dk.hardwareCount = kept;
}

static int dk_destroy_window(DkWindow *w)
{
    if (w->destroyed)
    {
        return 0;
    }
    if (w->style & WS_VISIBLE)
    {
        dk_set_visible(w, 0);
    }
    for (u32 i = 0; i < dk.topCount; i++)
    {
        DkWindow *owned = dk.top[i];
        if (owned->owner == w && !owned->destroyed)
        {
            dk_destroy_window(owned);
            i = (u32)-1; /* the list changed */
        }
    }
    dk_send(w, WM_DESTROY, 0, 0);
    for (DkWindow *c = w->children; c;)
    {
        DkWindow *next = c->sibling;
        dk_destroy_window(c);
        c = next;
    }
    if (dk.focus && dk_is_within(dk.focus, w))
    {
        dk.focus = 0;
    }
    if (dk.capture && dk_is_within(dk.capture, w))
    {
        dk.capture = 0;
    }
    for (u32 i = 0; i < DK_TIMERS; i++)
    {
        if (dk.timers[i].active && dk.timers[i].window == w->o.handle)
        {
            dk.timers[i].active = 0;
        }
    }
    dk_send(w, WM_NCDESTROY, 0, 0);
    w->destroyed = 1;
    if (dk_is_child(w))
    {
        DkWindow **p = &w->parent->children;
        while (*p && *p != w)
        {
            p = &(*p)->sibling;
        }
        if (*p)
        {
            *p = w->sibling;
        }
    }
    int index = dk_top_index(w);
    if (index >= 0)
    {
        for (u32 i = (u32)index; i + 1 < dk.topCount; i++)
        {
            dk.top[i] = dk.top[i + 1];
        }
        dk.topCount--;
        if (dk.active == w)
        {
            dk.active = 0;
            DkWindow *next = w->owner && !w->owner->destroyed
                ? w->owner
                : 0;
            for (u32 i = dk.topCount; !next && i > 0; i--)
            {
                if (dk.top[i - 1]->style & WS_VISIBLE)
                {
                    next = dk.top[i - 1];
                }
            }
            if (next)
            {
                dk_activate(next, 1);
            }
        }
    }
    dk_drop_posted(w->o.handle);
    gdi_forget_window(w);
    dk_free_handle(w->o.handle);
    /* Callers up the stack may still hold the window; it is freed when the outermost message loop
     * next asks for a message. */
    w->sibling = dk_graveyard;
    dk_graveyard = w;
    return 1;
}

static void dk_bury(void)
{
    while (dk_graveyard)
    {
        DkWindow *w = dk_graveyard;
        dk_graveyard = w->sibling;
        dk_free(w->text);
        dk_free(w->control);
        dk_free(w->dialog);
        dk_free(w);
    }
}

static void dk_set_visible(DkWindow *w, int visible)
{
    if (visible)
    {
        w->style |= WS_VISIBLE;
        dk_invalidate(w, 0, 1, 1);
        if (!dk_is_child(w))
        {
            w->frameDirty = 1;
        }
        return;
    }
    if (dk_is_child(w))
    {
        if (w->parent)
        {
            dk_invalidate(w->parent, &w->rect, 1, 0);
        }
        w->style &= ~WS_VISIBLE;
    }
    else
    {
        DkRect frame = dk_frame(w);
        int wasShown = dk_top_shown(w);
        w->style &= ~WS_VISIBLE;
        if (wasShown)
        {
            dk_invalidate_screen(frame);
        }
    }
    if (dk.focus && dk_is_within(dk.focus, w))
    {
        dk_set_focus(dk_is_child(w)
                         ? w->parent
                         : 0);
    }
}

static int dk_show_window(DkWindow *w, int command)
{
    int was = !!(w->style & WS_VISIBLE), show = command != 0;
    if ((command == 2 || command == 6 || command == 7) && !dk_is_child(w))
    {
        /* Minimizing has no meaning on a console; the window stays as it is. */
        return was;
    }
    if (show != was)
    {
        dk_send(w, WM_SHOWWINDOW, show, 0);
        dk_set_visible(w, show);
        if (show && !dk_is_child(w) && command != 4 && command != 8)
        {
            dk_activate(w, 1);
        }
    }
    return was;
}

static void dk_move_window(DkWindow *w, int x, int y, int width, int height, int move, int size, int notify)
{
    DkRect old = w->rect;
    int oldWidth = old.right - old.left, oldHeight = old.bottom - old.top;
    DkRect rect = rect_make(move
                                ? x
                                : old.left,
                            move
                                ? y
                                : old.top,
                            size
                                ? (width > 0
                                       ? width
                                       : 0)
                                : oldWidth,
                            size
                                ? (height > 0
                                       ? height
                                       : 0)
                                : oldHeight);
    if (!dk_is_child(w))
    {
        DkRect saved = w->rect;
        w->rect = rect;
        dk_place_top_level(w);
        rect = w->rect;
        w->rect = saved;
    }
    if (rect.left == old.left && rect.top == old.top && rect.right == old.right && rect.bottom == old.bottom)
    {
        return;
    }
    if (dk_is_child(w) && (w->style & WS_VISIBLE))
    {
        dk_invalidate(w->parent, &w->rect, 1, 0);
    }
    DkRect oldFrame = dk_frame(w);
    int shown = !dk_is_child(w) && dk_top_shown(w);
    w->rect = rect;
    if (shown)
    {
        w->frameDirty = 1;
        dk_invalidate_screen(oldFrame);
    }
    if (w->style & WS_VISIBLE)
    {
        dk_invalidate(w, 0, 1, 1);
    }
    if (notify)
    {
        if (rect.left != old.left || rect.top != old.top)
        {
            dk_send(w, WM_MOVE, 0, (iptr)(u32)((rect.left & 0xFFFF) | (rect.top & 0xFFFF) << 16));
        }
        int cx = rect.right - rect.left, cy = rect.bottom - rect.top;
        if (cx != oldWidth || cy != oldHeight)
        {
            dk_send(w, WM_SIZE, 0, (iptr)(u32)((cx & 0xFFFF) | (cy & 0xFFFF) << 16));
        }
    }
}

static void dk_enable_window(DkWindow *w, int enable)
{
    int enabled = !(w->style & WS_DISABLED);
    if (enabled == !!enable)
    {
        return;
    }
    if (dk_is_child(w))
    {
        /* A popup's footer may name this control (a hidden push button). */
        dk_top(w)->frameDirty = 1;
    }
    if (enable)
    {
        w->style &= ~WS_DISABLED;
    }
    else
    {
        w->style |= WS_DISABLED;
        if (dk.focus && dk_is_within(dk.focus, w))
        {
            dk_set_focus(0);
        }
        if (dk.capture && dk_is_within(dk.capture, w))
        {
            dk.capture = 0;
        }
    }
    dk_send(w, WM_ENABLE, !!enable, 0);
    if (dk_is_child(w))
    {
        dk_invalidate(w, 0, 1, 1);
    }
}

static DkWindow *dk_set_focus(DkWindow *w)
{
    DkWindow *old = dk.focus;
    if (w == old || (w && w->destroyed))
    {
        return old;
    }
    if (w && (dk_top(w)->style & WS_DISABLED) && !dk_top(w)->dialog)
    {
        return old;
    }
    dk.focus = w;
    if (w)
    {
        dk_top(w)->frameDirty = 1;
    }
    if (old && !old->destroyed)
    {
        dk_top(old)->frameDirty = 1;
    }
    if (old && !old->destroyed)
    {
        dk_send(old, WM_KILLFOCUS, w
                                       ? w->o.handle
                                       : 0,
                0);
    }
    if (w && dk.focus == w)
    {
        dk_top(w)->lastFocus = w;
        if (dk.active != dk_top(w))
        {
            dk_activate(dk_top(w), 0);
        }
        dk_send(w, WM_SETFOCUS, old && !old->destroyed
                                    ? old->o.handle
                                    : 0,
                0);
    }
    return old;
}

static void dk_activate(DkWindow *top, int focus)
{
    if (dk.active == top || top->destroyed)
    {
        return;
    }
    DkWindow *old = dk.active;
    dk.active = top;
    /* The active window comes to the front of the stacking order. */
    int index = dk_top_index(top);
    if (index >= 0 && (u32)index + 1 < dk.topCount)
    {
        for (u32 i = (u32)index; i + 1 < dk.topCount; i++)
        {
            dk.top[i] = dk.top[i + 1];
        }
        dk.top[dk.topCount - 1] = top;
        dk_invalidate(top, 0, 1, 1);
    }
    top->frameDirty = 1;
    if (old && !old->destroyed)
    {
        old->frameDirty = 1;
        dk_send(old, WM_ACTIVATE, 0, top->o.handle);
    }
    else
    {
        dk_send(top, WM_ACTIVATEAPP, 1, 0);
    }
    dk_send(top, WM_ACTIVATE, 1, old && !old->destroyed
                                     ? old->o.handle
                                     : 0);
    if (focus && dk.active == top)
    {
        DkWindow *target = top->lastFocus && !top->lastFocus->destroyed && dk_is_within(top->lastFocus, top)
            ? top->lastFocus
            : top;
        if (!top->dialog || target != top)
        {
            dk_set_focus(target);
        }
    }
}

/* ---------------------------------------------------------------- messages */

static iptr dk_send(DkWindow *w, u32 message, iptr wparam, iptr lparam)
{
    if (w->destroyed && message != WM_NCDESTROY)
    {
        return 0;
    }
    if (w->builtin)
    {
        return w->builtin(w, message, wparam, lparam);
    }
    if (!w->procedure)
    {
        return dk_def_window_proc(w, message, wparam, lparam);
    }
    return ((DkProcedure)w->procedure)(w->o.handle, message, wparam, lparam);
}

static void dk_post(iptr window, u32 message, iptr wparam, iptr lparam)
{
    if (dk.postedCount >= DK_POSTED)
    {
        hal_log("desktop: message queue full\n");
        return;
    }
    DkMsg m = {window, message, wparam, lparam, dk_now(), 0, 0};
    dk.posted[dk.postedCount++] = m;
}

static int dk_matches(const DkMsg *m, iptr filter, u32 min, u32 max)
{
    return (!filter || m->window == filter) && ((!min && !max) || (m->message >= min && m->message <= max));
}

static int dk_key_down(int vk)
{
    return !!(dk.keys[vk & 0xFF] & 0x80);
}

static void dk_set_key(int vk, int down)
{
    vk &= 0xFF;
    if (down)
    {
        if (!(dk.keys[vk] & 0x80))
        {
            dk.keys[vk] ^= 1;
        }
        dk.keys[vk] |= 0x80;
    }
    else
    {
        dk.keys[vk] &= 0x7F;
    }
}

/* Keyboard input is queued against its top-level window and goes to whichever of its windows has the
 * focus when the program retrieves it. */
static DkMsg dk_resolve_keyboard(DkMsg m)
{
    if (m.message < WM_KEYDOWN || m.message > WM_SYSKEYUP)
    {
        return m;
    }
    DkWindow *top = dk_window(m.window);
    if (top && dk.focus && dk_top(dk.focus) == top)
    {
        m.window = dk.focus->o.handle;
    }
    return m;
}

static void dk_queue_key(DkWindow *top, int key, int down, int repeat)
{
    if (!top || ((top->style & WS_DISABLED) && !top->dialog) || dk.hardwareCount >= DK_HARDWARE)
    {
        return;
    }
    u32 lparam = 1 | (u32)(key & 0xFF) << 16 | (repeat || !down
                                                     ? 1u << 30
                                                     : 0) |
        (down
             ? 0
             : 1u << 31);
    DkMsg m = {top->o.handle, down
                                  ? WM_KEYDOWN
                                  : WM_KEYUP,
               key, (iptr)lparam, dk_now(), 0, 0};
    dk.hardware[dk.hardwareCount++] = m;
}

/* The window keyboard input goes to: the active window, or the enabled popup a disabled one owns. */
static DkWindow *dk_input_window(void)
{
    DkWindow *target = dk.active;
    if (!target)
    {
        for (u32 i = dk.topCount; i > 0 && !target; i--)
        {
            if (dk.top[i - 1]->style & WS_VISIBLE)
            {
                target = dk.top[i - 1];
            }
        }
    }
    for (u32 guard = 0; target && (target->style & WS_DISABLED) && guard < DK_TOP_LEVEL; guard++)
    {
        DkWindow *popup = 0;
        for (u32 i = 0; i < dk.topCount; i++)
        {
            if (dk.top[i]->owner == target && (dk.top[i]->style & WS_VISIBLE))
            {
                popup = dk.top[i];
            }
        }
        if (!popup)
        {
            break;
        }
        target = popup;
    }
    return target;
}

static int dk_in_dialog(DkWindow *w)
{
    return w && (w->dialog || w->owner);
}

/* Pad buttons to keys. In the program's own windows the profile maps buttons to virtual keys. In popups
 * whose push buttons the footer stands in for (dlg_take_buttons), A and B press those buttons and up/down
 * are arrows (for lists). In other popups A is Enter, which presses the button the footer names, up/down
 * are arrows and left/right move between controls. */
static void dk_pad_keys(u16 pressed, u16 released, DkWindow *target)
{
    DkWindow *popup = target;
    while (popup && !popup->dialog && dk_is_child(popup))
    {
        popup = popup->parent;
    }
    if (dk_in_dialog(target))
    {
        /* A game key pressed before a dialog opened (e.g. the move that ends the level) and released
         * while it is up must still go up and stop repeating, or the game sees it held once the dialog
         * closes. */
        for (u32 bit = 0; bit < 16; bit++)
        {
            u16 key = dk.profile.keys[bit];
            if (key && !(key & (DK_PROFILE_CONTROL | DK_PROFILE_SHIFT)) && (released & (1u << bit)))
            {
                dk_queue_key(target, key, 0, 0);
                if (dk.heldKey == key)
                {
                    dk.heldKey = 0;
                }
            }
        }
    }
    if (dk_in_dialog(target) && popup && popup->dialog && popup->dialog->buttonA)
    {
        static const struct
        {
            u16 button, key;
        } arrows[] = {{PAD_UP, VK_UP}, {PAD_DOWN, VK_DOWN}};
        for (u32 i = 0; i < 2; i++)
        {
            if (pressed & arrows[i].button)
            {
                dk_queue_key(target, arrows[i].key, 1, 0);
                dk.heldKey = arrows[i].key;
                dk.heldNext = dk_now() + 400;
            }
            if (released & arrows[i].button)
            {
                dk_queue_key(target, arrows[i].key, 0, 0);
                if (dk.heldKey == arrows[i].key)
                {
                    dk.heldKey = 0;
                }
            }
        }
        if (pressed & PAD_A)
        {
            dlg_press(popup, popup->dialog->buttonA);
        }
        else if (pressed & PAD_B)
        {
            dlg_press(popup, popup->dialog->buttonB);
        }
        return;
    }
    if (dk_in_dialog(target))
    {
        static const struct
        {
            u16 button, key;
        } map[] = {{PAD_A, VK_RETURN}, {PAD_UP, VK_UP}, {PAD_DOWN, VK_DOWN}};
        for (u32 i = 0; i < sizeof(map) / sizeof(map[0]); i++)
        {
            if (pressed & map[i].button)
            {
                dk_queue_key(target, map[i].key, 1, 0);
                dk.heldKey = map[i].key;
                dk.heldNext = dk_now() + 400;
            }
            if (released & map[i].button)
            {
                dk_queue_key(target, map[i].key, 0, 0);
                if (dk.heldKey == map[i].key)
                {
                    dk.heldKey = 0;
                }
            }
        }
        if (pressed & (PAD_LEFT | PAD_RIGHT))
        {
            int back = !!(pressed & PAD_LEFT);
            if (back)
            {
                dk_queue_key(target, VK_SHIFT, 1, 0);
            }
            dk_queue_key(target, VK_TAB, 1, 0);
            dk_queue_key(target, VK_TAB, 0, 0);
            if (back)
            {
                dk_queue_key(target, VK_SHIFT, 0, 0);
            }
        }
        return;
    }
    for (u32 bit = 0; bit < 16; bit++)
    {
        u16 key = dk.profile.keys[bit], mask = (u16)(1u << bit);
        if (!key)
        {
            continue;
        }
        if (key & (DK_PROFILE_CONTROL | DK_PROFILE_SHIFT))
        {
            /* A chord (such as an accelerator) is typed once per press: modifiers down, the key down and
             * up, modifiers up. It does not repeat while held. */
            if (pressed & mask)
            {
                if (key & DK_PROFILE_CONTROL)
                {
                    dk_queue_key(target, VK_CONTROL, 1, 0);
                }
                if (key & DK_PROFILE_SHIFT)
                {
                    dk_queue_key(target, VK_SHIFT, 1, 0);
                }
                dk_queue_key(target, key & 0xFF, 1, 0);
                dk_queue_key(target, key & 0xFF, 0, 0);
                if (key & DK_PROFILE_SHIFT)
                {
                    dk_queue_key(target, VK_SHIFT, 0, 0);
                }
                if (key & DK_PROFILE_CONTROL)
                {
                    dk_queue_key(target, VK_CONTROL, 0, 0);
                }
            }
            continue;
        }
        if (pressed & mask)
        {
            dk_queue_key(target, key, 1, 0);
            dk.heldKey = key;
            dk.heldNext = dk_now() + (u32)(dk.keyboardDelay + 1) * 250;
        }
        if (released & mask)
        {
            dk_queue_key(target, key, 0, 0);
            if (dk.heldKey == key)
            {
                dk.heldKey = 0;
            }
        }
    }
}

static void dk_repeat_held_key(void)
{
    if (!dk.heldKey || dk.hardwareCount || (s32)(dk_now() - dk.heldNext) < 0)
    {
        return;
    }
    DkWindow *target = dk_input_window();
    if (!target)
    {
        dk.heldKey = 0;
        return;
    }
    dk.heldNext = dk_now() + 33;
    dk_queue_key(target, dk.heldKey, 1, 1);
}

/* A controller state as buttons, with the stick acting as the D-pad when the profile says so. */
static u16 dk_pad_bits(const HalPad *pad)
{
    u16 buttons = pad->buttons;
    if (dk.profile.stickAsDpad)
    {
        if (pad->x <= -40)
        {
            buttons |= PAD_LEFT;
        }
        else if (pad->x >= 40)
        {
            buttons |= PAD_RIGHT;
        }
        if (pad->y >= 40)
        {
            buttons |= PAD_UP;
        }
        else if (pad->y <= -40)
        {
            buttons |= PAD_DOWN;
        }
    }
    return buttons;
}

/* The buttons held now. */
static u16 dk_read_pad(void)
{
    HalPad pad;
    hal_pad_read(&pad);
    return dk_pad_bits(&pad);
}

/* Takes the next queued change of controller state as buttons; returns 0 when there is none. */
static int dk_next_pad(u16 *buttons)
{
    HalPad pad;
    for (;;)
    {
        if (!hal_pad_next(&pad))
        {
            return 0;
        }
        u16 next = dk_pad_bits(&pad);
        if (next != *buttons)
        {
            *buttons = next;
            return 1;
        }
    }
}

/* Every button pressed since buttons was last brought up to date (which this does), in any order. */
static u16 dk_take_presses(u16 *buttons)
{
    u16 pressed = 0, previous = *buttons;
    while (dk_next_pad(buttons))
    {
        pressed |= *buttons & ~previous;
        previous = *buttons;
    }
    return pressed;
}

/* Turns every queued change of controller state into key messages, in order, or opens the menu on Start. */
static void dk_poll_input(void)
{
    u16 previous = dk.padButtons;
    while (dk_next_pad(&dk.padButtons))
    {
        u16 buttons = dk.padButtons, pressed = buttons & ~previous, released = previous & ~buttons;
        previous = buttons;
        DkWindow *target = dk_input_window();
        if ((pressed & PAD_START) && !dk.menuOpen && target && !dk_in_dialog(target) && target->menu)
        {
            menu_overlay_run(target);
            /* Buttons used in the menu, or held when it closes, must not leak into the program; game keys
             * held when it opened and let go inside it go up now. */
            hal_pad_flush();
            dk.padButtons = dk_read_pad();
            dk.heldKey = 0;
            u16 letGo = buttons & ~pressed & ~dk.padButtons & ~PAD_START;
            DkWindow *after = dk_input_window();
            if (letGo && after)
            {
                dk_pad_keys(0, letGo, after);
            }
            return;
        }
        if (target)
        {
            dk_pad_keys(pressed & ~PAD_START, released & ~PAD_START, target);
        }
    }
}

/* The PeekMessage core: posted, input, paint, timer, quit. */
static int dk_get_message(DkMsg *m, iptr filter, u32 min, u32 max, int remove)
{
    if (!dk_dispatch_depth)
    {
        dk_bury();
    }
    dk_poll_input();
    dk_repeat_held_key();
    audio_poll();
    for (u32 i = 0; i < dk.postedCount; i++)
    {
        if (dk_matches(&dk.posted[i], filter, min, max))
        {
            *m = dk.posted[i];
            if (remove)
            {
                for (u32 j = i; j + 1 < dk.postedCount; j++)
                {
                    dk.posted[j] = dk.posted[j + 1];
                }
                dk.postedCount--;
            }
            return 1;
        }
    }
    if (dk.hardwareCount)
    {
        DkMsg input = dk_resolve_keyboard(dk.hardware[0]);
        if (dk_matches(&input, filter, min, max))
        {
            *m = input;
            if (remove)
            {
                for (u32 j = 0; j + 1 < dk.hardwareCount; j++)
                {
                    dk.hardware[j] = dk.hardware[j + 1];
                }
                dk.hardwareCount--;
                if (input.message == WM_KEYDOWN || input.message == WM_SYSKEYDOWN)
                {
                    dk_set_key((int)input.wparam, 1);
                }
                else if (input.message == WM_KEYUP || input.message == WM_SYSKEYUP)
                {
                    dk_set_key((int)input.wparam, 0);
                }
            }
            return 1;
        }
    }
    dk_draw_frames();
    if ((!min && !max) || (WM_PAINT >= min && WM_PAINT <= max))
    {
        DkWindow *paint = dk_find_paint(filter);
        if (paint)
        {
            DkMsg p = {paint->o.handle, WM_PAINT, 0, 0, dk_now(), 0, 0};
            *m = p;
            return 1;
        }
    }
    if ((!min && !max) || (WM_TIMER >= min && WM_TIMER <= max))
    {
        u32 now = dk_now();
        for (u32 n = 0; n < DK_TIMERS; n++)
        {
            /* Round-robin from the last serviced timer keeps timers fair. */
            u32 i = (dk.nextTimer + n) % DK_TIMERS;
            DkTimer *t = &dk.timers[i];
            if (t->active && (s32)(now - t->due) >= 0 && (!filter || t->window == filter))
            {
                DkMsg tm = {t->window, WM_TIMER, (iptr)t->id, t->procedure, now, 0, 0};
                *m = tm;
                if (remove)
                {
                    t->due = now + t->interval;
                    dk.nextTimer = i + 1;
                }
                return 1;
            }
        }
    }
    if (dk.quit && !filter)
    {
        DkMsg q = {0, WM_QUIT, dk.quitCode, 0, dk_now(), 0, 0};
        *m = q;
        if (remove)
        {
            dk.quit = 0;
        }
        return 1;
    }
    return 0;
}

/* When the next timer is due, if any. */
static int dk_next_timer(u32 *due)
{
    int any = 0;
    for (u32 i = 0; i < DK_TIMERS; i++)
    {
        const DkTimer *t = &dk.timers[i];
        if (t->active && (!any || (s32)(t->due - *due) < 0))
        {
            *due = t->due;
            any = 1;
        }
    }
    return any;
}

/* Called when the program found no message. Waits for the next video field and shows what was drawn, or
 * returns sooner when a timer falls due or the controller changes, so neither waits for the screen. */
static void dk_idle(void)
{
    u32 frame = hal_video_frame(), due = 0;
    int timed = dk_next_timer(&due);
    while (hal_video_frame() == frame)
    {
        if (hal_pad_pending() || (timed && (s32)(dk_now() - due) >= 0))
        {
            return;
        }
    }
    dk_present(0);
}

static iptr dk_dispatch(const DkMsg *m)
{
    if (m->message == WM_TIMER && m->lparam)
    {
        dk_dispatch_depth++;
        ((DkTimerProcedure)m->lparam)(m->window, m->message, m->wparam, dk_now());
        dk_dispatch_depth--;
        return 0;
    }
    DkWindow *w = dk_window(m->window);
    if (!w)
    {
        return 0;
    }
    dk_dispatch_depth++;
    iptr result = dk_send(w, m->message, m->wparam, m->lparam);
    dk_dispatch_depth--;
    if (m->message == WM_PAINT && !w->destroyed && w->update.count && w->procedure)
    {
        /* A procedure that ignored WM_PAINT still validates through DefWindowProc in Win32; never let
         * an unhandled region spin the loop. */
        w->update.count = 0;
    }
    return result;
}

/* Only the pad produces keys, and none of its keys are characters, so there is nothing to translate
 * except Enter, Escape and Tab in dialogs. */
static int dk_translate(const DkMsg *m)
{
    if (m->message != WM_KEYDOWN)
    {
        return 0;
    }
    u32 vk = (u32)m->wparam;
    int control = dk_key_down(VK_CONTROL), shift = dk_key_down(VK_SHIFT);
    u16 ch = vk == VK_RETURN
        ? '\r'
        : vk == VK_ESCAPE
            ? 0x1B
            : vk == VK_TAB
                ? '\t'
                : vk == VK_SPACE
                    ? ' '
                    : 0;
    if (vk >= 'A' && vk <= 'Z')
    {
        /* As in Windows: Ctrl+letter is the control character (Ctrl+N is 0x0E), otherwise the letter in
         * the case Shift gives it. */
        ch = (u16)(control
                       ? vk - 'A' + 1
                       : shift
                           ? vk
                           : vk + 32);
    }
    else if (vk >= '0' && vk <= '9' && !control && !shift)
    {
        ch = (u16)vk;
    }
    if (!ch || dk.postedCount >= DK_POSTED)
    {
        return 0;
    }
    for (u32 i = dk.postedCount; i > 0; i--)
    {
        dk.posted[i] = dk.posted[i - 1];
    }
    DkMsg c = *m;
    c.message = WM_CHAR;
    c.wparam = ch;
    dk.posted[0] = c;
    dk.postedCount++;
    return 1;
}

/* ---------------------------------------------------------------- timers */

static u32 dk_set_timer(iptr window, u32 id, u32 interval, iptr procedure)
{
    if (window && !dk_window(window))
    {
        return 0;
    }
    static u32 anonymous = 0x7F00;
    if (!window)
    {
        id = anonymous++;
    }
    if (interval < 10)
    {
        interval = 10;
    }
    DkTimer *timer = 0;
    for (u32 i = 0; i < DK_TIMERS && !timer; i++)
    {
        if (dk.timers[i].active && dk.timers[i].window == window && dk.timers[i].id == id)
        {
            timer = &dk.timers[i];
        }
    }
    for (u32 i = 0; i < DK_TIMERS && !timer; i++)
    {
        if (!dk.timers[i].active)
        {
            timer = &dk.timers[i];
        }
    }
    if (!timer)
    {
        hal_log("desktop: too many timers\n");
        return 0;
    }
    timer->active = 1;
    timer->window = window;
    timer->id = id;
    timer->interval = interval;
    timer->procedure = procedure;
    timer->due = dk_now() + interval;
    return window
        ? (id
               ? id
               : 1)
        : id;
}

static int dk_kill_timer(iptr window, u32 id)
{
    int found = 0;
    for (u32 i = 0; i < DK_TIMERS; i++)
    {
        if (dk.timers[i].active && dk.timers[i].window == window && dk.timers[i].id == id)
        {
            dk.timers[i].active = 0;
            found = 1;
        }
    }
    return found;
}

/* ---------------------------------------------------------------- scrolling */

static void dk_scroll_window(DkWindow *w, int dx, int dy, const DkRect *scroll, const DkRect *clipRect)
{
    int ox, oy;
    dk_screen_origin(w, &ox, &oy);
    DkRect area = rect_intersect(rect_intersect(scroll
                                                    ? *scroll
                                                    : dk_client(w),
                                                clipRect
                                                    ? *clipRect
                                                    : dk_client(w)),
                                 dk_client(w));
    if (rect_empty(area))
    {
        return;
    }
    DkRegion visible;
    dk_visible_region(w, 0, &visible);
    DkRect target = rect_offset(area, ox, oy);
    DkRect moved = rect_intersect(rect_offset(target, dx, dy), target);
    if (!rect_empty(moved))
    {
        u16 *p = dk.screen.pixels;
        int stride = dk.screen.stride;
        int width = moved.right - moved.left, height = moved.bottom - moved.top;
        if (visible.count == 1)
        {
            /* The usual case: moved in place, rows in the order that reads each source row before it is
             * overwritten, and each row with memmove for the sideways overlap. */
            DkRect r = rect_intersect(visible.r[0], moved);
            for (int i = 0; !rect_empty(r) && i < r.bottom - r.top; i++)
            {
                int y = dy > 0
                    ? r.bottom - 1 - i
                    : r.top + i;
                hal_memmove(p + y * stride + r.left, p + (y - dy) * stride + r.left - dx,
                            (u32)(r.right - r.left) * 2);
            }
        }
        else
        {
            /* Several visible parts may read each other's pixels: copy from a snapshot. */
            u16 *buffer = n64_heap_alloc((u32)(width * height) * 2, 0);
            if (!buffer)
            {
                hal_log_hex("desktop: out of memory; request", (u32)(width * height) * 2);
            }
            for (int y = 0; buffer && y < height; y++)
            {
                hal_memcpy(buffer + y * width, p + (moved.top - dy + y) * stride + moved.left - dx, (u32)width * 2);
            }
            for (u32 v = 0; buffer && v < visible.count; v++)
            {
                DkRect r = rect_intersect(visible.r[v], moved);
                for (int y = r.top; y < r.bottom; y++)
                {
                    hal_memcpy(p + y * stride + r.left, buffer + (y - moved.top) * width + r.left - moved.left,
                               (u32)(r.right - r.left) * 2);
                }
            }
            dk_free(buffer);
        }
        dk_mark_dirty(moved);
    }
    DkRegion exposed;
    region_set(&exposed, area);
    region_subtract(&exposed, rect_offset(moved, -ox, -oy));
    DkRegion pending = w->update;
    region_intersect_rect(&pending, area);
    region_offset(&pending, dx, dy);
    for (u32 i = 0; i < exposed.count; i++)
    {
        dk_invalidate(w, &exposed.r[i], 1, 0);
    }
    for (u32 i = 0; i < pending.count; i++)
    {
        dk_invalidate(w, &pending.r[i], 1, 0);
    }
    if (!scroll)
    {
        for (DkWindow *c = w->children; c; c = c->sibling)
        {
            c->rect = rect_offset(c->rect, dx, dy);
        }
    }
}

/* ---------------------------------------------------------------- default procedure */

static iptr dk_def_window_proc(DkWindow *w, u32 message, iptr wparam, iptr lparam)
{
    switch (message)
    {
    case WM_NCCREATE:
        return 1;
    case WM_CLOSE:
        dk_destroy_window(w);
        return 0;
    case WM_PAINT:
    {
        iptr dc = gdi_begin_paint(w, 0);
        gdi_release_dc(dc);
        return 0;
    }
    case WM_ERASEBKGND:
        gdi_erase(w, wparam, w->cls->background);
        return w->cls->background
            ? 1
            : 0;
    case WM_SETTEXT:
        dk_set_text(w, (const u16 *)lparam);
        if (dk_is_child(w))
        {
            dk_invalidate(w, 0, 1, 1);
        }
        return 1;
    case WM_GETTEXT:
        return dk_copy_text(w->text, lparam, (int)wparam);
    case WM_GETTEXTLENGTH:
        return (iptr)dk_wide_length(w->text);
    case WM_SETFONT:
        w->font = wparam;
        if (lparam)
        {
            dk_invalidate(w, 0, 1, 1);
        }
        return 0;
    case WM_GETFONT:
        return w->font;
    case WM_SYSCOMMAND:
        if ((wparam & 0xFFF0) == 0xF060)
        {
            dk_post(dk_top(w)->o.handle, WM_CLOSE, 0, 0);
        }
        return 0;
    default:
        if (message >= WM_CTLCOLORMSGBOX && message <= WM_CTLCOLORSTATIC)
        {
            DkDc *dc = (DkDc *)dk_object(wparam, DK_DC);
            int white = message == WM_CTLCOLOREDIT || message == WM_CTLCOLORLISTBOX;
            if (dc)
            {
                dc->textColor = dk_system_color(COLOR_WINDOWTEXT);
                dc->bkColor = dk_system_color(white
                                                  ? COLOR_WINDOW
                                                  : COLOR_BTNFACE);
            }
            return gdi_system_brush(white
                                        ? COLOR_WINDOW
                                        : COLOR_BTNFACE);
        }
        return 0;
    }
}

/* ---------------------------------------------------------------- window data */

static iptr dk_get_window_long(DkWindow *w, int index)
{
    switch (index)
    {
    case -4:
        return w->procedure;
    case -6:
        return 0x400000;
    case -8:
        return dk_is_child(w)
            ? w->parent->o.handle
            : w->owner
                ? w->owner->o.handle
                : 0;
    case -12:
        return w->id;
    case -16:
        return (iptr)w->style;
    case -20:
        return (iptr)w->exStyle;
    case -21:
        return w->userData;
    }
    if (index >= 0 && index + 4 <= w->extraBytes)
    {
        const u8 *p = w->extra + index;
        return (iptr)((u32)p[0] << 24 | (u32)p[1] << 16 | (u32)p[2] << 8 | p[3]);
    }
    return 0;
}

static iptr dk_set_window_long(DkWindow *w, int index, iptr value)
{
    iptr old = dk_get_window_long(w, index);
    switch (index)
    {
    case -4:
        w->procedure = value;
        w->builtin = 0;
        break;
    case -12:
        w->id = value;
        break;
    case -16:
        w->style = (u32)value;
        break;
    case -20:
        w->exStyle = (u32)value;
        break;
    case -21:
        w->userData = value;
        break;
    default:
        if (index >= 0 && index + 4 <= w->extraBytes)
        {
            u8 *p = w->extra + index;
            u32 v = (u32)value;
            p[0] = (u8)(v >> 24);
            p[1] = (u8)(v >> 16);
            p[2] = (u8)(v >> 8);
            p[3] = (u8)v;
        }
        else
        {
            return 0;
        }
    }
    return old;
}
