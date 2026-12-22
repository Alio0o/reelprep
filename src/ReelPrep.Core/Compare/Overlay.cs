namespace ReelPrep.Core.Compare;

/// <summary>Where one direction of a picture falls in another version: position there = Scale × position here + Offset, in pixels.</summary>
public sealed record AxisFit(double Scale, double Offset)
{
    public double Map(double v) => Scale * v + Offset;
    public double Back(double v) => (v - Offset) / Scale;
}

/// <summary>
/// Lays two versions of the same picture exactly over each other. Black bars can't be trusted for it: they're often
/// trimmed a few lines differently, and a picture a few pixels off scores as if it were a bad copy. So small textured
/// patches are looked up in the other version, and a line through where they are gives the size and place. Pure.
/// </summary>
public static class Overlay
{
    private const int Patch = 64, Reach = 16;

    public readonly record struct Match(double X, double Y, double Dx, double Dy, bool GoodX, bool GoodY);

    /// <summary>Patches of <paramref name="a"/> found in <paramref name="b"/>, both grey and <paramref name="w"/>×<paramref name="h"/>.</summary>
    public static List<Match> FindPatches(byte[] a, byte[] b, int w, int h)
    {
        var spots = new List<(int X, int Y)>();
        for (int y = Reach; y + Patch + Reach <= h; y += Math.Max(Patch, (h - Patch - 2 * Reach) / 7))
            for (int x = Reach; x + Patch + Reach <= w; x += Math.Max(Patch, (w - Patch - 2 * Reach) / 12)) spots.Add((x, y));
        var found = new Match?[spots.Count];
        const int side = 2 * Reach + 1;
        Parallel.For(0, spots.Count, n =>
        {
            var (px, py) = spots[n];
            // Every second pixel each way is plenty.
            Span<float> t = stackalloc float[Patch * Patch / 4];
            double sum = 0, sq = 0;
            int k = 0;
            for (int y = 0; y < Patch; y += 2) for (int x = 0; x < Patch; x += 2) { float v = a[(py + y) * w + px + x]; t[k++] = v; sum += v; sq += v * v; }
            double mean = sum / k, power = sq - sum * mean;
            if (power < k * 36) return; // too plain
            var scores = new double[side * side];
            for (int dy = -Reach; dy <= Reach; dy++)
                for (int dx = -Reach; dx <= Reach; dx++)
                {
                    double s = 0, s2 = 0, st = 0;
                    k = 0;
                    for (int y = 0; y < Patch; y += 2)
                    {
                        int row = (py + y + dy) * w + px + dx;
                        for (int x = 0; x < Patch; x += 2) { double v = b[row + x]; s += v; s2 += v * v; st += v * t[k++]; }
                    }
                    double p2 = s2 - s * s / k;
                    scores[(dy + Reach) * side + dx + Reach] = p2 < 1 ? 0 : (st - s * mean) / Math.Sqrt(power * p2);
                }
            int best = Array.IndexOf(scores, scores.Max());
            int bx = best % side, by = best / side;
            if (scores[best] < 0.9 || bx is < 3 or > side - 4 || by is < 3 or > side - 4) return;
            // An edge running along a direction says nothing about the place in that direction.
            bool Sharp(int step) => scores[best] - Math.Max(scores[best - 3 * step], scores[best + 3 * step]) > 0.02;
            double Between(int step)
            {
                double l = scores[best - step], c = scores[best], r = scores[best + step], d = l - 2 * c + r;
                return d >= 0 ? 0 : Math.Clamp(0.5 * (l - r) / d, -0.5, 0.5);
            }
            found[n] = new Match(px + Patch / 2.0, py + Patch / 2.0, bx - Reach + Between(1), by - Reach + Between(side), Sharp(1), Sharp(side));
        });
        return [.. found.Where(f => f != null).Select(f => f!.Value)];
    }

    /// <summary>The line through the pairs, leaving out the ones that don't fit. Null when there are too few to be sure.</summary>
    public static AxisFit? Fit(IReadOnlyList<(double Here, double There)> pairs)
    {
        const int fewest = 10;
        if (pairs.Count < fewest) return null;
        // The usual case first: the same size, only moved.
        double move = Median(pairs.Select(p => p.There - p.Here));
        if (pairs.Count(p => Math.Abs(p.There - p.Here - move) < 0.6) >= pairs.Count * 0.7) return new AxisFit(1, Math.Round(move));

        var use = pairs.ToList();
        AxisFit fit = new(1, 0);
        foreach (var limit in new[] { 4.0, 2.0, 1.0 })
        {
            fit = Line(use);
            use = [.. pairs.Where(p => Math.Abs(fit.Map(p.Here) - p.There) < limit * Math.Max(1, fit.Scale))];
            if (use.Count < fewest) return null;
        }
        fit = Line(use);
        return use.Count >= pairs.Count * 0.5 ? fit : null;
    }

    private static AxisFit Line(List<(double Here, double There)> p)
    {
        double mx = p.Average(v => v.Here), my = p.Average(v => v.There);
        double xx = p.Sum(v => (v.Here - mx) * (v.Here - mx)), xy = p.Sum(v => (v.Here - mx) * (v.There - my));
        double s = xx < 1 ? 1 : xy / xx;
        return new AxisFit(s, my - s * mx);
    }

    private static double Median(IEnumerable<double> values) { var v = values.Order().ToList(); return v[v.Count / 2]; }
}
