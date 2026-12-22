namespace JiadianLyricify.Core.Usb;

public static class DirtyRectDiff
{
    public const int TileW = 16;
    public const int TileH = 8;
    public const int MaxRects = 6;

    private const int PixelSpike = 10;
    private const float TileMean = 1.2f;
    private static readonly int TightDiff = 2;

    private static void Unpack(byte hi, byte lo, out int r, out int g, out int b)
    {
        int v = (hi << 8) | lo;
        int r5 = (v >> 11) & 0x1F;
        int g6 = (v >> 5) & 0x3F;
        int b5 = v & 0x1F;
        r = (r5 << 3) | (r5 >> 2);
        g = (g6 << 2) | (g6 >> 4);
        b = (b5 << 3) | (b5 >> 2);
    }

    public static List<DirtyRect> Compute(ReadOnlySpan<byte> prev, ReadOnlySpan<byte> cur, int w, int h)
    {
        if (prev.Length != cur.Length || prev.Length != w * h * 2)
        {
            return [new DirtyRect(0, 0, w, h)];
        }

        if (prev.SequenceEqual(cur))
        {
            return [];
        }

        int cols = (w + TileW - 1) / TileW;
        int rows = (h + TileH - 1) / TileH;

        var mask = new bool[rows * cols];
        bool anyDirty = false;

        for (int ty = 0; ty < rows; ty++)
        {
            int y0 = ty * TileH;
            int y1 = Math.Min(y0 + TileH, h);
            for (int tx = 0; tx < cols; tx++)
            {
                int x0 = tx * TileW;
                int x1 = Math.Min(x0 + TileW, w);
                int count = (x1 - x0) * (y1 - y0);
                long sum = 0;
                bool spike = false;

                for (int y = y0; y < y1 && !spike; y++)
                {
                    int row = y * w * 2;
                    int spanStart = row + x0 * 2;
                    int spanLen = (x1 - x0) * 2;
                    if (prev.Slice(spanStart, spanLen).SequenceEqual(cur.Slice(spanStart, spanLen)))
                    {
                        continue;
                    }

                    for (int x = x0; x < x1; x++)
                    {
                        int o = row + x * 2;
                        if (prev[o] == cur[o] && prev[o + 1] == cur[o + 1])
                        {
                            continue;
                        }

                        Unpack(prev[o], prev[o + 1], out int pr, out int pg, out int pb);
                        Unpack(cur[o], cur[o + 1], out int cr, out int cg, out int cb);
                        int dr = Math.Abs(pr - cr);
                        int dg = Math.Abs(pg - cg);
                        int db = Math.Abs(pb - cb);
                        sum += dr + dg + db;
                        int md = Math.Max(dr, Math.Max(dg, db));
                        if (md > PixelSpike)
                        {
                            spike = true;
                            break;
                        }
                    }
                }

                if (spike || (sum / (count * 3.0f)) > TileMean)
                {
                    mask[ty * cols + tx] = true;
                    anyDirty = true;
                }
            }
        }

        if (!anyDirty)
        {
            return [];
        }

        // Greedy grid decomposition
        var rects = new List<DirtyRect>();
        for (int ty = 0; ty < rows; ty++)
        {
            int tx = 0;
            while (tx < cols)
            {
                if (!mask[ty * cols + tx])
                {
                    tx++;
                    continue;
                }

                int tx1 = tx;
                while (tx1 + 1 < cols && mask[ty * cols + tx1 + 1])
                {
                    tx1++;
                }

                int ty1 = ty;
                while (ty1 + 1 < rows)
                {
                    bool rowOk = true;
                    for (int xx = tx; xx <= tx1; xx++)
                    {
                        if (!mask[(ty1 + 1) * cols + xx])
                        {
                            rowOk = false;
                            break;
                        }
                    }
                    if (!rowOk) break;
                    ty1++;
                }

                for (int yy = ty; yy <= ty1; yy++)
                {
                    for (int xx = tx; xx <= tx1; xx++)
                    {
                        mask[yy * cols + xx] = false;
                    }
                }

                rects.Add(new DirtyRect(tx * TileW, ty * TileH, (tx1 - tx + 1) * TileW, (ty1 - ty + 1) * TileH));
                tx = tx1 + 1;
            }
        }

        // Coalesce nearby rects (e.g., fragmented karaoke line shards) when overhead is tiny
        bool coalesced = true;
        while (coalesced && rects.Count > 1)
        {
            coalesced = false;
            for (int i = 0; i < rects.Count && !coalesced; i++)
            {
                var a = rects[i];
                int aArea = a.Width * a.Height;
                for (int j = i + 1; j < rects.Count; j++)
                {
                    var b = rects[j];
                    int nx0 = Math.Min(a.X, b.X);
                    int ny0 = Math.Min(a.Y, b.Y);
                    int nx1 = Math.Max(a.X + a.Width, b.X + b.Width);
                    int ny1 = Math.Max(a.Y + a.Height, b.Y + b.Height);
                    int nw = nx1 - nx0;
                    int nh = ny1 - ny0;
                    int grow = Math.Max(0, nw * nh - (aArea + b.Width * b.Height));
                    if (grow <= 512)
                    {
                        rects[i] = new DirtyRect(nx0, ny0, nw, nh);
                        rects.RemoveAt(j);
                        coalesced = true;
                        break;
                    }
                }
            }
        }

        // Greedy merge to <= MaxRects
        while (rects.Count > MaxRects)
        {
            int bestI = 0;
            int bestJ = 1;
            DirtyRect bestRect = default;
            int bestGrow = int.MaxValue;

            for (int i = 0; i < rects.Count; i++)
            {
                var a = rects[i];
                int aArea = a.Width * a.Height;
                for (int j = i + 1; j < rects.Count; j++)
                {
                    var b = rects[j];
                    int nx0 = Math.Min(a.X, b.X);
                    int ny0 = Math.Min(a.Y, b.Y);
                    int nx1 = Math.Max(a.X + a.Width, b.X + b.Width);
                    int ny1 = Math.Max(a.Y + a.Height, b.Y + b.Height);
                    int nw = nx1 - nx0;
                    int nh = ny1 - ny0;
                    int grow = Math.Max(0, nw * nh - (aArea + b.Width * b.Height));
                    if (grow < bestGrow)
                    {
                        bestGrow = grow;
                        bestI = i;
                        bestJ = j;
                        bestRect = new DirtyRect(nx0, ny0, nw, nh);
                    }
                }
            }

            rects[bestI] = bestRect;
            rects.RemoveAt(bestJ);
        }

        // Ensure all rects are strictly disjoint after merging (prevents double-draws in mode 2)
        MergeOverlapping(rects);

        // Tighten bounding boxes to actual changed pixels
        var tightened = new List<DirtyRect>(rects.Count);
        foreach (var r in rects)
        {
            int x1 = Math.Min(r.X + r.Width, w);
            int y1 = Math.Min(r.Y + r.Height, h);
            if (x1 <= r.X || y1 <= r.Y) continue;
            tightened.Add(TightBbox(prev, cur, w, r.X, r.Y, x1, y1));
        }

        return tightened;
    }

