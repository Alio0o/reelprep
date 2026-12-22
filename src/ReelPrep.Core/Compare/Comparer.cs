using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Media;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Compare;

/// <summary>Where one scene is in every version: the seek point, and the number of its first picture counted from there.</summary>
public sealed record Scene(IReadOnlyList<(double Seek, double Length, int First, double Time)> At);

/// <summary>One version measured against another: the mean, the worst moments, and each scene.</summary>
public sealed record PairScore(double Mean, double Real, double Low, IReadOnlyList<double> Scenes)
{
    /// <summary>The score that counts: the same as in Compress, unless much of it comes from sharpening.</summary>
    public double Score => Math.Min(Mean, Real + Usual);
    /// <summary>It was sharpened: the picture gained more from it than an ordinary conversion does.</summary>
    public bool Sharpened => Mean - Real > 2 * Usual;
    private const double Usual = 3;
}

/// <summary>The versions, lined up, as clips of the same scenes in the same size.</summary>
public sealed class LinedUp
{
    public required IReadOnlyList<MediaInfo> Infos { get; init; }
    public required IReadOnlyList<Scene> Scenes { get; init; }
    public required int Tried { get; init; }
    public required string Dir { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required IReadOnlyList<string> Notes { get; init; }
    /// <summary>Versions with other colours or brightness than the rest.</summary>
    public required IReadOnlySet<int> OtherColours { get; init; }
    /// <summary>Whether a score between these two says something about quality, not just about colour.</summary>
    public bool IsFair(int version, int against) => version == against || (!OtherColours.Contains(version) && !OtherColours.Contains(against));
    internal ConcurrentDictionary<(int, int), PairScore> Pairs { get; } = [];
    /// <summary>A measurement already made, or null.</summary>
    public PairScore? Known(int version, int against) => Pairs.GetValueOrDefault((version, against));
    public string Clip(int i) => Path.Join(Dir, $"v{i}.mkv");
}

/// <summary>
/// Says which of two to four versions of the same film looks best. Finds the same scenes in each (they may start at a
/// different time, have black bars or another size), and measures them against each other picture by picture (VMAF).
/// Only reads the files.
/// </summary>
public sealed partial class Comparer(ToolSet tools, EncoderInfo encoder)
{
    public delegate void ProgressHandler(string stage, double percent);

    /// <summary>Pictures per scene: two seconds of film.</summary>
    public const int SceneFrames = 48;
    private const double Matches = 0.9;

    private string Ffmpeg => tools.PathOf(ToolId.Ffmpeg);
    private readonly SemaphoreSlim _slots = new(6);

    private static string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
    /// <summary>The graphics card takes longer to get going than a few seconds of 1080p take on the processor.</summary>
    private string[] Card(Track v, double seconds) => encoder.GraphicsCard && (v.Height > 1088 || seconds > 15) ? ["-hwaccel", "cuda"] : [];

    private async Task<ProcessResult> RunAsync(List<string> args, string what, string dir, CancellationToken ct)
    {
        await _slots.WaitAsync(ct);
        try
        {
            var r = await ProcessRunner.RunAsync(Ffmpeg, args, ct: ct, workingDir: dir);
            if (!r.Ok) throw new InvalidOperationException($"Couldn't {what}: {string.Join(" ", r.Errors.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(2))}");
            return r;
        }
        finally { _slots.Release(); }
    }

    // ---------- lining up ----------

    private readonly record struct Area(int X, int Y, int Width, int Height)
    {
        // "exact": otherwise an odd line is rounded to an even one, a pixel off.
        public string Filter => $"crop={Width}:{Height}:{X}:{Y}:exact=1,";
    }

    /// <param name="Area">The picture without its black bars, near enough to recognise a scene.</param>
    private sealed record Source(MediaInfo Info, Track Video, Area Area, bool Interlaced)
    {
        public string Crop => Area.Width == Video.Width && Area.Height == Video.Height ? "" : Area.Filter;
        public double Duration => Video.DurationSeconds > 0 ? Video.DurationSeconds : Info.DurationSeconds;
    }

    [GeneratedRegex(@"crop=(\d+):(\d+):(\d+):(\d+)")] private static partial Regex CropLine();
    [GeneratedRegex(@"pts_time:\s*(-?[\d.]+)")] private static partial Regex PtsTime();

