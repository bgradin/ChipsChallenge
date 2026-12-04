/* Desktop memory, handles, wide strings and the virtual clock. */

static void *dk_alloc(u32 bytes)
{
    void *p = n64_heap_alloc(bytes ? bytes : 1, 1);
    if (!p)
    {
        hal_log_hex("desktop: out of memory; request", bytes);
    }
    return p;
}

static void dk_free(void *p)
{
    if (p)
    {
        n64_heap_free(p);
    }
}

/* Handles are small distinct values (never 0, never a pointer, never an atom) in one table. Values are
 * handed out round-robin so a destroyed window's handle is not soon reused. */
static iptr dk_new_handle(DkObject *o, u8 kind)
{
    for (u32 n = 0; n < DK_HANDLES; n++)
    {
        u32 i = (dk.nextHandle + n) % DK_HANDLES;
        if (!dk.handles[i])
        {
            dk.handles[i] = o;
            dk.nextHandle = i + 1;
            o->kind = kind;
            o->handle = (iptr)(0x10000 + i * 4);
            return o->handle;
        }
    }
    hal_log("desktop: handle table full\n");
    return 0;
}

static u32 dk_handle_index(iptr handle)
{
    u32 value = (u32)handle;
    if (value < 0x10000 || value >= 0x10000 + DK_HANDLES * 4 || (value & 3))
    {
        return DK_HANDLES;
    }
    return (value - 0x10000) / 4;
}

static void dk_free_handle(iptr handle)
{
    u32 i = dk_handle_index(handle);
    if (i < DK_HANDLES)
    {
        dk.handles[i] = 0;
    }
}

/* The object behind a handle, of the given kind (DK_FREE accepts any kind). */
static DkObject *dk_object(iptr handle, u8 kind)
{
    u32 i = dk_handle_index(handle);
    DkObject *o = i < DK_HANDLES
        ? dk.handles[i]
        : 0;
    return o && (kind == DK_FREE || o->kind == kind)
        ? o
        : 0;
}

static DkWindow *dk_window(iptr handle)
{
    DkWindow *w = (DkWindow *)dk_object(handle, DK_WINDOW);
    return w && !w->destroyed
        ? w
        : 0;
}

static u32 dk_wide_length(const u16 *text)
{
    u32 n = 0;
    while (text && text[n])
    {
        n++;
    }
    return n;
}

/* A heap copy of length units of text (all of it when length < 0), NUL terminated. */
static u16 *dk_wide_copy(const u16 *text, int length)
{
    u32 n = length < 0
        ? dk_wide_length(text)
        : (u32)length;
    u16 *copy = dk_alloc((n + 1) * 2);
    if (copy)
    {
        for (u32 i = 0; i < n; i++)
        {
            copy[i] = text[i];
        }
        copy[n] = 0;
    }
    return copy;
}

static u16 *dk_ascii(const char *text)
{
    u32 n = 0;
    while (text[n])
    {
        n++;
    }
    u16 *wide = dk_alloc((n + 1) * 2);
    if (wide)
    {
        for (u32 i = 0; i <= n; i++)
        {
            wide[i] = (u8)text[i];
        }
    }
    return wide;
}

static u16 dk_upper(u16 c)
{
    return c >= 'a' && c <= 'z'
        ? (u16)(c - 32)
        : c;
}

static int dk_wide_iequal(const u16 *a, const u16 *b)
{
    for (u32 i = 0;; i++)
    {
        if (dk_upper(a[i]) != dk_upper(b[i]))
        {
            return 0;
        }
        if (!a[i])
        {
            return 1;
        }
    }
}

/* Copies text into a caller buffer of capacity units, NUL terminated; returns the units copied. */
static int dk_copy_text(const u16 *text, iptr buffer, int capacity)
{
    if (!buffer || capacity <= 0)
    {
        return 0;
    }
    u16 *out = (u16 *)buffer;
    int n = (int)dk_wide_length(text);
    if (n > capacity - 1)
    {
        n = capacity - 1;
    }
    for (int i = 0; i < n; i++)
    {
        out[i] = text[i];
    }
    out[n] = 0;
    return n;
}

/* GetTickCount: wall time minus the time spent with the menu open, so the program never sees it. */
static u32 dk_now(void)
{
    u32 now = hal_milliseconds();
    return (dk.paused
        ? dk.pausedAt
        : now) - dk.pausedTotal;
}

static void dk_pause(int paused)
{
    if (paused && !dk.paused)
    {
        dk.pausedAt = hal_milliseconds();
        dk.paused = 1;
    }
    else if (!paused && dk.paused)
    {
        dk.pausedTotal += hal_milliseconds() - dk.pausedAt;
        dk.paused = 0;
    }
}

/* Classic Windows system colors as COLORREF (0x00BBGGRR), with the desktop's green for captions and
 * highlighted items. */
static u32 dk_system_color(int index)
{
    static const u32 colors[] = {0xC0C0C0, 0x808000, 0x008000, 0x808080, 0xC0C0C0, 0xFFFFFF,
                                 0x000000, 0x000000, 0x000000, 0xFFFFFF, 0xC0C0C0, 0xC0C0C0,
                                 0x808080, 0x008000, 0xFFFFFF, 0xC0C0C0, 0x808080, 0x808080,
                                 0x000000, 0xC0C0C0, 0xFFFFFF, 0x000000, 0xDFDFDF};
    return index >= 0 && index < (int)(sizeof(colors) / sizeof(colors[0]))
        ? colors[index]
        : 0xC0C0C0;
}

static void dk_mark_dirty(DkRect r)
{
    DkRect screen = {0, 0, dk.screen.width, dk.screen.height};
    dk.dirty = rect_union(dk.dirty, rect_intersect(r, screen));
}

/* Makes drawn pixels visible. The desktop draws into a back buffer; the dirty part is copied to the
 * framebuffer the video interface shows, so only finished frames are ever seen. With wait, the copy
 * starts at the next video field, ahead of the beam, so it does not tear. */
static void dk_present(int wait)
{
    if (rect_empty(dk.dirty))
    {
        return;
    }
    if (wait)
    {
        hal_video_wait_vblank();
    }
    DkRect d = dk.dirty;
    dk.dirty.left = dk.dirty.top = dk.dirty.right = dk.dirty.bottom = 0;
    /* Whole 8-byte units: 4 pixels. */
    int left = d.left & ~3, right = (d.right + 3) & ~3;
    if (right > dk.screen.width)
    {
        right = dk.screen.width;
    }
    int words = (right - left) / 4;
    for (int y = d.top; y < d.bottom; y++)
    {
        hal_copy64(dk.front + y * dk.screen.stride + left, dk.screen.pixels + y * dk.screen.stride + left, (u32)words);
    }
    dk.presentedFrame = hal_video_frame();
}
