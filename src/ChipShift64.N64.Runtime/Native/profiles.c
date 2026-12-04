/* Win32 private profile (INI) services on N64: each profile is a file of Windows-style text in the N64.Runtime
 * save store (save.h), named by the final component of its path in upper case, and written back to SRAM after
 * every change. Game-agnostic. */

static int n64_iequal(const char *a, u32 alength, const u8 *b)
{
    u32 i = 0;
    for (; i < alength && b[i]; i++)
    {
        if (n64_upper((u8)a[i]) != n64_upper(b[i]))
        {
            return 0;
        }
    }
    return i == alength && !b[i];
}

/* The profile named by the final component of path, created when create is set. */
static N64SaveFile *n64_profile(const u8 *path, int create)
{
    const u8 *name = win16_file_name(path);
    char upper[N64_SAVE_NAME];
    u32 length = 0;
    for (; name[length]; length++)
    {
        if (length + 1 >= N64_SAVE_NAME)
        {
            return 0;
        }
        upper[length] = (char)n64_upper(name[length]);
    }
    upper[length] = 0;
    return n64_save_file(upper, create);
}

/* A line of an INI text: [start, end) without the line break; next = start of the following line. */
typedef struct
{
    u32 start, end, next;
} IniLine;

static int ini_line(const char *text, u32 length, u32 at, IniLine *line)
{
    if (at >= length)
    {
        return 0;
    }
    line->start = at;
    while (at < length && text[at] != '\r' && text[at] != '\n')
    {
        at++;
    }
    line->end = at;
    if (at < length && text[at] == '\r')
    {
        at++;
    }
    if (at < length && text[at] == '\n')
    {
        at++;
    }
    line->next = at;
    return 1;
}

static void ini_trim(const char *text, u32 *start, u32 *end)
{
    while (*start < *end && (text[*start] == ' ' || text[*start] == '\t'))
    {
        (*start)++;
    }
    while (*end > *start && (text[*end - 1] == ' ' || text[*end - 1] == '\t'))
    {
        (*end)--;
    }
}

/* If the line is "[name]", returns 1 and the trimmed name range. */
static int ini_section(const char *text, const IniLine *line, u32 *start, u32 *end)
{
    u32 s = line->start, e = line->end;
    ini_trim(text, &s, &e);
    if (e - s < 2 || text[s] != '[')
    {
        return 0;
    }
    u32 close = s + 1;
    while (close < e && text[close] != ']')
    {
        close++;
    }
    if (close == e)
    {
        return 0;
    }
    *start = s + 1;
    *end = close;
    ini_trim(text, start, end);
    return 1;
}

/* If the line is "key=value", returns 1 with trimmed key and value ranges. */
static int ini_entry(const char *text, const IniLine *line, u32 *key, u32 *keyEnd, u32 *value,
                     u32 *valueEnd)
{
    u32 equals = line->start;
    while (equals < line->end && text[equals] != '=')
    {
        equals++;
    }
    if (equals == line->end)
    {
        return 0;
    }
    *key = line->start;
    *keyEnd = equals;
    ini_trim(text, key, keyEnd);
    *value = equals + 1;
    *valueEnd = line->end;
    ini_trim(text, value, valueEnd);
    if (*valueEnd - *value >= 2 &&
        ((text[*value] == '"' && text[*valueEnd - 1] == '"') ||
         (text[*value] == '\'' && text[*valueEnd - 1] == '\'')))
    {
        (*value)++;
        (*valueEnd)--;
    }
    return *keyEnd > *key;
}

static int ini_name_is(const char *text, u32 start, u32 end, const u8 *name)
{
    return n64_iequal(text + start, end - start, name);
}

