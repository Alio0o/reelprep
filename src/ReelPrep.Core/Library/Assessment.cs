using System.Text.RegularExpressions;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Media;
using ReelPrep.Core.Tasks;

namespace ReelPrep.Core.Library;

/// <summary>How much compressing a video is worth. In order: the first is the most urgent.</summary>
public enum Priority { High, Medium, Low, Leave, Unknown }

/// <summary>What Library Check found out about one video.</summary>
public sealed class Assessment
{
    public required MediaInfo Info { get; init; }
    public bool IsEpisode { get; init; }
    public CompressPreset Preset { get; init; }
    public CompressPlan? Plan { get; init; }
    /// <summary>Already about as small as its picture allows: compressing it again would only cost quality.</summary>
    public bool Lean { get; init; }
    /// <summary>How Compress made this file ("Medium, Fast p4"), or null. Then it's done: compressing it again would cost quality.</summary>
    public string? Made { get; init; }
    public double VideoKbps { get; init; }
    public long SizeAfter { get; init; }
    /// <summary>Measured on samples of this file, or of others in its season; null: worked out from the numbers only.</summary>
    public Trial? Trial { get; init; }
    public bool TrialShared { get; init; }
    public Priority Priority { get; internal set; }
    public required IReadOnlyList<string> PlexIssues { get; init; }

    public string Path => Info.Path;
    public long Size => Info.Size;
    public long Saves => Lean || Made != null || Plan == null ? 0 : Math.Max(0, Size - SizeAfter);
    public double SavesShare => Size > 0 ? (double)Saves / Size : 0;
    public bool WorthIt => Priority is Priority.High or Priority.Medium or Priority.Low;

    public string Why => Priority switch
    {
        Priority.Unknown => "The video's size or length can't be read",
        Priority.Leave when Made != null => $"Already compressed by ReelPrep ({Made})",
        Priority.Leave when Lean => "Already small for its length and picture; compressing it again would only cost quality",
        Priority.Leave when Trial != null => "Tested: compressing it would save too little to be worth it",
        Priority.Leave => "Compressing it would save too little to be worth it",
        _ => $"{(Trial == null ? "Guess: " : "")}{(Trial?.VideoKbps ?? Assessor.ExpectedKbps(Plan!, Preset)):N0} kb/s is enough"
             + (Trial == null ? "" : TrialShared ? ", from tests of this season" : $", tested at {Trial.Score:0}/100"),
    };
}

/// <summary>
/// Decides which videos are worth compressing. The file's size alone says little: a 2 GB film can be generous or tight. What counts is
/// the video bitrate for its picture size and format, against what ReelPrep's presets need for the same picture, and what that
/// saves in all for the film or the season.
/// </summary>
public static partial class Assessor
{
    private const long MB = 1024 * 1024, GB = 1024 * MB;

    /// <summary>What a preset usually needs for a full 1080p picture, in H.265 on the graphics card.</summary>
    internal static double UsualKbps(CompressPreset p) => p switch
    {
        CompressPreset.Small => 1300, CompressPreset.High => 3100, CompressPreset.Ultra => 3800, _ => 1900,
    };

    /// <summary>How many bits of H.265 do the work of one bit in this format.</summary>
    internal static double Efficiency(string codec) => Codecs.Key(codec) switch
    {
        "hevc" or "vp9" => 1, "av1" => 1.2, "h.264" => 0.65, "vc1" => 0.5, "mpeg4" => 0.5, "mpeg2video" => 0.35, _ => 0.5,
    };

    /// <summary>The video's bitrate as H.265 at the size it would be converted to.</summary>
    internal static double EqualKbps(CompressPlan p) => p.SourceVideoKbps * Efficiency(p.Video.Codec)
        * Math.Pow(Math.Min(1, p.Width * (double)p.Height / (p.Video.Width * (double)p.Video.Height)), 0.75);

    /// <summary>The bitrate to expect without a test. A source with far more bits usually has more detail and grain, so it needs somewhat more.</summary>
    public static double ExpectedKbps(CompressPlan p, CompressPreset preset)
    {
        double usual = UsualKbps(preset) * p.SizeShare, equal = EqualKbps(p);
        return equal <= usual ? equal : Math.Min(PresetGoal.Of(preset).CapKbps * p.SizeShare, usual * Math.Pow(equal / usual, 0.2));
    }

