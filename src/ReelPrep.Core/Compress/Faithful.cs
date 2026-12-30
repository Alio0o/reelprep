using System.Globalization;
using ReelPrep.Core.Media;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Compress;

/// <summary>
/// Compares a new file with the one it was made from, over the whole length, before it may replace it: is there a picture
/// wherever the original has one, does every sound track begin and end where it did, without holes. It doesn't rely on how the file was made.
/// </summary>
public static class Faithful
{
    /// <summary>Seconds. Files with doubled or broken frames lose one here and there, so a single frame isn't a fault.</summary>
    internal const double Hole = 0.25, Start = 0.1, SoundHole = 0.5;
    /// <summary>The most seconds between two places a player can jump to, in a newly converted picture.</summary>
    public const double Gap = 5;

    /// <summary>Null when it's faithful, otherwise what's wrong. <paramref name="audio"/>: the original's tracks, in the order the new file has them.</summary>
    public static async Task<string?> CompareAsync(ToolSet tools, string original, int video, IReadOnlyList<int> audio, string made, CancellationToken ct, bool newPicture = false, bool everyPicture = false, Times? known = null)
    {
        if (!tools.Has(ToolId.Ffprobe)) return null;
        var ffprobe = tools.PathOf(ToolId.Ffprobe);
        var read = await Task.WhenAll(known != null ? Task.FromResult(known) : ReadAsync(ffprobe, original, ct), ReadAsync(ffprobe, made, ct));
        var (from, to) = (read[0], read[1]);
        if (to.Video < 0) return "it has no picture.";
        if (from.Empty(video)) return "the original has no picture in it, so there's nothing to compare with.";
        if (to.Empty(to.Video)) return "it has no picture.";
        if (to.Audio.Count < audio.Count) return "a sound track is missing.";
        if (Picture(from.Of(video, from.Origin), to.Of(to.Video, 0)) is { } p) return p;
        if (everyPicture && Lost(from.Of(video, from.Origin), to.Of(to.Video, 0)) is { } lost) return lost;
        if (Jumps(from.JumpsOf(video, from.Origin), to.JumpsOf(to.Video, 0), newPicture) is { } j) return j;
        if (to.Apart >= Layout.TooFar) return $"sound and picture lie {to.Apart:0} seconds apart in it.";
        for (int i = 0; i < audio.Count; i++)
            if (Sound(from.Of(audio[i], from.Origin), to.Of(to.Audio[i], 0), i + 1) is { } s) return s;
        return null;
    }

    internal static string? Picture(IReadOnlyList<double> before, IReadOnlyList<double> after)
    {
        if (before.Count < 2) return null; // the original doesn't say when its pictures are shown (some old AVI files)
        if (after.Count < 2) return "it has no picture.";
        if (Math.Abs(after[0] - before[0]) > Start) return $"the picture starts at {after[0]:0.00} instead of {before[0]:0.00} seconds.";
        if (Missing(before, after, Hole) is { } gone) return $"the picture is missing at {At(gone)}.";
        return Missing(after, before, Hole) is { } extra ? $"there is a picture at {At(extra)} where the original has none." : null;
    }

    /// <summary>Formats where every packet is a picture. Old ones (DivX) hold empty packets, which can't be counted.</summary>
    public static bool Countable(Track video) => video.FieldOrder is not ("tt" or "bb" or "tb" or "bt") && Codecs.Key(video.Codec) is ("hevc" or "h.264" or "av1" or "vp9");

    /// <summary>
    /// Single pictures gone here and there leave no hole to see, but the film stutters. A few are allowed (broken ones in the original);
    /// about half gone means the original holds its pictures in two parts each.
    /// </summary>
    internal static string? Lost(IReadOnlyList<double> before, IReadOnlyList<double> after)
    {
        int lost = before.Count - after.Count;
        return lost > Math.Max(5, before.Count * 0.001) && lost < before.Count * 0.4
            ? string.Create(CultureInfo.InvariantCulture, $"{lost:N0} of its {before.Count:N0} pictures are missing.") : null;
    }

    internal static string? Sound(IReadOnlyList<double> before, IReadOnlyList<double> after, int track)
    {
        if (before.Count < 2) return null;
        if (after.Count < 2) return $"sound track {track} is empty.";
        if (Math.Abs(after[0] - before[0]) > Start) return $"sound track {track} starts at {after[0]:0.00} instead of {before[0]:0.00} seconds.";
        if (Math.Abs(after[^1] - before[^1]) > SoundHole) return $"sound track {track} ends at {At(after[^1])} instead of {At(before[^1])}.";
        return Missing(before, after, SoundHole) is { } gone ? $"sound track {track} is missing at {At(gone)}." : null;
    }

    /// <summary>A copied picture must keep the original's jump points; a new one must have them close together, over the whole length.</summary>
    internal static string? Jumps(IReadOnlyList<double> before, IReadOnlyList<double> after, bool newPicture)
    {
        if (after.Count == 0) return before.Count == 0 ? null : "a player can't jump to any place in it.";
        double most = newPicture ? Gap : before.Zip(before.Skip(1), (a, b) => b - a).DefaultIfEmpty(0).Max() + Hole;
        for (int i = 1; i < after.Count; i++)
            if (after[i] - after[i - 1] > most) return $"there's no place to jump to between {At(after[i - 1])} and {At(after[i])}.";
        return null;
    }