/* Copies items into a double-NUL-terminated list, Win32 style; returns the count without the final NUL. */
static u32 ini_list_add(u8 *output, u32 size, u32 *used, int *truncated, const char *text, u32 start,
                        u32 end)
{
    for (u32 i = start; i < end && !*truncated; i++)
    {
        if (*used + 2 >= size)
        {
            *truncated = 1;
            break;
        }
        output[(*used)++] = (u8)text[i];
    }
    if (!*truncated)
    {
        output[(*used)++] = 0;
    }
    return *used;
}

ABI u32 native_GetPrivateProfileStringA(const u8 *app, const u8 *key, const u8 *fallback,
                                        u8 *output, u32 size, const u8 *file)
{
    if (!output || !size)
    {
        return 0;
    }
    N64SaveFile *profile = file
        ? n64_profile(file, 0)
        : 0;
    const char *text = profile
        ? profile->data
        : "";
    u32 length = profile
        ? profile->length
        : 0;
    if (!app || !key)
    {
        /* Enumerate sections (app == NULL) or the keys of one section. */
        u32 used = 0;
        int truncated = 0, inside = 0;
        IniLine line;
        for (u32 at = 0; ini_line(text, length, at, &line); at = line.next)
        {
            u32 s, e, v, ve;
            if (ini_section(text, &line, &s, &e))
            {
                inside = app && ini_name_is(text, s, e, app);
                if (!app)
                {
                    ini_list_add(output, size, &used, &truncated, text, s, e);
                }
            }
            else if (app && inside && ini_entry(text, &line, &s, &e, &v, &ve))
            {
                ini_list_add(output, size, &used, &truncated, text, s, e);
            }
        }
        if (size == 1)
        {
            output[0] = 0;
            return 0;
        }
        if (truncated)
        {
            output[size - 2] = 0;
            output[size - 1] = 0;
            return size - 2;
        }
        output[used] = 0;
        return used;
    }
    IniLine line;
    int inside = 0;
    for (u32 at = 0; ini_line(text, length, at, &line); at = line.next)
    {
        u32 s, e, v, ve;
        if (ini_section(text, &line, &s, &e))
        {
            inside = ini_name_is(text, s, e, app);
        }
        else if (inside && ini_entry(text, &line, &s, &e, &v, &ve) && ini_name_is(text, s, e, key))
        {
            u32 n = 0;
            for (; v + n < ve && n + 1 < size; n++)
            {
                output[n] = (u8)text[v + n];
            }
            output[n] = 0;
            return n;
        }
    }
    const u8 *value = fallback
        ? fallback
        : (const u8 *)"";
    u32 end = 0;
    while (value[end])
    {
        end++;
    }
    while (end && value[end - 1] == ' ')
    {
        end--;
    }
    u32 n = 0;
    for (; n < end && n + 1 < size; n++)
    {
        output[n] = value[n];
    }
    output[n] = 0;
    return n;
}

ABI u32 native_GetPrivateProfileIntA(const u8 *app, const u8 *key, int fallback, const u8 *file)
{
    u8 value[32];
    u32 length = native_GetPrivateProfileStringA(app, key, (const u8 *)"", value, sizeof(value), file);
    if (!length)
    {
        return (u32)fallback;
    }
    u32 i = 0;
    int negative = 0, result = 0;
    if (value[i] == '-' || value[i] == '+')
    {
        negative = value[i++] == '-';
    }
    while (value[i] >= '0' && value[i] <= '9')
    {
        result = result * 10 + (value[i++] - '0');
    }
    return (u32)(negative
                     ? -result
                     : result);
}

/* Replaces text[start, end) with replacement (length bytes); fails if the profile would overflow. */
static int ini_splice(N64SaveFile *profile, u32 start, u32 end, const char *replacement, u32 length)
{
    char *text = profile->data;
    u32 total = profile->length, grown = total - (end - start) + length;
    if (grown > sizeof(profile->data))
    {
        hal_log("profiles: file is full; change not saved\n");
        return 0;
    }
    if (length != end - start)
    {
        if (length > end - start)
        {
            for (u32 i = total; i > end; i--)
            {
                text[i - 1 + length - (end - start)] = text[i - 1];
            }
        }
        else
        {
            for (u32 i = end; i < total; i++)
            {
                text[i - (end - start) + length] = text[i];
            }
        }
    }
    hal_memcpy(text + start, replacement, length);
    profile->length = grown;
    return 1;
}