    public static Assessment Assess(MediaInfo info, bool episode, CompressOptions options, CompressPreset preset, PlexCheckOptions plex, Trial? trial = null, bool shared = false, string? made = null)
    {
        var issues = PlexRules.Issues(info, plex);
        CompressPlan? plan = null;
        try { plan = CompressPlan.Make(info, options); } catch (ProbeException) { }
        if (plan == null || plan.SourceVideoKbps <= 0)
            return new Assessment { Info = info, IsEpisode = episode, Preset = preset, PlexIssues = issues, Made = made, Priority = Priority.Unknown };
        // Lean stays lean whatever a test says: a test compares with this file, not with what it was made from.
        bool lean = EqualKbps(plan) <= UsualKbps(preset) * plan.SizeShare * 1.25;
        return new Assessment
        {
            Info = info, IsEpisode = episode, Preset = preset, Plan = plan, Lean = lean, Made = made, VideoKbps = plan.SourceVideoKbps, PlexIssues = issues,
            Trial = trial, TrialShared = shared, SizeAfter = plan.EstimateSize(trial?.VideoKbps ?? ExpectedKbps(plan, preset)),
        };
    }

    /// <summary>
    /// Sets the priorities of one folder's videos: how far each is above the bitrate its picture needs. That is a rate, so 20 minutes
    /// and an hour are judged alike. What it frees in all only keeps trifles down; a season counts as a whole there.
    /// </summary>
    public static void Rank(IReadOnlyList<Assessment> folder)
    {
        long season = folder.Where(a => a.IsEpisode).Sum(a => a.Saves);
        foreach (var a in folder.Where(a => a.Plan != null))
        {
            long total = a.IsEpisode ? season : a.Saves;
            a.Priority = a.SavesShare >= 0.4 && total >= 1 * GB ? Priority.High
                : a.SavesShare >= 0.3 && total >= 300 * MB ? Priority.Medium
                : a.SavesShare >= 0.15 && a.Saves >= 40 * MB ? Priority.Low
                : Priority.Leave;
        }
    }

    /// <summary>"Seasons 1–3, 5" for folders named so, or null when one of them isn't a season.</summary>
    public static string? Seasons(IEnumerable<string> folders)
    {
        var n = new SortedSet<int>();
        foreach (var f in folders)
        {
            if (SeasonNumber().Match(f) is not { Success: true } m) return null;
            n.Add(int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
        }
        if (n.Count == 0) return null;
        var parts = new List<string>();
        for (int from = n.Min; ;)
        {
            int to = from;
            while (n.Contains(to + 1)) to++;
            parts.Add(from == to ? $"{from}" : to == from + 1 ? $"{from}, {to}" : $"{from}–{to}");
            if (to == n.Max) break;
            from = n.First(x => x > to);
        }
        return (n.Count == 1 ? "Season " : "Seasons ") + string.Join(", ", parts);
    }

    [GeneratedRegex(@"\b(?:season|series|staffel)[ ._-]?0*(\d{1,3})\b(?!\s*[-–]\s*\d)|\bS0*(\d{1,2})\b", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonNumber();

    // ---------- films and episodes ----------

    [GeneratedRegex(@"\bS\d{1,2}[ ._-]?E\d{1,3}|\b\d{1,2}x\d{2,3}\b|\b(episode|ep)[ ._-]?\d+", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeName();
    [GeneratedRegex(@"\b(season|series|staffel)[ ._-]?\d+|^S\d{1,2}$|\bS\d{1,2}\b|^specials?$", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonFolder();

    /// <summary>An episode by its name or folder, or one of several short videos in a folder.</summary>
    public static bool IsEpisode(string path, double seconds, int videosInFolder) =>
        EpisodeName().IsMatch(System.IO.Path.GetFileNameWithoutExtension(path))
        || SeasonFolder().IsMatch(System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)) ?? "")
        || (videosInFolder >= 4 && seconds is > 0 and < 75 * 60);

    // ---------- which ones to test ----------

    /// <summary>The episodes to test first: the first, middle and last of those worth compressing. All of them when there are three or fewer.</summary>
    public static IReadOnlyList<T> Sample<T>(IReadOnlyList<T> season) => season.Count <= 3 ? season : [season[0], season[season.Count / 2], season[^1]];

    /// <summary>The tested episodes would shrink by very different amounts, so they can't speak for the rest.</summary>
    public static bool Disagree(IReadOnlyList<double> shares) => shares.Count > 1 && shares.Max() - shares.Min() > 0.15;

    /// <summary>What the tested episodes say about the others: their average.</summary>
    public static Trial Average(IReadOnlyList<Trial> t) =>
        new(t[t.Count / 2].Setting, t.Average(x => x.VideoKbps), t.Average(x => x.Score), t.Min(x => x.Low));
}
