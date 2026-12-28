using System.Globalization;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Compress;

/// <summary>
/// The order of sound and picture inside an MKV. They must lie side by side: when the sound was written far ahead, playing
/// from the start works, but a player that jumps there shows the picture racing to catch up with the sound.
/// </summary>
public static class Layout
{
    /// <summary>Seconds that sound and picture may lie apart; normal files stay near one.</summary>
    public const double TooFar = 4;

    /// <summary>
    /// The last check of an MKV ffmpeg wrote, whatever step it came from: measured, and put in order when needed.
    /// Null when it's fine (now), otherwise why not.
    /// </summary>
    public static async Task<string?> EnsureAsync(ToolSet tools, string file, CancellationToken ct)
    {
        if (!IsMkv(file) || !tools.Has(ToolId.Ffprobe)) return null;
        if (await ApartAsync(tools, file, ct) < TooFar) return null;
        if (!tools.Has(ToolId.Mkvmerge)) return "sound and picture lie too far apart in it, and putting them in order needs MKVToolNix.";
        var ordered = Path.Join(Path.GetDirectoryName(file), "ordered-" + Path.GetFileName(file));
        try
        {
            if (await RewriteAsync(tools, file, ordered, ct) is { } problem) return problem;
            File.Move(ordered, file, true);
            return null;
        }
        finally { if (File.Exists(ordered)) File.Delete(ordered); }
    }

    /// <summary>By its first bytes: an unfinished file's name doesn't end in .mkv.</summary>
    private static bool IsMkv(string file)
    {
        using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Span<byte> b = stackalloc byte[4];
        return f.ReadAtLeast(b, 4, false) == 4 && b.SequenceEqual((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3]);
    }

    /// <summary>The most seconds that sound and picture lie apart anywhere in the file. Reads all of it.</summary>
    public static async Task<double> ApartAsync(ToolSet tools, string file, CancellationToken ct)
    {
        var ffprobe = tools.PathOf(ToolId.Ffprobe);
        string? video = null;
        var sound = new Dictionary<string, double>();
        var s = await ProcessRunner.RunAsync(ffprobe, ["-v", "error", "-show_entries", "stream=index,codec_type:stream_disposition=attached_pic", "-of", "csv=p=0", file], ct: ct);
        foreach (var f in s.Output.Split('\n').Select(l => l.Trim().Split(',')).Where(f => f.Length >= 3))
        {
            if (f[1] == "video" && f[2] != "1") video ??= f[0];
            if (f[1] == "audio") sound[f[0]] = double.NaN;
        }
        if (video == null || sound.Count == 0) return 0;
        double picture = double.NaN, most = 0;
        await ProcessRunner.RunAsync(ffprobe, ["-v", "error", "-show_entries", "packet=stream_index,pts_time", "-of", "csv=p=0", file], line =>
        {
            var f = line.Split(',');
            if (f.Length < 2 || !double.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var t)) return;
            // Counted when the one behind turns up: sound that simply goes on after the last picture is no fault.
            if (f[0] == video)
            {
                foreach (var a in sound.Values) if (a - t > most) most = a - t;
                if (!(picture >= t)) picture = t;
            }
            else if (sound.ContainsKey(f[0]))
            {
                if (picture - t > most) most = picture - t;
                sound[f[0]] = t;
            }
        }, ct: ct);
        return most;
    }

    /// <summary>Writes <paramref name="source"/> to <paramref name="target"/> in the right order, converting nothing. Null when done, otherwise why not.</summary>
    public static async Task<string?> RewriteAsync(ToolSet tools, string source, string target, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync(tools.PathOf(ToolId.Mkvmerge), ["-q", "--disable-track-statistics-tags", "-o", target, source], ct: ct);
        // Exit code 1 is "done, with warnings".
        return r.ExitCode is 0 or 1 && File.Exists(target) ? null : "MKVToolNix couldn't put the parts in order: " + (r.Output + " " + r.Errors).Trim();
    }
}
