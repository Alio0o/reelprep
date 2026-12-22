using System.Numerics;

namespace ReelPrep.Core.Compare;

/// <summary>A stretch of a video as tiny grey pictures with their times, to find the same moment in another version.</summary>
public sealed class Fingerprint
{
    public const int Width = 96, Height = 54, Size = Width * Height;

    /// <summary>Each picture with its brightness and contrast taken out, so a differently graded version still matches.</summary>
    private readonly float[] _pixels;
    public IReadOnlyList<double> Times { get; }
    public bool[] Flat { get; }
    public double[] Mean { get; }
    public double[] Contrast { get; }
    public int Count => Times.Count;

    public Fingerprint(ReadOnlySpan<byte> grey, IReadOnlyList<double> times)
    {
        int n = Math.Min(grey.Length / Size, times.Count);
        Times = [.. times.Take(n)];
        _pixels = new float[n * Size];
        Flat = new bool[n];
        Mean = new double[n];
        Contrast = new double[n];
        for (int f = 0; f < n; f++)
        {
            var src = grey.Slice(f * Size, Size);
            double sum = 0, sq = 0;
            foreach (var b in src) { sum += b; sq += b * (double)b; }
            double mean = sum / Size, sd = Math.Sqrt(Math.Max(0, sq / Size - mean * mean));
            Mean[f] = mean;
            Contrast[f] = sd;
            if (sd < 3) { Flat[f] = true; continue; } // black, or one plain colour: it matches anything
            float scale = (float)(1 / (sd * Math.Sqrt(Size)));
            for (int i = 0; i < Size; i++) _pixels[f * Size + i] = (src[i] - (float)mean) * scale;
        }
    }

    /// <summary>How alike two pictures are: 1 is the same.</summary>
    private static double Alike(Fingerprint a, int i, Fingerprint b, int j)
    {
        var x = a._pixels.AsSpan(i * Size, Size);
        var y = b._pixels.AsSpan(j * Size, Size);
        var sum = Vector<float>.Zero;
        int k = 0;
        for (; k <= Size - Vector<float>.Count; k += Vector<float>.Count) sum += new Vector<float>(x[k..]) * new Vector<float>(y[k..]);
        double total = Vector.Sum(sum);
        for (; k < Size; k++) total += x[k] * y[k];
        return total;
    }

    /// <summary>The scene can be recognised: most of it isn't black.</summary>
    public bool Usable(int length) => Count >= length && Flat.Take(length).Count(f => !f) >= length * 3 / 4;

    /// <summary>Where the first <paramref name="length"/> pictures of <paramref name="scene"/> are in <paramref name="other"/>: the first
    /// picture's number and how alike they are. Among equally good places (a still picture), the one nearest <paramref name="expected"/> seconds.</summary>
    public static (int First, double Score)? Find(Fingerprint scene, int length, Fingerprint other, double? expected = null, int step = 1)
    {
        if (scene.Count < length || other.Count < length) return null;
        var scores = new double[other.Count - length + 1];
        Parallel.For(0, scores.Length, at =>
        {
            double sum = 0;
            int n = 0;
            for (int i = 0; i < length; i += step)
            {
                if (scene.Flat[i]) continue;
                sum += Alike(scene, i, other, at + i);
                n++;
            }
            scores[at] = n == 0 ? 0 : sum / n;
        });
        double best = scores.Max();
        int first = Enumerable.Range(0, scores.Length).Where(i => scores[i] >= best - (1 - best) * 0.05 - 1e-6)
            .MinBy(i => expected is { } e ? Math.Abs(other.Times[i] - e) : -scores[i]);
        return (first, best);
    }
}
