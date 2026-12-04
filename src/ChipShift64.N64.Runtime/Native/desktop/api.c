/* The Win32 services the shared runtime calls (ui_native_* and gui_native_*), answered by the desktop.
 * Semantics follow Win16.Desktop/Win32DesktopApi.cs; structure layouts are described in desktop.h. */

#define API_RECT(p) (*(const DkRect *)(void *)(p))

static DkWindow *api_window(iptr handle)
{
    return handle
        ? dk_window(handle)
        : 0;
}

static DkWindow *api_control(iptr dialog, iptr id)
{
    DkWindow *d = api_window(dialog);
    return d
        ? dlg_find_control(d, (int)id)
        : 0;
}

static DkDc *api_dc(iptr handle)
{
    return (DkDc *)dk_object(handle, DK_DC);
}

static void api_read_message(iptr p, DkMsg *m)
{
    const u8 *b = (const u8 *)p;
    m->window = *(const iptr *)b;
    m->message = ui_get32(b + 8);
    m->wparam = *(const iptr *)(b + 16);
    m->lparam = *(const iptr *)(b + 24);
    m->time = ui_get32(b + 32);
    m->x = (int)ui_get32(b + 36);
    m->y = (int)ui_get32(b + 40);
}

static void api_write_message(iptr p, const DkMsg *m)
{
    u8 *b = (u8 *)p;
    hal_memset(b, 0, 48);
    *(iptr *)b = m->window;
    ui_put32(b + 8, m->message);
    *(iptr *)(b + 16) = m->wparam;
    *(iptr *)(b + 24) = m->lparam;
    ui_put32(b + 32, m->time);
    ui_put32(b + 36, (u32)m->x);
    ui_put32(b + 40, (u32)m->y);
}

/* ---------------------------------------------------------------- kernel */

ABI iptr ui_native_GetModuleHandleW(iptr name)
{
    return 0x400000;
}

ABI iptr ui_native_GetTickCount(void)
{
    return (iptr)dk_now();
}

ABI iptr gui_native_MulDiv(iptr a, iptr b, iptr c)
{
    int number = (int)a, numerator = (int)b, denominator = (int)c;
    if (!denominator)
    {
        return -1;
    }
    long long product = (long long)number * numerator, half = (denominator < 0
                                                                    ? -(long long)denominator
                                                                    : denominator) /
                                                               2;
    long long result = (product < 0) != (denominator < 0)
        ? (product - (product < 0
                          ? half
                          : -half)) /
            denominator
        : (product + (product < 0
                          ? -half
                          : half)) /
            denominator;
    return result > 0x7FFFFFFFLL || result < -0x80000000LL
        ? -1
        : (iptr)result;
}

ABI iptr ui_native_CreateEventW(iptr attributes, iptr manual, iptr initial, iptr name)
{
    DkEvent *e = dk_alloc(sizeof(DkEvent));
    if (!e)
    {
        return 0;
    }
    e->signals = initial
        ? 1
        : 0;
    if (!dk_new_handle(&e->o, DK_EVENT))
    {
        dk_free(e);
        return 0;
    }
    return e->o.handle;
}

ABI iptr ui_native_SetEvent(iptr handle)
{
    DkEvent *e = (DkEvent *)dk_object(handle, DK_EVENT);
    if (!e)
    {
        return 0;
    }
    e->signals++;
    return 1;
}

/* One task, one thread: nothing else can signal while we wait, so a wait consumes a signal if there is
 * one and otherwise returns at once. The task lifecycle treats either as a wake-up. */
ABI iptr ui_native_WaitForSingleObject(iptr handle, iptr timeout)
{
    DkEvent *e = (DkEvent *)dk_object(handle, DK_EVENT);
    if (!e)
    {
        return (iptr)0xFFFFFFFFu;
    }
    if (e->signals)
    {
        e->signals--;
    }
    return 0;
}

ABI iptr ui_native_CloseHandle(iptr handle)
{
    DkObject *o = dk_object(handle, DK_EVENT);
    if (!o)
    {
        return 0;
    }
    dk_free_handle(handle);
    dk_free(o);
    return 1;
}

