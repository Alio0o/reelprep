using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using ReelPrep.Core.Media;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Compress;

/// <summary>
/// Does what a viewer does: jumps to places all over the new file, looks at the picture and listens to the sound that come,
/// and compares them with the same moment of the original. It works from the finished file alone, not from how it was made.
/// </summary>
public static partial class JumpTest
{
    private const int W = 64, H = 36, Rate = 2000;

    /// <summary>Null when every jump gave the right picture and sound, otherwise what went wrong.
    /// <paramref name="audio"/>: the original's sound track that became the new file's first one, or null.</summary>
    public static async Task<string?> RunAsync(ToolSet tools, string original, Track video, int? audio, string made, double duration, double farthest, CancellationToken ct, int jumps = 24)
    {
        if (duration < 4) return null;
        var ffmpeg = tools.PathOf(ToolId.Ffmpeg);
        // Uneven steps, so that they can't all fall on jump points by chance.
        var places = Enumerable.Range(0, jumps).Select(i => duration * (0.01 + 0.97 * (i + 0.37 * (i % 3)) / jumps)).ToList();
        var problems = new string?[jumps];
        var shifts = new int?[jumps];
        await Parallel.ForAsync(0, jumps, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (i, token) =>
        {
            var (picture, landed) = await JumpAsync(ffmpeg, made, places[i], token);
            if (picture == null || landed is not { } at) { problems[i] = $"a jump to {At(places[i])} shows no picture."; return; }
            if (at > places[i] + 0.5 || places[i] - at > farthest) { problems[i] = $"a jump to {At(places[i])} ends up at {At(at)}."; return; }
            var there = await PicturesAsync(ffmpeg, original, video, at, token);
            // An even picture (black, a fade) looks like any other; an original that can't be read there says nothing.
            if (there.Count > 0 && there.Max(Contrast) > 4 && !there.Any(p => Same(p, picture, video.IsHdr)))
            { problems[i] = $"a jump to {At(places[i])} shows another picture than the original."; return; }
            if (audio is { } a) shifts[i] = Shift(await SoundAsync(ffmpeg, original, $"0:{a}", places[i], token), await SoundAsync(ffmpeg, made, "0:a:0", places[i], token));
        });
        if (problems.FirstOrDefault(p => p != null) is { } wrong) return wrong;
        // One place alone can mislead (music that repeats itself); sound that is really off is off in several.
        var off = shifts.Select((s, i) => (s, i)).Where(x => x.s is { } v && Math.Abs(v) > Rate * 0.08).ToList();
        return off.Count >= 2 && off.Count * 5 >= shifts.Count(s => s != null) ? $"after a jump to {At(places[off[0].i])} the sound is {Math.Abs(off[0].s!.Value) * 1000 / Rate} ms off." : null;
    }