    /// <summary>The first time in <paramref name="wanted"/> with nothing in <paramref name="there"/> near it. Both in order.</summary>
    private static double? Missing(IReadOnlyList<double> wanted, IReadOnlyList<double> there, double near)
    {
        int j = 0;
        foreach (var t in wanted)
        {
            while (j + 1 < there.Count && Math.Abs(there[j + 1] - t) <= Math.Abs(there[j] - t)) j++;
            if (Math.Abs(there[j] - t) > near) return t;
        }
        return null;
    }

    private static string At(double s) => TimeSpan.FromSeconds(Math.Max(0, s)).ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture);

    public sealed record Times(double Origin, int Video, List<int> Audio, Dictionary<int, List<double>> Tracks, HashSet<int> Unclear, Dictionary<int, List<double>> Keys, double Apart, Dictionary<int, long> Bytes)
    {
        /// <summary>A track with nothing in it at all, not even packets without a time.</summary>
        public bool Empty(int track) => !Tracks.ContainsKey(track) && !Unclear.Contains(track);

        public List<double> JumpsOf(int track, double origin) =>
            Keys.TryGetValue(track, out var k) ? [.. k.Select(x => x - origin).Order()] : [];

        public List<double> Of(int track, double origin)
        {
            if (Unclear.Contains(track) || !Tracks.TryGetValue(track, out var t)) return [];
            var list = t.ConvertAll(x => x - origin);
            list.Sort();
            return list;
        }
    }

    /// <summary>
    /// What a file really holds, counted from its pictures instead of taken from its labels: those are written by whatever made
    /// the file, and are often wrong. Null when the pictures carry no times.
    /// </summary>
    internal static Measured? Measure(Times t, int video)
    {
        var shown = t.Of(video, 0);
        if (shown.Count < 24) return null;
        var gaps = shown.Zip(shown.Skip(1), (a, b) => b - a).Where(g => g > 0).Order().ToList();
        double seconds = shown[^1] - shown[0] + (gaps.Count > 0 ? gaps[gaps.Count / 2] : 0);
        return seconds <= 0 ? null : new(shown.Count, seconds, (shown.Count - 1) / (shown[^1] - shown[0]), t.Bytes.GetValueOrDefault(video));
    }

    internal static async Task<Times> ReadAsync(string ffprobe, string file, CancellationToken ct)
    {
        double origin = 0;
        int video = -1;
        var audio = new List<int>();
        var head = await ProcessRunner.RunAsync(ffprobe, ["-v", "error", "-show_entries", "format=start_time:stream=index,codec_type:stream_disposition=attached_pic", "-of", "csv", file], ct: ct);
        foreach (var f in head.Output.Split('\n').Select(l => l.Trim().Split(',')))
        {
            if (f[0] == "format" && f.Length > 1 && Number(f[1]) is { } o) origin = o;
            if (f[0] != "stream" || f.Length < 4 || !int.TryParse(f[1], out var id)) continue;
            if (f[2] == "video" && f[3] != "1" && video < 0) video = id;
            if (f[2] == "audio") audio.Add(id);
        }
        var tracks = new Dictionary<int, List<double>>();
        var none = new Dictionary<int, int>();
        var bytes = new Dictionary<int, long>();
        var keys = new Dictionary<int, List<double>>();
        // How far sound and picture lie from each other in the file, counted when the one behind turns up.
        var latest = audio.ToDictionary(a => a, _ => double.NaN);
        double shown = double.NaN, apart = 0;
        await ProcessRunner.RunAsync(ffprobe, ["-v", "error", "-show_entries", "packet=stream_index,pts_time,size,flags", "-of", "csv=p=0", file], line =>
        {
            var f = line.Split(',');
            if (f.Length < 2 || !int.TryParse(f[0], out var id)) return;
            if (f.Length > 2 && long.TryParse(f[2], out var size)) bytes[id] = bytes.GetValueOrDefault(id) + size;
            if (Number(f[1]) is { } t)
            {
                if (!tracks.TryGetValue(id, out var list)) tracks[id] = list = []; list.Add(t);
                if (id == video)
                {
                    if (f.Length > 3 && f[3].StartsWith('K')) { if (!keys.TryGetValue(id, out var k)) keys[id] = k = []; k.Add(t); }
                    foreach (var a in latest.Values) if (a - t > apart) apart = a - t;
                    if (!(shown >= t)) shown = t;
                }
                else if (latest.ContainsKey(id)) { if (shown - t > apart) apart = shown - t; latest[id] = t; }
            }
            else none[id] = none.GetValueOrDefault(id) + 1;
        }, ct: ct);
        // A track where many packets carry no time can't be judged.
        var unclear = none.Where(n => n.Value * 20 > n.Value + (tracks.TryGetValue(n.Key, out var l) ? l.Count : 0)).Select(n => n.Key).ToHashSet();
        return new(origin, video, audio, tracks, unclear, keys, apart, bytes);
    }

    private static double? Number(string s) => double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
}

/// <summary>A picture track as it really is: counted, not as its labels say.</summary>
public sealed record Measured(int Pictures, double Seconds, double Rate, long Bytes)
{
    public double Kbps => Bytes / 125.0 / Seconds;
}