/* The only library is WinMM (audio.c); others, such as help viewers, are absent. */
ABI iptr ui_native_LoadLibraryW(iptr name)
{
    return audio_load_library((const u16 *)name);
}

ABI iptr ui_native_LoadLibraryExW(iptr name, iptr file, iptr flags)
{
    return audio_load_library((const u16 *)name);
}

ABI iptr ui_native_FreeLibrary(iptr module)
{
    return 1;
}

ABI iptr ui_native_GetProcAddress(iptr module, iptr name)
{
    return audio_procedure(module, (const char *)name);
}

ABI iptr ui_native_GetFileAttributesW(iptr name)
{
    return (iptr)0xFFFFFFFFu;
}

/* ---------------------------------------------------------------- classes and windows */

ABI iptr ui_native_RegisterClassW(iptr p)
{
    const u8 *c = (const u8 *)p;
    iptr name = *(const iptr *)(c + 64);
    static u16 ordinal[8];
    const u16 *text = (const u16 *)name;
    if ((u32)name <= 0xFFFF)
    {
        /* "#n" for an atom name. */
        u32 v = (u32)name, n = 0;
        char digits[6];
        int count = 0;
        do
        {
            digits[count++] = (char)('0' + v % 10);
            v /= 10;
        } while (v);
        ordinal[n++] = '#';
        while (count)
        {
            ordinal[n++] = (u16)digits[--count];
        }
        ordinal[n] = 0;
        text = ordinal;
    }
    DkClass *existing = dk_find_class((iptr)text);
    if (existing && !existing->builtin)
    {
        return 0;
    }
    DkClass *cls = dk_register(text, ui_get32(c), *(const iptr *)(c + 8), 0, (int)ui_get32(c + 20),
                               *(const iptr *)(c + 48), 0);
    if (!cls)
    {
        return 0;
    }
    cls->instance = *(const iptr *)(c + 24);
    cls->icon = *(const iptr *)(c + 32);
    cls->cursor = *(const iptr *)(c + 40);
    cls->menuName = *(const iptr *)(c + 56);
    return cls->atom;
}

ABI iptr ui_native_UnregisterClassW(iptr name, iptr instance)
{
    DkClass *cls = dk_find_class(name);
    if (!cls || cls->builtin)
    {
        return 0;
    }
    for (DkClass **at = &dk.classes; *at; at = &(*at)->next)
    {
        if (*at == cls)
        {
            *at = cls->next;
            dk_free(cls);
            return 1;
        }
    }
    return 0;
}

ABI iptr ui_native_CreateWindowExW(iptr exStyle, iptr className, iptr title, iptr style, iptr x, iptr y,
                                   iptr width, iptr height, iptr parent, iptr menu, iptr instance, iptr param)
{
    DkClass *cls = dk_find_class(className);
    if (!cls)
    {
        return 0;
    }
    static const u16 empty[1];
    DkWindow *w = dk_create_window((u32)exStyle, cls, title
                                                          ? (const u16 *)title
                                                          : empty,
                                   (u32)style, (int)x, (int)y, (int)width, (int)height, api_window(parent), menu,
                                   param, 0);
    return w
        ? w->o.handle
        : 0;
}

ABI iptr ui_native_DestroyWindow(iptr handle)
{
    DkWindow *w = api_window(handle);
    return w && dk_destroy_window(w);
}

ABI iptr gui_native_DestroyWindow(iptr handle)
{
    return ui_native_DestroyWindow(handle);
}

ABI iptr ui_native_DefWindowProcW(iptr handle, iptr message, iptr wparam, iptr lparam)
{
    DkWindow *w = api_window(handle);
    return w
        ? dk_def_window_proc(w, (u32)message, wparam, lparam)
        : 0;
}

ABI iptr ui_native_GetClassNameW(iptr handle, iptr buffer, iptr capacity)
{
    DkWindow *w = api_window(handle);
    return w
        ? dk_copy_text(w->cls->name, buffer, (int)capacity)
        : 0;
}

ABI iptr ui_native_GetParent(iptr handle)
{
    DkWindow *w = api_window(handle);
    return !w
        ? 0
        : dk_is_child(w)
            ? w->parent->o.handle
            : w->owner
                ? w->owner->o.handle
                : 0;
}

