namespace ReelPrep.Core.Compare;

/// <summary>
/// How much fine detail a picture really has. Quality scores are fooled by sharpening; this isn't: a picture that was
/// blown up or squeezed hard has little left at the finest sizes, whatever was done to it afterwards.
/// </summary>
public static class Detail
{
    /// <summary>The finest twelfths that count: below them all versions look alike, above them there's mostly noise.</summary>
    private const int Bands = 12, From = 5, To = 10;

    /// <summary>The strength of each band (coarse to fine) in one grey picture, in decibels.</summary>
    public static double[] Spectrum(ReadOnlySpan<byte> grey, int width, int height)
    {
        int n = 256;
        while (n * 2 <= width && n < 1024) n *= 2;
        var sum = new double[n / 2];
        var window = new double[n];
        for (int i = 0; i < n; i++) window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n);
        double[] re = new double[n], im = new double[n];
        for (int y = 0; y < height; y += 2)
            foreach (int x0 in (int[])[0, width - n])
            {
                var row = grey.Slice(y * width + x0, n);
                double mean = 0;
                foreach (var v in row) mean += v;
                mean /= n;
                for (int i = 0; i < n; i++) { re[i] = (row[i] - mean) * window[i]; im[i] = 0; }
                Fft(re, im);
                for (int i = 0; i < n / 2; i++) sum[i] += re[i] * re[i] + im[i] * im[i];
            }
        var bands = new double[Bands];
        for (int b = 0; b < Bands; b++)
        {
            int a = b * (n / 2) / Bands, e = (b + 1) * (n / 2) / Bands;
            double p = 0;
            for (int i = a; i < e; i++) p += sum[i];
            bands[b] = 10 * Math.Log10(p / (e - a) + 1e-6);
        }
        return bands;
    }

    /// <summary>Each version's fine detail against the first one's, in decibels: the usual difference over the scenes.</summary>
    /// <param name="spectra">[version][scene]</param>
    public static double[] Compare(IReadOnlyList<IReadOnlyList<double[]>> spectra) => [.. spectra.Select(v =>
        Enumerable.Range(From, To - From + 1).Average(b =>
        {
            var d = Enumerable.Range(0, v.Count).Select(s => v[s][b] - spectra[0][s][b]).Order().ToList();
            return (d[(d.Count - 1) / 2] + d[d.Count / 2]) / 2;
        }))];

    private static void Fft(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double angle = -2 * Math.PI / len, wr = Math.Cos(angle), wi = Math.Sin(angle);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = i; k < i + len / 2; k++)
                {
                    int m = k + len / 2;
                    double tr = re[m] * cr - im[m] * ci, ti = re[m] * ci + im[m] * cr;
                    re[m] = re[k] - tr; im[m] = im[k] - ti;
                    re[k] += tr; im[k] += ti;
                    (cr, ci) = (cr * wr - ci * wi, cr * wi + ci * wr);
                }
            }
        }
    }
}
