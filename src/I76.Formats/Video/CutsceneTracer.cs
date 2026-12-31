namespace I76.Formats.Video;

/// <summary>
/// A whole movie as polygons, a picture at a time and in order (<see cref="FacetTracer"/>), looking a little ahead in it: for the cuts, where
/// the tracer starts afresh, and for the red clouds some movies end in, which are not facets but smooth, and become a grid of blended colours.
/// </summary>
public sealed class CutsceneTracer
{
    private const int Ahead = 30;          // pictures looked ahead (2 s): a cloud is one that lasts as long, not a dark red moment
    private const int GridX = 80, GridY = 60, Small = 4;

    private sealed record Picture(byte[] Pixels, byte[] Palette, byte[] Thumb, double Change, float[]? Cloud);

    private readonly int _w, _h;
    private readonly Func<(byte[] Pixels, byte[] Palette)?> _next;
    private readonly List<Picture> _pictures = [];
    private readonly List<double> _changes = [];   // of the last few shown
    private readonly FacetTracer _tracer;
    private readonly double[] _weight = new double[256], _green = new double[256], _blue = new double[256];
    private bool _ended, _inCloud;
    private byte[]? _lastThumb;
    private Picture? _last;
    private FacetMesh? _lastMesh;
    private int[]? _gridXy, _gridIndex;

    /// <param name="next">The movie's next picture (arrays it will not write again), or null after the last.</param>
    public CutsceneTracer(int width, int height, Func<(byte[] Pixels, byte[] Palette)?> next)
    {
        _w = width; _h = height; _next = next;
        _tracer = new FacetTracer(width, height);
    }

    private sealed record Step(Picture Picture, FacetTracer.Found? Found);
    private Task<Step?>? _coming;

    /// <summary>The next picture, or null after the last. The one after it is read and its facets found meanwhile, on another thread (<c>next</c> is called there).</summary>
    public FacetMesh? Next()
    {
        var step = (_coming ?? Task.Run(Prepare)).GetAwaiter().GetResult();
        if (step is null) return null;
        _coming = Task.Run(Prepare);
        if (step.Picture.Cloud is not null && step.Found is null) return Clouds(step.Picture);
        return step.Found is null ? _lastMesh : _lastMesh = _tracer.Outline(step.Found);   // (none: the same picture again)
    }

    private Step? Prepare()
    {
        while (!_ended && _pictures.Count <= Ahead) Read();
        if (_pictures.Count == 0) return null;
        var p = _pictures[0];
        bool cut = IsCut();
        _inCloud = p.Cloud is not null && (_inCloud || (_pictures.Count >= Ahead && _pictures.Take(Ahead).All(q => q.Cloud is not null)));
        _pictures.RemoveAt(0);
        _changes.Add(p.Change);
        if (_changes.Count > 6) _changes.RemoveAt(0);
        if (_inCloud) { _last = null; return new Step(p, null); }
        p = p with { Cloud = null };
        if (!cut && _last is { } l && l.Pixels.AsSpan().SequenceEqual(p.Pixels) && l.Palette.AsSpan().SequenceEqual(p.Palette)) return new Step(p, null);
        cut |= _last is null;
        _last = p;
        return new Step(p, _tracer.Find(p.Pixels, p.Palette, cut));
    }

    /// <summary>The pictures read ahead but not yet traced, for a player that goes on without tracing.</summary>
    public List<(byte[] Pixels, byte[] Palette)> Untraced()
    {
        var rest = new List<(byte[], byte[])>();
        if (_coming?.GetAwaiter().GetResult() is { } step) rest.Add((step.Picture.Pixels, step.Picture.Palette));
        rest.AddRange(_pictures.Select(p => (p.Pixels, p.Palette)));
        _pictures.Clear(); _coming = null;
        return rest;
    }

    /// <summary>Waits for what is being read, so that the movie can be closed.</summary>
    public void Finish() { try { _coming?.Wait(); } catch (AggregateException) { } }

    private void Read()
    {
        if (_next() is not var (px, pal)) { _ended = true; return; }
        int tw = _w / Small, th = _h / Small, o = 0;
        var thumb = new byte[tw * th * 3];
        for (int y = 0; y < th; y++)
            for (int x = 0; x < tw; x++, o += 3)
            {
                int c = px[y * Small * _w + x * Small] * 3;
                thumb[o] = pal[c]; thumb[o + 1] = pal[c + 1]; thumb[o + 2] = pal[c + 2];
            }
        double change = 0;
        if (_lastThumb is { } l)
        {
            long sum = 0;
            for (int i = 0; i < thumb.Length; i += 3)
                sum += Math.Max(Math.Abs(thumb[i] - l[i]), Math.Max(Math.Abs(thumb[i + 1] - l[i + 1]), Math.Abs(thumb[i + 2] - l[i + 2])));
            change = sum / (double)(tw * th);
        }
        _lastThumb = thumb;
        _pictures.Add(new Picture(px, pal, thumb, change, Cloud(px, pal, thumb)));
    }

