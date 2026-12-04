/* Menus, accelerators and the full-screen menu the Start button opens. Menu data follows
 * Win16.Desktop/DesktopMenus.cs; instead of a host menu bar, the program's menu is drawn over the whole
 * screen from its live state (check marks and grayed items included) and driven with the pad. While it is
 * open the program is suspended and its clock stops. */

static iptr menu_create(int popup)
{
    DkMenu *menu = dk_alloc(sizeof(DkMenu));
    if (!menu)
    {
        return 0;
    }
    menu->popup = popup;
    if (!dk_new_handle(&menu->o, DK_MENU))
    {
        dk_free(menu);
        return 0;
    }
    return menu->o.handle;
}

static int menu_append(iptr handle, u32 flags, iptr item, const u16 *text)
{
    DkMenu *menu = (DkMenu *)dk_object(handle, DK_MENU);
    if (!menu)
    {
        return 0;
    }
    if (menu->count == menu->capacity)
    {
        int capacity = menu->capacity
            ? menu->capacity * 2
            : 8;
        DkMenuEntry *items = dk_alloc((u32)capacity * sizeof(DkMenuEntry));
        if (!items)
        {
            return 0;
        }
        for (int i = 0; i < menu->count; i++)
        {
            items[i] = menu->items[i];
        }
        dk_free(menu->items);
        menu->items = items;
        menu->capacity = capacity;
    }
    DkMenuEntry *entry = &menu->items[menu->count++];
    static const u16 empty[1];
    entry->flags = flags;
    entry->text = dk_wide_copy(text
                                   ? text
                                   : empty,
                               -1);
    entry->popup = 0;
    entry->id = 0;
    if (flags & MF_POPUP)
    {
        entry->popup = (DkMenu *)dk_object(item, DK_MENU);
    }
    else
    {
        entry->id = item;
    }
    return 1;
}

static int menu_destroy(iptr handle)
{
    DkMenu *menu = (DkMenu *)dk_object(handle, DK_MENU);
    if (!menu)
    {
        return 0;
    }
    for (int i = 0; i < menu->count; i++)
    {
        if (menu->items[i].popup)
        {
            menu_destroy(menu->items[i].popup->o.handle);
        }
        dk_free(menu->items[i].text);
    }
    for (u32 i = 0; i < dk.topCount; i++)
    {
        if (dk.top[i]->menu == menu)
        {
            dk.top[i]->menu = 0;
        }
    }
    dk_free_handle(handle);
    dk_free(menu->items);
    dk_free(menu);
    return 1;
}

static DkMenuEntry *menu_find(DkMenu *menu, u32 item, u32 flags)
{
    if (flags & MF_BYPOSITION)
    {
        return item < (u32)menu->count
            ? &menu->items[item]
            : 0;
    }
    for (int i = 0; i < menu->count; i++)
    {
        DkMenuEntry *entry = &menu->items[i];
        if (!entry->popup && (u32)entry->id == item && !(entry->flags & MF_SEPARATOR))
        {
            return entry;
        }
        if (entry->popup)
        {
            DkMenuEntry *nested = menu_find(entry->popup, item, flags);
            if (nested)
            {
                return nested;
            }
        }
    }
    return 0;
}

static int menu_check(iptr handle, u32 item, u32 flags)
{
    DkMenu *menu = (DkMenu *)dk_object(handle, DK_MENU);
    DkMenuEntry *entry = menu
        ? menu_find(menu, item, flags)
        : 0;
    if (!entry)
    {
        return -1;
    }
    int previous = (int)(entry->flags & MF_CHECKED);
    entry->flags = (entry->flags & ~MF_CHECKED) | (flags & MF_CHECKED);
    return previous;
}

static int menu_enable(iptr handle, u32 item, u32 flags)
{
    DkMenu *menu = (DkMenu *)dk_object(handle, DK_MENU);
    DkMenuEntry *entry = menu
        ? menu_find(menu, item, flags)
        : 0;
    if (!entry)
    {
        return -1;
    }
    int previous = (int)(entry->flags & (MF_GRAYED | MF_DISABLED));
    entry->flags = (entry->flags & ~(MF_GRAYED | MF_DISABLED)) | (flags & (MF_GRAYED | MF_DISABLED));
    return previous;
}