ABI iptr ui_native_SetParent(iptr handle, iptr parentHandle)
{
    DkWindow *w = api_window(handle), *parent = api_window(parentHandle);
    if (!w || !dk_is_child(w) || !parent)
    {
        return 0;
    }
    DkWindow *old = w->parent;
    for (DkWindow **at = &old->children; *at; at = &(*at)->sibling)
    {
        if (*at == w)
        {
            *at = w->sibling;
            break;
        }
    }
    w->sibling = 0;
    w->parent = parent;
    DkWindow **tail = &parent->children;
    while (*tail)
    {
        tail = &(*tail)->sibling;
    }
    *tail = w;
    dk_invalidate(old, 0, 1, 1);
    dk_invalidate(w, 0, 1, 1);
    return old->o.handle;
}

ABI iptr ui_native_GetWindowLongW(iptr handle, iptr index)
{
    DkWindow *w = api_window(handle);
    return w
        ? dk_get_window_long(w, (int)index)
        : 0;
}

ABI iptr ui_native_GetWindowLongPtrW(iptr handle, iptr index)
{
    return ui_native_GetWindowLongW(handle, index);
}

ABI iptr ui_native_SetWindowLongW(iptr handle, iptr index, iptr value)
{
    DkWindow *w = api_window(handle);
    return w
        ? dk_set_window_long(w, (int)index, value)
        : 0;
}

ABI iptr ui_native_SetWindowLongPtrW(iptr handle, iptr index, iptr value)
{
    return ui_native_SetWindowLongW(handle, index, value);
}

ABI iptr gui_native_IsIconic(iptr handle)
{
    DkWindow *w = api_window(handle);
    return w && w->minimized;
}

ABI iptr gui_native_ShowWindow(iptr handle, iptr command)
{
    DkWindow *w = api_window(handle);
    return w && dk_show_window(w, (int)command);
}

ABI iptr gui_native_EnableWindow(iptr handle, iptr enable)
{
    DkWindow *w = api_window(handle);
    if (!w)
    {
        return 0;
    }
    int wasDisabled = !!(w->style & WS_DISABLED);
    dk_enable_window(w, enable != 0);
    return wasDisabled;
}

ABI iptr ui_native_SetWindowTextW(iptr handle, iptr text)
{
    DkWindow *w = api_window(handle);
    return w
        ? dk_send(w, WM_SETTEXT, 0, text)
        : 0;
}

ABI iptr gui_native_SetWindowTextW(iptr handle, iptr text)
{
    return ui_native_SetWindowTextW(handle, text);
}

ABI iptr ui_native_GetClientRect(iptr handle, iptr rect)
{
    DkWindow *w = api_window(handle);
    if (!w || !rect)
    {
        return 0;
    }
    *(DkRect *)rect = dk_client(w);
    return 1;
}

ABI iptr ui_native_GetWindowRect(iptr handle, iptr rect)
{
    DkWindow *w = api_window(handle);
    if (!w || !rect)
    {
        return 0;
    }
    int x, y;
    dk_screen_origin(w, &x, &y);
    *(DkRect *)rect = rect_offset(dk_client(w), x, y);
    return 1;
}

ABI iptr ui_native_AdjustWindowRect(iptr rect, iptr style, iptr menu)
{
    /* Frames are drawn by the desktop outside the client area; menus are not shown in the window. */
    return 1;
}

ABI iptr ui_native_SetWindowPos(iptr handle, iptr after, iptr x, iptr y, iptr cx, iptr cy, iptr flags)
{
    DkWindow *w = api_window(handle);
    if (!w)
    {
        return 0;
    }
    u32 f = (u32)flags;
    dk_move_window(w, (int)x, (int)y, (int)cx, (int)cy, !(f & 2), !(f & 1), 1);
    if (f & 0x40)
    {
        dk_show_window(w, 5);
    }
    else if (f & 0x80)
    {
        dk_show_window(w, 0);
    }
    return 1;
}

ABI iptr gui_native_SetFocus(iptr handle)
{
    DkWindow *target = api_window(handle);
    if (handle && !target)
    {
        return 0;
    }
    DkWindow *old = dk_set_focus(target);
    return old
        ? old->o.handle
        : 0;
}

