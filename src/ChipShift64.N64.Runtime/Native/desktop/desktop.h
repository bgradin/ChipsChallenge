/* A single-task Win32 desktop for the Nintendo 64: windows, messages, painting, a 16-bit software GDI,
 * dialogs and standard controls, menus shown as a full-screen pad-driven overlay, and the controller as
 * the only input. A C port of the subset of src/Win16.Desktop (the portable C# desktop) that the shared
 * Win16 runtime calls through ui_native_* / gui_native_*. Game-agnostic: game specifics arrive in the
 * presentation profile (profile.c).
 *
 * Structure layouts follow the shared runtime's Win64 conventions on a big-endian, 32-bit CPU:
 *  - pointer and handle slots hold the native 32-bit value in the first 4 bytes of each 8-byte slot;
 *  - RECTs, wide strings and the int/u32 out-parameters are native order;
 *  - LOGFONTW, TEXTMETRICA, BITMAP, MSG/PAINTSTRUCT integer fields, DLGTEMPLATE, ACCEL and DIBs are
 *    little-endian (read and written through ui_get / ui_put).
 * Included into runtime_win16.c after the shared runtime. */
#ifndef N64_DESKTOP_H
#define N64_DESKTOP_H

typedef int s32;

typedef struct
{
    int left, top, right, bottom;
} DkRect;

/* Non-overlapping rectangles; enough for update regions and window clipping. On overflow a region
 * collapses to its bounding rectangle, which is always a valid superset for repainting. */
#define DK_REGION_RECTS 24
typedef struct
{
    u32 count;
    DkRect r[DK_REGION_RECTS];
} DkRegion;

/* RGBA5551 pixels (the framebuffer format). Bit 0 (alpha) is always set. */
typedef struct
{
    u16 *pixels;
    int width, height, stride;
} DkSurface;

enum
{
    DK_FREE,
    DK_WINDOW,
    DK_DC,
    DK_BITMAP,
    DK_BRUSH,
    DK_PEN,
    DK_FONT,
    DK_PALETTE,
    DK_MENU,
    DK_ACCEL,
    DK_ICON,
    DK_CURSOR,
    DK_EVENT,
    DK_MODULE
};

typedef struct
{
    u8 kind, stock;
    iptr handle;
} DkObject;

struct DkWindow;
typedef iptr (*DkBuiltin)(struct DkWindow *, u32, iptr, iptr);
typedef ABI iptr (*DkProcedure)(iptr, u32, iptr, iptr);
typedef ABI void (*DkTimerProcedure)(iptr, u32, iptr, u32);

typedef struct DkClass
{
    struct DkClass *next;
    u16 name[64];
    u16 atom;
    u32 style;
    iptr procedure;
    DkBuiltin builtin;
    int windowExtra;
    iptr background, menuName, icon, cursor, instance;
} DkClass;

typedef struct
{
    iptr procedure, result;
    int ended, baseX, baseY;
    iptr font;
    /* Hidden push buttons that the controller's A and B press instead (0: none). See dlg_take_buttons. */
    int buttonA, buttonB;
} DkDialog;

typedef struct DkWindow
{
    DkObject o;
    DkClass *cls;
    u32 style, exStyle;
    struct DkWindow *parent, *owner, *children, *sibling;
    /* Child windows: parent client coordinates. Top-level windows: screen coordinates of the client. */
    DkRect rect;
    u16 *text;
    iptr id, procedure, userData, font;
    DkBuiltin builtin;
    u8 *extra;
    int extraBytes;
    DkRegion update;
    int erase, destroyed, minimized, frameDirty;
    struct DkMenu *menu;
    DkDialog *dialog;
    void *control;
    struct DkWindow *lastFocus;
} DkWindow;

typedef struct
{
    DkObject o;
    DkSurface surface;
    int bitsPerPixel;
} DkBitmap;

