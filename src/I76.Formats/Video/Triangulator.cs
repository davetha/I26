namespace I76.Formats.Video;

/// <summary>
/// Ear clipping of one polygon without holes, after Mapbox's earcut (ISC License, Copyright (c) 2016, Mapbox): tolerant of the
/// touching and slightly crossing outlines a traced picture has. Keeps its arrays between calls; not for two threads at once.
/// </summary>
public sealed class Triangulator
{
    private long[] _x = [], _y = [];
    private int[] _i = [], _prev = [], _next = [], _z = [], _pz = [], _nz = [];
    private int _n;
    private long _minX, _minY;
    private double _inv;
    private int[] _out = [];
    private int _outN;

    /// <summary>The triangles of the polygon <paramref name="xy"/> (x, y pairs), as indices of its points; good until the next call.</summary>
    public ReadOnlySpan<int> Run(ReadOnlySpan<int> xy)
    {
        int n = xy.Length / 2;
        _outN = 0; _n = 0;
        if (n < 3) return default;
        if (_out.Length < n * 3 + 6) _out = new int[n * 6 + 6];
        if (_x.Length < n * 3) Grow(n * 4);
        if (n == 3)
        {
            _out[0] = 0; _out[1] = 1; _out[2] = 2;
            return _out.AsSpan(0, 3);
        }
        long sum = 0;
        for (int i = 0, j = n - 1; i < n; j = i++) sum += (long)(xy[2 * j] - xy[2 * i]) * (xy[2 * i + 1] + xy[2 * j + 1]);
        int last = -1;
        if (sum > 0) for (int i = 0; i < n; i++) last = Insert(i, xy[2 * i], xy[2 * i + 1], last);
        else for (int i = n - 1; i >= 0; i--) last = Insert(i, xy[2 * i], xy[2 * i + 1], last);
        if (Same(last, _next[last])) { int nx = _next[last]; Remove(last); last = nx; }
        _inv = 0;
        if (n > 40)
        {
            long maxX = _minX = xy[0], maxY = _minY = xy[1];
            for (int i = 1; i < n; i++)
            {
                _minX = Math.Min(_minX, xy[2 * i]); maxX = Math.Max(maxX, xy[2 * i]);
                _minY = Math.Min(_minY, xy[2 * i + 1]); maxY = Math.Max(maxY, xy[2 * i + 1]);
            }
            long size = Math.Max(maxX - _minX, maxY - _minY);
            _inv = size > 0 ? 32767.0 / size : 0;
        }
        Clip(last, 0);
        return _out.AsSpan(0, _outN);
    }

    private void Grow(int n)
    {
        Array.Resize(ref _x, n); Array.Resize(ref _y, n); Array.Resize(ref _i, n); Array.Resize(ref _prev, n);
        Array.Resize(ref _next, n); Array.Resize(ref _z, n); Array.Resize(ref _pz, n); Array.Resize(ref _nz, n);
    }

    private int Node(int i, long x, long y)
    {
        if (_n == _x.Length) Grow(_n * 2);
        int p = _n++;
        _i[p] = i; _x[p] = x; _y[p] = y; _z[p] = -1; _pz[p] = _nz[p] = -1;
        return p;
    }

    private int Insert(int i, long x, long y, int last)
    {
        int p = Node(i, x, y);
        if (last < 0) { _prev[p] = p; _next[p] = p; }
        else { _next[p] = _next[last]; _prev[p] = last; _prev[_next[last]] = p; _next[last] = p; }
        return p;
    }

    private void Remove(int p)
    {
        _prev[_next[p]] = _prev[p]; _next[_prev[p]] = _next[p];
        if (_pz[p] >= 0) _nz[_pz[p]] = _nz[p];
        if (_nz[p] >= 0) _pz[_nz[p]] = _pz[p];
    }

    private bool Same(int a, int b) => _x[a] == _x[b] && _y[a] == _y[b];
    private long Area(int p, int q, int r) => (_y[q] - _y[p]) * (_x[r] - _x[q]) - (_x[q] - _x[p]) * (_y[r] - _y[q]);

    private void Emit(int a, int b, int c)
    {
        if (_outN + 3 > _out.Length) Array.Resize(ref _out, _out.Length * 2);
        _out[_outN++] = _i[a]; _out[_outN++] = _i[b]; _out[_outN++] = _i[c];
    }

