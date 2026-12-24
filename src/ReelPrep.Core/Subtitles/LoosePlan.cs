using ReelPrep.Core.Media;
using ReelPrep.Core.Tasks;

namespace ReelPrep.Core.Subtitles;

/// <summary>What happens to subtitle files lying beside a video.</summary>
public enum LooseSubtitles
{
    /// <summary>Left alone.</summary>
    Leave,
    /// <summary>Put inside the video when it is written again anyway; otherwise named and placed so that Plex finds them. Extras are removed.</summary>
    Tidy,
    /// <summary>Always put inside the video, even if it has to be written again just for that. Extras are removed.</summary>
    Merge,
}

public enum LooseAction { Leave, Remove, Merge, Rename, Check }

/// <summary>A loose subtitle with what its name and its text say.</summary>
public sealed record LooseSubtitle(LooseFile Name, SubtitleFacts? Facts)
{
    public string Path => Name.File.Path;
    public string Extension => System.IO.Path.GetExtension(Path).ToLowerInvariant();
    public string Label => System.IO.Path.GetFileName(Path);
    public bool IsText => Extension is ".srt" or ".ass" or ".ssa" or ".vtt" or ".smi";
    /// <summary>The language: the name's, or the text's when the name doesn't say and there's only one it can be.</summary>
    public string Code => Name.Code ?? (Facts?.Languages is [var one] ? one : "und");

    public static IReadOnlyList<LooseSubtitle> Read(IEnumerable<LooseFile> files) =>
        [.. files.OrderBy(f => f.File.Path, Paths.Cmp).Select(f => new LooseSubtitle(f, SubtitleReader.Read(f.File)))];
}

/// <param name="Forced">Only the foreign-language lines: by its name, or because it's far shorter than the full one.</param>
/// <param name="Target">Where a renamed one goes.</param>
public sealed record LooseChange(LooseSubtitle Subtitle, LooseAction Action, string Why, bool Forced = false, bool Sdh = false, string? Target = null)
{
    public string Code => Subtitle.Code;
    public bool Does => Action is LooseAction.Remove or LooseAction.Merge or LooseAction.Rename;
    public string TrackName => $"{Language.Label(Code)} Subtitles{(Forced ? " (Forced)" : Sdh ? " (SDH)" : "")}";
    public string ActionText => Action switch
    {
        LooseAction.Remove => "Remove the file",
        LooseAction.Merge => "Put inside the video",
        LooseAction.Rename => $"Move to “{Path.GetFileName(Target)}”",
        LooseAction.Check => "Check this one yourself: " + Why,
        _ => "Leave as it is",
    };
}

/// <summary>Decides what happens to a video's loose subtitles. Pure: reads and changes nothing.</summary>
public static class LoosePlanner
{
    /// <param name="output">The video as it will be named.</param>
    /// <param name="inside">The subtitles the video will have inside it.</param>
    /// <param name="merging">A new video file is being written, so subtitles can go in without an extra copy.</param>
    public static List<LooseChange> Make(string output, double duration, IReadOnlyList<LooseSubtitle> subtitles, IEnumerable<Track> inside,
        LooseSubtitles mode, IReadOnlyCollection<string> languages, bool merging)
    {
        if (mode == LooseSubtitles.Leave) return [.. subtitles.Select(s => new LooseChange(s, LooseAction.Leave, "Loose subtitles are left alone"))];
        var result = new List<LooseChange>();
        var good = new List<LooseSubtitle>();
        foreach (var s in subtitles)
        {
            if (Verdict(s, duration, languages) is { } v) result.Add(v);
            else good.Add(s);
        }

        var text = inside.Where(t => !PlexRules.IsPicture(t)).Select(t => (Language.Identify(t).Code, Forced: LightCleanerTask.SubtitleKind(t) == " (Forced)")).ToList();
        foreach (var g in good.GroupBy(s => s.Code))
        {
            var label = Language.Label(g.Key);
            if (text.Any(t => t.Code == g.Key && !t.Forced))
            {
                result.AddRange(g.Select(s => new LooseChange(s, LooseAction.Remove, $"The video already has {label} text subtitles inside")));
                continue;
            }
            int most = g.Max(s => s.Facts!.Lines);
            bool IsForced(LooseSubtitle s) => s.Name.Forced || (g.Count() > 1 && s.Facts!.Lines < most * 0.25);
            bool IsSdh(LooseSubtitle s) => s.Name.Sdh || s.Facts!.SdhShare >= 0.03;

            var full = g.Where(s => !IsForced(s)).OrderBy(IsSdh).ThenByDescending(s => s.Name.Placed).ThenByDescending(s => s.Facts!.Lines).ToList();
            var forced = g.Where(IsForced).OrderByDescending(s => s.Name.Placed).ThenByDescending(s => s.Facts!.Lines).ToList();
            // A short one on its own may be all there is, or a file that was cut off.
            if (full.Count == 1 && full[0].Facts!.Lines < 40 && duration > 900)
            {
                result.Add(new LooseChange(full[0], LooseAction.Check, $"it has only {full[0].Facts!.Lines} lines"));
                full.Clear();
            }
            Keep(full, false);
            if (text.Any(t => t.Code == g.Key && t.Forced)) result.AddRange(forced.Select(s => new LooseChange(s, LooseAction.Remove, $"The video already has forced {label} subtitles inside")));
            else Keep(forced, true);

            void Keep(List<LooseSubtitle> list, bool isForced)
            {
                if (list.Count == 0) return;
                result.Add(Kept(list[0], isForced, IsSdh(list[0]), label));
                foreach (var s in list.Skip(1))
                    result.Add(new LooseChange(s, LooseAction.Remove, IsSdh(s) && !IsSdh(list[0])
                        ? $"{label} for the hard of hearing; the normal {label} one is kept" : $"Another {label} one; “{list[0].Label}” is kept"));
            }
        }
        return [.. result.OrderBy(c => c.Subtitle.Path, Paths.Cmp)];

        LooseChange Kept(LooseSubtitle s, bool forced, bool sdh, string label)
        {
            var kind = forced ? $"{label}, only the foreign-language lines" : label;
            if (merging && CanMerge(s, duration)) return new(s, LooseAction.Merge, kind, forced, sdh);
            if (s.Name.Placed && s.Name.Forced == forced && Path.GetFileName(s.Path).StartsWith(Path.GetFileNameWithoutExtension(output) + ".", StringComparison.OrdinalIgnoreCase))
                return new(s, LooseAction.Leave, $"{kind}: Plex finds it where it is", forced, sdh);
            var target = Path.Join(Path.GetDirectoryName(output), $"{Path.GetFileNameWithoutExtension(output)}.{s.Code}{(forced ? ".forced" : sdh ? ".sdh" : "")}{s.Extension}");
            return new(s, LooseAction.Rename, $"{kind}: put where Plex finds it", forced, sdh, target);
        }
    }