typedef struct
{
    DkObject o;
    u32 color;
    int hollow;
} DkBrush, DkPen;

typedef struct
{
    DkObject o;
    u8 logFont[92];
    int halves, bold, italic, underline, fixed; /* halves: size in half steps of the 13-pixel cell */
    int ascent, descent, height, internalLeading, averageWidth, maxWidth, weight;
    u8 pitch;
} DkFont;

enum
{
    DK_DC_WINDOW,
    DK_DC_MEMORY,
    DK_DC_SCREEN
};

typedef struct
{
    DkObject o;
    int kind;
    DkWindow *window;
    int hasPaintClip, hasClipRect;
    DkRegion paintClip;
    DkRect clipRect;
    DkBitmap *bitmap;
    DkBrush *brush;
    DkPen *pen;
    DkFont *font;
    u32 bkColor, textColor, textAlign;
    int bkMode, penX, penY;
} DkDc;

typedef struct
{
    u32 flags;
    iptr id;
    u16 *text;
    struct DkMenu *popup;
} DkMenuEntry;

typedef struct DkMenu
{
    DkObject o;
    int popup, count, capacity;
    DkMenuEntry *items;
} DkMenu;

typedef struct
{
    DkObject o;
    int count;
    struct
    {
        u8 flags;
        u16 key, command;
    } entries[];
} DkAccel;

typedef struct
{
    DkObject o;
    u32 signals;
} DkEvent;

typedef struct
{
    iptr window;
    u32 message;
    iptr wparam, lparam;
    u32 time;
    int x, y;
} DkMsg;

typedef struct
{
    iptr window, procedure;
    u32 id, interval, due, active;
} DkTimer;

#define DK_HANDLES 2048
#define DK_POSTED 256
#define DK_HARDWARE 64
#define DK_TIMERS 32
#define DK_TOP_LEVEL 16

/* Presentation profile (profile.c), supplied by the ROM builder (N64.Rom.DesktopProfile): how the pad
 * drives the program and how its menu is shown. */
#define DK_PROFILE_HIDDEN 32
#define DK_PROFILE_CONTROL 0x100
#define DK_PROFILE_SHIFT 0x200
#define DK_PROFILE_DIALOGS 8
typedef struct
{
    u16 keys[16];                   /* virtual key for each pad button bit (bit 15 = A ... bit 0 = C-right),
                                     * with DK_PROFILE_CONTROL / DK_PROFILE_SHIFT for a chord */
    int stickAsDpad;
    u32 hiddenCount;
    u32 hidden[DK_PROFILE_HIDDEN];  /* command ids; 0x80000000 | position for top-level popups */
    u32 suppressedCount;
    u16 suppressed[DK_PROFILE_DIALOGS][48]; /* captions of dialogs cancelled unseen (DLG_DISMISSED) */
} DkProfile;

static struct
{
    DkSurface screen;
    DkObject *handles[DK_HANDLES];
    u32 nextHandle;
    DkClass *classes;
    u16 nextAtom;
    DkWindow *top[DK_TOP_LEVEL]; /* top-level windows, bottom to top */
    u32 topCount;
    DkMsg posted[DK_POSTED];
    u32 postedCount;
    DkMsg hardware[DK_HARDWARE];
    u32 hardwareCount;
    DkTimer timers[DK_TIMERS];
    u32 nextTimer;
    u8 keys[256];
    int quit, quitCode;
    DkWindow *focus, *capture, *active;
    DkClass *dialogClass;
    iptr stock[18], systemBrushes[32];
    DkBitmap *defaultBitmap;
    DkDc *ownDcs[DK_TOP_LEVEL * 4];
    DkWindow *ownDcWindows[DK_TOP_LEVEL * 4];
    /* Virtual clock: milliseconds the program has run, excluding time spent in the menu. */
    u32 pausedAt, pausedTotal, paused;
    u16 padButtons;
    u16 heldKey;
    u32 heldNext;
    int keyboardDelay;
    DkRect dirty; /* screen pixels drawn since the last present */
    u16 *front;   /* the framebuffer shown (uncached view); dk.screen is the back buffer */
    u32 presentedFrame;
    DkProfile profile;
    int menuOpen;
} dk;