ABI iptr gui_native_SetCapture(iptr handle)
{
    DkWindow *old = dk.capture;
    dk.capture = api_window(handle);
    return old
        ? old->o.handle
        : 0;
}

ABI iptr gui_native_ReleaseCapture(void)
{
    dk.capture = 0;
    return 1;
}

/* ---------------------------------------------------------------- messages */

ABI iptr ui_native_PeekMessageW(iptr message, iptr window, iptr min, iptr max, iptr remove)
{
    DkMsg m;
    if (!dk_get_message(&m, window, (u32)min, (u32)max, (int)(remove & 1)))
    {
        dk_idle();
        return 0;
    }
    /* A program that is never idle still shows each new frame, once per video field. */
    if (hal_video_frame() != dk.presentedFrame)
    {
        dk_present(0);
    }
    api_write_message(message, &m);
    return 1;
}

ABI iptr ui_native_TranslateMessage(iptr message)
{
    DkMsg m;
    api_read_message(message, &m);
    return dk_translate(&m);
}

ABI iptr ui_native_DispatchMessageW(iptr message)
{
    DkMsg m;
    api_read_message(message, &m);
    return dk_dispatch(&m);
}

ABI iptr ui_native_TranslateAcceleratorW(iptr handle, iptr table, iptr message)
{
    DkWindow *w = api_window(handle);
    if (!w)
    {
        return 0;
    }
    DkMsg m;
    api_read_message(message, &m);
    return accel_translate(w, table, &m);
}

ABI iptr ui_native_PostMessageW(iptr handle, iptr message, iptr wparam, iptr lparam)
{
    if (handle && !api_window(handle))
    {
        return 0;
    }
    dk_post(handle, (u32)message, wparam, lparam);
    return 1;
}

ABI iptr ui_native_SendMessageW(iptr handle, iptr message, iptr wparam, iptr lparam)
{
    DkWindow *w = api_window(handle);
    return w
        ? dk_send(w, (u32)message, wparam, lparam)
        : 0;
}

ABI iptr ui_native_PostQuitMessage(iptr code)
{
    dk.quit = 1;
    dk.quitCode = (int)code;
    return 0;
}

ABI iptr ui_native_SetTimer(iptr handle, iptr id, iptr interval, iptr procedure)
{
    return (iptr)dk_set_timer(handle, (u32)id, (u32)interval, procedure);
}

ABI iptr ui_native_KillTimer(iptr handle, iptr id)
{
    return dk_kill_timer(handle, (u32)id);
}

ABI iptr gui_native_GetKeyState(iptr key)
{
    return dk_key_down((int)key)
        ? (iptr)(short)0xFF80
        : 0;
}

/* ---------------------------------------------------------------- painting */

ABI iptr ui_native_BeginPaint(iptr handle, iptr paint)
{
    DkWindow *w = api_window(handle);
    return w
        ? gdi_begin_paint(w, (u8 *)paint)
        : 0;
}

ABI iptr ui_native_EndPaint(iptr handle, iptr paint)
{
    return paint && gdi_release_dc(*(const iptr *)paint);
}

ABI iptr ui_native_GetDC(iptr handle)
{
    if (handle && !api_window(handle))
    {
        return 0;
    }
    return gdi_get_dc(api_window(handle));
}

ABI iptr ui_native_ReleaseDC(iptr handle, iptr hdc)
{
    return gdi_release_dc(hdc);
}

ABI iptr ui_native_InvalidateRect(iptr handle, iptr rect, iptr erase)
{
    const DkRect *r = rect
        ? &API_RECT(rect)
        : 0;
    if (!handle)
    {
        for (u32 i = 0; i < dk.topCount; i++)
        {
            dk_invalidate(dk.top[i], 0, erase != 0, 1);
        }
        return 1;
    }
    DkWindow *w = api_window(handle);
    if (!w)
    {
        return 0;
    }
    dk_invalidate(w, r, erase != 0, 1);
    return 1;
}

