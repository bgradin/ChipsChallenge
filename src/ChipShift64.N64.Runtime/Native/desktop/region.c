/* Half-open integer rectangles (Win32 RECT semantics) and small rectangle-list regions. */

static int rect_empty(DkRect r)
{
    return r.right <= r.left || r.bottom <= r.top;
}

static DkRect rect_make(int x, int y, int width, int height)
{
    DkRect r = {x, y, x + width, y + height};
    return r;
}

static DkRect rect_offset(DkRect r, int dx, int dy)
{
    DkRect o = {r.left + dx, r.top + dy, r.right + dx, r.bottom + dy};
    return o;
}

static DkRect rect_inflate(DkRect r, int dx, int dy)
{
    DkRect o = {r.left - dx, r.top - dy, r.right + dx, r.bottom + dy};
    return o;
}

static DkRect rect_intersect(DkRect a, DkRect b)
{
    DkRect r = {a.left > b.left
                    ? a.left
                    : b.left,
                a.top > b.top
                    ? a.top
                    : b.top,
                a.right < b.right
                    ? a.right
                    : b.right,
                a.bottom < b.bottom
                    ? a.bottom
                    : b.bottom};
    if (rect_empty(r))
    {
        DkRect none = {0, 0, 0, 0};
        return none;
    }
    return r;
}

static DkRect rect_union(DkRect a, DkRect b)
{
    if (rect_empty(a))
    {
        return b;
    }
    if (rect_empty(b))
    {
        return a;
    }
    DkRect r = {a.left < b.left
                    ? a.left
                    : b.left,
                a.top < b.top
                    ? a.top
                    : b.top,
                a.right > b.right
                    ? a.right
                    : b.right,
                a.bottom > b.bottom
                    ? a.bottom
                    : b.bottom};
    return r;
}

static int rect_contains(DkRect r, int x, int y)
{
    return x >= r.left && x < r.right && y >= r.top && y < r.bottom;
}

static void region_set(DkRegion *g, DkRect r)
{
    g->count = 0;
    if (!rect_empty(r))
    {
        g->r[g->count++] = r;
    }
}

static DkRect region_bounds(const DkRegion *g)
{
    DkRect b = {0, 0, 0, 0};
    for (u32 i = 0; i < g->count; i++)
    {
        b = rect_union(b, g->r[i]);
    }
    return b;
}

static void region_collapse(DkRegion *g)
{
    DkRect b = region_bounds(g);
    region_set(g, b);
}

static void region_add(DkRegion *g, DkRect r, int *overflow)
{
    if (rect_empty(r))
    {
        return;
    }
    if (g->count >= DK_REGION_RECTS)
    {
        *overflow = 1;
        g->r[0] = rect_union(g->r[0], r);
        return;
    }
    g->r[g->count++] = r;
}

static void region_subtract(DkRegion *g, DkRect cut)
{
    if (rect_empty(cut) || !g->count)
    {
        return;
    }
    DkRegion result;
    result.count = 0;
    int overflow = 0;
    for (u32 n = 0; n < g->count; n++)
    {
        DkRect r = g->r[n], i = rect_intersect(r, cut);
        if (rect_empty(i))
        {
            region_add(&result, r, &overflow);
            continue;
        }
        DkRect above = {r.left, r.top, r.right, i.top}, below = {r.left, i.bottom, r.right, r.bottom},
               left = {r.left, i.top, i.left, i.bottom}, right = {i.right, i.top, r.right, i.bottom};
        region_add(&result, above, &overflow);
        region_add(&result, below, &overflow);
        region_add(&result, left, &overflow);
        region_add(&result, right, &overflow);
    }
    if (overflow)
    {
        /* Too fragmented to represent: keep the original area (a superset) rather than lose pixels. */
        return;
    }
    *g = result;
}

static void region_union(DkRegion *g, DkRect r)
{
    if (rect_empty(r))
    {
        return;
    }
    region_subtract(g, r);
    if (g->count >= DK_REGION_RECTS)
    {
        region_collapse(g);
        g->r[0] = rect_union(g->r[0], r);
        return;
    }
    g->r[g->count++] = r;
}

static void region_intersect_rect(DkRegion *g, DkRect clip)
{
    u32 kept = 0;
    for (u32 i = 0; i < g->count; i++)
    {
        DkRect r = rect_intersect(g->r[i], clip);
        if (!rect_empty(r))
        {
            g->r[kept++] = r;
        }
    }
    g->count = kept;
}

static void region_intersect(DkRegion *g, const DkRegion *other)
{
    DkRegion result;
    result.count = 0;
    int overflow = 0;
    for (u32 a = 0; a < g->count; a++)
    {
        for (u32 b = 0; b < other->count; b++)
        {
            region_add(&result, rect_intersect(g->r[a], other->r[b]), &overflow);
        }
    }
    *g = result;
}

static void region_offset(DkRegion *g, int dx, int dy)
{
    for (u32 i = 0; i < g->count; i++)
    {
        g->r[i] = rect_offset(g->r[i], dx, dy);
    }
}