static iptr menu_sub(iptr handle, int position)
{
    DkMenu *menu = (DkMenu *)dk_object(handle, DK_MENU);
    return menu && position >= 0 && position < menu->count && menu->items[position].popup
        ? menu->items[position].popup->o.handle
        : 0;
}

/* ---------------------------------------------------------------- accelerators */

static iptr accel_create(const u8 *entries, int count)
{
    if (count <= 0 || count > 4096)
    {
        return 0;
    }
    DkAccel *table = dk_alloc(sizeof(DkAccel) + (u32)count * sizeof(table->entries[0]));
    if (!table)
    {
        return 0;
    }
    table->count = count;
    for (int i = 0; i < count; i++)
    {
        const u8 *at = entries + i * 6;
        table->entries[i].flags = at[0];
        table->entries[i].key = ui_get16(at + 2);
        table->entries[i].command = ui_get16(at + 4);
    }
    if (!dk_new_handle(&table->o, DK_ACCEL))
    {
        dk_free(table);
        return 0;
    }
    return table->o.handle;
}

static int accel_translate(DkWindow *window, iptr handle, const DkMsg *m)
{
    DkAccel *table = (DkAccel *)dk_object(handle, DK_ACCEL);
    if (!table || (m->message != WM_KEYDOWN && m->message != WM_SYSKEYDOWN && m->message != WM_CHAR &&
                   m->message != WM_SYSCHAR))
    {
        return 0;
    }
    int shift = dk_key_down(VK_SHIFT), control = dk_key_down(VK_CONTROL),
        alt = m->message == WM_SYSKEYDOWN || m->message == WM_SYSCHAR;
    for (int i = 0; i < table->count; i++)
    {
        u8 flags = table->entries[i].flags;
        u16 key = table->entries[i].key, command = table->entries[i].command;
        if (flags & 1)
        {
            if ((m->message != WM_KEYDOWN && m->message != WM_SYSKEYDOWN) || key != (u16)m->wparam ||
                !!(flags & 4) != shift || !!(flags & 8) != control || !!(flags & 0x10) != alt)
            {
                continue;
            }
        }
        else if ((m->message != WM_CHAR && m->message != WM_SYSCHAR) || key != (u16)m->wparam ||
                 !!(flags & 0x10) != alt)
        {
            continue;
        }
        if (window->style & WS_DISABLED)
        {
            return 1;
        }
        DkMenuEntry *entry = window->menu
            ? menu_find(window->menu, command, 0)
            : 0;
        if (entry)
        {
            /* As if the menu were opened, so the program can update the item first (as Windows does). */
            dk_send(window, WM_INITMENU, window->menu->o.handle, 0);
            for (int p = 0; p < window->menu->count && !window->destroyed; p++)
            {
                DkMenu *popup = window->menu->items[p].popup;
                if (popup && menu_find(popup, command, 0))
                {
                    dk_send(window, WM_INITMENUPOPUP, popup->o.handle, p);
                    break;
                }
            }
            if (window->destroyed || !window->menu)
            {
                return 1;
            }
            entry = menu_find(window->menu, command, 0);
        }
        if (entry && (entry->flags & (MF_GRAYED | MF_DISABLED)))
        {
            return 1;
        }
        dk_send(window, WM_COMMAND, (iptr)(u32)(command | 1u << 16), 0);
        return 1;
    }
    return 0;
}

/* ---------------------------------------------------------------- the Start menu */

#define OVERLAY_ITEMS 32

typedef struct
{
    DkMenuEntry *entry;
    int position, enabled;
} OverlayItem;

