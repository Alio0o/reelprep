using System.Globalization;
using ReelPrep.Core.Media;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Compress;

/// <summary>How hard the graphics card works: one encode can't fill it (each frame waits for the ones before), so the
/// film is converted in two or three parts at the same time. The value is the number of parts.</summary>
public enum CompressSpeed { Normal = 1, Fast = 2, Fastest = 3 }

/// <summary>Where a video is divided. <paramref name="Cuts"/> are the exact times of the frames that start the second
/// and later parts, <paramref name="First"/> the time of the very first frame; all on the file's own clock, which
/// begins at <paramref name="Origin"/>.</summary>
public sealed record PartPlan(double Origin, double First, IReadOnlyList<double> Cuts, double FrameTime)
{
    public int Count => Cuts.Count + 1;
    public double StartOf(int part) => part == 0 ? First : Cuts[part - 1];
    public double? EndOf(int part) => part < Cuts.Count ? Cuts[part] : null;
}

/// <summary>Finds the places to divide a video, and checks the result around them.</summary>
public static class Parts
{
    /// <summary>Shorter parts aren't worth the joining.</summary>
    public const double Shortest = 20;

    public static int CountFor(CompressSpeed speed, double duration) => Math.Clamp((int)(duration / Shortest), 1, Math.Clamp((int)speed, 1, 3));

    private static string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>Null when the video can't be divided safely (no clear frame times); it's then converted in one piece.</summary>
    public static async Task<PartPlan?> FindAsync(string ffprobe, CompressPlan plan, int count, CancellationToken ct)
    {
        if (count < 2) return null;
        var path = plan.Info.Path;
        var r = await ProcessRunner.RunAsync(ffprobe, ["-v", "error", "-show_entries", "format=start_time", "-of", "csv=p=0", path], ct: ct);
        if (!r.Ok || Number(r.Output) is not { } origin) return null;
        var head = await PacketsAsync(ffprobe, path, plan.Video.Id, origin, 3, ct);
        if (head.Count < 10) return null;
        double first = head[0].Time, frame = Typical(head);
        if (frame <= 0) return null;
        var cuts = new List<double>();
        for (int i = 1; i < count; i++)
        {
            double wanted = origin + plan.Duration * i / count;
            // The next place where the picture starts afresh: quick to seek to, and a natural cut.
            var near = await PacketsAsync(ffprobe, path, plan.Video.Id, wanted, 30, ct);
            var cut = near.Where(p => p.Key && p.Time >= wanted - 15).Select(p => (double?)p.Time).FirstOrDefault();
            if (cut is not { } at || at <= (cuts.Count > 0 ? cuts[^1] : first) + Shortest / 2 || at >= origin + plan.Duration - Shortest / 4) return null;
            cuts.Add(at);
        }
        return new PartPlan(origin, first, cuts, frame);
    }

    /// <summary>Every frame around each join must be there once, at its own time. Returns what's wrong, or null.</summary>
    public static async Task<string?> CheckJoinsAsync(string ffprobe, CompressPlan plan, PartPlan parts, string made, CancellationToken ct)
    {
        foreach (var cut in parts.Cuts)
        {
            var before = (await PacketsAsync(ffprobe, plan.Info.Path, plan.Video.Id, cut - 1, 2.5, ct)).Select(p => p.Time - parts.Origin).ToList();
            var after = (await PacketsAsync(ffprobe, made, 0, cut - parts.Origin - 1, 2.5, ct)).Select(p => p.Time).ToList();
            if (CompareTimes(before, after, cut - parts.Origin, parts.FrameTime) is { } problem) return problem;
        }
        return null;
    }

    internal static string? CompareTimes(IEnumerable<double> before, IEnumerable<double> after, double cut, double frame)
    {
        // Whole frames either side of the join; the window's edges fall between frames.
        double from = cut - 12.5 * frame, to = cut + 12.5 * frame;
        var a = before.Where(t => t > from && t < to).Order().ToList();
        var b = after.Where(t => t > from && t < to).Order().ToList();
        string at = TimeSpan.FromSeconds(cut).ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture);
        if (a.Count == 0 || a.Count != b.Count) return $"{b.Count} frames instead of {a.Count} around the join at {at}.";
        return a.Zip(b).Any(p => Math.Abs(p.First - p.Second) > Math.Max(0.004, frame / 4)) ? $"a frame is out of step at the join at {at}." : null;
    }

    private static double Typical(List<(double Time, bool Key)> packets)
    {
        var gaps = packets.Zip(packets.Skip(1), (a, b) => b.Time - a.Time).Order().ToList();
        return gaps[gaps.Count / 2];
    }

    private static async Task<List<(double Time, bool Key)>> PacketsAsync(string ffprobe, string path, int stream, double from, double length, CancellationToken ct)
    {
        // It starts reading at the keyframe before "from", and a length ("%+5") would count from there: give the end itself.
        var r = await ProcessRunner.RunAsync(ffprobe, ["-v", "error", "-select_streams", stream.ToString(CultureInfo.InvariantCulture),
            "-read_intervals", $"{N(Math.Max(0, from))}%{N(Math.Max(0, from) + length)}", "-show_entries", "packet=pts_time,flags", "-of", "csv=p=0", path], ct: ct);
        var list = new List<(double, bool)>();
        foreach (var line in r.Output.Split('\n'))
        {
            var f = line.Trim().Split(',');
            if (f.Length >= 2 && Number(f[0]) is { } t) list.Add((t, f[1].StartsWith('K')));
        }
        list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return list;
    }

    private static double? Number(string s) => double.TryParse(s.Trim().TrimEnd(','), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
}
