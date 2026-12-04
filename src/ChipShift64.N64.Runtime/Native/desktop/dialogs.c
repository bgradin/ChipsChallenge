/* Dialogs from DLGTEMPLATEs, keyboard (pad) navigation and message boxes. A port of
 * Win16.Desktop/DesktopDialogs.cs; message boxes, which the C# desktop leaves to the host, are built here
 * as ordinary dialogs. */

#define DS_SETFONT 0x40u

static iptr dlg_call(iptr procedure, DkWindow *w, u32 message, iptr wparam, iptr lparam)
{
    return ((DkProcedure)procedure)(w->o.handle, message, wparam, lparam);
}

/* Visible, enabled tab stops of a dialog in creation order (depth first). */
static int dlg_tab_stops(DkWindow *w, DkWindow **out, int count, int capacity)
{
    for (DkWindow *c = w->children; c; c = c->sibling)
    {
        if ((c->style & WS_VISIBLE) && !(c->style & WS_DISABLED) && (c->style & WS_TABSTOP) && count < capacity)
        {
            out[count++] = c;
        }
        count = dlg_tab_stops(c, out, count, capacity);
    }
    return count;
}

static DkWindow *dlg_next_tab(DkWindow *dialog, DkWindow *from, int previous)
{
    DkWindow *list[64];
    int count = dlg_tab_stops(dialog, list, 0, 64), index = -1;
    if (!count)
    {
        return 0;
    }
    for (int i = 0; i < count; i++)
    {
        if (list[i] == from)
        {
            index = i;
        }
    }
    if (index < 0)
    {
        return previous
            ? list[count - 1]
            : list[0];
    }
    return list[(index + (previous
                              ? count - 1
                              : 1)) %
                count];
}

static DkWindow *dlg_find_control(DkWindow *dialog, int id)
{
    for (DkWindow *c = dialog->children; c; c = c->sibling)
    {
        if ((int)c->id == id)
        {
            return c;
        }
    }
    for (DkWindow *c = dialog->children; c; c = c->sibling)
    {
        DkWindow *nested = dlg_find_control(c, id);
        if (nested)
        {
            return nested;
        }
    }
    return 0;
}

static int dlg_is_class(DkWindow *w, char first)
{
    return w->cls->name[0] == (u16)first;
}

static DkWindow *dlg_default_button(DkWindow *w)
{
    for (DkWindow *c = w->children; c; c = c->sibling)
    {
        if (dlg_is_class(c, 'B') && (c->style & 0xF) == 1)
        {
            return c;
        }
        DkWindow *nested = dlg_default_button(c);
        if (nested)
        {
            return nested;
        }
    }
    return 0;
}

/* The button Enter presses: the focused push button, else the default button, else IDOK. */
static DkWindow *dlg_enter_button(DkWindow *dialog)
{
    DkWindow *button = dk.focus && dk_is_within(dk.focus, dialog) && dlg_is_class(dk.focus, 'B') &&
            (dk.focus->style & 0xF) <= 1
        ? dk.focus
        : 0;
    if (!button)
    {
        button = dlg_default_button(dialog);
    }
    if (!button)
    {
        button = dlg_find_control(dialog, IDOK);
    }
    return button;
}

/* Popups show what the controller's buttons do instead of drawing push buttons. A popup with one or two
 * push buttons has them hidden: A presses the default one (else OK, else the first) and B the other, and
 * the footer names them. When the buttons sat below everything else, the popup shrinks to drop their row.
 * Popups with more buttons keep them, chosen with left/right and pressed with A. */