/* The entries of menu as shown: hidden items removed, separators only between items. */
static int overlay_items(DkMenu *menu, int topLevel, OverlayItem *out)
{
    int count = 0;
    for (int i = 0; i < menu->count && count < OVERLAY_ITEMS; i++)
    {
        DkMenuEntry *e = &menu->items[i];
        int separator = (e->flags & MF_SEPARATOR) || (!e->popup && !e->id && (!e->text || !e->text[0]));
        if (separator)
        {
            if (count && !(out[count - 1].entry->flags & MF_SEPARATOR) && out[count - 1].entry->text &&
                out[count - 1].entry->text[0])
            {
                out[count].entry = e;
                out[count].position = i;
                out[count].enabled = 0;
                count++;
            }
            continue;
        }
        if (e->popup
                ? topLevel && profile_hidden(0x80000000u | (u32)i)
                : profile_hidden((u32)e->id))
        {
            continue;
        }
        if (e->popup && !overlay_items(e->popup, 0, (OverlayItem[OVERLAY_ITEMS]){0}))
        {
            continue; /* a popup whose items are all hidden */
        }
        out[count].entry = e;
        out[count].position = i;
        out[count].enabled = !(e->flags & (MF_GRAYED | MF_DISABLED));
        count++;
    }
    while (count && ((out[count - 1].entry->flags & MF_SEPARATOR) || !out[count - 1].entry->text ||
                     !out[count - 1].entry->text[0]))
    {
        count--;
    }
    return count;
}

static int overlay_is_separator(const OverlayItem *item)
{
    const DkMenuEntry *e = item->entry;
    return (e->flags & MF_SEPARATOR) || (!e->popup && !e->id && (!e->text || !e->text[0]));
}

#define OVERLAY_ANIMATION_FRAMES 8 /* fields: about 0.13 s each way */

/* The menu window: one size for every level, so moving between levels does not resize it. */
typedef struct
{
    DkRect frame, content;
    DkFont *font;
    int row;
    u16 *saved; /* the program's pixels under the window */
} OverlayPanel;

/* What the footer says: at the top level, and in a submenu (which B leaves). */
static const char overlay_root_hint[] = "A: Select    Start: Close", overlay_sub_hint[] = "A: Select    B: Back    Start: Close";

static int overlay_row_height(const OverlayPanel *panel, const OverlayItem *item)
{
    return overlay_is_separator(item)
        ? 10
        : panel->row;
}

/* Widest label and tallest list over a menu and the submenus reachable from it. */
static void overlay_measure(DkMenu *menu, int topLevel, const OverlayPanel *panel, int *width, int *height, int depth)
{
    OverlayItem items[OVERLAY_ITEMS];
    int count = overlay_items(menu, topLevel, items), total = 0;
    for (int i = 0; i < count; i++)
    {
        total += overlay_row_height(panel, &items[i]);
        u16 label[96];
        int length = chrome_append_label(label, 0, 96, items[i].entry->text);
        int w = font_measure(panel->font, label, length);
        if (w > *width)
        {
            *width = w;
        }
        if (items[i].entry->popup && depth < 8)
        {
            overlay_measure(items[i].entry->popup, 0, panel, width, height, depth + 1);
        }
    }
    if (total > *height)
    {
        *height = total;
    }
}

static void overlay_layout(OverlayPanel *panel, DkMenu *root)
{
    panel->font = chrome_font();
    panel->row = panel->font->height + 8;
    int width = 0, height = 0;
    overlay_measure(root, 1, panel, &width, &height, 0);
    width += 34 + 34; /* check mark margin, submenu arrow */
    u16 hint[48];
    int hintWidth = font_measure(panel->font, hint, chrome_append(hint, 0, 48, overlay_sub_hint)) + 24;
    if (width < hintWidth)
    {
        width = hintWidth;
    }
    if (width < 240)
    {
        width = 240;
    }
    if (width > dk.screen.width - 40)
    {
        width = dk.screen.width - 40;
    }
    height += 8;
    DkRect content = rect_make(0, 0, width, height);
    DkRect frame = chrome_frame(content);
    int fw = frame.right - frame.left, fh = frame.bottom - frame.top;
    int dx = (dk.screen.width - fw) / 2 - frame.left, dy = (dk.screen.height - fh) / 2 - frame.top;
    panel->content = rect_offset(content, dx, dy);
    panel->frame = rect_offset(frame, dx, dy);
    panel->frame = rect_intersect(panel->frame, rect_make(0, 0, dk.screen.width, dk.screen.height));
}

static void overlay_save(OverlayPanel *panel, int restore)
{
    DkRect f = panel->frame;
    int w = f.right - f.left;
    for (int y = f.top; y < f.bottom; y++)
    {
        u16 *screen = dk.screen.pixels + y * dk.screen.stride + f.left, *copy = panel->saved + (y - f.top) * w;
        for (int x = 0; x < w; x++)
        {
            if (restore)
            {
                screen[x] = copy[x];
            }
            else
            {
                copy[x] = screen[x];
            }
        }
    }
    if (restore)
    {
        dk_mark_dirty(f);
    }
}