/* Win32 constants used by the desktop subset. */
#define WM_CREATE 0x01
#define WM_DESTROY 0x02
#define WM_MOVE 0x03
#define WM_SIZE 0x05
#define WM_ACTIVATE 0x06
#define WM_SETFOCUS 0x07
#define WM_KILLFOCUS 0x08
#define WM_ENABLE 0x0A
#define WM_SETTEXT 0x0C
#define WM_GETTEXT 0x0D
#define WM_GETTEXTLENGTH 0x0E
#define WM_PAINT 0x0F
#define WM_CLOSE 0x10
#define WM_QUIT 0x12
#define WM_ERASEBKGND 0x14
#define WM_SHOWWINDOW 0x18
#define WM_ACTIVATEAPP 0x1C
#define WM_SETCURSOR 0x20
#define WM_SETFONT 0x30
#define WM_GETFONT 0x31
#define WM_NCCREATE 0x81
#define WM_NCDESTROY 0x82
#define WM_GETDLGCODE 0x87
#define WM_KEYDOWN 0x100
#define WM_KEYUP 0x101
#define WM_CHAR 0x102
#define WM_SYSKEYDOWN 0x104
#define WM_SYSKEYUP 0x105
#define WM_SYSCHAR 0x106
#define WM_INITDIALOG 0x110
#define WM_COMMAND 0x111
#define WM_SYSCOMMAND 0x112
#define WM_TIMER 0x113
#define WM_INITMENU 0x116
#define WM_INITMENUPOPUP 0x117
#define WM_CTLCOLORMSGBOX 0x132
#define WM_CTLCOLOREDIT 0x133
#define WM_CTLCOLORLISTBOX 0x134
#define WM_CTLCOLORBTN 0x135
#define WM_CTLCOLORDLG 0x136
#define WM_CTLCOLORSTATIC 0x138
#define WS_POPUP 0x80000000u
#define WS_CHILD 0x40000000u
#define WS_VISIBLE 0x10000000u
#define WS_DISABLED 0x08000000u
#define WS_CLIPCHILDREN 0x02000000u
#define WS_CAPTION 0x00C00000u
#define WS_BORDER 0x00800000u
#define WS_DLGFRAME 0x00400000u
#define WS_VSCROLL 0x00200000u
#define WS_GROUP 0x00020000u
#define WS_TABSTOP 0x00010000u
#define CW_USEDEFAULT ((int)0x80000000)
#define COLOR_WINDOW 5
#define COLOR_WINDOWTEXT 8
#define COLOR_HIGHLIGHT 13
#define COLOR_HIGHLIGHTTEXT 14
#define COLOR_BTNFACE 15
#define COLOR_BTNSHADOW 16
#define COLOR_GRAYTEXT 17
#define VK_TAB 0x09
#define VK_RETURN 0x0D
#define VK_SHIFT 0x10
#define VK_CONTROL 0x11
#define VK_ESCAPE 0x1B
#define VK_SPACE 0x20
#define VK_PRIOR 0x21
#define VK_NEXT 0x22
#define VK_END 0x23
#define VK_HOME 0x24
#define VK_LEFT 0x25
#define VK_UP 0x26
#define VK_RIGHT 0x27
#define VK_DOWN 0x28
#define IDOK 1
#define IDCANCEL 2
#define MF_GRAYED 1u
#define MF_DISABLED 2u
#define MF_CHECKED 8u
#define MF_POPUP 0x10u
#define MF_BYPOSITION 0x400u
#define MF_SEPARATOR 0x800u

