using System.Numerics;

namespace I76.Formats.Video;

/// <summary>
/// One picture as flat-coloured triangles. <see cref="Xy"/> holds x, y pairs in 1/<see cref="Scale"/> of a movie pixel, <see cref="Rgb"/> a colour
/// a vertex. To be drawn in the order given: a facet that lies inside another comes after it and covers it (no holes are cut).
/// </summary>
public sealed record FacetMesh(int[] Xy, byte[] Rgb, int[] Indices)
{
    public const int Scale = 32;
}

/// <summary>
/// Traces a movie's pictures, drawn in 1996 as flat-shaded polygons, back into polygons: pixels of one colour become a facet, its outline
/// straightened to lines fitted through its edge pixels, a corner where they meet. Outlines are shared between neighbours, so nothing gapes,
/// and what did not change since the picture before comes out the same, so a still edge stays still. A picture goes through two halves, each in the
/// pictures' order: <see cref="Find"/> its facets, then <see cref="Outline"/> them; one thread may find the next while another outlines this one.
/// </summary>
public sealed class FacetTracer
{
    private const int Tolerance = 7;        // colours this near share a facet
    private const double Straighten = 1.2;  // pixels an outline may move when straightened
    private const int Stroke = 90, StrokeWindow = 25;
    private const int StrokeCrowd = 87;     // of 25x25 pixels

    private readonly int _w, _h, _cw;       // _cw: corners in a row
    private readonly byte[] _rgb;
    private readonly int[] _lead;
    private readonly int[] _count, _fineCount, _best, _parent, _dense, _union;
    private readonly double[] _r, _g, _b, _bestD;
    private readonly long[] _add;
    private int[] _edges = new int[1 << 18];
    private readonly byte[] _fine, _crowd, _dark;
    private readonly byte[][] _open, _close;
    private readonly int[] _columns;
    private readonly List<(int R, int G, int B)> _leaders = [];
    private readonly Dictionary<int, int> _leaderOf = [];
    private readonly (Triangulator Ears, int[] Tri)[] _workers = [.. Enumerable.Range(0, 4).Select(_ => (new Triangulator(), new int[1 << 14]))];

    /// <summary>A picture's facets, found but not yet outlined.</summary>
    public sealed class Found
    {
        internal Found(int width, int height) { Label = new int[(width + 2) * (height + 2)]; First = new int[width * height]; Rgb = new byte[width * height * 3]; Exact = new byte[width * height]; }
        /// <summary>The facet of each pixel, with a border of -1; each facet's first pixel and colour; the pixels whose outline is kept as it is.</summary>
        internal readonly int[] Label, First;
        internal readonly byte[] Rgb, Exact;
        internal int Count;
        internal bool Fresh;
    }

    private readonly System.Collections.Concurrent.ConcurrentBag<Found> _spare = [];

    /// <summary>A stretch of outline between two corners where three facets meet (or a whole one that meets none).</summary>
    private struct Arc { public int Path, PathN, Keep, KeepN; public bool Exact; }

    private sealed class Picture(int corners)
    {
        public int[] Path = new int[1 << 18], Keep = new int[1 << 16];
        public (double X, double Y, double C, double Weight)[] Line = new (double, double, double, double)[1 << 16];
        public Arc[] Arcs = new Arc[1 << 14];
        public int PathN, KeepN, ArcN;
        public readonly int[] At = new int[corners * 4];   // the arc leaving a corner in a direction, +1
        public void Clear() { PathN = KeepN = ArcN = 0; Array.Clear(At); }
    }

    private Picture _now, _before;
    private readonly bool[] _kept, _passed;   // corners the picture before kept, and those its outlines passed
    private readonly double[] _m00, _m01, _m11, _b0, _b1;
    private readonly int[] _px, _py;
    private int[] _ring = new int[1 << 12], _junction = new int[1 << 10], _part = new int[1 << 16];
    private int[] _keep1 = new int[256], _keep2 = new int[256], _cuts = new int[256], _polygon = new int[1 << 12];