static void dlg_take_buttons(DkWindow *dialog)
{
    DkDialog *state = dialog->dialog;
    DkWindow *buttons[2], *a = 0, *b = 0;
    int count = 0;
    for (DkWindow *c = dialog->children; c; c = c->sibling)
    {
        if (dlg_is_class(c, 'B') && (c->style & 0xF) <= 1 && (c->style & WS_VISIBLE))
        {
            if (count < 2)
            {
                buttons[count] = c;
            }
            count++;
        }
    }
    if (!state || count == 0 || count > 2)
    {
        return;
    }
    for (int i = 0; i < count; i++)
    {
        if ((buttons[i]->style & 0xF) == 1)
        {
            a = buttons[i];
        }
    }
    for (int i = 0; i < count && !a; i++)
    {
        if (buttons[i]->id == IDOK)
        {
            a = buttons[i];
        }
    }
    if (!a)
    {
        a = buttons[0];
    }
    if (count == 2)
    {
        b = buttons[0] == a
            ? buttons[1]
            : buttons[0];
    }
    int height = dialog->rect.bottom - dialog->rect.top;
    int contentTop = height, contentBottom = 0, buttonTop = height;
    for (DkWindow *c = dialog->children; c; c = c->sibling)
    {
        if (!(c->style & WS_VISIBLE))
        {
            continue;
        }
        if (c == a || c == b)
        {
            buttonTop = c->rect.top < buttonTop
                ? c->rect.top
                : buttonTop;
        }
        else
        {
            contentTop = c->rect.top < contentTop
                ? c->rect.top
                : contentTop;
            contentBottom = c->rect.bottom > contentBottom
                ? c->rect.bottom
                : contentBottom;
        }
    }
    state->buttonA = (int)a->id;
    state->buttonB = b
        ? (int)b->id
        : 0;
    a->style &= ~WS_VISIBLE;
    if (b)
    {
        b->style &= ~WS_VISIBLE;
    }
    if (contentBottom > 0 && buttonTop >= contentBottom)
    {
        /* Keep the margin the content has above it below it too. */
        int margin = contentTop < 4
            ? 4
            : contentTop > 16
                ? 16
                : contentTop;
        int fitted = contentBottom + margin;
        if (fitted < height)
        {
            dk_move_window(dialog, 0, 0, dialog->rect.right - dialog->rect.left, fitted, 0, 1, 0);
        }
    }
}

/* Presses a hidden push button for the controller: the button's click, if it is enabled. */
static void dlg_press(DkWindow *dialog, int id)
{
    DkWindow *button = id
        ? dlg_find_control(dialog, id)
        : 0;
    if (button && !(button->style & WS_DISABLED))
    {
        dk_post(dialog->o.handle, WM_COMMAND, (iptr)(u16)id, button->o.handle);
    }
}

static void dlg_focus_control(DkWindow *control)
{
    dk_set_focus(control);
    if (dlg_is_class(control, 'E'))
    {
        dk_send(control, 0xB1, 0, -1);
    }
}

static iptr dlg_def_dialog_proc(DkWindow *w, u32 message, iptr wparam, iptr lparam)
{
    DkDialog *state = w->dialog;
    /* Dialog procedures never see window creation; DefDlgProc owns it. */
    iptr result = state && state->procedure && message != WM_NCCREATE && message != WM_CREATE
        ? dlg_call(state->procedure, w, message, wparam, lparam)
        : 0;
    if ((message >= WM_CTLCOLORMSGBOX && message <= WM_CTLCOLORSTATIC) || message == WM_INITDIALOG)
    {
        if (result || message == WM_INITDIALOG)
        {
            return result;
        }
    }
    else if (result)
    {
        return 0;
    }
    if (w->destroyed)
    {
        return 0;
    }
    switch (message)
    {
    case WM_ERASEBKGND:
    {
        iptr brush = dk_send(w, WM_CTLCOLORDLG, wparam, w->o.handle);
        gdi_erase(w, wparam, brush
                                 ? brush
                                 : gdi_system_brush(COLOR_BTNFACE));
        return 1;
    }
    case WM_CLOSE:
    {
        DkWindow *cancel = dlg_find_control(w, IDCANCEL);
        if (!cancel || !(cancel->style & WS_DISABLED))
        {
            dk_send(w, WM_COMMAND, IDCANCEL, cancel
                                                 ? cancel->o.handle
                                                 : 0);
        }
        return 0;
    }
    case WM_SETFOCUS:
    {
        DkWindow *last = w->lastFocus;
        if (last && !last->destroyed && last != w && dk_is_within(last, w))
        {
            dk_set_focus(last);
        }
        else
        {
            DkWindow *first = dlg_next_tab(w, 0, 0);
            if (first)
            {
                dk_set_focus(first);
            }
        }
        return 0;
    }
    case WM_COMMAND:
    case WM_INITDIALOG:
        return 0;
    default:
        return dk_def_window_proc(w, message, wparam, lparam);
    }
}