/* region.c */
static int rect_empty(DkRect r);
static DkRect rect_make(int x, int y, int width, int height);
static DkRect rect_offset(DkRect r, int dx, int dy);
static DkRect rect_inflate(DkRect r, int dx, int dy);
static DkRect rect_intersect(DkRect a, DkRect b);
static DkRect rect_union(DkRect a, DkRect b);
static int rect_contains(DkRect r, int x, int y);
static void region_set(DkRegion *g, DkRect r);
static DkRect region_bounds(const DkRegion *g);
static void region_union(DkRegion *g, DkRect r);
static void region_subtract(DkRegion *g, DkRect cut);
static void region_intersect_rect(DkRegion *g, DkRect clip);
static void region_intersect(DkRegion *g, const DkRegion *other);
static void region_offset(DkRegion *g, int dx, int dy);

/* core: memory, handles, text */
static void *dk_alloc(u32 bytes);
static void dk_free(void *p);
static iptr dk_new_handle(DkObject *o, u8 kind);
static void dk_free_handle(iptr handle);
static DkObject *dk_object(iptr handle, u8 kind);
static DkWindow *dk_window(iptr handle);
static u32 dk_wide_length(const u16 *text);
static u16 *dk_wide_copy(const u16 *text, int length);
static u16 *dk_ascii(const char *text);
static int dk_wide_iequal(const u16 *a, const u16 *b);
static int dk_copy_text(const u16 *text, iptr buffer, int capacity);
static u32 dk_now(void);
static u32 dk_system_color(int index);
static void dk_mark_dirty(DkRect r);

/* windows.c */
static iptr dk_send(DkWindow *w, u32 message, iptr wparam, iptr lparam);
static void dk_post(iptr window, u32 message, iptr wparam, iptr lparam);
static DkWindow *dk_create_window(u32 exStyle, DkClass *cls, const u16 *title, u32 style, int x, int y,
                                  int width, int height, DkWindow *parent, iptr menuOrId, iptr param,
                                  DkDialog *dialog);
static int dk_destroy_window(DkWindow *w);
static int dk_show_window(DkWindow *w, int command);
static void dk_set_visible(DkWindow *w, int visible);
static void dk_move_window(DkWindow *w, int x, int y, int width, int height, int move, int size, int notify);
static void dk_enable_window(DkWindow *w, int enable);
static DkWindow *dk_set_focus(DkWindow *w);
static void dk_activate(DkWindow *top, int focus);
static DkWindow *dk_top(DkWindow *w);
static int dk_is_child(const DkWindow *w);
static int dk_is_within(const DkWindow *candidate, const DkWindow *ancestor);
static DkRect dk_client(const DkWindow *w);
static void dk_client_origin(const DkWindow *w, int *x, int *y);
static DkRect dk_frame(const DkWindow *top);
static void dk_invalidate(DkWindow *w, const DkRect *rect, int erase, int children);
static void dk_invalidate_screen(DkRect area);
static void dk_validate(DkWindow *w, const DkRect *rect);
static void dk_visible_region(DkWindow *w, int clipChildren, DkRegion *out);
static void dk_update_window(DkWindow *w);
static int dk_get_message(DkMsg *m, iptr filter, u32 min, u32 max, int remove);
static iptr dk_dispatch(const DkMsg *m);
static int dk_translate(const DkMsg *m);
static void dk_idle(void);
static void dk_present(int wait);
static DkClass *dk_find_class(iptr name);
static DkClass *dk_register(const u16 *name, u32 style, iptr procedure, DkBuiltin builtin, int extra,
                            iptr background, u16 atom);
