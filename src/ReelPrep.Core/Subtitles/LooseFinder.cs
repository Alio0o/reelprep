using System.Text.RegularExpressions;
using ReelPrep.Core.Media;
using ReelPrep.Core.Scan;

namespace ReelPrep.Core.Subtitles;

/// <summary>A subtitle file next to a video (or in its Subs folder), and what its name says.</summary>
/// <param name="Code">Language in the name ("eng"), or null.</param>
/// <param name="Mismatch">Why the name may not belong to this video, or null.</param>
/// <param name="Placed">Beside the video and named so that Plex finds it and knows the language.</param>
public sealed record LooseFile(ScannedFile File, string? Code, bool Forced, bool Sdh, string? Mismatch, bool Placed);

/// <summary>Finds which video each loose subtitle belongs to. Goes by names only; <see cref="SubtitleReader"/> looks inside.</summary>
public static partial class LooseFinder
{
    public static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { ".srt", ".ass", ".ssa", ".vtt", ".smi", ".sub", ".idx", ".sup" };

    private static readonly HashSet<string> SubFolders = new(StringComparer.OrdinalIgnoreCase) { "Subs", "Sub", "Subtitles", "Subtitle" };

    /// <summary>Codes seen on subtitles that ReelPrep has no name for: enough to know that they are another language.</summary>
    private static readonly HashSet<string> Others = ["baq", "eus", "glg", "bos", "mac", "mkd", "alb", "sqi", "est", "lav", "lit", "geo", "kat", "arm", "hye", "aze", "kaz", "mon", "bur", "khm", "lao", "sin", "nep", "fil", "wel", "gle", "afr", "swa"];

    public static bool IsSubFolder(string dir) => SubFolders.Contains(Path.GetFileName(dir));

    /// <summary>The subtitle files that can belong to videos in <paramref name="dir"/>: beside them, and in a Subs folder.</summary>
    public static List<ScannedFile> Near(string dir)
    {
        var list = new List<ScannedFile>();
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };
        void Add(string folder)
        {
            foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", options))
                if (Extensions.Contains(f.Extension) && !f.Name.StartsWith("._", StringComparison.Ordinal))
                    list.Add(new ScannedFile(f.FullName, Path.GetRelativePath(dir, f.FullName), f.Length, f.LastWriteTimeUtc));
        }
        try
        {
            Add(dir);
            foreach (var sub in Directory.EnumerateDirectories(dir, "*", options).Where(IsSubFolder))
            {
                Add(sub);
                foreach (var inner in Directory.EnumerateDirectories(sub, "*", options)) Add(inner);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return list;
    }

    /// <summary>The loose subtitles of one video.</summary>
    public static List<LooseFile> For(string video)
    {
        video = Path.GetFullPath(video); // one spelling, whatever slashes it came with
        var dir = Path.GetDirectoryName(video)!;
        var near = Near(dir);
        if (near.Count == 0) return [];
        return Match([.. Directory.EnumerateFiles(dir).Where(f => Scanner.VideoExtensions.Contains(Path.GetExtension(f)))], near).Found.GetValueOrDefault(video) ?? [];
    }

    /// <summary>Gives each subtitle to at most one video. <c>Unmatched</c>: files that belong to none of them; they are never touched.</summary>
    public static (Dictionary<string, List<LooseFile>> Found, int Unmatched) Match(IReadOnlyCollection<string> videos, IEnumerable<ScannedFile> subtitles)
    {
        var folders = videos.GroupBy(v => Path.GetDirectoryName(v)!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var found = new Dictionary<string, List<LooseFile>>(StringComparer.OrdinalIgnoreCase);
        int unmatched = 0;
        foreach (var s in subtitles)
        {
            var dir = Path.GetDirectoryName(s.Path)!;
            var stem = Path.GetFileNameWithoutExtension(s.Path);
            string home = dir;
            string? group = null; // Subs\<group>\2_English.srt
            if (IsSubFolder(dir)) home = Path.GetDirectoryName(dir) ?? dir;
            else if (Path.GetDirectoryName(dir) is { } up && IsSubFolder(up)) { home = Path.GetDirectoryName(up) ?? up; group = Path.GetFileName(dir); }

            if (!folders.TryGetValue(home, out var here)) { unmatched++; continue; }
            var video = (group == null ? null : Pick(here, group)) ?? Pick(here, stem) ?? (here.Count == 1 ? here[0] : null);
            if (video == null) { unmatched++; continue; }
            if (!found.TryGetValue(video, out var list)) found[video] = list = [];
            list.Add(Describe(s, video, stem, beside: home == dir));
        }
        return (found, unmatched);
    }

    /// <summary>The video a name belongs to: the longest video name it starts with, or the only one with the same episode number.</summary>
    private static string? Pick(List<string> videos, string name)
    {
        var byName = videos.Where(v => StartsWith(name, Path.GetFileNameWithoutExtension(v))).MaxBy(v => Path.GetFileNameWithoutExtension(v).Length);
        if (byName != null) return byName;
        if (EpisodeOf(name) is not { } e) return null;
        var same = videos.Where(v => EpisodeOf(Path.GetFileNameWithoutExtension(v)) == e).ToList();
        return same.Count == 1 ? same[0] : null;
    }

    private static bool StartsWith(string name, string video) =>
        name.StartsWith(video, StringComparison.OrdinalIgnoreCase) && (name.Length == video.Length || !char.IsLetterOrDigit(name[video.Length]));

    /// <summary>"S01E05" (also from "1x05"), or null.</summary>
    internal static string? EpisodeOf(string name)
    {
        var m = Episode().Match(name);
        if (!m.Success) return null;
        var g = m.Groups;
        return $"S{int.Parse(g[1].Success ? g[1].Value : g[3].Value):00}E{int.Parse(g[2].Success ? g[2].Value : g[4].Value):00}";
    }

    private static LooseFile Describe(ScannedFile s, string video, string stem, bool beside)
    {
        var name = Path.GetFileNameWithoutExtension(video);
        bool full = StartsWith(stem, name);
        var tokens = Tokens().Matches(full ? stem[name.Length..] : stem).Select(m => m.Value.ToLowerInvariant()).ToList();
        string? code = null;
        bool forced = false, sdh = false, unknown = false;
        foreach (var t in tokens)
        {
            if (t is "forced" or "foreign") forced = true;
            else if (t is "sdh" or "cc") sdh = true;
            else if (t == "hi" && code != null) sdh = true; // "en.hi": hearing impaired; on its own it's Hindi
            // Two letters mean a language only straight after the video's name: elsewhere "it" and "no" are words.
            else if ((full || t.Length > 2) && (Language.FromToken(t) ?? (Others.Contains(t) ? t : null)) is { } c) code ??= c;
            else if (t is "default" or "full" or "dialogue" || t.All(char.IsDigit) && !full) { }
            else unknown = true;
        }
        string? mismatch = null;
        if (EpisodeOf(stem) is { } se && EpisodeOf(name) is { } ve && se != ve) mismatch = $"its name says {se}, the video is {ve}";
        else if (full && unknown) mismatch = "its name doesn't quite match the video's";
        return new LooseFile(s, code, forced, sdh, mismatch, beside && full && code != null && !unknown);
    }

    [GeneratedRegex(@"(?i)(?<![a-z0-9])s(\d{1,2})[ ._-]?e(\d{1,3})(?!\d)|(?<![a-z0-9])(\d{1,2})x(\d{2,3})(?!\d)")]
    private static partial Regex Episode();

    [GeneratedRegex(@"\p{L}+|\d+")]
    private static partial Regex Tokens();
}