    public FacetTracer(int width, int height)
    {
        _w = width; _h = height; _cw = width + 1;
        int n = width * height, corners = _cw * (height + 1);
        _rgb = new byte[n * 3]; _lead = new int[n];
        _count = new int[n]; _fineCount = new int[n]; _best = new int[n]; _parent = new int[n]; _dense = new int[n]; _union = new int[n];
        _r = new double[n]; _g = new double[n]; _b = new double[n]; _bestD = new double[n]; _add = new long[n];
        _fine = new byte[n]; _crowd = new byte[n]; _dark = new byte[n];
        int padded = (width + 12) * 3 * (height + 12);
        _open = [new byte[padded], new byte[padded], new byte[padded], new byte[padded]]; _close = [new byte[padded], new byte[padded], new byte[padded], new byte[padded]];
        _columns = new int[width];
        _now = new Picture(corners); _before = new Picture(corners);
        _kept = new bool[corners]; _passed = new bool[corners];
        _m00 = new double[corners]; _m01 = new double[corners]; _m11 = new double[corners]; _b0 = new double[corners]; _b1 = new double[corners];
        _px = new int[corners]; _py = new int[corners];
    }

    public FacetMesh Trace(byte[] pixels, byte[] palette) => Outline(Find(pixels, palette, false));

    /// <summary>The first half. <paramref name="cut"/>: the picture has nothing to do with the one before.</summary>
    public Found Find(byte[] pixels, byte[] palette, bool cut)
    {
        if (cut) { _leaders.Clear(); _leaderOf.Clear(); }
        for (int i = 0, o = 0; i < pixels.Length; i++, o += 3)
        {
            int c = pixels[i] * 3;
            _rgb[o] = palette[c]; _rgb[o + 1] = palette[c + 1]; _rgb[o + 2] = palette[c + 2];
        }
        bool anyFine = FindLettering();
        Quantise(pixels, palette);
        var found = _spare.TryTake(out var f) ? f : new Found(_w, _h);
        found.Fresh = cut;
        Regions(anyFine, found);
        MarkExact(found);
        return found;
    }

    // ---- facets ----

    /// <summary>Colours within the tolerance of one another share a leader, kept for the whole shot, so that a facet does not change hands.</summary>
    private void Quantise(byte[] pixels, byte[] palette)
    {
        var used = new int[256];
        foreach (byte p in pixels) used[p]++;
        var sum = new Dictionary<int, int>();
        int Key(int i) => (palette[i * 3] << 16) | (palette[i * 3 + 1] << 8) | palette[i * 3 + 2];
        for (int i = 0; i < 256; i++) if (used[i] > 0) sum[Key(i)] = sum.GetValueOrDefault(Key(i)) + used[i];
        foreach (var (key, _) in sum.OrderByDescending(k => k.Value).ThenBy(k => k.Key))
        {
            if (_leaderOf.ContainsKey(key)) continue;
            int r = key >> 16, g = (key >> 8) & 255, b = key & 255, near = -1, d = int.MaxValue;
            for (int j = 0; j < _leaders.Count; j++)
            {
                var l = _leaders[j];
                int e = Math.Max(Math.Abs(l.R - r), Math.Max(Math.Abs(l.G - g), Math.Abs(l.B - b)));
                if (e < d) { d = e; near = j; }
            }
            if (d <= Tolerance) _leaderOf[key] = near;
            else { _leaderOf[key] = _leaders.Count; _leaders.Add((r, g, b)); }
        }
        for (int i = 0; i < 256; i++) if (used[i] > 0) used[i] = _leaderOf[Key(i)];
        for (int i = 0; i < pixels.Length; i++) _lead[i] = used[pixels[i]];
    }

    private static int Root(int[] u, int i)
    {
        while (u[i] != i) i = u[i] = u[u[i]];
        return i;
    }