    private static string At(double s) => TimeSpan.FromSeconds(Math.Max(0, s)).ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture);
    private static string N(double v) => Math.Max(0, v).ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>As a player jumps: through the file's own index, to the jump point before the wanted time.</summary>
    private static async Task<(byte[]? Picture, double? Landed)> JumpAsync(string ffmpeg, string file, double at, CancellationToken ct)
    {
        var (data, log) = await ReadAsync(ffmpeg, ["-hide_banner", "-nostdin", "-v", "info", "-noaccurate_seek", "-ss", N(at), "-i", file, "-map", "0:v:0", "-an", "-sn",
            "-vf", $"showinfo=checksum=0,setpts=PTS-STARTPTS,scale={W}:{H}:flags=area,format=gray", "-frames:v", "1", "-f", "rawvideo", "-"], ct);
        // ffmpeg counts from the wanted time, so a picture before it has a negative time (and is thrown away unless the clock is set back to 0).
        var m = ShownAt().Match(log);
        double? landed = m.Success ? at + double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        return (data.Length >= W * H ? data[..(W * H)] : null, landed);
    }

    private static async Task<List<byte[]>> PicturesAsync(string ffmpeg, string file, Track video, double at, CancellationToken ct)
    {
        var deinterlace = video.FieldOrder is "tt" or "bb" or "tb" or "bt" ? "bwdif=mode=send_frame," : "";
        var (data, _) = await ReadAsync(ffmpeg, ["-hide_banner", "-nostdin", "-v", "error", "-ss", N(at - 0.15), "-t", "0.35", "-i", file, "-map", $"0:{video.Id}", "-an", "-sn",
            "-vf", $"{deinterlace}scale={W}:{H}:flags=area,format=gray", "-fps_mode", "passthrough", "-f", "rawvideo", "-"], ct);
        return [.. data.Chunk(W * H).Where(c => c.Length == W * H)];
    }

    private static async Task<short[]> SoundAsync(string ffmpeg, string file, string track, double at, CancellationToken ct)
    {
        var (data, _) = await ReadAsync(ffmpeg, ["-hide_banner", "-nostdin", "-v", "error", "-ss", N(at), "-t", "3", "-i", file, "-map", track, "-vn", "-sn",
            "-ac", "1", "-ar", $"{Rate}", "-f", "s16le", "-"], ct);
        var s = new short[data.Length / 2];
        Buffer.BlockCopy(data, 0, s, 0, s.Length * 2);
        return s;
    }

    internal static double Contrast(byte[] p)
    {
        double mean = p.Average(b => (double)b);
        return Math.Sqrt(p.Average(b => (b - mean) * (b - mean)));
    }

    /// <summary>Whether two pictures show the same thing. Even ones (black just before a scene starts) have nothing in them to
    /// line up, so for those it goes by their brightness.</summary>
    internal static bool Same(byte[] original, byte[] made, bool hdr) =>
        Contrast(original) <= 4 && Contrast(made) <= 4
            ? Math.Abs(original.Average(b => (double)b) - made.Average(b => (double)b)) < (hdr ? 40 : 12)
            : Alike(original, made) >= (hdr ? 0.7 : 0.85);

    /// <summary>1 for the same picture, whatever its brightness; about 0 for unrelated ones.</summary>
    internal static double Alike(byte[] a, byte[] b)
    {
        double ma = a.Average(x => (double)x), mb = b.Average(x => (double)x), ab = 0, aa = 0, bb = 0;
        for (int i = 0; i < a.Length; i++) { double x = a[i] - ma, y = b[i] - mb; ab += x * y; aa += x * x; bb += y * y; }
        return ab / Math.Sqrt(aa * bb + 1e-9);
    }

    /// <summary>How many samples <paramref name="b"/> comes after <paramref name="a"/>. Null when it's silent or the two are too different to say.</summary>
    internal static int? Shift(short[] a, short[] b)
    {
        const int Most = Rate / 2;
        int n = Math.Min(a.Length, b.Length) - 2 * Most;
        if (n < Rate || a.Average(x => Math.Abs((double)x)) < 60) return null;
        double best = 0, unmoved = 0, aa = 0;
        int at = 0;
        for (int i = 0; i < n; i++) aa += (double)a[i + Most] * a[i + Most];
        for (int lag = -Most; lag <= Most; lag++)
        {
            double ab = 0, bb = 0;
            for (int i = 0; i < n; i++) { double y = b[i + Most + lag]; ab += a[i + Most] * y; bb += y * y; }
            double like = Math.Abs(ab) / Math.Sqrt(aa * bb + 1);
            if (Math.Abs(lag) <= Rate / 50) unmoved = Math.Max(unmoved, like);
            if (like > best) (best, at) = (like, lag);
        }
        return best < 0.6 ? null : unmoved > best * 0.9 ? 0 : at;
    }

    private static async Task<(byte[] Data, string Log)> ReadAsync(string exe, IEnumerable<string> args, CancellationToken ct)
    {
        using var p = new Process { StartInfo = new(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
        p.Start();
        try
        {
            using var data = new MemoryStream();
            var log = p.StandardError.ReadToEndAsync(ct);
            await p.StandardOutput.BaseStream.CopyToAsync(data, ct);
            await p.WaitForExitAsync(ct);
            return (data.ToArray(), await log);
        }
        catch { try { p.Kill(true); } catch (InvalidOperationException) { } throw; }
    }

    [GeneratedRegex(@"pts_time:(-?[\d.]+)")]
    private static partial Regex ShownAt();
}
