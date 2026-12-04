/* The Win16 layer on the Nintendo 64, as one translation unit: the shared Win16 runtime
 * (src/Win16.Runtime/Native) unchanged, then the Win32 services it calls, implemented on the N64.Runtime
 * library (src/N64.Runtime/Native), and the program entry the library boots. Built by rebuild_payload.py.
 * Game-agnostic. */
#define WIN16_ABI
#define WIN16_BIG_ENDIAN
/* Pointers are 32 bits: Win32 handle and argument slots are pointer-sized, as on Win64. */
#define WIN16_IPTR long
#define WIN16_NATIVE_ALIGN __attribute__((aligned(8)))
#define NE_RUNTIME
#define NE_WHOLE_TASK
/* The program's binding table is fixed for the task: checked once, not on every entry. */
#define WIN16_PROGRAM_TABLE_FIXED
/* Guest memory accesses find their segment through a cache instead of a list walk. */
#define WIN16_SEGMENT_CACHE
/* 4 MiB console budget; see the memory plan in N64Program. */
#define WIN16_HEAP_MAXIMUM (2u * 1024 * 1024)
#define WIN16_HEAP_BLOCKS 8192
#define WIN16_GUEST_ALLOCATIONS 2048
#define WIN16_GUEST_BYTES (768u * 1024)
#include "runtime_common.h"
#include "native_image.h"
#include "app.h"
#include "audio.h"
#include "hal.h"
#include "heap.h"
#include "romfs.h"
#include "save.h"
#include "alu.c"
#include "kernel.c"
#include "profiles.c"
#include "desktop/desktop.h"
#include "desktop/region.c"
#include "desktop/core.c"
#include "desktop/gdi.c"
#include "desktop/font.c"
#include "desktop/chrome.c"
#include "desktop/windows.c"
#include "desktop/controls.c"
#include "desktop/dialogs.c"
#include "desktop/menus.c"
#include "desktop/profile.c"
#include "winmm.c"
#include "desktop/api.c"
#include "win32_stubs.g.c"
#include "win16_main.c"