    /// <summary>Joined pixels of one leader are a region; specks then go into the neighbour nearest in colour (the fainter against it, the larger a speck may be).</summary>
    private void Regions(bool anyFine, Found found)
    {
        int[] label = found.Label, first = found.First;
        int w = _w, h = _h, size = w * h;
        var u = _union; var q = _lead;
        for (int y = 0, i = 0; y < h; y++)
            for (int x = 0; x < w; x++, i++)
            {
                int c = q[i], at = -1;
                if (x > 0 && q[i - 1] == c) at = Root(u, i - 1);
                if (y > 0 && q[i - w] == c)
                {
                    int up = Root(u, i - w);
                    if (at < 0) at = up;
                    else if (at != up) { int lo = Math.Min(at, up); u[Math.Max(at, up)] = lo; at = lo; }
                }
                u[i] = at < 0 ? i : at;
            }
        int n = 0;
        for (int i = 0, o = 0; i < size; i++, o += 3)
        {
            int r = Root(u, i), k;
            if (r == i) { k = _dense[i] = n++; _count[k] = 0; _fineCount[k] = 0; _r[k] = _g[k] = _b[k] = 0; }
            else k = _dense[r];
            q[i] = k;
            _count[k]++; _r[k] += _rgb[o]; _g[k] += _rgb[o + 1]; _b[k] += _rgb[o + 2];
            if (anyFine) _fineCount[k] += _fine[i];
        }
        for (int k = 0; k < n; k++) { _r[k] /= _count[k]; _g[k] /= _count[k]; _b[k] /= _count[k]; _parent[k] = k; }

        int e = 0;
        void Edge(int a, int b)
        {
            if (e + 2 > _edges.Length) Array.Resize(ref _edges, _edges.Length * 2);
            _edges[e++] = a; _edges[e++] = b;
        }
        for (int y = 0, i = 0; y < h; y++)
        {
            int la = -1, lb = -1;
            for (int x = 0; x < w; x++, i++)
            {
                int a = q[i];
                if (x + 1 < w && q[i + 1] != a) Edge(a, q[i + 1]);
                if (y + 1 < h && q[i + w] is var b && b != a && (a != la || b != lb)) { Edge(a, b); la = a; lb = b; }
            }
        }
        for (int pass = 0; pass < 8; pass++)
        {
            for (int k = 0; k < n; k++) { _best[k] = -1; _bestD[k] = double.MaxValue; }
            bool any = false;
            for (int i = 0; i < e; i += 2)
            {
                int x = _edges[i], y = _edges[i + 1];
                if (_count[x] > _count[y] || (_count[x] == _count[y] && x < y)) (x, y) = (y, x);   // x the smaller
                int c = _count[x];
                if (c >= 22) continue;
                double d = Math.Max(Math.Abs(_r[x] - _r[y]), Math.Max(Math.Abs(_g[x] - _g[y]), Math.Abs(_b[x] - _b[y])));
                if (!((c < 4 && d < 60) || (c < 9 && d < 40) || d < 16)) continue;
                if (d >= 12 && _fineCount[x] * 2 > c) continue;
                if (d < _bestD[x] || (d == _bestD[x] && y < _best[x])) { _bestD[x] = d; _best[x] = y; any = true; }
            }
            if (!any) break;
            // (each goes to a larger one, or an equal one of lower number: no rings)
            for (int k = 0; k < n; k++) if (_best[k] >= 0) _parent[k] = _best[k];
            for (int k = 0; k < n; k++) _add[k] = 0;
            for (int k = 0; k < n; k++)
                if (_best[k] >= 0) { int r = Root(_parent, k); _add[r] += _count[k]; _fineCount[r] += _fineCount[k]; }
            for (int k = 0; k < n; k++)
                if (_add[k] > 0)
                {
                    double c = _count[k], a = _add[k];
                    _r[k] = (_r[k] * c + Math.Round(_r[k]) * a) / (c + a); _g[k] = (_g[k] * c + Math.Round(_g[k]) * a) / (c + a); _b[k] = (_b[k] * c + Math.Round(_b[k]) * a) / (c + a);
                    _count[k] += (int)_add[k];
                }
            int o = 0;
            for (int i = 0; i < e; i += 2)
            {
                int a = Root(_parent, _edges[i]), b = Root(_parent, _edges[i + 1]);
                if (a != b) { _edges[o++] = a; _edges[o++] = b; }
            }
            e = o;
        }
        int m = 0;
        for (int k = 0; k < n; k++)
            if (_parent[k] == k) { _dense[k] = m; _count[m] = _count[k]; first[m] = -1; found.Rgb[m * 3] = (byte)Math.Round(_r[k]); found.Rgb[m * 3 + 1] = (byte)Math.Round(_g[k]); found.Rgb[m * 3 + 2] = (byte)Math.Round(_b[k]); m++; }
        for (int k = 0; k < n; k++) _best[k] = _dense[Root(_parent, k)];
        Array.Fill(label, -1);
        for (int y = 0, i = 0; y < h; y++)
            for (int x = 0, o = (y + 1) * (w + 2) + 1; x < w; x++, i++, o++)
            {
                int k = label[o] = _best[q[i]];
                if (first[k] < 0) first[k] = i;
            }
        found.Count = m;
    }