    private static void MergeOverlapping(List<DirtyRect> rects)
    {
        bool merged = true;
        while (merged)
        {
            merged = false;
            for (int i = 0; i < rects.Count && !merged; i++)
            {
                var a = rects[i];
                for (int j = i + 1; j < rects.Count; j++)
                {
                    var b = rects[j];
                    bool overlaps = a.X < b.X + b.Width && b.X < a.X + a.Width
                                 && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
                    if (overlaps)
                    {
                        int nx0 = Math.Min(a.X, b.X);
                        int ny0 = Math.Min(a.Y, b.Y);
                        int nx1 = Math.Max(a.X + a.Width, b.X + b.Width);
                        int ny1 = Math.Max(a.Y + a.Height, b.Y + b.Height);
                        rects[i] = new DirtyRect(nx0, ny0, nx1 - nx0, ny1 - ny0);
                        rects.RemoveAt(j);
                        merged = true;
                        break;
                    }
                }
            }
        }
    }

    public static bool ShouldSendFullFrame(IReadOnlyList<DirtyRect> rects, int width, int height)
    {
        long totalPixels = 0;
        for (int i = 0; i < rects.Count; i++)
        {
            totalPixels += (long)rects[i].Width * rects[i].Height;
        }
        return totalPixels > (long)(width * height * 0.85);
    }

    private static DirtyRect TightBbox(
        ReadOnlySpan<byte> prev,
        ReadOnlySpan<byte> cur,
        int w,
        int x0,
        int y0,
        int x1,
        int y1)
    {
        int minX = x1;
        int minY = y1;
        int maxX = x0;
        int maxY = y0;
        bool any = false;

        for (int y = y0; y < y1; y++)
        {
            int row = y * w * 2;
            for (int x = x0; x < x1; x++)
            {
                int o = row + x * 2;
                if (prev[o] == cur[o] && prev[o + 1] == cur[o + 1])
                {
                    continue;
                }

                if (TightDiff >= 4)
                {
                    Unpack(prev[o], prev[o + 1], out int pr, out int pg, out int pb);
                    Unpack(cur[o], cur[o + 1], out int cr, out int cg, out int cb);
                    int md = Math.Max(Math.Abs(pr - cr), Math.Max(Math.Abs(pg - cg), Math.Abs(pb - cb)));
                    if (md <= TightDiff)
                    {
                        continue;
                    }
                }

                any = true;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }

        return any
            ? new DirtyRect(minX, minY, maxX - minX + 1, maxY - minY + 1)
            : new DirtyRect(x0, y0, x1 - x0, y1 - y0);
    }
}
