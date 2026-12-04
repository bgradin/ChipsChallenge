/* First-fit allocator over one arena. Each block has an 8-byte header: size (including header) and a used
 * flag. Adjacent free blocks are merged on free. */
#include "heap.h"
#include "hal.h"

typedef struct
{
    u32 size, used;
} HeapHeader;

static struct
{
    u8 *start, *end;
} heap;

void n64_heap_init(void *start, void *end)
{
    heap.start = (u8 *)(((u32)start + 7) & ~7u);
    heap.end = (u8 *)((u32)end & ~7u);
    HeapHeader *first = (HeapHeader *)heap.start;
    first->size = (u32)(heap.end - heap.start);
    first->used = 0;
}

void *n64_heap_alloc(u32 bytes, int zero)
{
    if (!heap.start || bytes > 0x00FFFFFFu)
    {
        return 0;
    }
    u32 need = (bytes + sizeof(HeapHeader) + 7) & ~7u;
    for (u8 *p = heap.start; p < heap.end;)
    {
        HeapHeader *h = (HeapHeader *)p;
        if (!h->used && h->size >= need)
        {
            if (h->size - need >= sizeof(HeapHeader) + 8)
            {
                HeapHeader *rest = (HeapHeader *)(p + need);
                rest->size = h->size - need;
                rest->used = 0;
                h->size = need;
            }
            h->used = 1;
            if (zero)
            {
                hal_memset(h + 1, 0, h->size - sizeof(HeapHeader));
            }
            return h + 1;
        }
        p += h->size;
    }
    hal_log_hex("heap exhausted; request", bytes);
    return 0;
}

int n64_heap_free(void *pointer)
{
    if (!pointer)
    {
        return 0;
    }
    HeapHeader *previous = 0;
    for (u8 *p = heap.start; p < heap.end;)
    {
        HeapHeader *h = (HeapHeader *)p;
        if ((void *)(h + 1) == pointer)
        {
            if (!h->used)
            {
                return 0;
            }
            h->used = 0;
            HeapHeader *next = (HeapHeader *)(p + h->size);
            if ((u8 *)next < heap.end && !next->used)
            {
                h->size += next->size;
            }
            if (previous && !previous->used)
            {
                previous->size += h->size;
            }
            return 1;
        }
        previous = h;
        p += h->size;
    }
    return 0;
}