    // ---- lettering ----

    /// <summary>Where thin high-contrast strokes crowd together (lettering): that is traced to the pixel, not straightened.</summary>
    private bool FindLettering()
    {
        const int pad = 6;
        int row = (_w + 2 * pad) * 3, rows = _h + 2 * pad;
        // opened: least of 7x7, then most of 7x7; closed the other way round; outside the picture counts for neither
        void Half(byte[][] m, bool open)
        {
            byte outside = open ? (byte)255 : (byte)0;
            Pad(m[0], outside, row, pad); Least(m[0], m[1], m[3], row, rows, open); Border(m[1], (byte)(255 - outside), row, pad); Least(m[1], m[2], m[3], row, rows, !open);
            var to = open ? _fine : _dark; var by = m[2]; int sign = open ? 1 : -1;
            for (int y = 0; y < _h; y++)
            {
                int a = y * _w * 3, b = (y + pad) * row + pad * 3;
                for (int x = 0; x < _w; x++, a += 3, b += 3)
                    to[y * _w + x] = (_rgb[a] - by[b]) * sign > Stroke || (_rgb[a + 1] - by[b + 1]) * sign > Stroke || (_rgb[a + 2] - by[b + 2]) * sign > Stroke ? (byte)1 : (byte)0;
            }
        }
        Parallel.Invoke(() => Half(_open, true), () => Half(_close, false));
        int thin = 0;
        for (int i = 0; i < _fine.Length; i++) thin += _fine[i] |= _dark[i];
        if (thin <= StrokeCrowd) { Array.Clear(_fine); return false; }
        // crowded: over a seventh of the 25x25 around; then 4 pixels out
        const int half = StrokeWindow / 2;
        static int Mirror(int v, int n) => v < 0 ? -v : v >= n ? 2 * n - 2 - v : v;
        Array.Clear(_columns);
        for (int y = -half; y < half; y++) { int s = Mirror(y, _h) * _w; for (int x = 0; x < _w; x++) _columns[x] += _fine[s + x]; }
        bool any = false;
        Array.Clear(_crowd);
        for (int y = 0; y < _h; y++)
        {
            int s = Mirror(y + half, _h) * _w, sum = 0;
            for (int x = 0; x < _w; x++) _columns[x] += _fine[s + x];
            for (int x = -half; x < half; x++) sum += _columns[Mirror(x, _w)];
            for (int x = 0; x < _w; x++)
            {
                sum += _columns[Mirror(x + half, _w)];
                if (sum > StrokeCrowd) { _crowd[y * _w + x] = 1; any = true; }
                sum -= _columns[Mirror(x - half, _w)];
            }
            s = Mirror(y - half, _h) * _w;
            for (int x = 0; x < _w; x++) _columns[x] -= _fine[s + x];
        }
        Array.Clear(_fine);
        if (any) Spread(_crowd, _fine, 4);
        return any;
    }

    private void Pad(byte[] to, byte outside, int row, int pad)
    {
        Array.Fill(to, outside);
        for (int y = 0; y < _h; y++) Array.Copy(_rgb, y * _w * 3, to, (y + pad) * row + pad * 3, _w * 3);
    }

    private void Border(byte[] m, byte outside, int row, int pad)
    {
        Array.Fill(m, outside, 0, pad * row); Array.Fill(m, outside, (pad + _h) * row, pad * row);
        for (int y = pad; y < pad + _h; y++) { Array.Fill(m, outside, y * row, pad * 3); Array.Fill(m, outside, y * row + (pad + _w) * 3, pad * 3); }
    }

    /// <summary>The least (or most) of the 7x7 around each byte (3 bytes a pixel), for all but the outer 3 pixels; in steps of 2, 4, 7 wide.</summary>
    private static void Least(byte[] from, byte[] to, byte[] spare, int row, int rows, bool least)
    {
        int n = row * rows;
        from.AsSpan(0, n).CopyTo(to);
        // backwards from each place, then shifted 3 pixels on
        Step(to, spare, 3, n, least); Step(spare, to, 6, n, least); Step(to, spare, 9, n, least);
        Step(spare, to, row, n, least); Step(to, spare, 2 * row, n, least); Step(spare, to, 3 * row, n, least);
        int shift = 3 * row + 9;
        Buffer.BlockCopy(to, 0, spare, shift, n - shift);
        spare.AsSpan(0, n).CopyTo(to);

        static void Step(byte[] a, byte[] o, int by, int n, bool least)
        {
            int v = Vector<byte>.Count, i = 0;
            if (least) for (; i + by + v <= n; i += v) Vector.Min(new Vector<byte>(a, i), new Vector<byte>(a, i + by)).CopyTo(o, i);
            else for (; i + by + v <= n; i += v) Vector.Max(new Vector<byte>(a, i), new Vector<byte>(a, i + by)).CopyTo(o, i);
            for (; i + by < n; i++) o[i] = least ? Math.Min(a[i], a[i + by]) : Math.Max(a[i], a[i + by]);
            for (; i < n; i++) o[i] = a[i];
        }
    }