    private int Filter(int start, int end = -1)
    {
        if (end < 0) end = start;
        int p = start; bool again;
        do
        {
            again = false;
            if (Same(p, _next[p]) || Area(_prev[p], p, _next[p]) == 0)
            {
                Remove(p); p = end = _prev[p];
                if (p == _next[p]) break;
                again = true;
            }
            else p = _next[p];
        } while (again || p != end);
        return end;
    }

    private void Clip(int ear, int pass)
    {
        if (pass == 0 && _inv > 0) Curve(ear);
        int stop = ear;
        while (_prev[ear] != _next[ear])
        {
            int a = _prev[ear], c = _next[ear];
            if (_inv > 0 ? EarHashed(ear) : Ear(ear))
            {
                Emit(a, ear, c);
                Remove(ear);
                ear = _next[c]; stop = ear;
                continue;
            }
            ear = c;
            if (ear != stop) continue;
            if (pass == 0) Clip(Filter(ear), 1);
            else if (pass == 1) { ear = Cure(Filter(ear)); Clip(ear, 2); }
            else Split(ear);
            break;
        }
    }

    private static bool Inside(long ax, long ay, long bx, long by, long cx, long cy, long px, long py) =>
        (cx - px) * (ay - py) >= (ax - px) * (cy - py) && (ax - px) * (by - py) >= (bx - px) * (ay - py) && (bx - px) * (cy - py) >= (cx - px) * (by - py);

    private bool Blocks(int p, int a, int b, int c, long x0, long y0, long x1, long y1)
    {
        long x = _x[p], y = _y[p];
        return x >= x0 && x <= x1 && y >= y0 && y <= y1 && p != a && p != c && !(x == _x[a] && y == _y[a])
            && Inside(_x[a], _y[a], _x[b], _y[b], _x[c], _y[c], x, y) && Area(_prev[p], p, _next[p]) >= 0;
    }

    private bool Ear(int b)
    {
        int a = _prev[b], c = _next[b];
        if (Area(a, b, c) >= 0) return false;
        long x0 = Math.Min(_x[a], Math.Min(_x[b], _x[c])), x1 = Math.Max(_x[a], Math.Max(_x[b], _x[c]));
        long y0 = Math.Min(_y[a], Math.Min(_y[b], _y[c])), y1 = Math.Max(_y[a], Math.Max(_y[b], _y[c]));
        for (int p = _next[c]; p != a; p = _next[p]) if (Blocks(p, a, b, c, x0, y0, x1, y1)) return false;
        return true;
    }

    private bool EarHashed(int b)
    {
        int a = _prev[b], c = _next[b];
        if (Area(a, b, c) >= 0) return false;
        long x0 = Math.Min(_x[a], Math.Min(_x[b], _x[c])), x1 = Math.Max(_x[a], Math.Max(_x[b], _x[c]));
        long y0 = Math.Min(_y[a], Math.Min(_y[b], _y[c])), y1 = Math.Max(_y[a], Math.Max(_y[b], _y[c]));
        int minZ = Z(x0, y0), maxZ = Z(x1, y1);
        for (int p = _pz[b]; p >= 0 && _z[p] >= minZ; p = _pz[p]) if (Blocks(p, a, b, c, x0, y0, x1, y1)) return false;
        for (int p = _nz[b]; p >= 0 && _z[p] <= maxZ; p = _nz[p]) if (Blocks(p, a, b, c, x0, y0, x1, y1)) return false;
        return true;
    }

    private int Cure(int start)
    {
        int p = start;
        do
        {
            int a = _prev[p], b = _next[_next[p]];
            if (!Same(a, b) && Cross(a, p, _next[p], b) && Local(a, b) && Local(b, a))
            {
                Emit(a, p, b);
                Remove(p); Remove(_next[p]);
                p = start = b;
            }
            p = _next[p];
        } while (p != start);
        return Filter(p);
    }

    private void Split(int start)
    {
        int a = start;
        do
        {
            for (int b = _next[_next[a]]; b != _prev[a]; b = _next[b])
                if (_i[a] != _i[b] && Valid(a, b))
                {
                    int c = Bridge(a, b);
                    a = Filter(a, _next[a]); c = Filter(c, _next[c]);
                    Clip(a, 0); Clip(c, 0);
                    return;
                }
            a = _next[a];
        } while (a != start);
    }

