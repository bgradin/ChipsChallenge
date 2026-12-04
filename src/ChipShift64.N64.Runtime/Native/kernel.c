/* Win32 kernel services the shared Win16 runtime calls (native_*), on the N64.Runtime library: the one RAM
 * heap, read-only files from the ROM file system, and fixed paths. Included into runtime_win16.c after the shared
 * runtime, so every definition is checked against the runtime's own extern declarations. Game-agnostic. */

/* ---------------- heap ---------------- */
/* Win32 heaps map onto the single N64.Runtime heap; the runtime creates one. */
static struct
{
    u32 created;
} win16_heap;

ABI void *native_HeapCreate(u32 flags, unsigned long long initial, unsigned long long maximum)
{
    if (win16_heap.created)
    {
        return 0;
    }
    win16_heap.created = 1;
    return &win16_heap;
}

ABI int native_HeapDestroy(void *heap)
{
    if (heap != &win16_heap)
    {
        return 0;
    }
    win16_heap.created = 0;
    return 1;
}

ABI void *native_HeapAlloc(void *heap, u32 flags, unsigned long long bytes)
{
    if (heap != &win16_heap || bytes > 0x00FFFFFFu)
    {
        return 0;
    }
    return n64_heap_alloc((u32)bytes, flags & 8); /* HEAP_ZERO_MEMORY */
}

ABI int native_HeapFree(void *heap, u32 flags, void *pointer)
{
    return heap == &win16_heap && n64_heap_free(pointer);
}

/* ---------------- files ---------------- */
#define WIN16_OPEN_FILES 8

static struct
{
    u32 start, size, position, open;
} n64_files[WIN16_OPEN_FILES];

/* The final component of a DOS path ("C:\GAME\CHIPS.DAT" → "CHIPS.DAT"), the name files have in the ROM file
 * system and the save store. */
static const u8 *win16_file_name(const u8 *path)
{
    const u8 *name = path;
    for (const u8 *p = path; *p; p++)
    {
        if (*p == '\\' || *p == '/' || *p == ':')
        {
            name = p + 1;
        }
    }
    return name;
}

static u8 n64_upper(u8 c)
{
    return c >= 'a' && c <= 'z'
        ? (u8)(c - 32)
        : c;
}

ABI int native_OpenFile(const u8 *name, void *output, u32 style)
{
    u8 *of = output;
    u32 start, size;
    if (!n64_romfs_find((const char *)win16_file_name(name), &start, &size))
    {
        of[2] = 2; /* ERROR_FILE_NOT_FOUND */
        of[3] = 0;
        return -1;
    }
    for (int i = 0; i < WIN16_OPEN_FILES; i++)
    {
        if (!n64_files[i].open)
        {
            n64_files[i].open = 1;
            n64_files[i].start = start;
            n64_files[i].size = size;
            n64_files[i].position = 0;
            for (u32 c = 0; c < 127 && name[c]; c++)
            {
                of[8 + c] = name[c];
                of[9 + c] = 0;
            }
            return i;
        }
    }
    of[2] = 4; /* ERROR_TOO_MANY_OPEN_FILES */
    of[3] = 0;
    return -1;
}

ABI int native__lclose(int file)
{
    if (file < 0 || file >= WIN16_OPEN_FILES || !n64_files[file].open)
    {
        return -1;
    }
    n64_files[file].open = 0;
    return 0;
}

ABI u32 native__lread(int file, void *buffer, u32 count)
{
    if (file < 0 || file >= WIN16_OPEN_FILES || !n64_files[file].open)
    {
        return 0xFFFFFFFFu;
    }
    u32 left = n64_files[file].size - n64_files[file].position;
    if (count > left)
    {
        count = left;
    }
    hal_rom_read(buffer, n64_files[file].start + n64_files[file].position, count);
    n64_files[file].position += count;
    return count;
}

ABI int native__llseek(int file, int offset, int origin)
{
    if (file < 0 || file >= WIN16_OPEN_FILES || !n64_files[file].open || origin < 0 || origin > 2)
    {
        return -1;
    }
    int base = origin == 0
        ? 0
        : origin == 1
        ? (int)n64_files[file].position
        : (int)n64_files[file].size;
    int position = base + offset;
    if (position < 0)
    {
        return -1;
    }
    n64_files[file].position = (u32)position;
    return position;
}

/* ---------------- paths ---------------- */
static const char n64_module_path[] = "C:\\GAME\\PROGRAM.EXE";
static const char n64_windows_path[] = "C:\\WINDOWS";

static u32 n64_copy_path(const char *source, u8 *output, u32 size)
{
    u32 length = 0;
    while (source[length])
    {
        length++;
    }
    if (length >= size)
    {
        return length + 1;
    }
    for (u32 i = 0; i <= length; i++)
    {
        output[i] = (u8)source[i];
    }
    return length;
}

ABI u32 native_GetModuleFileNameA(void *module, u8 *output, u32 size)
{
    return n64_copy_path(n64_module_path, output, size);
}

ABI u32 native_GetWindowsDirectoryA(u8 *output, u32 size)
{
    return n64_copy_path(n64_windows_path, output, size);
}

ABI u32 native_GetShortPathNameA(const u8 *path, u8 *output, u32 size)
{
    return n64_copy_path((const char *)path, output, size);
}

ABI int package_SetCurrentDirectoryA(const u8 *directory)
{
    return 1;
}

/* Package tracing is a Windows diagnostics feature: never enabled on N64. */
ABI u32 package_GetEnvironmentVariableA(const u8 *name, u8 *output, u32 size)
{
    return 0;
}

ABI iptr package_CreateFileA(const u8 *name, u32 access, u32 share, void *security, u32 creation,
                             u32 flags, iptr templateFile)
{
    return -1;
}

ABI int package_WriteFile(iptr file, const void *buffer, u32 count, u32 *written, void *overlapped)
{
    return 0;
}

ABI int package_SetFilePointerEx(iptr file, long long distance, long long *position, u32 method)
{
    return 0;
}