ABI iptr ui_native_ValidateRect(iptr handle, iptr rect)
{
    DkWindow *w = api_window(handle);
    if (!w)
    {
        return 0;
    }
    dk_validate(w, rect
                       ? &API_RECT(rect)
                       : 0);
    return 1;
}

ABI iptr gui_native_UpdateWindow(iptr handle)
{
    DkWindow *w = api_window(handle);
    if (!w)
    {
        return 0;
    }
    dk_update_window(w);
    return 1;
}

ABI iptr ui_native_ScrollWindow(iptr handle, iptr dx, iptr dy, iptr scroll, iptr clip)
{
    DkWindow *w = api_window(handle);
    if (!w)
    {
        return 0;
    }
    dk_scroll_window(w, (int)dx, (int)dy, scroll
                                              ? &API_RECT(scroll)
                                              : 0,
                     clip
                         ? &API_RECT(clip)
                         : 0);
    return 1;
}

/* ---------------------------------------------------------------- dialogs */

/* The caption of a DLGTEMPLATE, for the profile's suppressed dialogs. */
static void api_dialog_caption(const u8 *t, u16 *caption, u32 capacity)
{
    u32 at = 18;
    u16 skip[64];
    dlg_name(t, &at, skip, 64);
    dlg_name(t, &at, skip, 64);
    dlg_name(t, &at, caption, capacity);
}

ABI iptr ui_native_DialogBoxIndirectParamW(iptr instance, iptr dialogTemplate, iptr owner, iptr procedure,
                                           iptr param)
{
    u16 caption[128];
    api_dialog_caption((const u8 *)dialogTemplate, caption, 128);
    if (profile_suppressed(caption))
    {
        return dlg_dialog_box((const u8 *)dialogTemplate, owner, procedure, param, DLG_DISMISSED);
    }
    dk_present(1);
    return dlg_dialog_box((const u8 *)dialogTemplate, owner, procedure, param, DLG_MODAL);
}

ABI iptr package_CreateDialogIndirectParamW(iptr instance, const void *dialogTemplate, iptr owner,
                                            iptr procedure, iptr param)
{
    return dlg_dialog_box((const u8 *)dialogTemplate, owner, procedure, param, DLG_MODELESS);
}

ABI iptr ui_native_EndDialog(iptr handle, iptr result)
{
    DkWindow *w = api_window(handle);
    return w && dlg_end_dialog(w, result);
}

ABI iptr ui_native_GetDlgItem(iptr dialog, iptr id)
{
    DkWindow *c = api_control(dialog, id);
    return c
        ? c->o.handle
        : 0;
}

ABI iptr gui_native_GetDlgItem(iptr dialog, iptr id)
{
    return ui_native_GetDlgItem(dialog, id);
}

ABI iptr ui_native_SetDlgItemTextW(iptr dialog, iptr id, iptr text)
{
    DkWindow *c = api_control(dialog, id);
    return c
        ? dk_send(c, WM_SETTEXT, 0, text)
        : 0;
}

ABI iptr ui_native_GetDlgItemTextW(iptr dialog, iptr id, iptr buffer, iptr capacity)
{
    DkWindow *c = api_control(dialog, id);
    return c
        ? dk_send(c, WM_GETTEXT, capacity, buffer)
        : 0;
}

ABI iptr ui_native_GetDlgItemInt(iptr dialog, iptr id, iptr valid, iptr isSigned)
{
    DkWindow *c = api_control(dialog, id);
    int ok = 0;
    long long value = 0;
    if (c && c->text)
    {
        const u16 *t = c->text;
        while (*t == ' ' || *t == '\t')
        {
            t++;
        }
        int negative = 0;
        if (*t == '-' || *t == '+')
        {
            negative = *t == '-';
            t++;
        }
        int digits = 0;
        while (*t >= '0' && *t <= '9' && value <= 0xFFFFFFFFLL)
        {
            value = value * 10 + (*t++ - '0');
            digits++;
        }
        while (*t == ' ' || *t == '\t')
        {
            t++;
        }
        if (negative)
        {
            value = -value;
        }
        ok = digits && !*t &&
             (isSigned
                  ? value >= -0x80000000LL && value <= 0x7FFFFFFFLL
                  : value >= 0 && value <= 0xFFFFFFFFLL);
    }
    if (valid)
    {
        *(int *)valid = ok;
    }
    return ok
        ? (iptr)value
        : 0;
}

