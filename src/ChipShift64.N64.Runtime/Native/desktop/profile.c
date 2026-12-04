/* Presentation profile: which pad buttons are which keys, which menu entries the full-screen menu leaves
 * out, and which dialogs are never shown. The ROM builder supplies it as a file (N64.Rom.DesktopProfile);
 * without one the program gets no keys and its whole menu. Game-agnostic. */
#define PROFILE_FILE "DESKTOP.N64"
#define PROFILE_DESKTOP_MAGIC 0x4E363444u /* "N64D" */

static u32 profile_be32(const u8 *p)
{
    return (u32)p[0] << 24 | (u32)p[1] << 16 | (u32)p[2] << 8 | p[3];
}

static u16 profile_be16(const u8 *p)
{
    return (u16)(p[0] << 8 | p[1]);
}

/* Parses a profile file into dk.profile; returns 0 (leaving it empty) if any part is invalid. */
static int profile_decode(const u8 *data, u32 size)
{
    DkProfile *p = &dk.profile;
    hal_memset(p, 0, sizeof *p);
    u32 at = 8 + 16 * 2 + 4 + 4;
    if (size < at || profile_be32(data) != PROFILE_DESKTOP_MAGIC || profile_be32(data + 4) != 1)
    {
        return 0;
    }
    for (u32 bit = 0; bit < 16; bit++)
    {
        p->keys[bit] = profile_be16(data + 8 + bit * 2);
    }
    p->stickAsDpad = profile_be32(data + 40) & 1;
    u32 hidden = profile_be32(data + 44);
    if (hidden > DK_PROFILE_HIDDEN || at + hidden * 4 + 4 > size)
    {
        goto invalid;
    }
    for (u32 i = 0; i < hidden; i++, at += 4)
    {
        p->hidden[i] = profile_be32(data + at);
    }
    p->hiddenCount = hidden;
    u32 dialogs = profile_be32(data + at);
    at += 4;
    if (dialogs > DK_PROFILE_DIALOGS)
    {
        goto invalid;
    }
    for (u32 i = 0; i < dialogs; i++)
    {
        if (at + 2 > size)
        {
            goto invalid;
        }
        u32 length = profile_be16(data + at);
        at += 2;
        if (length >= sizeof p->suppressed[i] / 2 || at + length * 2 > size)
        {
            goto invalid;
        }
        for (u32 c = 0; c < length; c++, at += 2)
        {
            p->suppressed[i][c] = profile_be16(data + at);
        }
        p->suppressed[i][length] = 0;
    }
    p->suppressedCount = dialogs;
    return 1;
invalid:
    hal_memset(p, 0, sizeof *p);
    return 0;
}

static void profile_load(void)
{
    u32 start, size;
    if (!n64_romfs_find(PROFILE_FILE, &start, &size))
    {
        hal_log("desktop: no presentation profile\n");
        return;
    }
    u8 *data = dk_alloc(size);
    if (!data)
    {
        hal_fatal("no memory for the presentation profile", size);
    }
    hal_rom_read(data, start, size);
    if (!profile_decode(data, size))
    {
        hal_log("desktop: invalid presentation profile ignored\n");
    }
    dk_free(data);
}

static int profile_hidden(u32 id)
{
    for (u32 i = 0; i < dk.profile.hiddenCount; i++)
    {
        if (dk.profile.hidden[i] == id)
        {
            return 1;
        }
    }
    return 0;
}

static int profile_suppressed(const u16 *caption)
{
    if (!caption)
    {
        return 0;
    }
    for (u32 i = 0; i < dk.profile.suppressedCount; i++)
    {
        if (dk_wide_iequal(dk.profile.suppressed[i], caption))
        {
            return 1;
        }
    }
    return 0;
}