/* Grows (opening) or shrinks (closing) an empty window from the center, one step per video field. */
static void overlay_animate(OverlayPanel *panel, int opening)
{
    if (!panel->saved)
    {
        return;
    }
    DkRect f = panel->frame;
    int cx = (f.left + f.right) / 2, cy = (f.top + f.bottom) / 2, w = f.right - f.left, h = f.bottom - f.top;
    const int n = OVERLAY_ANIMATION_FRAMES;
    for (int step = 1; step <= n; step++)
    {
        int t = opening
            ? step
            : n - step;
        /* Ease out: fast at first, settling into place. */
        int ease = n * n - (n - t) * (n - t), scale = 150 + 850 * ease / (n * n);
        int bw = w * scale / 1000, bh = h * scale / 1000;
        overlay_save(panel, 1);
        if (t > 0)
        {
            chrome_draw_box(rect_make(cx - bw / 2, cy - bh / 2, bw, bh));
        }
        dk_present(1);
    }
}

static void overlay_draw(OverlayPanel *panel, const u16 *title, int submenu, OverlayItem *items, int count, int selected)
{
    DkRegion clip;
    region_set(&clip, panel->frame);
    u16 hint[48], label[96];
    chrome_append(hint, 0, 48, submenu
                                   ? overlay_sub_hint
                                   : overlay_root_hint);
    chrome_append_label(label, 0, 96, title);
    chrome_draw(&clip, panel->frame, label, hint);
    DkRect c = panel->content;
    gdi_screen_fill(c, CHROME_FACE);
    DkRegion text;
    region_set(&text, c);
    int y = c.top + 4;
    for (int i = 0; i < count; i++)
    {
        int row = overlay_row_height(panel, &items[i]);
        if (overlay_is_separator(&items[i]))
        {
            gdi_screen_fill(rect_make(c.left + 8, y + row / 2 - 1, c.right - c.left - 16, 1), 0x808080);
            gdi_screen_fill(rect_make(c.left + 8, y + row / 2, c.right - c.left - 16, 1), 0xFFFFFF);
            y += row;
            continue;
        }
        DkMenuEntry *e = items[i].entry;
        u32 ink = items[i].enabled
            ? 0x000000
            : 0x808080;
        if (i == selected)
        {
            gdi_screen_fill(rect_make(c.left + 2, y, c.right - c.left - 4, row), CHROME_GREEN);
            ink = items[i].enabled
                ? 0xFFFFFF
                : 0x9CC89C;
        }
        int length = chrome_append_label(label, 0, 96, e->text);
        font_draw(&dk.screen, &text, c.left + 34, y + (row - panel->font->height) / 2, panel->font, label, length,
                  gdi_pixel(ink));
        if (e->flags & MF_CHECKED)
        {
            /* A check mark in the margin. */
            int cx = c.left + 12, cy = y + row / 2;
            for (int t = 0; t < 2; t++)
            {
                for (int k = 0; k < 4; k++)
                {
                    gdi_screen_fill(rect_make(cx + k, cy - 1 + k + t, 1, 1), ink);
                }
                for (int k = 0; k < 8; k++)
                {
                    gdi_screen_fill(rect_make(cx + 3 + k, cy + 2 - k + t, 1, 1), ink);
                }
            }
        }
        if (e->popup)
        {
            int cx = c.right - 20, cy = y + row / 2;
            for (int k = 0; k < 5; k++)
            {
                gdi_screen_fill(rect_make(cx + k, cy - 5 + k, 1, 11 - 2 * k), ink);
            }
        }
        y += row;
    }
    dk_mark_dirty(panel->frame);
    dk_present(1);
}

static int overlay_step(OverlayItem *items, int count, int selected, int direction)
{
    for (int n = 0; n < count; n++)
    {
        selected = (selected + direction + count) % count;
        if (!overlay_is_separator(&items[selected]))
        {
            return selected;
        }
    }
    return selected;
}

/* Runs the menu until a command is chosen or Start closes it. The program is suspended meanwhile: no
 * messages are delivered and GetTickCount stands still. The menu is a window like the program's popups,
 * centered over the program, which shows around it unchanged. */