    /// <summary>Settles the ones to remove or to check; null: a good subtitle in a chosen language.</summary>
    private static LooseChange? Verdict(LooseSubtitle s, double duration, IReadOnlyCollection<string> languages)
    {
        if (s.Name.Mismatch is { } wrong) return new(s, LooseAction.Check, wrong);
        if (!s.IsText) return new(s, LooseAction.Remove, s.Extension == ".sub" || s.Extension == ".idx" || s.Extension == ".sup" ? "Not text: Plex would have to burn it into the video" : "Plex can't use this format");
        var looks = s.Facts?.Languages ?? [];
        // Another language, and nothing in the text says otherwise.
        if (s.Code != "und" && !languages.Contains(s.Code) && !looks.Any(languages.Contains))
            return new(s, LooseAction.Remove, $"{Language.Label(s.Code)}; only {Language.Labels(languages)} subtitles are kept");
        if (s.Facts is not { Lines: > 0 } f) return new(s, LooseAction.Check, "it can't be read, or it's empty");
        if (s.Name.Code is { } said && looks.Count > 0 && !looks.Contains(said))
            return new(s, LooseAction.Check, $"its name says {Language.Label(said)}, but the text looks {string.Join(" or ", looks.Select(Language.Label))}");
        if (s.Code == "und")
            return looks.Count > 0 && !looks.Any(languages.Contains)
                ? new(s, LooseAction.Remove, $"Looks {string.Join(" or ", looks.Select(Language.Label))}; only {Language.Labels(languages)} subtitles are kept")
                : new(s, LooseAction.Check, "its language isn't clear");
        if (duration > 0 && f.Last > duration + 90) return new(s, LooseAction.Check, $"it runs {Clock(f.Last - duration)} past the end of the video, so it may be for another version");
        if (duration > 900 && !s.Name.Forced && f.Lines >= 40 && f.Last < duration * 0.6)
            return new(s, LooseAction.Check, $"it stops at {Clock(f.Last)} of {Clock(duration)}, so it may be for something else or cut off");
        return null;
    }

    /// <summary>Formats MKV and MP4 can take as they are, that end with the video (one that runs on would make the file longer).</summary>
    private static bool CanMerge(LooseSubtitle s, double duration) =>
        s.Extension is ".srt" or ".ass" or ".ssa" && (duration <= 0 || s.Facts!.Last <= duration + 1) && (s.Facts!.Unicode || CharsetOf(s) != null);

    /// <summary>The older encoding a file that isn't Unicode is most likely in; null when it is Unicode, or there's no telling.</summary>
    internal static string? CharsetOf(LooseSubtitle s) => s.Facts!.Unicode ? null : s.Code switch
    {
        "eng" or "spa" or "por" or "fre" or "ita" or "ger" or "dut" or "swe" or "nor" or "dan" or "fin" or "ice" or "cat" => "CP1252",
        "pol" or "cze" or "slo" or "hun" or "rum" or "hrv" or "slv" => "CP1250",
        "rus" or "ukr" or "bul" or "srp" => "CP1251",
        "gre" => "CP1253", "tur" => "CP1254", "heb" => "CP1255", "ara" or "per" or "urd" => "CP1256",
        _ => null,
    };

    private static string Clock(double seconds) => TimeSpan.FromSeconds(seconds).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss");

    /// <summary>"put 1 loose subtitle inside, remove 30", or "" when nothing happens.</summary>
    public static string Describe(IReadOnlyCollection<LooseChange> changes)
    {
        int merge = changes.Count(c => c.Action == LooseAction.Merge), move = changes.Count(c => c.Action == LooseAction.Rename), remove = changes.Count(c => c.Action == LooseAction.Remove);
        var parts = new List<string>();
        if (merge > 0) parts.Add($"put {merge} loose subtitle{(merge == 1 ? "" : "s")} inside");
        if (move > 0) parts.Add($"move {move} loose subtitle{(move == 1 ? "" : "s")} beside the video");
        if (remove > 0) parts.Add(parts.Count > 0 ? $"remove {remove}" : $"remove {remove} loose subtitle{(remove == 1 ? "" : "s")}");
        return string.Join(", ", parts);
    }
}