    /// <summary>Marks everything within <paramref name="by"/> pixels, across and down, of a marked one.</summary>
    private void Spread(byte[] from, byte[] to, int by)
    {
        for (int y = 0; y < _h; y++)
            for (int x = 0, i = y * _w; x < _w; x++, i++)
                if (from[i] != 0 && !(x > 0 && x + 1 < _w && y > 0 && y + 1 < _h && from[i - 1] != 0 && from[i + 1] != 0 && from[i - _w] != 0 && from[i + _w] != 0))
                    for (int v = Math.Max(0, y - by); v <= Math.Min(_h - 1, y + by); v++)
                        Array.Fill(to, (byte)1, v * _w + Math.Max(0, x - by), Math.Min(_w - 1, x + by) - Math.Max(0, x - by) + 1);
                else if (from[i] != 0) to[i] = 1;
    }

    /// <summary>Lettering, and the smallest facets (a star: a few bright pixels, which straightening would drop), keep their pixels' outline.</summary>
    private void MarkExact(Found found)
    {
        byte[] exact = found.Exact; int[] label = found.Label;
        Array.Copy(_fine, exact, _fine.Length);
        for (int y = 0; y < _h; y++)
            for (int x = 0, o = (y + 1) * (_w + 2) + 1; x < _w; x++, o++)
                if (_count[label[o]] < 9)
                    for (int v = Math.Max(0, y - 1); v <= Math.Min(_h - 1, y + 1); v++)
                        for (int u = Math.Max(0, x - 1); u <= Math.Min(_w - 1, x + 1); u++) exact[v * _w + u] = 1;
    }

    private static bool ExactAt(byte[] exact, int corner, int cw)
    {
        int x = corner % cw, y = corner / cw, w = cw - 1;
        return x < w && y * w < exact.Length && exact[y * w + x] != 0;
    }

    // ---- outlines ----

    private static void Push(ref int[] a, ref int n, int v)
    {
        if (n == a.Length) Array.Resize(ref a, n * 2);
        a[n++] = v;
    }