static void menu_overlay_run(DkWindow *owner)
{
    if (!owner->menu)
    {
        return;
    }
    dk.menuOpen = 1;
    dk_pause(1);
    dk_send(owner, WM_INITMENU, owner->menu->o.handle, 0);
    OverlayPanel panel;
    overlay_layout(&panel, owner->menu);
    dk_present(1);
    panel.saved = dk_alloc((u32)((panel.frame.right - panel.frame.left) * (panel.frame.bottom - panel.frame.top) * 2));
    if (panel.saved)
    {
        overlay_save(&panel, 0);
    }
    overlay_animate(&panel, 1);
    DkMenu *stack[8];
    int selections[8], depth = 0, command = -1;
    stack[0] = owner->menu;
    selections[0] = -1;
    u16 buttons = dk.padButtons, repeatButton = 0;
    u32 repeatAt = 0;
    int redraw = 1;
    for (;;)
    {
        OverlayItem items[OVERLAY_ITEMS];
        DkMenu *menu = stack[depth];
        int count = overlay_items(menu, depth == 0, items);
        int selected = selections[depth];
        if (selected < 0 || selected >= count || overlay_is_separator(&items[selected]))
        {
            selected = count
                ? overlay_step(items, count, -1, 1)
                : 0;
            for (int i = 0; i < count; i++)
            {
                if (items[i].enabled)
                {
                    selected = i;
                    break;
                }
            }
            selections[depth] = selected;
        }
        if (redraw)
        {
            static const u16 rootTitle[] = {'M', 'e', 'n', 'u', 0};
            const u16 *title = rootTitle;
            if (depth)
            {
                OverlayItem parents[OVERLAY_ITEMS];
                int parentCount = overlay_items(stack[depth - 1], depth == 1, parents);
                if (selections[depth - 1] < parentCount)
                {
                    title = parents[selections[depth - 1]].entry->text;
                }
            }
            overlay_draw(&panel, title, depth > 0, items, count, selected);
            redraw = 0;
        }
        hal_video_wait_vblank();
        u16 pressed = dk_take_presses(&buttons), now = buttons;
        /* Up and down repeat while held. */
        u16 vertical = now & (PAD_UP | PAD_DOWN);
        if (pressed & (PAD_UP | PAD_DOWN))
        {
            repeatButton = pressed & (PAD_UP | PAD_DOWN);
            repeatAt = hal_milliseconds() + 400;
        }
        else if (vertical && vertical == repeatButton && (s32)(hal_milliseconds() - repeatAt) >= 0)
        {
            pressed |= vertical;
            repeatAt = hal_milliseconds() + 120;
        }
        else if (!vertical)
        {
            repeatButton = 0;
        }
        if (pressed & PAD_START)
        {
            break;
        }
        if ((pressed & (PAD_B | PAD_LEFT)) && depth)
        {
            depth--;
            redraw = 1;
            continue;
        }
        if (!count)
        {
            continue;
        }
        if (pressed & PAD_UP)
        {
            selections[depth] = overlay_step(items, count, selected, -1);
            redraw = 1;
        }
        else if (pressed & PAD_DOWN)
        {
            selections[depth] = overlay_step(items, count, selected, 1);
            redraw = 1;
        }
        else if (pressed & (PAD_A | PAD_RIGHT))
        {
            OverlayItem *item = &items[selected];
            if (!item->enabled)
            {
                continue;
            }
            if (item->entry->popup)
            {
                if (depth + 1 < 8)
                {
                    dk_send(owner, WM_INITMENUPOPUP, item->entry->popup->o.handle, item->position);
                    stack[++depth] = item->entry->popup;
                    selections[depth] = -1;
                    redraw = 1;
                }
            }
            else if (pressed & PAD_A)
            {
                command = (int)(u16)item->entry->id;
                break;
            }
        }
    }
    if (panel.saved)
    {
        overlay_animate(&panel, 0);
        overlay_save(&panel, 1);
        dk_present(1);
        dk_free(panel.saved);
    }
    else
    {
        dk_invalidate_screen(rect_make(0, 0, dk.screen.width, dk.screen.height));
    }
    dk.menuOpen = 0;
    dk_pause(0);
    if (command >= 0 && !owner->destroyed)
    {
        dk_post(owner->o.handle, WM_COMMAND, command, 0);
    }
}