static iptr dk_def_window_proc(DkWindow *w, u32 message, iptr wparam, iptr lparam);
static void dk_set_text(DkWindow *w, const u16 *text);
static int dk_key_down(int vk);
static void dk_pause(int paused);
static void dk_screen_origin(const DkWindow *w, int *x, int *y);
static DkWindow *dk_input_window(void);
static int dk_in_dialog(DkWindow *w);
static u16 dk_read_pad(void);
static u16 dk_upper(u16 c);
static u32 dk_set_timer(iptr window, u32 id, u32 interval, iptr procedure);
static int dk_kill_timer(iptr window, u32 id);
static void dk_scroll_window(DkWindow *w, int dx, int dy, const DkRect *scroll, const DkRect *clipRect);
static iptr dk_get_window_long(DkWindow *w, int index);
static iptr dk_set_window_long(DkWindow *w, int index, iptr value);

/* gdi.c */
static void gdi_init(void);
static u16 gdi_pixel(u32 colorRef);
static u32 gdi_color_ref(u16 pixel);
static DkBrush *gdi_brush(iptr handle);
static iptr gdi_system_brush(int index);
static iptr gdi_get_dc(DkWindow *window);
static int gdi_release_dc(iptr handle);
static iptr gdi_begin_paint(DkWindow *w, u8 *paint);
static void gdi_fill_rect(iptr hdc, DkRect rect, u32 colorRef);
static void gdi_frame_rect(iptr hdc, DkRect rect, u32 colorRef);
static void gdi_erase(DkWindow *w, iptr hdc, iptr brush);
static int gdi_draw_text(iptr hdc, const u16 *text, int length, DkRect *rect, u32 format);
static void gdi_focus_rect(iptr hdc, DkRect r);
static void gdi_line(iptr hdc, int x0, int y0, int x1, int y1, u32 colorRef);
static void gdi_screen_fill(DkRect r, u32 colorRef);
static void gdi_screen_text(const u16 *text, int length, int x, int y, u32 colorRef, DkFont *font);
static DkFont *gdi_dialog_font(void);
static DkFont *gdi_system_font(void);
static DkFont *gdi_font(iptr handle);
static DkFont *gdi_create_font(const u8 *logFont);
static void gdi_forget_window(DkWindow *w);

/* font.c */
static void font_init(void);
static int font_measure(const DkFont *f, const u16 *text, int length);
static void font_set_scale(DkFont *f, int halves);
static DkFont *chrome_font(void);
static void font_draw(DkSurface *s, const DkRegion *clip, int x, int y, const DkFont *f, const u16 *text,
                      int length, u16 ink);

/* controls.c / dialogs.c */
static void controls_register(void);
static DkWindow *dlg_find_control(DkWindow *dialog, int id);
static void dlg_press(DkWindow *dialog, int id);
static DkWindow *dlg_enter_button(DkWindow *dialog);
static iptr dlg_dialog_box(const u8 *dialogTemplate, iptr ownerHandle, iptr procedure, iptr param,
                           int modal);
static int dlg_end_dialog(DkWindow *w, iptr result);
static int dlg_is_dialog_message(DkWindow *dialog, const DkMsg *m);
static int dlg_message_box(iptr owner, const u16 *text, const u16 *caption, u32 style);

/* menus.c */
static iptr menu_create(int popup);
static int menu_append(iptr handle, u32 flags, iptr item, const u16 *text);
static int menu_destroy(iptr handle);
static int menu_check(iptr handle, u32 item, u32 flags);
static int menu_enable(iptr handle, u32 item, u32 flags);
static iptr menu_sub(iptr handle, int position);
static DkMenuEntry *menu_find(DkMenu *menu, u32 item, u32 flags);
static iptr accel_create(const u8 *entries, int count);
static int accel_translate(DkWindow *window, iptr table, const DkMsg *m);
static void menu_overlay_run(DkWindow *owner);

/* Provided by the platform (audio.c): WinMM, and finished-song notifications. */
static void audio_poll(void);
static iptr audio_load_library(const u16 *name);
static iptr audio_procedure(iptr module, const char *name);

/* profile.c */
static void profile_load(void);
static int profile_hidden(u32 id);
static int profile_suppressed(const u16 *caption);
#endif
