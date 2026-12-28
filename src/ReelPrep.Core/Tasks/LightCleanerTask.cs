using System.Text.RegularExpressions;
using ReelPrep.Core.Media;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Tasks;

public sealed class CleanerOptions
{
    /// <summary>Audio languages to keep (ISO 639-2); other audio is removed when any of these is there.</summary>
    public List<string> AudioLanguages { get; set; } = ["eng"];
    /// <summary>Subtitle languages to keep (ISO 639-2); other subtitles are removed.</summary>
    public List<string> SubtitleLanguages { get; set; } = ["eng"];
    /// <summary>When audio in a chosen language exists, also keep the original-language track (for dubbed films).</summary>
    public bool KeepOriginalAudio { get; set; }

    // What the cleaner does; all on unless turned off. Removing tracks means writing the whole file again; the rest are
    // header edits that take seconds.
    /// <summary>Remove audio in other languages (when the file has audio in a chosen language).</summary>
    public bool RemoveOtherAudio { get; set; } = true;
    /// <summary>Remove subtitles in other languages.</summary>
    public bool RemoveOtherSubtitles { get; set; } = true;
    /// <summary>Name tracks "Video", "Audio", "English Subtitles" and set their languages.</summary>
    public bool TidyTrackNames { get; set; } = true;
    /// <summary>Set the file's title from its file name.</summary>
    public bool SetTitle { get; set; } = true;
    /// <summary>Remove tags (encoder, statistics and other metadata).</summary>
    public bool RemoveTags { get; set; } = true;

    /// <summary>Settings saved before there were lists: one language for audio and subtitles.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("Language")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OldLanguage
    {
        get => null;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            AudioLanguages = [value];
            SubtitleLanguages = [value];
        }
    }

    public CleanerOptions Clone() => new()
    {
        AudioLanguages = [.. AudioLanguages], SubtitleLanguages = [.. SubtitleLanguages], KeepOriginalAudio = KeepOriginalAudio,
        RemoveOtherAudio = RemoveOtherAudio, RemoveOtherSubtitles = RemoveOtherSubtitles, TidyTrackNames = TidyTrackNames,
        SetTitle = SetTitle, RemoveTags = RemoveTags,
    };
}

/// <summary>
/// The light cleaner (from _plex_light_cleaner.ps1): video untouched; English audio kept and other audio removed when
/// English exists; English subtitles only (all removed when none is English), formats untouched; fonts and other
/// attachments kept; title and tags cleaned; track names and languages normalised; other formats become MKV, except
/// MP4 and M4V, which stay as they are (written again with ffmpeg only when tracks are removed).
/// When only labels change, the file is edited in place with mkvpropedit instead of being written again.
/// </summary>
public sealed partial class LightCleanerTask : IMediaTask
{
    public string Id => "light-cleaner";
    public string Name => "Light cleaner";
    public string Description => "Keeps audio and subtitles in your languages, removes the rest, cleans titles, tags and track names. Video is never re-encoded.";
    public IReadOnlyList<ToolId> AnalyzeTools => [ToolId.Mkvmerge];
    public IReadOnlyList<ToolId> RunTools => [ToolId.Mkvmerge, ToolId.Mkvpropedit, ToolId.Ffmpeg];

    /// <summary>MP4 and M4V stay MP4: every Plex player plays them, and turning them into MKV only cost a full copy.
    /// They have no header editor like mkvpropedit, so they are written again (by ffmpeg) only when tracks go.</summary>
    internal static bool KeepsMp4(MediaInfo info) =>
        info.IsMp4 && Path.GetExtension(info.Path).ToLowerInvariant() is ".mp4" or ".m4v";

