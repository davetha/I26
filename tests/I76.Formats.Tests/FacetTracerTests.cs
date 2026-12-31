using I76.Formats.Video;
using Xunit;

namespace I76.Formats.Tests;

public class FacetTracerTests
{
    private static readonly byte[] Palette = [.. new byte[] { 10, 10, 10, 200, 40, 40, 40, 200, 40, 250, 250, 250 }, .. new byte[768 - 12]];

    /// <summary>A plain raster of the mesh in its drawing order, at pixel centres; -1 where nothing was drawn.</summary>
    private static int[] Raster(FacetMesh m, int w, int h)
    {
        var o = Enumerable.Repeat(-1, w * h).ToArray();
        for (int i = 0; i < m.Indices.Length; i += 3)
        {
            var (a, b, c) = (m.Indices[i], m.Indices[i + 1], m.Indices[i + 2]);
            double X(int v) => m.Xy[v * 2] / (double)FacetMesh.Scale;
            double Y(int v) => m.Xy[v * 2 + 1] / (double)FacetMesh.Scale;
            double area = (X(b) - X(a)) * (Y(c) - Y(a)) - (X(c) - X(a)) * (Y(b) - Y(a));
            if (area == 0) continue;
            int x0 = (int)Math.Min(X(a), Math.Min(X(b), X(c))), x1 = Math.Min(w - 1, (int)Math.Max(X(a), Math.Max(X(b), X(c))));
            int y0 = (int)Math.Min(Y(a), Math.Min(Y(b), Y(c))), y1 = Math.Min(h - 1, (int)Math.Max(Y(a), Math.Max(Y(b), Y(c))));
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    double px = x + .5 - X(a), py = y + .5 - Y(a);
                    double u = (px * (Y(c) - Y(a)) - (X(c) - X(a)) * py) / area, v = ((X(b) - X(a)) * py - px * (Y(b) - Y(a))) / area;
                    if (u >= -1e-9 && v >= -1e-9 && u + v <= 1 + 1e-9) o[y * w + x] = (m.Rgb[a * 3] << 16) | (m.Rgb[a * 3 + 1] << 8) | m.Rgb[a * 3 + 2];
                }
        }
        return o;
    }

    private static int Colour(int i) => (Palette[i * 3] << 16) | (Palette[i * 3 + 1] << 8) | Palette[i * 3 + 2];

    /// <summary>A square with another inside it, and a single bright pixel (a star): the inner ones are drawn over the outer, and nothing is lost.</summary>
    [Fact]
    public void FacetsInsideOthersAndSinglePixelsComeOutInPlace()
    {
        const int w = 64, h = 48;
        var px = new byte[w * h];
        for (int y = 8; y < 40; y++) for (int x = 10; x < 50; x++) px[y * w + x] = (byte)(x is >= 20 and < 34 && y is >= 16 and < 30 ? 2 : 1);
        px[3 * w + 58] = 3;
        var got = Raster(new FacetTracer(w, h).Trace(px, Palette), w, h);
        for (int i = 0; i < px.Length; i++) Assert.Equal(Colour(px[i]), got[i]);
    }

    /// <summary>A slanted edge is one straight line, not a stair, and covers the picture without a gap.</summary>
    [Fact]
    public void ASlantedEdgeIsStraight()
    {
        const int w = 64, h = 48;
        var px = new byte[w * h];
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) px[y * w + x] = (byte)(x + .5 > 12.3 + (y + .5) * .7 ? 1 : 0);
        var mesh = new FacetTracer(w, h).Trace(px, Palette);
        Assert.InRange(mesh.Indices.Length / 3, 4, 10);
        Assert.DoesNotContain(-1, Raster(mesh, w, h));
    }

    /// <summary>While one thing moves, a facet away from it keeps its corners to the bit: a still edge does not shimmer.</summary>
    [Fact]
    public void WhatStandsStillStaysStill()
    {
        const int w = 96, h = 64;
        var tracer = new FacetTracer(w, h);
        string? first = null;
        for (int t = 0; t < 6; t++)
        {
            var px = new byte[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    px[y * w + x] = (byte)(y > 10 && y < 50 && x > 5 + y * .31 && x < 40 - y * .17 ? 1 : Math.Abs(x - 60 - t * 3) + Math.Abs(y - 32) < 12 ? 2 : 0);
            var m = tracer.Trace(px, Palette);
            var still = string.Join(' ', Enumerable.Range(0, m.Rgb.Length / 3).Where(v => m.Rgb[v * 3] == 200).Select(v => (m.Xy[v * 2], m.Xy[v * 2 + 1])));
            Assert.NotEqual("", still);
            Assert.Equal(first ??= still, still);
        }
    }

    [Fact]
    public void ACutStartsAfreshAndEveryPictureComesOut()
    {
        const int w = 64, h = 48;
        int at = 0;
        var movie = new CutsceneTracer(w, h, () => at++ < 50 ? (Enumerable.Repeat((byte)(at <= 25 ? 1 : 3), w * h).ToArray(), Palette) : null);
        for (int i = 0; i < 50; i++) Assert.Equal(Colour(i < 25 ? 1 : 3), Raster(movie.Next()!, w, h)[w * 20 + 30]);
        Assert.Null(movie.Next());
    }

    /// <summary>A briefing's traced pictures lie near the movie's (root mean square over the picture, of 255; measured 4.7 mean, 5.3 worst), with nothing left out.</summary>
    [InstallFact]
    public void ABriefingTracesCloseToItsPictures()
    {
        var path = Directory.EnumerateFiles(TestInstall.Install.FindDir("smk")!).First(f => Path.GetFileName(f).Equals("INT08F01.SMK", StringComparison.OrdinalIgnoreCase));
        using var m = Smacker.Open(path);
        var tracer = new FacetTracer(m.Width, m.Height);
        for (int f = 0; f < 12; f++)
        {
            m.NextFrame();
            var mesh = tracer.Trace(m.Pixels, m.Palette);
            if (f % 6 != 5) continue;
            var got = Raster(mesh, m.Width, m.Height);
            double e = 0;
            for (int i = 0; i < got.Length; i++)
            {
                Assert.NotEqual(-1, got[i]);
                int c = m.Pixels[i] * 3;
                e += Math.Pow((got[i] >> 16) - m.Palette[c], 2) + Math.Pow(((got[i] >> 8) & 255) - m.Palette[c + 1], 2) + Math.Pow((got[i] & 255) - m.Palette[c + 2], 2);
            }
            Assert.InRange(Math.Sqrt(e / (got.Length * 3)), 0, 7);
        }
    }
}