ABI iptr ui_native_SendDlgItemMessageW(iptr dialog, iptr id, iptr message, iptr wparam, iptr lparam)
{
    DkWindow *c = api_control(dialog, id);
    return c
        ? dk_send(c, (u32)message, wparam, lparam)
        : 0;
}

ABI iptr ui_native_MessageBoxW(iptr owner, iptr text, iptr caption, iptr style)
{
    static const u16 error[] = {'E', 'r', 'r', 'o', 'r', 0}, empty[1];
    dk_present(1);
    hal_memset(dk.keys, 0, sizeof dk.keys);
    return dlg_message_box(owner, text
                                      ? (const u16 *)text
                                      : empty,
                           caption
                               ? (const u16 *)caption
                               : error,
                           (u32)style);
}

ABI iptr gui_native_MessageBeep(iptr type)
{
    return 1;
}

ABI iptr ui_native_WinHelpW(iptr window, iptr file, iptr command, iptr data)
{
    return 1;
}

/* ---------------------------------------------------------------- menus and accelerators */

ABI iptr ui_native_CreateMenu(void)
{
    return menu_create(0);
}

ABI iptr ui_native_CreatePopupMenu(void)
{
    return menu_create(1);
}

ABI iptr ui_native_AppendMenuW(iptr menu, iptr flags, iptr item, iptr text)
{
    u32 f = (u32)flags;
    return menu_append(menu, f, item, f & (MF_SEPARATOR | 0x100 | 4)
                                          ? 0
                                          : (const u16 *)text);
}

ABI iptr ui_native_DestroyMenu(iptr menu)
{
    return menu_destroy(menu);
}

ABI iptr gui_native_CheckMenuItem(iptr menu, iptr item, iptr flags)
{
    return menu_check(menu, (u32)item, (u32)flags);
}

ABI iptr gui_native_EnableMenuItem(iptr menu, iptr item, iptr flags)
{
    return menu_enable(menu, (u32)item, (u32)flags);
}

ABI iptr gui_native_GetSubMenu(iptr menu, iptr position)
{
    return menu_sub(menu, (int)position);
}

ABI iptr gui_native_DrawMenuBar(iptr window)
{
    return 1;
}

ABI iptr ui_native_CreateAcceleratorTableW(iptr entries, iptr count)
{
    return accel_create((const u8 *)entries, (int)count);
}

ABI iptr ui_native_DestroyAcceleratorTable(iptr table)
{
    DkObject *o = dk_object(table, DK_ACCEL);
    if (!o)
    {
        return 0;
    }
    dk_free_handle(table);
    dk_free(o);
    return 1;
}

/* ---------------------------------------------------------------- icons and cursors */

static iptr api_small_object(u8 kind)
{
    DkObject *o = dk_alloc(sizeof(DkObject));
    if (!o)
    {
        return 0;
    }
    if (!dk_new_handle(o, kind))
    {
        dk_free(o);
        return 0;
    }
    return o->handle;
}

ABI iptr ui_native_LoadCursorW(iptr instance, iptr name)
{
    static iptr cursor;
    if (!cursor)
    {
        cursor = api_small_object(DK_CURSOR);
        if (cursor)
        {
            dk_object(cursor, DK_CURSOR)->stock = 1;
        }
    }
    return cursor;
}

ABI iptr ui_native_LoadIconW(iptr instance, iptr name)
{
    static iptr icon;
    if (!icon)
    {
        icon = api_small_object(DK_ICON);
        if (icon)
        {
            dk_object(icon, DK_ICON)->stock = 1;
        }
    }
    return icon;
}

ABI iptr ui_native_CreateIconFromResourceEx(iptr bits, iptr size, iptr isIcon, iptr version, iptr cx, iptr cy,
                                            iptr flags)
{
    return api_small_object(isIcon
                                ? DK_ICON
                                : DK_CURSOR);
}

static iptr api_destroy_small(iptr handle, u8 kind)
{
    DkObject *o = dk_object(handle, kind);
    if (o && !o->stock)
    {
        dk_free_handle(handle);
        dk_free(o);
    }
    return 1;
}