    /// <summary>The second half, for each picture found, in order; the facets are given back with it.</summary>
    public FacetMesh Outline(Found found)
    {
        if (found.Fresh) { _now.Clear(); Array.Clear(_kept); Array.Clear(_passed); }
        int n = found.Count; var first = found.First;
        (_now, _before) = (_before, _now);
        _now.Clear();
        int cw = _cw, lw = _w + 2, partN = 0;
        var lab = found.Label;
        ReadOnlySpan<int> step = [1, cw, -1, -cw], lstep = [1, lw, -1, -lw];
        // the cells ahead of a corner, right and left of the way (from its north-west cell): east, south, west, north
        ReadOnlySpan<int> right = [lw + 1, lw, 0, 1], left = [1, lw + 1, lw, 0];
        var parts = new (int From, int To)[n];
        for (int r = 0; r < n; r++)
        {
            // around the facet's outside, with it on the right; holes are left alone (what fills them is drawn over it)
            int x0 = first[r] % _w, y0 = first[r] / _w, p0 = y0 * cw + x0, p = p0, l = y0 * lw + x0, d = 0, ring = 0, js = 0;
            do
            {
                int nw = lab[l], ne = lab[l + 1], sw = lab[l + lw], se = lab[l + lw + 1];
                int degree = (nw != ne ? 1 : 0) + (ne != se ? 1 : 0) + (se != sw ? 1 : 0) + (sw != nw ? 1 : 0);
                if (degree >= 3 || p == 0 || p == _w || p == _h * cw || p == _h * cw + _w) Push(ref _junction, ref js, ring);
                Push(ref _ring, ref ring, p);
                p += step[d]; l += lstep[d];
                if (lab[l + right[d]] != r) d = (d + 1) & 3;
                else if (lab[l + left[d]] == r) d = (d + 3) & 3;
            } while (p != p0 || d != 0);
            if (js == 0)
            {
                int least = 0;
                for (int i = 1; i < ring; i++) if (_ring[i] < _ring[least]) least = i;
                Push(ref _junction, ref js, least);
            }
            int from = partN;
            for (int j = 0; j < js; j++)
            {
                int a = _junction[j], len = (j + 1 < js ? _junction[j + 1] : _junction[0] + ring) - a;
                int At(int i) { int k = a + i; return _ring[k >= ring ? k - ring : k]; }
                int s0 = At(0), s1 = At(1), e0 = At(len), e1 = At(len - 1);
                bool back = e0 < s0 || (e0 == s0 && e1 < s1);
                int f0 = back ? e0 : s0, way = (back ? e1 : s1) - f0;
                int key = f0 * 4 + (way == 1 ? 0 : way == cw ? 1 : way == -1 ? 2 : 3);
                int arc = _now.At[key] - 1;
                if (arc < 0)
                {
                    int path = _now.PathN;
                    if (path + len + 1 > _now.Path.Length) Array.Resize(ref _now.Path, Math.Max(_now.Path.Length * 2, path + len + 1));
                    for (int i = 0; i <= len; i++) _now.Path[path + i] = At(back ? len - i : i);
                    _now.PathN += len + 1;
                    arc = Solve(path, len + 1, _before.At[key] - 1, found.Exact);
                    _now.At[key] = arc + 1;
                }
                Push(ref _part, ref partN, back ? ~arc : arc);
            }
            parts[r] = (from, partN);
        }
        Array.Clear(_kept); Array.Clear(_passed);
        for (int i = 0; i < _now.PathN; i++) _passed[_now.Path[i]] = true;
        for (int i = 0; i < _now.KeepN; i++) { int k = _now.Keep[i]; _kept[k] = true; _m00[k] = _m11[k] = .6; _m01[k] = _b0[k] = _b1[k] = 0; }
        PlaceCorners();
        var mesh = Triangulate(n, parts, found.Rgb);
        _spare.Add(found);
        return mesh;
    }

    /// <summary>The corners a stretch of outline keeps, and the line through the pixel edges of each run between two; the picture before's when it is the same.</summary>
    private int Solve(int path, int n, int old, byte[] exactAt)
    {
        var now = _now;
        if (now.ArcN == now.Arcs.Length) Array.Resize(ref now.Arcs, now.ArcN * 2);
        bool exact = ExactAt(exactAt, now.Path[path + n / 2], _cw);
        var c = new ReadOnlySpan<int>(now.Path, path, n);
        int at = now.KeepN, kn;
        if (now.Keep.Length < at + n) { int size = Math.Max(now.Keep.Length * 2, at + n); Array.Resize(ref now.Keep, size); Array.Resize(ref now.Line, size); }
        if (old >= 0 && _before.Arcs[old] is var o && o.PathN == n && o.Exact == exact && c.SequenceEqual(new ReadOnlySpan<int>(_before.Path, o.Path, n)))
        {
            kn = o.KeepN;
            Array.Copy(_before.Keep, o.Keep, now.Keep, at, kn); Array.Copy(_before.Line, o.Keep, now.Line, at, kn);
        }
        else if (exact)
        {
            kn = 0;
            for (int i = 0; i < n; i++)
                if (i == 0 || i == n - 1 || c[i] - c[i - 1] != c[i + 1] - c[i]) { now.Line[at + kn] = default; now.Keep[at + kn++] = c[i]; }
        }
        else
        {
            kn = Straight(c);
            for (int i = 0; i < kn; i++)
            {
                now.Keep[at + i] = c[_keep1[i]];
                now.Line[at + i] = i + 1 < kn ? Fit(c, _keep1[i], _keep1[i + 1]) : default;
            }
        }
        now.KeepN += kn;
        now.Arcs[now.ArcN] = new Arc { Path = path, PathN = n, Keep = at, KeepN = kn, Exact = exact };
        return now.ArcN++;
    }