/* Reads a template name (string, ordinal or empty) as a native string; returns the ordinal or -1. */
static int dlg_name(const u8 *t, u32 *at, u16 *out, u32 capacity)
{
    u16 first = ui_get16(t + *at);
    out[0] = 0;
    if (!first)
    {
        *at += 2;
        return -1;
    }
    if (first == 0xFFFF)
    {
        int ordinal = ui_get16(t + *at + 2);
        *at += 4;
        return ordinal;
    }
    u32 n = 0;
    for (;;)
    {
        u16 c = ui_get16(t + *at);
        *at += 2;
        if (!c)
        {
            break;
        }
        if (n + 1 < capacity)
        {
            out[n++] = c;
        }
    }
    out[n] = 0;
    return -1;
}

static int dlg_contains(const u16 *text, const char *part)
{
    for (u32 at = 0; text[at]; at++)
    {
        u32 i = 0;
        while (part[i] && dk_upper(text[at + i]) == dk_upper((u8)part[i]))
        {
            i++;
        }
        if (!part[i])
        {
            return 1;
        }
    }
    return 0;
}

/* Disables the owner, shows the dialog and runs messages until it ends; returns its result. */
static iptr dlg_run_modal(DkWindow *dialog, DkWindow *owner)
{
    DkDialog *state = dialog->dialog;
    if (!state->ended && !dialog->destroyed)
    {
        int ownerWasEnabled = owner && !(owner->style & WS_DISABLED);
        if (ownerWasEnabled)
        {
            dk_enable_window(owner, 0);
        }
        dk_show_window(dialog, 5);
        if (!dk.focus || !dk_is_within(dk.focus, dialog))
        {
            DkWindow *target = dlg_next_tab(dialog, 0, 0);
            if (target)
            {
                dlg_focus_control(target);
            }
        }
        while (!state->ended && !dialog->destroyed)
        {
            DkMsg m;
            if (!dk_get_message(&m, 0, 0, 0, 1))
            {
                dk_idle();
                continue;
            }
            if (m.message == WM_QUIT)
            {
                dk.quit = 1;
                dk.quitCode = (int)m.wparam;
                break;
            }
            if (dlg_is_dialog_message(dialog, &m))
            {
                continue;
            }
            dk_translate(&m);
            dk_dispatch(&m);
        }
        if (ownerWasEnabled && owner && !owner->destroyed)
        {
            dk_enable_window(owner, 1);
        }
    }
    iptr result = state->ended
        ? state->result
        : -1;
    if (!dialog->destroyed)
    {
        dk_destroy_window(dialog);
    }
    if (owner && !owner->destroyed && (owner->style & WS_VISIBLE))
    {
        dk.active = 0;
        dk_activate(owner, 1);
    }
    return result;
}

/* dlg_dialog_box modes. A dismissed dialog is created and initialized but never shown: its procedure gets
 * the Cancel command (as Esc sends it) and the result it ends with is returned, so the program decides
 * what cancelling means. */
#define DLG_MODELESS 0
#define DLG_MODAL 1
#define DLG_DISMISSED 2

/* Answers a dialog the way the program's own Cancel does; see DLG_DISMISSED. */
static iptr dlg_dismiss(DkWindow *dialog)
{
    DkDialog *state = dialog->dialog;
    if (!dialog->destroyed && !state->ended)
    {
        DkWindow *cancel = dlg_find_control(dialog, IDCANCEL);
        dk_send(dialog, WM_COMMAND, IDCANCEL, cancel
                                                  ? cancel->o.handle
                                                  : 0);
    }
    iptr result = IDCANCEL;
    if (state->ended)
    {
        result = state->result;
    }
    else
    {
        hal_log("desktop: a dismissed dialog did not end on Cancel\n");
    }
    if (!dialog->destroyed)
    {
        dk_destroy_window(dialog);
    }
    return result;
}

/* Creates a dialog and its controls from a DLGTEMPLATE (little-endian). Modal dialogs run until they end
 * and return their result; modeless ones return their handle; dismissed ones (DLG_DISMISSED) return the
 * result of cancelling them. */
