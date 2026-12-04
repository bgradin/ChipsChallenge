#include "save.h"

#define SAVE_MAGIC 0x4E363450u

static N64SaveFile files[N64_SAVE_FILES];
static u8 sram_image[HAL_SRAM_BYTES] __attribute__((aligned(16)));

static u32 crc32(const void *data, u32 length)
{
    const u8 *p = data;
    u32 crc = 0xFFFFFFFFu;
    while (length--)
    {
        crc ^= *p++;
        for (int i = 0; i < 8; i++)
        {
            crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1)));
        }
    }
    return ~crc;
}

static u32 be32(const u8 *p)
{
    return (u32)p[0] << 24 | (u32)p[1] << 16 | (u32)p[2] << 8 | p[3];
}

static void put_be32(u8 *p, u32 value)
{
    p[0] = (u8)(value >> 24);
    p[1] = (u8)(value >> 16);
    p[2] = (u8)(value >> 8);
    p[3] = (u8)value;
}

int n64_save_decode(const u8 *image, u32 size)
{
    hal_memset(files, 0, sizeof(files));
    if (size < N64_SAVE_HEADER || be32(image) != SAVE_MAGIC || be32(image + 4) != 1 ||
        be32(image + 8) > N64_SAVE_FILES)
    {
        return 0;
    }
    u32 count = be32(image + 8), offset = N64_SAVE_HEADER;
    for (u32 i = 0; i < count; i++)
    {
        if (offset + N64_SAVE_ENTRY > size)
        {
            hal_memset(files, 0, sizeof(files));
            return 0;
        }
        u32 length = be32(image + offset + N64_SAVE_NAME),
            crc = be32(image + offset + N64_SAVE_NAME + 4);
        if (length > sizeof(files[i].data) || offset + N64_SAVE_ENTRY + length > size ||
            crc32(image + offset + N64_SAVE_ENTRY, length) != crc ||
            image[offset + N64_SAVE_NAME - 1] != 0)
        {
            hal_memset(files, 0, sizeof(files));
            return 0;
        }
        hal_memcpy(files[i].name, image + offset, N64_SAVE_NAME);
        files[i].length = length;
        hal_memcpy(files[i].data, image + offset + N64_SAVE_ENTRY, length);
        offset += N64_SAVE_ENTRY + length;
    }
    return 1;
}

u32 n64_save_encode(u8 *image)
{
    u32 count = 0, offset = N64_SAVE_HEADER;
    for (u32 i = 0; i < N64_SAVE_FILES; i++)
    {
        if (!files[i].name[0])
        {
            continue;
        }
        hal_memcpy(image + offset, files[i].name, N64_SAVE_NAME);
        put_be32(image + offset + N64_SAVE_NAME, files[i].length);
        put_be32(image + offset + N64_SAVE_NAME + 4, crc32(files[i].data, files[i].length));
        hal_memcpy(image + offset + N64_SAVE_ENTRY, files[i].data, files[i].length);
        offset += N64_SAVE_ENTRY + files[i].length;
        count++;
    }
    put_be32(image, SAVE_MAGIC);
    put_be32(image + 4, 1);
    put_be32(image + 8, count);
    return offset;
}

int n64_save_load(void)
{
    hal_sram_read(sram_image, 0, HAL_SRAM_BYTES);
    if (!n64_save_decode(sram_image, HAL_SRAM_BYTES))
    {
        hal_log("save: no valid save data; starting fresh\n");
        return 0;
    }
    return 1;
}

void n64_save_commit(void)
{
    u32 used = (n64_save_encode(sram_image) + 7) & ~7u;
    hal_sram_write(sram_image, 0, used);
}

N64SaveFile *n64_save_file(const char *name, int create)
{
    u32 length = 0;
    while (name[length])
    {
        length++;
    }
    if (!length || length >= N64_SAVE_NAME)
    {
        return 0;
    }
    for (int i = 0; i < N64_SAVE_FILES; i++)
    {
        u32 c = 0;
        while (c <= length && files[i].name[c] == name[c])
        {
            c++;
        }
        if (files[i].name[0] && c > length)
        {
            return &files[i];
        }
    }
    for (int i = 0; create && i < N64_SAVE_FILES; i++)
    {
        if (!files[i].name[0])
        {
            hal_memset(files[i].name, 0, N64_SAVE_NAME);
            hal_memcpy(files[i].name, name, length);
            files[i].length = 0;
            return &files[i];
        }
    }
    return 0;
}