    private int Bridge(int a, int b)
    {
        int a2 = Node(_i[a], _x[a], _y[a]), b2 = Node(_i[b], _x[b], _y[b]), an = _next[a], bp = _prev[b];
        _next[a] = b; _prev[b] = a;
        _next[a2] = an; _prev[an] = a2;
        _next[b2] = a2; _prev[a2] = b2;
        _next[bp] = b2; _prev[b2] = bp;
        return b2;
    }

    private bool Valid(int a, int b) =>
        _i[_next[a]] != _i[b] && _i[_prev[a]] != _i[b] && !CrossesAny(a, b)
        && (Local(a, b) && Local(b, a) && Middle(a, b) && (Area(_prev[a], a, _prev[b]) != 0 || Area(a, _prev[b], b) != 0)
            || Same(a, b) && Area(_prev[a], a, _next[a]) > 0 && Area(_prev[b], b, _next[b]) > 0);

    private bool Cross(int p1, int q1, int p2, int q2)
    {
        int o1 = Math.Sign(Area(p1, q1, p2)), o2 = Math.Sign(Area(p1, q1, q2)), o3 = Math.Sign(Area(p2, q2, p1)), o4 = Math.Sign(Area(p2, q2, q1));
        return o1 != o2 && o3 != o4 || o1 == 0 && On(p1, p2, q1) || o2 == 0 && On(p1, q2, q1) || o3 == 0 && On(p2, p1, q2) || o4 == 0 && On(p2, q1, q2);
    }

    private bool On(int p, int q, int r) =>
        _x[q] <= Math.Max(_x[p], _x[r]) && _x[q] >= Math.Min(_x[p], _x[r]) && _y[q] <= Math.Max(_y[p], _y[r]) && _y[q] >= Math.Min(_y[p], _y[r]);

    private bool CrossesAny(int a, int b)
    {
        int p = a;
        do
        {
            int n = _next[p];
            if (_i[p] != _i[a] && _i[n] != _i[a] && _i[p] != _i[b] && _i[n] != _i[b] && Cross(p, n, a, b)) return true;
            p = n;
        } while (p != a);
        return false;
    }

    private bool Local(int a, int b) => Area(_prev[a], a, _next[a]) < 0
        ? Area(a, b, _next[a]) >= 0 && Area(a, _prev[a], b) >= 0
        : Area(a, b, _prev[a]) < 0 || Area(a, _next[a], b) < 0;

    private bool Middle(int a, int b)
    {
        int p = a; bool inside = false;
        double px = (_x[a] + _x[b]) / 2.0, py = (_y[a] + _y[b]) / 2.0;
        do
        {
            int n = _next[p];
            if (_y[p] > py != _y[n] > py && _y[n] != _y[p] && px < (_x[n] - _x[p]) * (py - _y[p]) / (_y[n] - _y[p]) + _x[p]) inside = !inside;
            p = n;
        } while (p != a);
        return inside;
    }

    private int Z(long lx, long ly)
    {
        int x = (int)((lx - _minX) * _inv), y = (int)((ly - _minY) * _inv);
        x = (x | (x << 8)) & 0x00FF00FF; x = (x | (x << 4)) & 0x0F0F0F0F; x = (x | (x << 2)) & 0x33333333; x = (x | (x << 1)) & 0x55555555;
        y = (y | (y << 8)) & 0x00FF00FF; y = (y | (y << 4)) & 0x0F0F0F0F; y = (y | (y << 2)) & 0x33333333; y = (y | (y << 1)) & 0x55555555;
        return x | (y << 1);
    }

    private int[] _order = [], _keys = [];

    /// <summary>Links the points along a Z-order curve, so that a corner's neighbours in the plane are near it in the list.</summary>
    private void Curve(int start)
    {
        int n = 0, p = start;
        do
        {
            if (_z[p] < 0) _z[p] = Z(_x[p], _y[p]);
            if (n == _order.Length) { Array.Resize(ref _order, n * 2 + 64); Array.Resize(ref _keys, n * 2 + 64); }
            _order[n] = p; _keys[n++] = _z[p];
            p = _next[p];
        } while (p != start);
        Array.Sort(_keys, _order, 0, n);
        for (int k = 0; k < n; k++) { _pz[_order[k]] = k > 0 ? _order[k - 1] : -1; _nz[_order[k]] = k + 1 < n ? _order[k + 1] : -1; }
    }
}