static iptr dlg_dialog_box(const u8 *t, iptr ownerHandle, iptr procedure, iptr param, int modal)
{
    u32 style = ui_get32(t), exStyle = ui_get32(t + 4);
    int count = ui_get16(t + 8), cx = (short)ui_get16(t + 14), cy = (short)ui_get16(t + 16);
    u32 at = 18;
    u16 name[64], className[64], title[128], face[64];
    dlg_name(t, &at, name, 64);
    dlg_name(t, &at, className, 64);
    dlg_name(t, &at, title, 128);
    DkDialog *state = dk_alloc(sizeof(DkDialog));
    if (!state)
    {
        return modal
            ? -1
            : 0;
    }
    state->procedure = procedure;
    state->baseX = 8;
    state->baseY = 16;
    if (style & DS_SETFONT)
    {
        int points = ui_get16(t + at);
        at += 2;
        dlg_name(t, &at, face, 64);
        if (points == 8 && dlg_contains(face, "Sans Serif"))
        {
            state->font = dk.stock[12];
        }
        else
        {
            u8 logFont[92];
            hal_memset(logFont, 0, 92);
            ui_put32(logFont, (u32)-((points * 96 * 103 + 72 * 50) / (72 * 100)));
            ui_put32(logFont + 16, 400);
            for (u32 i = 0; face[i] && i < 31; i++)
            {
                ui_put16(logFont + 28 + i * 2, face[i]);
            }
            DkFont *f = gdi_create_font(logFont);
            state->font = f
                ? f->o.handle
                : dk.stock[12];
        }
        state->baseX = (points * 6 + 4) / 8 > 0
            ? (points * 6 + 4) / 8
            : 1;
        state->baseY = (points * 13 + 4) / 8 > 0
            ? (points * 13 + 4) / 8
            : 1;
    }
    else
    {
        state->font = dk.stock[13];
    }
    int width = cx * state->baseX / 4, height = cy * state->baseY / 8;
    DkWindow *owner = dk_window(ownerHandle);
    if (owner)
    {
        owner = dk_top(owner);
    }
    int left = owner
        ? owner->rect.left + (owner->rect.right - owner->rect.left - width) / 2
        : (dk.screen.width - width) / 2;
    int top = owner
        ? owner->rect.top + (owner->rect.bottom - owner->rect.top - height > 0
                                 ? (owner->rect.bottom - owner->rect.top - height) / 3
                                 : 0)
        : (dk.screen.height - height) / 3;
    DkClass *cls = className[0]
        ? dk_find_class((iptr)className)
        : 0;
    if (!cls)
    {
        cls = dk.dialogClass;
    }
    /* A dialog without an owner still gets a frame: it is a popup over the program. */
    DkWindow *dialog = dk_create_window(exStyle, cls, title, (style & ~(WS_VISIBLE | WS_CHILD)) | WS_POPUP, left, top,
                                        width, height, owner, 0, param, state);
    if (!dialog)
    {
        dk_free(state);
        return modal
            ? -1
            : 0;
    }
    if (cls != dk.dialogClass)
    {
        dialog->builtin = dlg_def_dialog_proc;
    }
    for (int i = 0; i < count; i++)
    {
        at = (at + 3) & ~3u;
        u32 itemStyle = ui_get32(t + at), itemEx = ui_get32(t + at + 4);
        int ix = (short)ui_get16(t + at + 8), iy = (short)ui_get16(t + at + 10), icx = (short)ui_get16(t + at + 12),
            icy = (short)ui_get16(t + at + 14), id = ui_get16(t + at + 16);
        at += 18;
        u16 itemClass[64], text[256];
        int classOrdinal = dlg_name(t, &at, itemClass, 64);
        dlg_name(t, &at, text, 256);
        int extra = ui_get16(t + at);
        at += 2 + (extra > 2
                       ? (u32)(extra - 2)
                       : 0);
        DkClass *controlClass = classOrdinal >= 0x80 && classOrdinal <= 0x84
            ? dk_find_class(classOrdinal)
            : dk_find_class((iptr)itemClass);
        if (!controlClass)
        {
            controlClass = dk_find_class(0x82);
        }
        DkWindow *control = dk_create_window(itemEx, controlClass, text, itemStyle | WS_CHILD, ix * state->baseX / 4,
                                             iy * state->baseY / 8, icx * state->baseX / 4, icy * state->baseY / 8,
                                             dialog, id, 0, 0);
        if (control)
        {
            dk_send(control, WM_SETFONT, state->font, 0);
        }
    }
    dk_send(dialog, WM_SETFONT, state->font, 0);
    DkWindow *first = dlg_next_tab(dialog, 0, 0);
    if (dk_send(dialog, WM_INITDIALOG, first
                                           ? first->o.handle
                                           : 0,
                param) &&
        first && !dialog->destroyed)
    {
        dlg_focus_control(first);
    }
    if (!dialog->destroyed)
    {
        dlg_take_buttons(dialog);
    }
    if (modal == DLG_DISMISSED)
    {
        return dlg_dismiss(dialog);
    }
    if (modal == DLG_MODELESS)
    {
        if ((style & WS_VISIBLE) && !dialog->destroyed)
        {
            dk_show_window(dialog, 5);
        }
        return dialog->destroyed
            ? 0
            : dialog->o.handle;
    }
    return dlg_run_modal(dialog, owner);
}