    /// <summary>A cut: the picture changes far more than from any to the next around it.</summary>
    private bool IsCut()
    {
        double c = _pictures[0].Change;
        if (c <= 18) return false;
        var near = _changes.Concat(_pictures.Take(7).Select(p => p.Change)).Order().ToArray();
        double median = (near[(near.Length - 1) / 2] + near[near.Length / 2]) / 2;
        return c > 3 * median;
    }

    // ---- clouds ----

    /// <summary>The red of a picture that is nothing but smooth red cloud, over the grid; else null.</summary>
    private float[]? Cloud(byte[] px, byte[] pal, byte[] thumb)
    {
        int most = 0, n = thumb.Length / 3; long red = 0, rest = 0;
        for (int i = 0; i < thumb.Length; i += 3) { most = Math.Max(most, thumb[i]); red += thumb[i]; rest += thumb[i + 1] + thumb[i + 2]; }
        if (most < 8 || red / (double)n < rest / (double)n + .3) return null;
        double limit = Math.Max(9, .2 * most); int over = 0;
        for (int i = 0; i < thumb.Length; i += 3) if (Math.Max(thumb[i + 1], thumb[i + 2]) > limit) over++;
        if (over > n / 200) return null;
        var r = new float[_w * _h];
        for (int i = 0; i < r.Length; i++) r[i] = pal[px[i] * 3];
        var smooth = (float[])r.Clone();
        foreach (int half in (int[])[4, 4, 5]) Blur(smooth, half);   // (three boxes: near a Gaussian of 5 pixels)
        double e = 0;
        for (int i = 0; i < r.Length; i++) { double d = r[i] - smooth[i]; e += d * d; }
        if (e / r.Length > 81) return null;
        var grid = new float[(GridX + 1) * (GridY + 1)];
        for (int y = 0, o = 0; y <= GridY; y++)
            for (int x = 0; x <= GridX; x++, o++) grid[o] = smooth[Math.Min(_h - 1, y * _h / GridY) * _w + Math.Min(_w - 1, x * _w / GridX)];
        return grid;
    }

    private float[] _line = [];

    private void Blur(float[] a, int half)
    {
        int long1 = Math.Max(_w, _h);
        if (_line.Length < long1) _line = new float[long1];
        void Along(int start, int step, int n)
        {
            for (int i = 0; i < n; i++) _line[i] = a[start + i * step];
            double sum = _line[0] * (half + 1.0);
            for (int i = 1; i <= half; i++) sum += _line[Math.Min(i, n - 1)];
            for (int i = 0; i < n; i++)
            {
                a[start + i * step] = (float)(sum / (2 * half + 1));
                sum += _line[Math.Min(n - 1, i + half + 1)] - _line[Math.Max(0, i - half)];
            }
        }
        for (int y = 0; y < _h; y++) Along(y * _w, 1, _w);
        for (int x = 0; x < _w; x++) Along(x, _w, _h);
    }

    /// <summary>The grid with the cloud's own green and blue for each strength of red, learnt over the stretch (the movie dithers them).</summary>
    private FacetMesh Clouds(Picture p)
    {
        for (int i = 0; i < p.Thumb.Length; i += 3) { int r = p.Thumb[i]; _weight[r]++; _green[r] += p.Thumb[i + 1]; _blue[r] += p.Thumb[i + 2]; }
        var tint = new (byte G, byte B)[256];
        for (int r = 0; r < 256; r++)
        {
            double w = 1e-12, g = 0, b = 0;
            for (int k = 0; k < 256; k++) if (_weight[k] > 0) { double d = (r - k) / 20.0, e = Math.Exp(-.5 * d * d); w += e * _weight[k]; g += e * _green[k]; b += e * _blue[k]; }
            tint[r] = ((byte)Math.Min(255, Math.Round(g / w)), (byte)Math.Min(255, Math.Round(b / w)));
        }
        if (_gridXy is null)
        {
            _gridXy = new int[(GridX + 1) * (GridY + 1) * 2]; _gridIndex = new int[GridX * GridY * 6];
            for (int y = 0, o = 0; y <= GridY; y++) for (int x = 0; x <= GridX; x++) { _gridXy[o++] = x * _w * FacetMesh.Scale / GridX; _gridXy[o++] = y * _h * FacetMesh.Scale / GridY; }
            for (int y = 0, o = 0; y < GridY; y++)
                for (int x = 0; x < GridX; x++) { int q = y * (GridX + 1) + x; foreach (int k in (int[])[q, q + GridX + 1, q + 1, q + 1, q + GridX + 1, q + GridX + 2]) _gridIndex[o++] = k; }
        }
        var rgb = new byte[p.Cloud!.Length * 3];
        for (int i = 0; i < p.Cloud.Length; i++) { byte r = (byte)Math.Clamp(Math.Round(p.Cloud[i]), 0, 255); rgb[i * 3] = r; rgb[i * 3 + 1] = tint[r].G; rgb[i * 3 + 2] = tint[r].B; }
        return new FacetMesh(_gridXy, rgb, _gridIndex!);
    }
}
