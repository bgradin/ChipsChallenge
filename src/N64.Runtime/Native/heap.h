/* One RAM heap for the whole program: a first-fit allocator over the memory between the loaded program and
 * the framebuffer (set up by main.c before n64_app_main runs). Not safe to call from interrupts. */
#ifndef N64_HEAP_H
#define N64_HEAP_H
#include "n64_hw.h"

void n64_heap_init(void *start, void *end);
/* 8-byte aligned memory, zero-filled when zero is set; 0 when no block is large enough. */
void *n64_heap_alloc(u32 bytes, int zero);
/* Returns 0 if pointer is not a live allocation. */
int n64_heap_free(void *pointer);
#endif