static int dlg_end_dialog(DkWindow *w, iptr result)
{
    DkWindow *dialog = w;
    while (!dialog->dialog && dk_is_child(dialog))
    {
        dialog = dialog->parent;
    }
    if (!dialog->dialog)
    {
        return 0;
    }
    dialog->dialog->result = result;
    dialog->dialog->ended = 1;
    if (dialog->style & WS_VISIBLE)
    {
        dk_set_visible(dialog, 0);
    }
    return 1;
}

static int dlg_is_dialog_message(DkWindow *dialog, const DkMsg *m)
{
    DkWindow *target = dk_window(m->window);
    if (!target || (!dk_is_within(target, dialog) && target != dialog))
    {
        return 0;
    }
    if (m->message == WM_CHAR && (m->wparam == '\t' || m->wparam == '\r' || m->wparam == 0x1B))
    {
        return 1;
    }
    if (m->message != WM_KEYDOWN)
    {
        return 0;
    }
    int code = target == dialog
        ? 0
        : (int)dk_send(target, WM_GETDLGCODE, m->wparam, 0);
    if (code & 4)
    {
        return 0;
    }
    switch ((int)m->wparam)
    {
    case VK_TAB:
        if (code & 2)
        {
            return 0;
        }
        {
            DkWindow *next = dlg_next_tab(dialog, dk.focus, dk_key_down(VK_SHIFT));
            if (next)
            {
                dlg_focus_control(next);
            }
        }
        return 1;
    case VK_RETURN:
    {
        DkWindow *button = dlg_enter_button(dialog);
        if (button && ((button->style & WS_DISABLED) || !(button->style & WS_VISIBLE)))
        {
            return 1;
        }
        dk_send(dialog, WM_COMMAND, button
                                        ? (iptr)(u16)button->id
                                        : IDOK,
                button
                    ? button->o.handle
                    : 0);
        return 1;
    }
    case VK_ESCAPE:
    {
        DkWindow *cancel = dlg_find_control(dialog, IDCANCEL);
        if (!cancel || !(cancel->style & WS_DISABLED))
        {
            dk_send(dialog, WM_COMMAND, IDCANCEL, cancel
                                                      ? cancel->o.handle
                                                      : 0);
        }
        return 1;
    }
    case VK_LEFT:
    case VK_UP:
    case VK_RIGHT:
    case VK_DOWN:
        if ((code & 1) || target == dialog)
        {
            return 0;
        }
        {
            DkWindow *next = dlg_next_tab(dialog, dk.focus, m->wparam == VK_LEFT || m->wparam == VK_UP);
            if (next)
            {
                dlg_focus_control(next);
            }
        }
        return 1;
    }
    return 0;
}

/* ---------------------------------------------------------------- message boxes */

static ABI iptr dlg_message_box_proc(iptr hwnd, u32 message, iptr wparam, iptr lparam)
{
    DkWindow *w = dk_window(hwnd);
    if (!w || message != WM_COMMAND || (wparam >> 16))
    {
        return 0;
    }
    int id = (int)(wparam & 0xFFFF);
    if (!dlg_find_control(w, id))
    {
        /* Escape with no Cancel button: a lone button answers it, otherwise it is ignored. */
        DkWindow *only = 0;
        int buttons = 0;
        for (DkWindow *c = w->children; c; c = c->sibling)
        {
            if (dlg_is_class(c, 'B'))
            {
                only = c;
                buttons++;
            }
        }
        if (buttons != 1)
        {
            return 1;
        }
        id = (int)only->id;
    }
    dlg_end_dialog(w, id);
    return 1;
}