ABI iptr ui_native_DestroyIcon(iptr icon)
{
    return api_destroy_small(icon, DK_ICON);
}

ABI iptr ui_native_DestroyCursor(iptr cursor)
{
    return api_destroy_small(cursor, DK_CURSOR);
}

ABI iptr gui_native_SetCursor(iptr cursor)
{
    static iptr current;
    iptr old = current;
    current = cursor;
    return old;
}

/* ---------------------------------------------------------------- system */

ABI iptr ui_native_GetSystemMetrics(iptr index)
{
    switch ((int)index)
    {
    case 0:
    case 16:
        return dk.screen.width;
    case 1:
    case 17:
        return dk.screen.height;
    case 2:
    case 3:
    case 9:
    case 10:
    case 20:
    case 21:
        return 16;
    case 11:
    case 12:
    case 13:
    case 14:
        return 32;
    case 19:
        return 1;
    case 30:
    case 31:
        return 18;
    case 36:
    case 37:
        return 4;
    case 43:
        return 2;
    default:
        return 0;
    }
}

ABI iptr ui_native_SystemParametersInfoW(iptr action, iptr value, iptr data, iptr flags)
{
    if (action == 0x16)
    {
        if (data)
        {
            *(int *)data = dk.keyboardDelay;
        }
        return 1;
    }
    if (action == 0x17)
    {
        int delay = (int)value;
        dk.keyboardDelay = delay < 0
            ? 0
            : delay > 3
                ? 3
                : delay;
        return 1;
    }
    if (action == 0x0A && data)
    {
        *(int *)data = 31;
        return 1;
    }
    return 0;
}

/* ---------------------------------------------------------------- GDI */

ABI iptr ui_native_GetStockObject(iptr index)
{
    return index >= 0 && index < 18
        ? dk.stock[index]
        : 0;
}

ABI iptr gui_native_GetStockObject(iptr index)
{
    return ui_native_GetStockObject(index);
}

ABI iptr ui_native_SelectObject(iptr hdc, iptr object)
{
    return gdi_select_object(hdc, object);
}

ABI iptr gui_native_SelectObject(iptr hdc, iptr object)
{
    return gdi_select_object(hdc, object);
}

ABI iptr ui_native_DeleteObject(iptr object)
{
    return gdi_delete_object(object);
}

ABI iptr gui_native_DeleteObject(iptr object)
{
    return gdi_delete_object(object);
}

ABI iptr ui_native_GetObjectType(iptr object)
{
    return gdi_object_type(object);
}

ABI iptr ui_native_GetObjectW(iptr object, iptr size, iptr buffer)
{
    return gdi_get_object(object, (int)size, (u8 *)buffer);
}

ABI iptr gui_native_CreateCompatibleDC(iptr hdc)
{
    DkDc *dc = gdi_new_dc(DK_DC_MEMORY, 0);
    return dc
        ? dc->o.handle
        : 0;
}

ABI iptr gui_native_DeleteDC(iptr hdc)
{
    return gdi_delete_dc(hdc);
}

ABI iptr ui_native_CreateDIBitmap(iptr hdc, iptr header, iptr init, iptr bits, iptr info, iptr usage)
{
    return gdi_create_dib_bitmap((const u8 *)header, (u32)init, (const u8 *)bits, (const u8 *)info, (u32)usage);
}

ABI iptr ui_native_SetDIBitsToDevice(iptr hdc, iptr x, iptr y, iptr w, iptr h, iptr sx, iptr sy, iptr start,
                                     iptr lines, iptr bits, iptr info, iptr usage)
{
    return gdi_set_dib_bits(hdc, (int)x, (int)y, (int)w, (int)h, (int)sx, (int)sy, (int)start, (int)lines,
                            (const u8 *)bits, (const u8 *)info, (int)usage);
}

ABI iptr gui_native_BitBlt(iptr hdc, iptr x, iptr y, iptr w, iptr h, iptr source, iptr sx, iptr sy, iptr rop)
{
    return gdi_stretch_blt(hdc, (int)x, (int)y, (int)w, (int)h, source, (int)sx, (int)sy, (int)w, (int)h,
                           (u32)rop);
}

