using ReelPrep.Core.Compare;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Media;
using ReelPrep.Core.Tools;

namespace ReelPrep.Tests;

public class RankingTests
{
    [Fact]
    public void The_one_with_most_fine_detail_is_picked()
    {
        Assert.Equal((2, 0, 1.9), Ranking.MostDetail([0, -2.6, 1.9]));
    }

    [Theory]
    [InlineData(95.8, 94.5, 95.8, false)] // an ordinary conversion: the usual score
    [InlineData(95.4, 85.7, 88.7, true)]  // blown up and sharpened: most of the score isn't detail
    public void Sharpening_earns_nothing(double usual, double real, double score, bool sharpened)
    {
        var p = new PairScore(usual, real, 0, []);
        Assert.Equal(score, p.Score, 3);
        Assert.Equal(sharpened, p.Sharpened);
    }

    [Fact]
    public void A_blurred_picture_has_less_fine_detail()
    {
        var random = new Random(1);
        var sharp = new byte[640 * 100];
        random.NextBytes(sharp);
        var soft = new byte[sharp.Length];
        for (int i = 2; i < sharp.Length - 2; i++) soft[i] = (byte)((sharp[i - 2] + sharp[i - 1] + sharp[i] + sharp[i + 1] + sharp[i + 2]) / 5);
        var d = Detail.Compare([[Detail.Spectrum(sharp, 640, 100)], [Detail.Spectrum(soft, 640, 100)]]);
        Assert.Equal(0, d[0]);
        Assert.True(d[1] < -5, $"{d[1]:0.0} dB");
    }

    [Fact]
    public void Best_value_is_the_smallest_that_still_looks_close()
    {
        var p = Ranking.Place(1, [97.4, 100, 82], [3_000, 9_000, 1_000]);
        Assert.Equal([1, 0, 2], p.Select(x => x.Index));
        Assert.Equal([1, 2, 3], p.Select(x => x.Place));
        Assert.Equal(100, p[0].Score);
        Assert.Equal(0, p.Single(x => x.BestValue).Index);
        Assert.Equal(1, p.Single(x => x.BestQuality).Index);
    }

    [Fact]
    public void The_best_is_also_the_best_value_when_nothing_smaller_comes_close()
    {
        var p = Ranking.Place(0, [100, 88], [3_000, 2_000]);
        Assert.True(p[0] is { BestQuality: true, BestValue: true });
    }
}

public class OverlayTests
{
    private static byte[] Noise(int w, int h, int shiftX, int shiftY)
    {
        // Smooth blobs from a fixed formula, so a shifted copy is exactly the same picture elsewhere.
        var b = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                double u = x - shiftX, v = y - shiftY;
                b[y * w + x] = (byte)(128 + 50 * Math.Sin(u * 0.31 + Math.Sin(v * 0.05) * 3) + 50 * Math.Cos(v * 0.27 + Math.Sin(u * 0.043) * 4));
            }
        return b;
    }

    [Fact]
    public void Finds_how_far_a_picture_was_moved()
    {
        var found = Overlay.FindPatches(Noise(960, 400, 0, 0), Noise(960, 400, 3, -4), 960, 400);
        Assert.True(found.Count > 20);
        Assert.Equal(new AxisFit(1, 3), Overlay.Fit([.. found.Where(m => m.GoodX).Select(m => (m.X, m.X + m.Dx))]));
        Assert.Equal(new AxisFit(1, -4), Overlay.Fit([.. found.Where(m => m.GoodY).Select(m => (m.Y, m.Y + m.Dy))]));
    }

    [Fact]
    public void Finds_another_size_and_ignores_wrong_matches()
    {
        var pairs = Enumerable.Range(0, 60).Select(i => (Here: i * 30.0, There: i * 30.0 * 2 / 3 + 12)).ToList();
        for (int i = 0; i < 60; i += 9) pairs[i] = (pairs[i].Here, pairs[i].There + 3);
        var fit = Overlay.Fit(pairs)!;
        Assert.Equal(2 / 3.0, fit.Scale, 3);
        Assert.Equal(12, fit.Offset, 0);
    }

    [Fact]
    public void Says_nothing_from_too_few_places() => Assert.Null(Overlay.Fit([(1, 2), (5, 6), (9, 10)]));
}

[Collection("media")]
public class ComparerTests(MediaFixture media)
{
    [Fact]
    public async Task Ranks_versions_that_start_later_have_bars_or_are_smaller()
    {
        if (!media.Tools.Has(ToolId.Ffmpeg)) return;
        var dir = Directory.CreateDirectory(Path.Join(media.Copy(), "versions")).FullName;
        string P(string n) => Path.Join(dir, n);
        async Task Make(params string[] args)
        {
            var r = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg), ["-v", "error", "-nostdin", "-y", .. args]);
            Assert.True(r.Ok, r.Errors);
        }
        // Moving, detailed and different all the time: a zoom into a fractal, with grain.
        await Make("-f", "lavfi", "-i", "mandelbrot=s=640x360:r=24:end_scale=0.02:end_pts=600", "-t", "24", "-vf", "noise=alls=6:allf=t,format=yuv420p", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", P("best.mkv"));
        await Task.WhenAll(
            Make("-ss", "2", "-i", P("best.mkv"), "-vf", "pad=640:480:0:62", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "30", P("bars and later.mkv")),
            // The biggest file, but only a small picture blown up and sharpened.
            Make("-i", P("best.mkv"), "-vf", "scale=240:-2,scale=640:360,unsharp=5:5:1.5", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "4", P("small.mkv")));
        var infos = new List<MediaInfo>();
        foreach (var n in new[] { "small.mkv", "bars and later.mkv", "best.mkv" }) infos.Add(await FfprobeProbe.ProbeAsync(media.Tools.PathOf(ToolId.Ffprobe), P(n)));
        var c = new Comparer(media.Tools, await EncoderCheck.DetectAsync(media.Tools));
        var l = await c.LineUpAsync(infos, null, default);
        try
        {
            Assert.All(l.Scenes, s => Assert.Equal(-2, s.At[1].Time - s.At[2].Time, 0.03));
            var (best, _) = await c.PickBestAsync(l, null, default);
            Assert.Equal(2, best);
            double bars = (await c.MeasureAsync(l, 1, 2, default)).Score, small = (await c.MeasureAsync(l, 0, 2, default)).Score;
            Assert.True(bars > small, $"bars {bars:0.0}, small {small:0.0}");
            Assert.All(await c.StillsAsync(l, 0, default), f => Assert.True(File.Exists(f)));
        }
        finally { Comparer.Discard(l); }
        Assert.False(Directory.Exists(l.Dir));
    }
}