static int dlg_message_box(iptr ownerHandle, const u16 *text, const u16 *caption, u32 style)
{
    static const char *const labels[] = {"", "OK", "Cancel", "Abort", "Retry", "Ignore", "Yes", "No"};
    static const u8 sets[6][3] = {{1, 0, 0}, {1, 2, 0}, {3, 4, 5}, {6, 7, 2}, {6, 7, 0}, {4, 2, 0}};
    static const u16 error[] = {'E', 'r', 'r', 'o', 'r', 0}, empty[1];
    u32 kind = style & 0xF;
    if (kind > 5)
    {
        kind = 0;
    }
    int buttons = sets[kind][2]
        ? 3
        : sets[kind][1]
            ? 2
            : 1;
    int defaultIndex = (int)((style >> 8) & 0xF);
    if (defaultIndex >= buttons)
    {
        defaultIndex = 0;
    }
    DkFont *font = chrome_font();
    const u16 *body = text
        ? text
        : empty;
    int length = (int)dk_wide_length(body);
    DkRect measure = {0, 0, dk.screen.width * 2 / 3, 0};
    gdi_text(0, 0, 0, 0, font, body, length, &measure, DT_CALCRECT | DT_WORDBREAK | DT_NOPREFIX | DT_EXPANDTABS, 0, 0,
             0);
    int buttonWidth = 64, buttonHeight = 22, gap = 8, margin = 14;
    int textWidth = measure.right - measure.left, textHeight = measure.bottom - measure.top;
    int rowWidth = buttons * buttonWidth + (buttons - 1) * gap;
    int width = (textWidth > rowWidth
                     ? textWidth
                     : rowWidth) +
        2 * margin;
    if (width < 160)
    {
        width = 160;
    }
    int height = margin + textHeight + margin + buttonHeight + margin;
    DkWindow *owner = dk_window(ownerHandle);
    if (!owner)
    {
        owner = dk_input_window();
    }
    if (owner)
    {
        owner = dk_top(owner);
    }
    int left = owner
        ? owner->rect.left + (owner->rect.right - owner->rect.left - width) / 2
        : (dk.screen.width - width) / 2;
    int top = owner
        ? owner->rect.top + (owner->rect.bottom - owner->rect.top - height) / 2
        : (dk.screen.height - height) / 2;
    DkDialog *state = dk_alloc(sizeof(DkDialog));
    if (!state)
    {
        return 0;
    }
    state->procedure = (iptr)dlg_message_box_proc;
    state->font = font->o.handle;
    state->baseX = font->averageWidth;
    state->baseY = font->height;
    DkWindow *dialog = dk_create_window(0, dk.dialogClass, caption
                                                               ? caption
                                                               : error,
                                        WS_POPUP | WS_CAPTION, left, top, width, height, owner, 0, 0, state);
    if (!dialog)
    {
        dk_free(state);
        return 0;
    }
    DkWindow *label = dk_create_window(0, dk_find_class(0x82), body, WS_CHILD | WS_VISIBLE | 0x80, margin, margin,
                                       width - 2 * margin, textHeight, dialog, 0xFFFF, 0, 0);
    if (label)
    {
        dk_send(label, WM_SETFONT, state->font, 0);
    }
    int x = (width - rowWidth) / 2;
    for (int i = 0; i < buttons; i++)
    {
        int id = sets[kind][i];
        u16 *caption16 = dk_ascii(labels[id]);
        DkWindow *button = dk_create_window(0, dk_find_class(0x80), caption16,
                                            WS_CHILD | WS_VISIBLE | WS_TABSTOP | (i == defaultIndex
                                                                                      ? 1u
                                                                                      : 0u),
                                            x + i * (buttonWidth + gap), height - margin - buttonHeight, buttonWidth,
                                            buttonHeight, dialog, id, 0, 0);
        dk_free(caption16);
        if (button)
        {
            dk_send(button, WM_SETFONT, state->font, 0);
            if (i == defaultIndex)
            {
                dialog->lastFocus = button;
            }
        }
    }
    dlg_take_buttons(dialog);
    dk_present(1);
    return (int)dlg_run_modal(dialog, owner);
}