    /// <summary>The picture without its black bars.</summary>
    private async Task<Source> ReadAsync(MediaInfo info, string dir, CancellationToken ct)
    {
        var v = info.Video.FirstOrDefault() ?? throw new ProbeException($"There's no video in {Path.GetFileName(info.Path)}.");
        if (v.Width <= 0 || v.Height <= 0 || info.DurationSeconds <= 0) throw new ProbeException($"The size or length of {Path.GetFileName(info.Path)} can't be read.");
        var found = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            var r = await RunAsync(["-hide_banner", "-nostdin", "-nostats", .. Card(v, 1), "-ss", N(info.DurationSeconds * (0.12 + 0.1 * i)), "-i", info.Path, "-map", $"0:{v.Id}",
                "-frames:v", "8", "-vf", "format=yuv420p,cropdetect=limit=24:round=2:reset=0:skip=0", "-f", "null", "-"], "read " + Path.GetFileName(info.Path), dir, ct);
            var m = CropLine().Matches(r.Errors);
            return m.Count == 0 ? null : m[^1].Groups.Values.Skip(1).Select(g => int.Parse(g.Value, CultureInfo.InvariantCulture)).ToArray();
        }));
        // A dark scene looks cropped, so the widest of them all counts.
        var good = found.OfType<int[]>().Where(c => c[0] > v.Width / 2 && c[1] > v.Height / 3).ToList();
        int x = 0, y = 0, w = v.Width, h = v.Height;
        if (good.Count > 0)
        {
            x = good.Min(c => c[2]); y = good.Min(c => c[3]);
            w = good.Max(c => c[2] + c[0]) - x; h = good.Max(c => c[3] + c[1]) - y;
            if (w > v.Width - 8) (x, w) = (0, v.Width);
            if (h > v.Height - 6) (y, h) = (0, v.Height);
        }
        return new Source(info, v, new Area(x, y, w, h), v.FieldOrder is "tt" or "bb" or "tb" or "bt");
    }

    private async Task<Fingerprint> FingerprintAsync(Source s, double seek, double length, string dir, CancellationToken ct)
    {
        var file = Path.Join(dir, Guid.NewGuid().ToString("N") + ".raw");
        try
        {
            var r = await RunAsync(["-hide_banner", "-nostdin", "-nostats", "-y", .. Card(s.Video, length), "-ss", N(seek), "-t", N(length), "-i", s.Info.Path, "-map", $"0:{s.Video.Id}",
                "-vf", $"{(s.Interlaced ? "bwdif=mode=send_frame," : "")}{s.Crop}scale={Fingerprint.Width}:{Fingerprint.Height}:flags=area,format=gray,showinfo=checksum=0",
                "-fps_mode", "passthrough", "-f", "rawvideo", file], "read " + Path.GetFileName(s.Info.Path), dir, ct);
            var times = PtsTime().Matches(r.Errors).Select(m => seek + double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
            return new Fingerprint(await File.ReadAllBytesAsync(file, ct), times);
        }
        finally { try { File.Delete(file); } catch (IOException) { } }
    }

    public async Task<LinedUp> LineUpAsync(IReadOnlyList<MediaInfo> infos, ProgressHandler? progress, CancellationToken ct, int scenes = 32)
    {
        var dir = Directory.CreateDirectory(Path.Join(Compressor.WorkDir, Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            progress?.Invoke("Looking at the files", 2);
            var sources = await Task.WhenAll(infos.Select(i => ReadAsync(i, dir, ct)));
            // The scenes are picked in the shortest version: a longer one has them all.
            int lead = Enumerable.Range(0, sources.Length).MinBy(i => sources[i].Duration);
            var pieces = CompressArgs.Pieces(sources[lead].Duration, scenes);
            if (pieces.Count == 1) pieces = [.. Enumerable.Range(0, Math.Max(1, (int)(sources[lead].Duration / 4))).Select(i => (i * 4.0 + 0.5, 2.0))];

            progress?.Invoke("Finding the same scenes", 8);
            var prints = await Task.WhenAll(pieces.Select(p => FingerprintAsync(sources[lead], p.Start, 3.5, dir, ct)));
            var usable = Enumerable.Range(0, pieces.Count).Where(i => prints[i].Usable(SceneFrames)).ToList();
            var places = new (double Seek, double Length, int First, double Time, double Bright, double Contrast)?[sources.Length][];
            int finished = 0;
            await Task.WhenAll(Enumerable.Range(0, sources.Length).Select(async i =>
            {
                places[i] = i == lead
                    ? [.. pieces.Select((p, n) => usable.Contains(n) ? ((double, double, int, double, double, double)?)(p.Start, 3.5, 0, prints[n].Times[0], 0, 1) : null)]
                    : await FindAsync(sources[lead], sources[i], pieces, prints, usable, dir, ct);
                progress?.Invoke("Finding the same scenes", 8 + 27.0 * Interlocked.Increment(ref finished) / sources.Length);
            }));

            var both = usable.Where(n => places.All(p => p[n] != null)).ToList();
            if (both.Count < Math.Max(1, Math.Min(6, usable.Count / 4)))
            {
                int worst = Enumerable.Range(0, sources.Length).Where(i => i != lead).MinBy(i => places[i].Count(p => p != null));
                throw new InvalidOperationException($"The same scenes weren't found in {Path.GetFileName(sources[lead].Info.Path)} and {Path.GetFileName(sources[worst].Info.Path)}. " +
                    "They may be different films or cuts, or run at a different number of pictures per second.");
            }

            var notes = new List<string>();
            var colours = new HashSet<int>();
            if (both.Count < usable.Count * 0.75) notes.Add($"Only {both.Count} of {usable.Count} scenes were found in every version, so they may be different cuts. The scores are for the scenes they share.");
            for (int i = 0; i < sources.Length; i++)
            {
                if (i == lead) continue;
                double bright = both.Select(n => Math.Abs(places[i][n]!.Value.Bright)).Order().ElementAt(both.Count / 2);
                double contrast = both.Select(n => places[i][n]!.Value.Contrast).Order().ElementAt(both.Count / 2);
                if (bright <= 6 && contrast is >= 0.88 and <= 1.14) continue;
                colours.Add(i);
                notes.Add($"{Path.GetFileName(sources[i].Info.Path)} and {Path.GetFileName(sources[lead].Info.Path)} have different colours or brightness (another release, or HDR). That lowers a score without looking worse: trust the side-by-side view more than the numbers.");
            }

            progress?.Invoke("Laying the pictures over each other", 35);
            var fits = await Task.WhenAll(Enumerable.Range(0, sources.Length).Select(i => i == lead ? Task.FromResult<(AxisFit X, AxisFit Y)?>((new(1, 0), new(1, 0)))
                : OverlayAsync(sources[lead], sources[i], both.Select(n => (places[lead][n]!.Value, places[i][n]!.Value)).ToList(), dir, ct)));
            var areas = Shared(sources, lead, fits, notes);

            // As it would fill a 1080p screen: smaller versions are enlarged, 4K is made smaller.
            var big = areas.MaxBy(s => (long)s.Width * s.Height)!;
            double scale = Math.Min(1, Math.Min(1920.0 / big.Width, 1080.0 / big.Height));
            int width = (int)Math.Round(big.Width * scale / 2) * 2, height = (int)Math.Round(big.Height * scale / 2) * 2;
            var lined = new LinedUp
            {
                Infos = infos, Dir = dir, Width = width, Height = height, Tried = usable.Count, Notes = notes, OtherColours = colours,
                Scenes = [.. both.Select(n => new Scene([.. places.Select(p => (p[n]!.Value.Seek, p[n]!.Value.Length, p[n]!.Value.First, p[n]!.Value.Time))]))],
            };
            progress?.Invoke("Taking the scenes", 40);
            await Task.WhenAll(sources.Select((s, i) => RunAsync(Extract(lined, s, areas[i], i), "take the scenes from " + Path.GetFileName(s.Info.Path), dir, ct)));
            return lined;
        }
        catch { Discard(dir); throw; }
    }

    private async Task<(double, double, int, double, double, double)?[]> FindAsync(Source a, Source b, IReadOnlyList<(double Start, double Length)> pieces, Fingerprint[] prints, List<int> usable, string dir, CancellationToken ct)
    {
        // PAL versions of films run 4 % faster: the same pictures, closer together.
        double ratio = b.Duration / a.Duration;
        double speed = Math.Abs(ratio - 25 / 23.976) < 0.004 ? 25 / 23.976 : Math.Abs(ratio - 23.976 / 25) < 0.004 ? 23.976 / 25 : 1;
        double extra = speed == 1 ? Math.Min(600, b.Duration - a.Duration) : 0;

        // A few scenes are looked for far and wide; they tell where to expect the others.
        var anchors = new ConcurrentDictionary<int, double>();
        var tries = usable.Count <= 5 ? usable : [.. Enumerable.Range(0, 5).Select(i => usable[(int)((i + 0.5) * usable.Count / 5)])];
        await Task.WhenAll(tries.Select(async n =>
        {
            // Most versions start within a few seconds of each other, so nearby first.
            double start = pieces[n].Start * speed;
            foreach (var (from, to) in new[] { (start - 10, start + 13), (start - 45 + Math.Min(0, extra), start + 48 + Math.Max(0, extra)) })
            {
                double seek = Math.Max(0, from);
                if (seek >= b.Duration) continue;
                var wide = await FingerprintAsync(b, seek, Math.Min(b.Duration, to) - seek, dir, ct);
                if (Fingerprint.Find(prints[n], SceneFrames, wide, step: 4) is not { } f || f.Score < Matches) continue;
                anchors[n] = wide.Times[f.First] - prints[n].Times[0];
                return;
            }
        }));

        var result = new (double, double, int, double, double, double)?[pieces.Count];
        if (anchors.IsEmpty) return result;
        await Task.WhenAll(usable.Select(async n =>
        {
            foreach (var shift in Shifts(anchors, n, pieces).Take(3))
            {
                double expected = prints[n].Times[0] + shift, seek = Math.Max(0, expected - 1.5);
                var near = await FingerprintAsync(b, seek, 5.5, dir, ct);
                if (Fingerprint.Find(prints[n], SceneFrames, near, expected) is not { } f || f.Score < Matches) continue;
                double bright = Enumerable.Range(0, SceneFrames).Average(i => near.Mean[f.First + i] - prints[n].Mean[i]);
                double contrast = Enumerable.Range(0, SceneFrames).Average(i => near.Contrast[f.First + i]) / Math.Max(1, prints[n].Contrast.Take(SceneFrames).Average());
                result[n] = (seek, 5.5, f.First, near.Times[f.First], bright, contrast);
                return;
            }
        }));
        return result;
    }

    /// <summary>Where a scene may be, likeliest first: between its two neighbours' shifts, then each of them.</summary>
    internal static List<double> Shifts(IReadOnlyDictionary<int, double> anchors, int n, IReadOnlyList<(double Start, double Length)> pieces)
    {
        var before = anchors.Where(a => a.Key <= n).OrderByDescending(a => a.Key).Select(a => ((int, double)?)(a.Key, a.Value)).FirstOrDefault();
        var after = anchors.Where(a => a.Key >= n).OrderBy(a => a.Key).Select(a => ((int, double)?)(a.Key, a.Value)).FirstOrDefault();
        var list = new List<double>();
        if (before is { } p && after is { } q)
        {
            double span = pieces[q.Item1].Start - pieces[p.Item1].Start;
            list.Add(span <= 0 ? p.Item2 : p.Item2 + (q.Item2 - p.Item2) * (pieces[n].Start - pieces[p.Item1].Start) / span);
        }
        if (before is { } b) list.Add(b.Item2);
        if (after is { } c) list.Add(c.Item2);
        return [.. list.Select(s => Math.Round(s, 3)).Distinct()];
    }

    /// <summary>How <paramref name="b"/>'s picture lies over <paramref name="a"/>'s, from one picture of up to eight scenes. Null when it can't be told.</summary>
    private async Task<(AxisFit X, AxisFit Y)?> OverlayAsync(Source a, Source b, IReadOnlyList<((double Seek, double Length, int First, double, double, double) A, (double Seek, double Length, int First, double, double, double) B)> scenes, string dir, CancellationToken ct)
    {
        double scale = Math.Min(1, 1920.0 / a.Area.Width);
        int w = (int)(a.Area.Width * scale), h = (int)(a.Area.Height * scale);
        async Task<byte[]> Grey(Source s, double seek, double length, int frame)
        {
            var file = Path.Join(dir, Guid.NewGuid().ToString("N") + ".raw");
            await RunAsync(["-hide_banner", "-nostdin", "-y", "-v", "error", .. Card(s.Video, length), "-ss", N(seek), "-t", N(length), "-i", s.Info.Path, "-map", $"0:{s.Video.Id}",
                "-vf", $"{(s.Interlaced ? "bwdif=mode=send_frame," : "")}trim=start_frame={frame},{s.Crop}scale={w}:{h}:flags=bicubic,format=gray", "-frames:v", "1", "-fps_mode", "passthrough", "-f", "rawvideo", file],
                "read " + Path.GetFileName(s.Info.Path), dir, ct);
            var bytes = await File.ReadAllBytesAsync(file, ct);
            File.Delete(file);
            return bytes;
        }
        int step = Math.Max(1, scenes.Count / 8);
        var all = await Task.WhenAll(scenes.Where((_, i) => i % step == 0).Take(8).Select(async s =>
        {
            var (x, y) = (Grey(a, s.A.Seek, s.A.Length, s.A.First + SceneFrames / 2), Grey(b, s.B.Seek, s.B.Length, s.B.First + SceneFrames / 2));
            await Task.WhenAll(x, y);
            return x.Result.Length < w * h || y.Result.Length < w * h ? [] : Overlay.FindPatches(x.Result, y.Result, w, h);
        }));
        var found = all.SelectMany(f => f).ToList();
        // In each file's own pixels.
        static double Own(double v, int start, int size, int of) => start + v * size / of;
        var fx = Overlay.Fit([.. found.Where(m => m.GoodX).Select(m => (Own(m.X, a.Area.X, a.Area.Width, w), Own(m.X + m.Dx, b.Area.X, b.Area.Width, w)))]);
        var fy = Overlay.Fit([.. found.Where(m => m.GoodY).Select(m => (Own(m.Y, a.Area.Y, a.Area.Height, h), Own(m.Y + m.Dy, b.Area.Y, b.Area.Height, h)))]);
        return fx == null || fy == null ? null : (fx, fy);
    }

    /// <summary>The part of the picture every version shows, in each version's own pixels.</summary>
    private static Area[] Shared(Source[] sources, int lead, (AxisFit X, AxisFit Y)?[] fits, List<string> notes)
    {
        var a = sources[lead].Area;
        for (int i = 0; i < sources.Length; i++)
        {
            if (fits[i] != null) continue;
            notes.Add($"The picture of {Path.GetFileName(sources[i].Info.Path)} couldn't be laid exactly over {Path.GetFileName(sources[lead].Info.Path)}, so its score can be too low: trust the side-by-side view more.");
            var b = sources[i].Area;
            double sx = b.Width / (double)a.Width, sy = b.Height / (double)a.Height;
            fits[i] = (new(sx, b.X - sx * a.X), new(sy, b.Y - sy * a.Y));
        }
        double left = a.X, top = a.Y, right = a.X + a.Width, bottom = a.Y + a.Height;
        for (int i = 0; i < sources.Length; i++)
        {
            var (b, (x, y)) = (sources[i].Area, fits[i]!.Value);
            (left, right) = (Math.Max(left, x.Back(b.X)), Math.Min(right, x.Back(b.X + b.Width)));
            (top, bottom) = (Math.Max(top, y.Back(b.Y)), Math.Min(bottom, y.Back(b.Y + b.Height)));
        }
        int l = (int)Math.Ceiling(left - 0.01), t = (int)Math.Ceiling(top - 0.01);
        int w = (int)Math.Floor(right - l + 0.01) / 2 * 2, h = (int)Math.Floor(bottom - t + 0.01) / 2 * 2;
        if (w < 64 || h < 64) throw new InvalidOperationException("The versions don't show the same part of the picture.");
        return [.. sources.Select((s, i) =>
        {
            var (x, y) = fits[i]!.Value;
            int bx = Math.Max(0, (int)Math.Round(x.Map(l))), by = Math.Max(0, (int)Math.Round(y.Map(t)));
            return new Area(bx, by, Math.Min(s.Video.Width - bx, (int)Math.Round(w * x.Scale)), Math.Min(s.Video.Height - by, (int)Math.Round(h * y.Scale)));
        })];
    }

    private List<string> Extract(LinedUp l, Source s, Area area, int index)
    {
        var a = new List<string> { "-hide_banner", "-nostdin", "-y", "-v", "error" };
        foreach (var scene in l.Scenes) a.AddRange([.. Card(s.Video, 1), "-ss", N(scene.At[index].Seek), "-t", N(scene.At[index].Length), "-i", s.Info.Path]);
        bool scales = area.Width != l.Width || area.Height != l.Height;
        var filters = area.Filter + CompressArgs.Filters(s.Video, false, l.Width, l.Height, scales, encoder);
        // Joined first, then converted once: HDR runs on the graphics card, which can't start one converter per scene.
        var single = s.Interlaced ? "bwdif=mode=send_frame," : "";
        var graph = string.Concat(l.Scenes.Select((scene, i) =>
                        $"[{i}:{s.Video.Id}]trim=start_frame={scene.At[index].First}:end_frame={scene.At[index].First + SceneFrames},{single}setsar=1,settb=AVTB,setpts=N/24/TB[v{i}];"))
                    + string.Concat(l.Scenes.Select((_, i) => $"[v{i}]")) + $"concat=n={l.Scenes.Count}:v=1:a=0,{filters}[v]";
        a.AddRange(["-filter_complex", graph, "-map", "[v]", "-fps_mode", "passthrough", "-c:v", "ffv1", "-level", "3", "-slices", "16", "-g", "1", "-f", "matroska", l.Clip(index)]);
        return a;
    }

    // ---------- measuring ----------

    /// <summary><paramref name="version"/> measured against <paramref name="against"/>, kept for the next time it's asked.</summary>
    public async Task<PairScore> MeasureAsync(LinedUp l, int version, int against, CancellationToken ct)
    {
        if (l.Pairs.TryGetValue((version, against), out var known)) return known;
        var log = $"s{version}-{against}.json";
        await RunAsync(CompressArgs.Measure(l.Clip(version), l.Clip(against), log, real: true), "compare the versions", l.Dir, ct);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Join(l.Dir, log), ct));
        var frames = doc.RootElement.GetProperty("frames").EnumerateArray().Select(f => f.GetProperty("metrics")).ToList();
        var v = frames.Select(m => m.GetProperty("vmaf").GetDouble()).ToList();
        var real = frames.Select(m => m.GetProperty("neg").GetDouble()).ToList();
        if (v.Count == 0) throw new InvalidOperationException("The scenes couldn't be compared.");
        return l.Pairs[(version, against)] = new PairScore(v.Average(), real.Average(), v.Order().ElementAt(v.Count / 20), [.. v.Chunk(SceneFrames).Select(c => c.Average())]);
    }

    /// <summary>How much fine detail each version has, against the first.</summary>
    public async Task<double[]> DetailAsync(LinedUp l, CancellationToken ct)
    {
        var spectra = await Task.WhenAll(Enumerable.Range(0, l.Infos.Count).Select(async i =>
        {
            var file = $"d{i}.raw";
            await RunAsync(["-hide_banner", "-nostdin", "-y", "-v", "error", "-i", l.Clip(i), "-vf", $"select=eq(mod(n\\,{SceneFrames})\\,{SceneFrames / 2}),format=gray",
                "-fps_mode", "passthrough", "-f", "rawvideo", file], "look at the detail", l.Dir, ct);
            var bytes = await File.ReadAllBytesAsync(Path.Join(l.Dir, file), ct);
            int size = l.Width * l.Height;
            return (IReadOnlyList<double[]>)[.. Enumerable.Range(0, bytes.Length / size).Select(f => Detail.Spectrum(bytes.AsSpan(f * size, size), l.Width, l.Height))];
        }));
        return Detail.Compare(spectra);
    }

    /// <summary>Works out which version is best, by the fine detail it kept. When two are level, the one that measures
    /// better against the other: what lost detail scores low against what kept it, less so the other way round.</summary>
    public async Task<(int Best, bool TooClose)> PickBestAsync(LinedUp l, ProgressHandler? progress, CancellationToken ct)
    {
        progress?.Invoke("Looking for the most detail", 55);
        var (best, second, lead) = Ranking.MostDetail(await DetailAsync(l, ct));
        if (lead >= Ranking.TooClose) return (best, false);
        progress?.Invoke("Measuring the picture", 60);
        double a = (await MeasureAsync(l, best, second, ct)).Real, b = (await MeasureAsync(l, second, best, ct)).Real;
        return (a >= b ? best : second, true);
    }

    // ---------- pictures to look at ----------

    /// <summary>The middle picture of a scene, from every version.</summary>
    public async Task<IReadOnlyList<string>> StillsAsync(LinedUp l, int scene, CancellationToken ct)
    {
        var files = Enumerable.Range(0, l.Infos.Count).Select(i => Path.Join(l.Dir, $"p{scene}-{i}.png")).ToList();
        await Task.WhenAll(files.Select((png, i) => File.Exists(png) ? Task.CompletedTask : RunAsync(["-hide_banner", "-nostdin", "-y", "-v", "error",
            "-ss", N((scene * SceneFrames + SceneFrames / 2 - 0.5) / 24), "-i", l.Clip(i), "-frames:v", "1", "-vf", "scale=in_color_matrix=bt709:out_range=pc,format=rgb24", "-update", "1", png], "take a picture", l.Dir, ct)));
        return files;
    }

    public static void Discard(LinedUp l) => Discard(l.Dir);

    private static void Discard(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