    /// <summary>Into _keep1: the places along the outline it turns at, once straightened. Corners the picture before had stay where the outline around them is the same.</summary>
    private int Straight(ReadOnlySpan<int> c)
    {
        int n = c.Length, k1 = 0, cuts = 0;
        Push(ref _cuts, ref cuts, 0);
        if (n > 2 && c[0] == c[n - 1])
        {
            int far = 0; long most = -1, x0 = c[0] % _cw, y0 = c[0] / _cw;
            for (int i = 0; i < n; i++) { long x = c[i] % _cw - x0, y = c[i] / _cw - y0, d = x * x + y * y; if (d > most) { most = d; far = i; } }
            if (far > 0 && far < n - 1) Push(ref _cuts, ref cuts, far);
        }
        Push(ref _cuts, ref cuts, n - 1);
        Run(c, cuts, ref _keep1, ref k1);
        if (n <= 2) return k1;
        cuts = 0;
        Push(ref _cuts, ref cuts, 0);
        for (int i = 1; i < n - 1; i++)
            if (_kept[c[i]] && _passed[c[i - 1]] && _passed[c[i + 1]] && _passed[c[Math.Max(0, i - 3)]] && _passed[c[Math.Min(n - 1, i + 3)]]) Push(ref _cuts, ref cuts, i);
        if (cuts == 1) return k1;
        Push(ref _cuts, ref cuts, n - 1);
        int k2 = 0;
        Run(c, cuts, ref _keep2, ref k2);
        if (k2 > k1 + 1 + k1 / 5) return k1;   // (old corners must not pile up)
        (_keep1, _keep2) = (_keep2, _keep1);
        return k2;
    }

    private void Run(ReadOnlySpan<int> c, int cuts, ref int[] keep, ref int n)
    {
        Push(ref keep, ref n, 0);
        for (int i = 0; i + 1 < cuts; i++) { Peucker(c, _cuts[i], _cuts[i + 1], ref keep, ref n); Push(ref keep, ref n, _cuts[i + 1]); }
    }

    private void Peucker(ReadOnlySpan<int> c, int i, int j, ref int[] keep, ref int n)
    {
        while (true)
        {
            if (j - i < 2) return;
            int ax = c[i] % _cw, ay = c[i] / _cw, bx = c[j] % _cw - ax, by = c[j] / _cw - ay, far = -1;
            double len = bx * bx + by * by, most = 0;
            for (int k = i + 1; k < j; k++)
            {
                int x = c[k] % _cw - ax, y = c[k] / _cw - ay, dot = x * bx + y * by;
                double d;
                if (dot <= 0) d = x * x + y * y;
                else if (dot >= len) d = (x - bx) * (x - bx) + (y - by) * (y - by);
                else { double s = x * by - y * bx; d = s * s / len; }
                if (d > most) { most = d; far = k; }
            }
            if (most <= Straighten * Straighten) return;
            Peucker(c, i, far, ref keep, ref n);
            Push(ref keep, ref n, far);
            i = far;
        }
    }

    /// <summary>The line (normal x, y; distance; weight) through the middles of the pixel edges of a run; none (weight 0) for the shortest.</summary>
    private (double, double, double, double) Fit(ReadOnlySpan<int> c, int i, int j)
    {
        int run = j - i, a = i, b = j;
        if (run < 3) return default;
        if (run >= 6) { a++; b--; }
        double n = b - a, sx = 0, sy = 0, xx = 0, yy = 0, xy = 0;
        int ox = c[i] % _cw, oy = c[i] / _cw;
        for (int k = a; k < b; k++)
        {
            double x = (c[k] % _cw + c[k + 1] % _cw) * .5 - ox, y = (c[k] / _cw + c[k + 1] / _cw) * .5 - oy;
            sx += x; sy += y; xx += x * x; yy += y * y; xy += x * y;
        }
        double gx = sx / n, gy = sy / n;
        xx -= gx * sx; yy -= gy * sy; xy -= gx * sy;
        double th = .5 * Math.Atan2(2 * xy, xx - yy), nx = -Math.Sin(th), ny = Math.Cos(th);
        return (nx, ny, nx * (gx + ox) + ny * (gy + oy), Math.Min(run, 12) / 4.0);
    }