static u32 ini_compose(char *line, const u8 *a, char separator, const u8 *b, const char *suffix)
{
    u32 n = 0;
    while (a && *a && n < 500)
    {
        line[n++] = (char)*a++;
    }
    if (separator)
    {
        line[n++] = separator;
    }
    while (b && *b && n < 1000)
    {
        line[n++] = (char)*b++;
    }
    while (*suffix)
    {
        line[n++] = *suffix++;
    }
    return n;
}

ABI int native_WritePrivateProfileStringA(const u8 *app, const u8 *key, const u8 *value,
                                          const u8 *file)
{
    if (!file)
    {
        return 0;
    }
    if (!app)
    {
        return 1; /* Flush request: changes are always written through. */
    }
    N64SaveFile *profile = n64_profile(file, key && value);
    if (!profile)
    {
        return !(key && value);
    }
    char *text = profile->data;
    IniLine line;
    int inside = 0, ok = 1;
    u32 sectionStart = 0, sectionEnd = 0, found = 0;
    for (u32 at = 0; ini_line(text, profile->length, at, &line); at = line.next)
    {
        u32 s, e, v, ve;
        if (ini_section(text, &line, &s, &e))
        {
            if (inside)
            {
                break;
            }
            inside = ini_name_is(text, s, e, app);
            if (inside)
            {
                sectionStart = line.start;
                sectionEnd = line.next;
                found = 1;
            }
        }
        else if (inside)
        {
            if (key && ini_entry(text, &line, &s, &e, &v, &ve) && ini_name_is(text, s, e, key))
            {
                if (value)
                {
                    char composed[1024];
                    u32 n = ini_compose(composed, key, '=', value, "");
                    ok = ini_splice(profile, line.start, line.end, composed, n);
                }
                else
                {
                    ok = ini_splice(profile, line.start, line.next, "", 0);
                }
                n64_save_commit();
                return ok;
            }
            if (line.end > line.start)
            {
                sectionEnd = line.next;
            }
        }
    }
    if (!key)
    {
        if (found)
        {
            /* Delete the whole section: header through the last line before the next section. */
            u32 end = sectionEnd;
            IniLine next;
            for (u32 at = sectionEnd; ini_line(text, profile->length, at, &next); at = next.next)
            {
                u32 s, e;
                if (ini_section(text, &next, &s, &e))
                {
                    break;
                }
                end = next.next;
            }
            ok = ini_splice(profile, sectionStart, end, "", 0);
            n64_save_commit();
        }
        return ok;
    }
    if (!value)
    {
        return 1; /* Deleting a key that does not exist. */
    }
    char composed[1100];
    if (found)
    {
        /* A file whose last line lacks a break gets one before the new entry. */
        u32 at = sectionEnd;
        u32 n = 0;
        if (at == profile->length && at && text[at - 1] != '\n')
        {
            composed[n++] = '\r';
            composed[n++] = '\n';
        }
        n += ini_compose(composed + n, key, '=', value, "\r\n");
        ok = ini_splice(profile, at, at, composed, n);
    }
    else
    {
        u32 at = profile->length, n = 0;
        if (at && text[at - 1] != '\n')
        {
            composed[n++] = '\r';
            composed[n++] = '\n';
        }
        composed[n++] = '[';
        n += ini_compose(composed + n, app, 0, 0, "]\r\n");
        n += ini_compose(composed + n, key, '=', value, "\r\n");
        ok = ini_splice(profile, at, at, composed, n);
    }
    n64_save_commit();
    return ok;
}