    private static bool Mp4Out(FilePlan plan) => Path.GetExtension(plan.OutputPath).ToLowerInvariant() is ".mp4" or ".m4v";

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".mov", ".avi", ".ts", ".m2ts", ".mts", ".webm", ".mpg", ".mpeg", ".vob", ".flv", ".ogm",
        ".wmv", ".asf", ".divx", ".3gp", ".rm", ".rmvb", ".mk3d",
    };

    public bool Handles(string extension) => Extensions.Contains(extension);

    public Task<MediaInfo> ProbeAsync(ToolSet tools, string path, CancellationToken ct) =>
        MkvMergeProbe.ProbeAsync(tools.PathOf(ToolId.Mkvmerge), path, ct);

    public FilePlan Plan(MediaInfo info, object options, IReadOnlyDictionary<int, TrackAction>? overrides = null)
    {
        var o = (CleanerOptions)options;
        var path = info.Path;
        if (info.Unsupported)
            return TaskHelpers.NotHandled(path, Id, $"mkvmerge can read {info.Container} files but can't remux them", info.Size);

        bool mp4 = KeepsMp4(info);
        var output = mp4 || Path.GetExtension(path).Equals(".mkv", StringComparison.OrdinalIgnoreCase) ? path : Path.ChangeExtension(path, ".mkv");
        List<string> audioList = o.AudioLanguages.Count > 0 ? o.AudioLanguages : ["eng"];
        List<string> subList = o.SubtitleLanguages.Count > 0 ? o.SubtitleLanguages : ["eng"];
        var audioLangs = audioList.ToHashSet();
        var subLangs = subList.ToHashSet();
        var audioLabel = Language.Labels(audioList);
        var subLabel = Language.Labels(subList);
        var changes = new List<TrackChange>();

        // Audio: the chosen languages when there is any, otherwise everything.
        var audio = info.Audio.ToList();
        var matches = audio.ToDictionary(t => t.Id, Language.Identify);
        var preferred = audio.Where(t => audioLangs.Contains(matches[t.Id].Code)).ToList();
        var keepAudio = preferred.Count > 0 && o.RemoveOtherAudio ? preferred.Select(t => t.Id).ToHashSet() : audio.Select(t => t.Id).ToHashSet();
        if (o.KeepOriginalAudio && preferred.Count > 0)
        {
            var original = audio.Where(t => !audioLangs.Contains(matches[t.Id].Code)).OrderByDescending(t => t.Default).FirstOrDefault();
            if (original != null) keepAudio.Add(original.Id);
        }

        // Subtitles: the preferred language only.
        var subs = info.Subtitles.ToList();
        var subMatches = subs.ToDictionary(t => t.Id, Language.Identify);

        TrackAction Choose(Track t, TrackAction recommended) =>
            overrides != null && overrides.TryGetValue(t.Id, out var a) && a is TrackAction.Keep or TrackAction.Drop ? a : recommended;

        // A file never loses all its sound: its only audio track can't be removed, and removing every track by hand is ignored.
        bool onlyAudio = audio.Count == 1;
        bool audioOverridesIgnored = audio.Count > 0 && audio.All(t => Choose(t, keepAudio.Contains(t.Id) ? TrackAction.Keep : TrackAction.Drop) == TrackAction.Drop);
        TrackAction ChooseAudio(Track t, TrackAction recommended) =>
            onlyAudio ? TrackAction.Keep : audioOverridesIgnored ? recommended : Choose(t, recommended);

        var keptAudioIds = audio.Where(t => ChooseAudio(t, keepAudio.Contains(t.Id) ? TrackAction.Keep : TrackAction.Drop) == TrackAction.Keep).Select(t => t.Id).ToList();
        // Kept audio in more than one language is named by language ("English", "Hindi"), so the player's list says
        // which is which; otherwise "Audio", or "Audio 1", "Audio 2".
        var keptLabels = keptAudioIds.Select(id => matches[id]).Select(m => m.Known ? m.Label : "Audio").ToList();
        bool byLanguage = keptLabels.Distinct().Count() > 1;
        var labelSeen = new Dictionary<string, int>();
        int audioNo = 0;
        foreach (var t in info.Tracks)
        {
            switch (t.Type)
            {
                case TrackType.Video:
                    changes.Add(Relabel(t, TrackAction.Keep, TrackAction.Keep, [], "Video is never changed; only its label", "Video", "und", null));
                    break;
                case TrackType.Audio:
                {
                    var m = matches[t.Id];
                    var rec = keepAudio.Contains(t.Id) ? TrackAction.Keep : TrackAction.Drop;
                    var act = ChooseAudio(t, rec);
                    TrackAction[] audioChoices = onlyAudio ? [TrackAction.Keep] : [TrackAction.Keep, TrackAction.Drop];
                    var why = rec == TrackAction.Keep
                        ? !o.RemoveOtherAudio && preferred.Count > 0 && !audioLangs.Contains(m.Code) ? $"{(m.Known ? m.Label : "Unknown language")} ({m.Why}); kept: removing other audio is turned off"
                        : onlyAudio && preferred.Count == 0 ? $"The only audio in this file ({(m.Known ? m.Label : "language unknown")}), so it's always kept"
                        : preferred.Count == 0 ? $"No {audioLabel} audio in this file, so all audio is kept" :
                          audioLangs.Contains(m.Code) ? $"{m.Label} ({m.Why})" : $"Original-language audio, kept by your option ({m.Why})"
                        : $"{(m.Known ? m.Label : "Unknown language")} ({m.Why}); only {audioLabel} audio is kept";
                    if (act == TrackAction.Keep)
                    {
                        audioNo++;
                        string name;
                        if (byLanguage)
                        {
                            var label = m.Known ? m.Label : "Audio";
                            int seen = labelSeen[label] = labelSeen.GetValueOrDefault(label) + 1;
                            name = keptLabels.Count(l => l == label) > 1 ? $"{label} {seen}" : label;
                        }
                        else name = keptAudioIds.Count > 1 ? $"Audio {audioNo}" : "Audio";
                        // The audio language is kept as it is (as the script did).
                        changes.Add(Relabel(t, act, rec, audioChoices, why, name, null, m));
                    }
                    else changes.Add(new TrackChange { Track = t, Action = act, Recommended = rec, Choices = audioChoices, Why = why, Language = m });
                    break;
                }
                case TrackType.Subtitle:
                {
                    var m = subMatches[t.Id];
                    bool match = subLangs.Contains(m.Code);
                    var rec = match || !o.RemoveOtherSubtitles ? TrackAction.Keep : TrackAction.Drop;
                    var act = Choose(t, rec);
                    var why = match ? $"{m.Label} ({m.Why})"
                        : !o.RemoveOtherSubtitles ? $"{(m.Known ? m.Label : "Unknown language")} ({m.Why}); kept: removing other subtitles is turned off"
                        : subs.Any(s => subLangs.Contains(subMatches[s.Id].Code)) ? $"{(m.Known ? m.Label : "Unknown language")} ({m.Why}); only {subLabel} subtitles are kept"
                        : $"{(m.Known ? m.Label : "Unknown language")} ({m.Why}); no {subLabel} subtitles here, so all are removed";
                    if (act == TrackAction.Keep)
                    {
                        var label = m.Known ? m.Label : "";
                        var name = (label.Length > 0 ? label + " Subtitles" : "Subtitles") + SubtitleKind(t);
                        changes.Add(Relabel(t, act, rec, [TrackAction.Keep, TrackAction.Drop], why, name, m.Known && m.Writable ? m.Code : null, m));
                    }
                    else changes.Add(new TrackChange { Track = t, Action = act, Recommended = rec, Choices = [TrackAction.Keep, TrackAction.Drop], Why = why, Language = m });
                    break;
                }
                default:
                    changes.Add(new TrackChange { Track = t, Action = TrackAction.Keep, Recommended = TrackAction.Keep, Why = "Kept as it is" });
                    break;
            }
        }

        var title = TaskHelpers.CleanTitle(output);
        string? newTitle = !o.SetTitle || info.Title == title ? null : title;
        bool removeTags = o.RemoveTags && info.HasTags;
        if (!o.TidyTrackNames)
            foreach (var c in changes) { c.NewName = null; c.NewLanguage = null; }
        if (mp4)
            foreach (var c in changes) c.NewName = null; // MP4 track names are left as they are; languages are still set
        int dropped = changes.Count(c => c.Action == TrackAction.Drop);
        bool remux = !info.IsMatroska && !mp4;
        var notes = new List<string>();

        FileAction action;
        string why2;
        if (dropped > 0 || remux)
        {
            action = FileAction.Rewrite;
            var parts = new List<string>();
            int da = changes.Count(c => c.Action == TrackAction.Drop && c.Track.Type == TrackType.Audio);
            int ds = changes.Count(c => c.Action == TrackAction.Drop && c.Track.Type == TrackType.Subtitle);
            if (remux) parts.Add($"{FormatName(info)} to MKV");
            if (da > 0) parts.Add($"remove {da} audio");
            if (ds > 0) parts.Add($"remove {ds} subtitle{(ds == 1 ? "" : "s")}");
            why2 = Capitalize(string.Join(", ", parts));
            if (!output.Equals(path, StringComparison.OrdinalIgnoreCase) && File.Exists(output))
                return new FilePlan
                {
                    Path = path, TaskId = Id, Info = info, Action = FileAction.NotHandled, Tracks = changes, OutputPath = output,
                    Size = info.Size, EstimatedSize = info.Size,
                    Why = $"{Path.GetFileName(output)} is already there; this file is left as it is",
                };
        }
        else if (mp4)
        {
            // Changing only the title, tags or labels of an MP4 means copying the whole file: not worth it.
            action = FileAction.NoChange;
            why2 = "MP4 with nothing to remove; left as it is";
        }
        else if (newTitle != null || removeTags || changes.Any(c => c.Relabels))
        {
            action = FileAction.InPlace;
            var parts = new List<string>();
            if (newTitle != null) parts.Add("title");
            if (removeTags) parts.Add("tags");
            int labels = changes.Count(c => c.Relabels);
            if (labels > 0) parts.Add($"{labels} track label{(labels == 1 ? "" : "s")}");
            why2 = "Fix " + string.Join(", ", parts) + " (header only)";
        }
        else
        {
            action = FileAction.NoChange;
            why2 = "Already clean";
        }

        long estimate = info.Size;
        if (action == FileAction.Rewrite)
        {
            foreach (var c in changes.Where(c => c.Action == TrackAction.Drop))
            {
                long b = TaskHelpers.Bytes(c.Track, info.DurationSeconds);
                if (b == 0) notes.Add("Some removed tracks don't say how big they are; the size after is a rough guess.");
                estimate -= b;
            }
        }
        if (keptAudioIds.Count == 0 && audio.Count > 0) notes.Add("No audio track is left.");

        return new FilePlan
        {
            Path = path, TaskId = Id, Info = info, Action = action, Why = why2, Tracks = changes, NewTitle = newTitle,
            RemoveTags = removeTags, OutputPath = output, Size = info.Size, EstimatedSize = Math.Max(0, estimate), Notes = notes.Distinct().ToList(),
        };
    }

    private static TrackChange Relabel(Track t, TrackAction act, TrackAction rec, IReadOnlyList<TrackAction> choices, string why,
        string name, string? language, LanguageMatch? match) => new()
    {
        Track = t,
        Action = act,
        Recommended = rec,
        Choices = choices,
        Why = why,
        Language = match,
        NewName = (t.Name ?? "") == name ? null : name,
        NewLanguage = language == null || SameLanguage(t, language) ? null : language,
    };

    private static bool SameLanguage(Track t, string code) =>
        t.Language.Equals(code, StringComparison.OrdinalIgnoreCase)
        && (t.LanguageIetf == null || code != "und" || t.LanguageIetf is "und" or "");

    /// <summary>" (Forced)" or " (SDH)", from the flags or the old name, so two English tracks stay apart.</summary>
    internal static string SubtitleKind(Track t)
    {
        var name = (t.Name ?? "").ToLowerInvariant();
        if (t.Forced || ForcedWord().IsMatch(name)) return " (Forced)";
        if (t.HearingImpaired || SdhWord().IsMatch(name)) return " (SDH)";
        return "";
    }

    [GeneratedRegex(@"\bforced\b")]
    private static partial Regex ForcedWord();

    [GeneratedRegex(@"\b(sdh|cc|hearing[ -]impaired|hi)\b")]
    private static partial Regex SdhWord();

    private static string FormatName(MediaInfo info) =>
        info.IsMp4 ? Path.GetExtension(info.Path).TrimStart('.').ToUpperInvariant() : info.Container.Split('/', ' ')[0];

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    public IReadOnlyList<ToolStep> Steps(FilePlan plan, object options, string target)
    {
        if (Mp4Out(plan)) return [Mp4Step(plan, target)];
        if (plan.Action == FileAction.InPlace)
        {
            var a = new List<string> { target };
            if (plan.NewTitle != null) a.AddRange(["--edit", "info", "--set", "title=" + plan.NewTitle]);
            if (plan.RemoveTags) a.AddRange(["--tags", "all:"]);
            foreach (var c in plan.Tracks.Where(c => c.Relabels))
            {
                a.AddRange(["--edit", $"track:@{c.Track.Number}"]);
                if (c.NewName != null)
                {
                    if (c.NewName.Length == 0) a.AddRange(["--delete", "name"]);
                    else a.AddRange(["--set", "name=" + c.NewName]);
                }
                if (c.NewLanguage != null) a.AddRange(["--set", "language=" + c.NewLanguage]);
            }
            return [new ToolStep(ToolId.Mkvpropedit, a, ProgressKind.None)];
        }

        var args = new List<string>
        {
            "--gui-mode", "-o", target,
            "--title", plan.NewTitle ?? plan.Info?.Title ?? (options is CleanerOptions { SetTitle: false } ? "" : TaskHelpers.CleanTitle(plan.OutputPath)),
            "--disable-track-statistics-tags",
        };
        // Tags go unless you turned that off (then the file keeps the ones it has).
        if (plan.RemoveTags || plan.Info?.HasTags != true) args.AddRange(["--no-global-tags", "--no-track-tags"]);
        var audio = plan.Tracks.Where(c => c.Track.Type == TrackType.Audio).ToList();
        var subs = plan.Tracks.Where(c => c.Track.Type == TrackType.Subtitle).ToList();
        if (audio.Count > 0)
        {
            var keep = audio.Where(c => c.Kept).Select(c => c.Track.Id.ToString()).ToList();
            if (keep.Count == 0) args.Add("--no-audio");
            else if (keep.Count < audio.Count) args.AddRange(["--audio-tracks", string.Join(",", keep)]);
        }
        if (subs.Count > 0)
        {
            var keep = subs.Where(c => c.Kept).Select(c => c.Track.Id.ToString()).ToList();
            if (keep.Count == 0) args.Add("--no-subtitles");
            else if (keep.Count < subs.Count) args.AddRange(["--subtitle-tracks", string.Join(",", keep)]);
        }
        foreach (var c in plan.Tracks.Where(c => c.Kept))
        {
            if (c.NewName != null) args.AddRange(["--track-name", $"{c.Track.Id}:{c.NewName}"]);
            if (c.NewLanguage != null) args.AddRange(["--language", $"{c.Track.Id}:{c.NewLanguage}"]);
        }
        // mkvmerge writes video, then audio, then subtitles, whatever order the source had them in. Say so outright,
        // so the result is the same with every mkvmerge version and the check knows what to expect.
        var order = OutputOrder(plan);
        if (!order.SequenceEqual(plan.Tracks.Where(c => c.Kept)))
            args.AddRange(["--track-order", string.Join(",", order.Select(c => $"0:{c.Track.Id}"))]);
        // Never --no-attachments: embedded fonts stay. Nothing is re-encoded: mkvmerge copies the streams.
        args.Add(plan.Path);
        return [new ToolStep(ToolId.Mkvmerge, args, ProgressKind.Mkvmerge)];
    }

    /// <summary>An MP4 written again as MP4: the removed tracks left out, everything else copied (no re-encoding).</summary>
    private static ToolStep Mp4Step(FilePlan plan, string target)
    {
        var info = plan.Info!;
        var a = new List<string> { "-hide_banner", "-nostdin", "-y", "-i", plan.Path, "-map", "0", "-map", "-0:d?" };
        foreach (var c in plan.Tracks.Where(c => !c.Kept))
        {
            var spec = c.Track.Type switch { TrackType.Audio => "a", TrackType.Subtitle => "s", _ => null };
            if (spec != null) a.AddRange(["-map", $"-0:{spec}:{c.Track.TypeIndex}"]);
        }
        // -copyinkf: without it ffmpeg leaves out every picture before the first one marked as a place to jump to,
        // and the whole picture track when none is marked.
        a.AddRange(["-map_chapters", "0", "-c", "copy", "-copyinkf:v"]);
        if (plan.RemoveTags) a.AddRange(["-map_metadata:g", "-1"]); // the file's own tags; track languages stay
        var title = plan.NewTitle ?? info.Title;
        if (!string.IsNullOrEmpty(title)) a.AddRange(["-metadata", "title=" + title]);
        var seen = new Dictionary<TrackType, int>();
        foreach (var c in plan.Tracks.Where(c => c.Kept))
        {
            int n = seen[c.Track.Type] = seen.GetValueOrDefault(c.Track.Type) + 1;
            var spec = c.Track.Type switch { TrackType.Video => "v", TrackType.Audio => "a", TrackType.Subtitle => "s", _ => null };
            if (spec != null && c.NewLanguage != null) a.AddRange([$"-metadata:s:{spec}:{n - 1}", "language=" + c.NewLanguage]);
        }
        a.AddRange(["-max_muxing_queue_size", "4096", "-progress", "pipe:1", "-nostats", "-f", "mp4", target]);
        return new ToolStep(ToolId.Ffmpeg, a, ProgressKind.Ffmpeg);
    }

    /// <summary>The kept tracks in the order a rewrite writes them: video, audio, subtitles, then anything else,
    /// each group in its original order. A header edit leaves the order as it was.</summary>
    internal static List<TrackChange> OutputOrder(FilePlan plan)
    {
        var kept = plan.Tracks.Where(c => c.Kept).ToList();
        if (plan.Action != FileAction.Rewrite || Mp4Out(plan)) return kept; // ffmpeg keeps the order
        static int Rank(TrackType t) => t switch { TrackType.Video => 0, TrackType.Audio => 1, TrackType.Subtitle => 2, _ => 3 };
        return kept.Select((c, i) => (c, i)).OrderBy(x => Rank(x.c.Track.Type)).ThenBy(x => x.i).Select(x => x.c).ToList();
    }

    public VerifyResult Verify(FilePlan plan, MediaInfo output)
    {
        var input = plan.Info!;
        bool mp4 = Mp4Out(plan);
        if (mp4 ? !output.IsMp4 : !output.IsMatroska) return VerifyResult.Fail($"The result is {output.Container}, not {(mp4 ? "MP4" : "Matroska")}.");
        var kept = OutputOrder(plan);
        if (output.Tracks.Count != kept.Count)
            return VerifyResult.Fail($"Expected {kept.Count} tracks, found {output.Tracks.Count}.");
        for (int i = 0; i < kept.Count; i++)
        {
            var want = kept[i];
            var got = output.Tracks[i];
            var n = $"Track {i + 1}";
            if (got.Type != want.Track.Type) return VerifyResult.Fail($"{n} is {got.Type}, expected {want.Track.Type}.");
            bool codecMayChange = !input.IsMatroska && !mp4 && got.Type == TrackType.Subtitle; // MP4 timed text becomes SRT
            if (!codecMayChange && got.Codec != want.Track.Codec) return VerifyResult.Fail($"{n} is {got.Codec}, expected {want.Track.Codec}.");
            if (got.Channels != want.Track.Channels) return VerifyResult.Fail($"{n} has {got.Channels} channels, expected {want.Track.Channels}.");
            var name = want.NewName ?? want.Track.Name ?? "";
            if (!mp4 && (got.Name ?? "") != name) return VerifyResult.Fail($"{n} is named “{got.Name}”, expected “{name}”.");
            var lang = want.NewLanguage ?? want.Track.Language;
            if (!got.Language.Equals(lang, StringComparison.OrdinalIgnoreCase)) return VerifyResult.Fail($"{n} has language {got.Language}, expected {lang}.");
            if (mp4) continue; // MP4 names and flags are whatever ffmpeg and the reader make of them
            if (got.Forced != want.Track.Forced || got.Default != want.Track.Default && input.IsMatroska)
                return VerifyResult.Fail($"{n} lost its default or forced flag.");
        }
        if (mp4) return LengthCheck(plan, input, output, kept, "MP4 kept as MP4; ");
        var title = plan.NewTitle ?? input.Title ?? "";
        if ((output.Title ?? "") != title && !(plan.Action == FileAction.Rewrite && plan.NewTitle == null && input.Title == null))
            return VerifyResult.Fail($"The title is “{output.Title}”, expected “{title}”.");
        if (output.HasTags && (plan.RemoveTags || !input.HasTags)) return VerifyResult.Fail("Tags are still there.");
        if (output.Attachments != input.Attachments) return VerifyResult.Fail($"{input.Attachments} attachment(s) before, {output.Attachments} after.");
        if (input.IsMatroska && output.Chapters != input.Chapters) return VerifyResult.Fail($"{input.Chapters} chapter(s) before, {output.Chapters} after.");
        return LengthCheck(plan, input, output, kept, "");
    }

    private static VerifyResult LengthCheck(FilePlan plan, MediaInfo input, MediaInfo output, List<TrackChange> kept, string prefix)
    {
        // The file is as long as its longest track. When a removed track ran past the others (a subtitle line after
        // the credits), the new file is rightly shorter: then it must be as long as the longest track it kept.
        string lengthNote = "";
        if (!TaskHelpers.DurationClose(input.DurationSeconds, output.DurationSeconds))
        {
            double keptLength = kept.Max(c => c.Track.DurationSeconds);
            double droppedLength = plan.Tracks.Where(c => !c.Kept).Select(c => c.Track.DurationSeconds).DefaultIfEmpty(0).Max();
            bool explained = keptLength > 0 && droppedLength > keptLength && TaskHelpers.DurationClose(keptLength, output.DurationSeconds);
            if (!explained)
                return VerifyResult.Fail($"Length {input.DurationSeconds:F1} s before, {output.DurationSeconds:F1} s after.");
            lengthNote = $" The file is {input.DurationSeconds - output.DurationSeconds:F0} s shorter because a removed track ran past the end ({droppedLength:F1} s); the kept tracks are {keptLength:F1} s, as before.";
        }
        return VerifyResult.Pass(prefix + (plan.Action == FileAction.InPlace
            ? "Labels, title and tags read back as planned; tracks unchanged."
            : prefix.Length > 0 ? $"{kept.Count} tracks as planned (types, codecs, channels, languages) and length match."
            : $"{kept.Count} tracks as planned (types, codecs, names, languages), attachments, chapters and length match.") + lengthNote);
    }
}