    /// <summary>A corner goes where the lines of the outlines through it meet, at most .9 pixel from where it was; along the picture's border it stays on it.</summary>
    private void PlaceCorners()
    {
        var now = _now;
        for (int a = 0; a < now.ArcN; a++)
        {
            ref var arc = ref now.Arcs[a];
            for (int i = arc.Keep; i + 1 < arc.Keep + arc.KeepN; i++)
            {
                var (nx, ny, c, w) = now.Line[i];
                if (w == 0) continue;
                for (int e = 0; e < 2; e++)
                {
                    int k = now.Keep[i + e];
                    double res = w * (c - nx * (k % _cw) - ny * (k / _cw));
                    _m00[k] += w * nx * nx; _m01[k] += w * nx * ny; _m11[k] += w * ny * ny; _b0[k] += res * nx; _b1[k] += res * ny;
                }
            }
        }
        for (int i = 0; i < now.KeepN; i++)
        {
            int k = now.Keep[i], x = k % _cw, y = k / _cw;
            double det = _m00[k] * _m11[k] - _m01[k] * _m01[k];
            double dx = (_m11[k] * _b0[k] - _m01[k] * _b1[k]) / det, dy = (_m00[k] * _b1[k] - _m01[k] * _b0[k]) / det;
            double l = Math.Sqrt(dx * dx + dy * dy), s = l > .9 ? .9 / l : 1;
            _px[k] = (int)Math.Round((x + (x == 0 || x == _w ? 0 : dx * s)) * FacetMesh.Scale);
            _py[k] = (int)Math.Round((y + (y == 0 || y == _h ? 0 : dy * s)) * FacetMesh.Scale);
        }
    }

    private int[] _xy = new int[1 << 16];

    private FacetMesh Triangulate(int n, (int From, int To)[] parts, byte[] colour)
    {
        var now = _now;
        int xyN = 0, triN = 0;
        var facets = new (long Area, int Xy, int XyN, int Tri, int TriN)[n];
        for (int r = 0; r < n; r++)
        {
            int start = xyN;
            for (int i = parts[r].From; i < parts[r].To; i++)
            {
                bool back = _part[i] < 0;
                ref var arc = ref now.Arcs[back ? ~_part[i] : _part[i]];
                for (int k = 0; k + 1 < arc.KeepN; k++)
                {
                    int c = now.Keep[back ? arc.Keep + arc.KeepN - 1 - k : arc.Keep + k];
                    Push(ref _xy, ref xyN, _px[c]); Push(ref _xy, ref xyN, _py[c]);
                }
            }
            facets[r].Xy = start; facets[r].XyN = xyN - start;
        }
        Parallel.For(0, _workers.Length, w =>
        {
            ref var worker = ref _workers[w];
            int used = 0;
            for (int r = w; r < n; r += _workers.Length)
            {
                ref var f = ref facets[r];
                var xy = _xy.AsSpan(f.Xy, f.XyN);
                long area = 0;
                for (int i = 0, j = xy.Length - 2; i < xy.Length; j = i, i += 2) area += (long)xy[j] * xy[i + 1] - (long)xy[i] * xy[j + 1];
                f.Area = Math.Abs(area); f.Tri = used;
                if (area != 0) foreach (int t in worker.Ears.Run(xy)) Push(ref worker.Tri, ref used, t);
                f.TriN = used - f.Tri;
            }
        });
        // the larger first: a facet inside another is the smaller one
        var order = new int[n]; var keys = new long[n];
        for (int r = 0; r < n; r++) { order[r] = r; keys[r] = -facets[r].Area; triN += facets[r].TriN; }
        Array.Sort(keys, order);
        var outXy = new int[xyN]; var rgb = new byte[xyN / 2 * 3]; var index = new int[triN];
        int v = 0, o = 0;
        foreach (int r in order)
        {
            var f = facets[r];
            if (f.TriN == 0) continue;
            var tri = _workers[r % _workers.Length].Tri;
            Array.Copy(_xy, f.Xy, outXy, v * 2, f.XyN);
            for (int i = 0; i < f.XyN / 2; i++) { rgb[(v + i) * 3] = colour[r * 3]; rgb[(v + i) * 3 + 1] = colour[r * 3 + 1]; rgb[(v + i) * 3 + 2] = colour[r * 3 + 2]; }
            for (int i = 0; i < f.TriN; i++) index[o++] = tri[f.Tri + i] + v;
            v += f.XyN / 2;
        }
        return new FacetMesh(outXy.AsSpan(0, v * 2).ToArray(), rgb.AsSpan(0, v * 3).ToArray(), index);
    }
}