ABI iptr gui_native_StretchBlt(iptr hdc, iptr x, iptr y, iptr w, iptr h, iptr source, iptr sx, iptr sy, iptr sw,
                               iptr sh, iptr rop)
{
    return gdi_stretch_blt(hdc, (int)x, (int)y, (int)w, (int)h, source, (int)sx, (int)sy, (int)sw, (int)sh,
                           (u32)rop);
}

ABI iptr ui_native_PatBlt(iptr hdc, iptr x, iptr y, iptr w, iptr h, iptr rop)
{
    return gdi_pat_blt(hdc, (int)x, (int)y, (int)w, (int)h, (u32)rop);
}

ABI iptr gui_native_PatBlt(iptr hdc, iptr x, iptr y, iptr w, iptr h, iptr rop)
{
    return ui_native_PatBlt(hdc, x, y, w, h, rop);
}

ABI iptr ui_native_CreateFontIndirectW(iptr logFont)
{
    DkFont *f = gdi_create_font((const u8 *)logFont);
    return f
        ? f->o.handle
        : 0;
}

ABI iptr ui_native_GetTextMetricsA(iptr hdc, iptr buffer)
{
    return gdi_text_metrics(hdc, (u8 *)buffer);
}

ABI iptr ui_native_DrawTextW(iptr hdc, iptr text, iptr count, iptr rect, iptr format)
{
    if (!rect)
    {
        return 0;
    }
    static const u16 empty[1];
    const u16 *t = text
        ? (const u16 *)text
        : empty;
    int length = (int)count < 0
        ? (int)dk_wide_length(t)
        : (int)count;
    DkRect r = API_RECT(rect);
    int height = gdi_draw_text(hdc, t, length, &r, (u32)format);
    if ((u32)format & 0x400)
    {
        *(DkRect *)rect = r;
    }
    return height;
}

static u32 api_set_color(iptr hdc, u32 *field, iptr color)
{
    if (!api_dc(hdc))
    {
        return 0xFFFFFFFFu;
    }
    u32 old = *field;
    *field = (u32)color & 0xFFFFFF;
    return old;
}

ABI iptr ui_native_SetBkColor(iptr hdc, iptr color)
{
    DkDc *dc = api_dc(hdc);
    return dc
        ? (iptr)api_set_color(hdc, &dc->bkColor, color)
        : (iptr)0xFFFFFFFFu;
}

ABI iptr gui_native_SetBkColor(iptr hdc, iptr color)
{
    return ui_native_SetBkColor(hdc, color);
}

ABI iptr gui_native_SetTextColor(iptr hdc, iptr color)
{
    DkDc *dc = api_dc(hdc);
    return dc
        ? (iptr)api_set_color(hdc, &dc->textColor, color)
        : (iptr)0xFFFFFFFFu;
}

ABI iptr ui_native_SetBkMode(iptr hdc, iptr mode)
{
    DkDc *dc = api_dc(hdc);
    if (!dc)
    {
        return 0;
    }
    int old = dc->bkMode;
    dc->bkMode = (int)mode;
    return old;
}

ABI iptr gui_native_SetBkMode(iptr hdc, iptr mode)
{
    return ui_native_SetBkMode(hdc, mode);
}

ABI iptr gui_native_GetDeviceCaps(iptr hdc, iptr index)
{
    return gdi_device_caps((int)index);
}

/* ---------------------------------------------------------------- start-up */

/* front: the framebuffer the video interface shows, through the uncached segment. The desktop draws into a
 * back buffer of the same size and copies finished frames to it (dk_present). */
static void desktop_init(u16 *front, int width, int height)
{
    dk.front = front;
    dk.screen.pixels = dk_alloc((u32)(width * height * 2));
    if (!dk.screen.pixels)
    {
        hal_fatal("no memory for the back buffer", (u32)(width * height * 2));
    }
    dk.screen.width = width;
    dk.screen.height = height;
    dk.screen.stride = width;
    dk.nextAtom = 0xC000;
    dk.keyboardDelay = 1;
    font_init();
    gdi_init();
    controls_register();
    profile_load();
}
