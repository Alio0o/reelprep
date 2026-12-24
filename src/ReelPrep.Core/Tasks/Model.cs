using ReelPrep.Core.Media;
using ReelPrep.Core.Subtitles;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Tasks;

/// <summary>What happens to a whole file.</summary>
public enum FileAction
{
    /// <summary>Nothing to do: left alone.</summary>
    NoChange,
    /// <summary>Only labels, title, tags or flags change: edited in the file's header, nothing copied.</summary>
    InPlace,
    /// <summary>Tracks dropped, audio converted or the format changes: a new file is written, checked, then swapped in.</summary>
    Rewrite,
    /// <summary>Not a file this task works on (or the tool can't read it).</summary>
    NotHandled,
    /// <summary>Couldn't be read.</summary>
    Failed,
}

public enum TrackAction { Keep, Drop, Convert }

/// <summary>What happens to one track, and why.</summary>
public sealed class TrackChange
{
    public required Track Track { get; init; }
    public required TrackAction Action { get; init; }
    public required TrackAction Recommended { get; init; }
    public bool UserSet => Action != Recommended;
    /// <summary>The actions the user may pick for this track (one entry: not changeable).</summary>
    public IReadOnlyList<TrackAction> Choices { get; init; } = [];
    public required string Why { get; init; }
    public LanguageMatch? Language { get; init; }

    /// <summary>New track name; null: unchanged, "" : removed.</summary>
    public string? NewName { get; set; }
    /// <summary>New language code; null: unchanged.</summary>
    public string? NewLanguage { get; set; }
    /// <summary>The track stops being on by default (kept, but players don't turn it on by themselves).</summary>
    public bool ClearDefault { get; set; }

    public string? TargetCodec { get; init; }
    public int TargetKbps { get; init; }
    public int TargetChannels { get; init; }

    public bool Relabels => NewName != null || NewLanguage != null || ClearDefault;
    public bool Kept => Action != TrackAction.Drop;

    public string ActionText => Action switch
    {
        TrackAction.Drop => "Remove",
        TrackAction.Convert when Track.Type == TrackType.Video => $"Convert to {Codecs.Friendly(TargetCodec ?? "")} at {TargetKbps:N0} kb/s",
        TrackAction.Convert => $"Convert to {TargetCodec?.ToUpperInvariant()} {TargetKbps}k {ChannelsName(TargetChannels)}".TrimEnd(),
        _ when Relabels => "Keep, " + RelabelText,
        _ => "Keep",
    };

    public string RelabelText
    {
        get
        {
            var parts = new List<string>();
            if (NewName != null) parts.Add(NewName.Length == 0 ? "clear the name" : $"name “{NewName}”");
            if (NewLanguage != null) parts.Add($"language {NewLanguage}");
            if (ClearDefault) parts.Add("not on by default");
            return string.Join(", ", parts);
        }
    }

    public static string ChannelsName(int ch) => ch switch { 0 => "", 1 => "mono", 2 => "stereo", 6 => "5.1", 8 => "7.1", _ => $"{ch} ch" };
}

/// <summary>A task's plan for one file: made at Analyze, shown for review, carried out by the runner.</summary>
public sealed class FilePlan
{
    public required string Path { get; init; }
    public required string TaskId { get; init; }
    public MediaInfo? Info { get; init; }
    public required FileAction Action { get; init; }
    /// <summary>One line: why this action ("2 audio tracks to remove", "Already clean").</summary>
    public required string Why { get; init; }
    public List<TrackChange> Tracks { get; init; } = [];
    /// <summary>New container title; null: unchanged.</summary>
    public string? NewTitle { get; init; }
    public bool RemoveTags { get; init; }
    /// <summary>Whether the result has tags, when the task knows it differs from the input (null: unchanged, or <see cref="RemoveTags"/>).
    /// Lets a later step in a chain be planned right.</summary>
    public bool? TagsAfter { get; init; }
    /// <summary>Where the result ends up (differs from Path when the format changes: .mp4 → .mkv).</summary>
    public required string OutputPath { get; init; }
    public long Size { get; init; }
    public long EstimatedSize { get; init; }
    /// <summary>Things worth knowing that don't stop the file (an existing .mkv, an unknown bitrate…).</summary>
    public List<string> Notes { get; init; } = [];
    /// <summary>Why Plex would have to transcode the file (as it will be after every step), from the Plex Direct Play
    /// check. Empty: it plays directly, or the check isn't part of the task.</summary>
    public List<string> PlexIssues { get; init; } = [];
    public bool WontDirectPlay => PlexIssues.Count > 0;

    /// <summary>A chain of tasks: each step's own plan, in order (empty for a single task).</summary>
    public IReadOnlyList<FilePlan> Stages { get; init; } = [];
    /// <summary>A chain: each step's probe of the file as it was analyzed, to plan again when a choice changes.</summary>
    public IReadOnlyList<MediaInfo?> StageSources { get; init; } = [];
    public IReadOnlyList<string> StageNames { get; init; } = [];
    public bool IsChain => Stages.Count > 0;

    /// <summary>The subtitle files lying beside the video, and what happens to each (Plex Direct Play only).</summary>
    public IReadOnlyList<LooseSubtitle> LooseFiles { get; init; } = [];
    public IReadOnlyList<LooseChange> Loose { get; init; } = [];
    /// <summary>The video itself stays as it is: only subtitle files beside it are moved or removed.</summary>
    public bool OnlyLoose => ChangesSomething && Action != FileAction.Rewrite && Loose.Any(c => c.Does) && !Stages.Any(s => s.ChangesSomething);
    /// <summary>The video is written again just to put subtitles inside.</summary>
    public bool RewriteForLoose => Action == FileAction.Rewrite && IsChain && !Stages.Any(s => s.Action == FileAction.Rewrite);

    public bool ChangesSomething => Action is FileAction.InPlace or FileAction.Rewrite;

    /// <summary>The list of changes, for the detail panel and the report.</summary>
    public IEnumerable<string> Changes()
    {
        if (IsChain)
        {
            for (int i = 0; i < Stages.Count; i++)
                if (Stages[i].ChangesSomething)
                    foreach (var c in Stages[i].Changes()) yield return $"{StageNames[i]}: {c}";
            foreach (var c in Loose.Where(c => c.Does || c.Action == LooseAction.Check)) yield return $"{c.Subtitle.Label}: {c.ActionText}{(c.Does ? $" ({c.Why})" : "")}";
            yield break;
        }
        if (NewTitle != null) yield return NewTitle.Length == 0 ? "Clear the title" : $"Title “{NewTitle}”";
        if (RemoveTags) yield return "Remove tags (release notes, encoder names, statistics)";
        if (!Path.Equals(OutputPath, StringComparison.OrdinalIgnoreCase))
            yield return $"Becomes {System.IO.Path.GetFileName(OutputPath)}";
        foreach (var t in Tracks.Where(t => t.Action != TrackAction.Keep || t.Relabels))
            yield return $"{TypeName(t.Track)} {t.Track.TypeIndex + 1} ({t.Track.Describe()}): {t.ActionText}";
    }

    public static string TypeName(Track t) => t.Type switch
    {
        TrackType.Video => "Video",
        TrackType.Audio => "Audio",
        TrackType.Subtitle => "Subtitle",
        _ => "Track",
    };
}

/// <summary>One run of a tool, writing to <c>target</c>.</summary>
/// <summary>One tool run. An optional step is skipped when its tool isn't installed.</summary>
/// <summary>One tool run. <paramref name="Leftovers"/>: files it makes on the way, deleted once the file is written or fails.</summary>
/// <summary><paramref name="Fallback"/>: run instead when this one fails with an error containing one of <paramref name="FallbackOn"/> (no NVIDIA encoder: use the CPU's).</summary>
public sealed record ToolStep(ToolId Tool, IReadOnlyList<string> Args, ProgressKind Progress, bool Optional = false, IReadOnlyList<string>? Leftovers = null,
    ToolStep? Fallback = null, IReadOnlyList<string>? FallbackOn = null);

public enum ProgressKind { None, Mkvmerge, Ffmpeg }

public sealed record VerifyResult(bool Ok, string Message)
{
    public static VerifyResult Pass(string message) => new(true, message);
    public static VerifyResult Fail(string message) => new(false, message);
}

/// <summary>
/// A job ReelPrep can do to video files. A task only decides (Plan), says how (Steps) and checks the result (Verify);
/// it never names, moves or deletes files — the runner owns that, the same way for every task.
/// </summary>
public interface IMediaTask
{
    string Id { get; }
    string Name { get; }
    string Description { get; }

    /// <summary>Tools needed to analyze, and to run (the run may need more, e.g. mkvpropedit).</summary>
    IReadOnlyList<ToolId> AnalyzeTools { get; }
    IReadOnlyList<ToolId> RunTools { get; }

    bool Handles(string extension);

    Task<MediaInfo> ProbeAsync(ToolSet tools, string path, CancellationToken ct);

    /// <summary>Pure: no files touched. <paramref name="overrides"/> are the user's per-track choices (by track id).</summary>
    FilePlan Plan(MediaInfo info, object options, IReadOnlyDictionary<int, TrackAction>? overrides = null);

    /// <summary>The tool runs that turn the original into <paramref name="target"/> (the original itself for InPlace).</summary>
    IReadOnlyList<ToolStep> Steps(FilePlan plan, object options, string target);

    /// <summary>Pure: compares the result (as probed by <see cref="ProbeAsync"/>) with the plan.</summary>
    VerifyResult Verify(FilePlan plan, MediaInfo output);
}

public static class TaskHelpers
{
    /// <summary>The title a file should carry: its name. Scene-style names with no spaces ("Movie.Name.2020") get their
    /// dots and underscores turned into spaces; names that already have spaces are kept as written ("Goes... Love").</summary>
    public static string CleanTitle(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        if (!name.Contains(' ')) name = System.Text.RegularExpressions.Regex.Replace(name, @"[_\.]+", " ");
        return System.Text.RegularExpressions.Regex.Replace(name, @"\s+", " ").Trim();
    }

    public static FilePlan NotHandled(string path, string taskId, string why, long size = 0) => new()
    {
        Path = path, TaskId = taskId, Action = FileAction.NotHandled, Why = why, OutputPath = path, Size = size, EstimatedSize = size,
    };

    public static FilePlan Failed(string path, string taskId, string why, long size = 0) => new()
    {
        Path = path, TaskId = taskId, Action = FileAction.Failed, Why = why, OutputPath = path, Size = size, EstimatedSize = size,
    };

    /// <summary>Tolerance for durations: what's allowed to differ after a remux or an audio conversion.</summary>
    public static bool DurationClose(double a, double b, double minSeconds = 2, double share = 0.01) =>
        a <= 0 || b <= 0 || Math.Abs(a - b) <= Math.Max(minSeconds, a * share);

    /// <summary>Rough bytes of a track when its statistics tags are missing.</summary>
    public static long Bytes(Track t, double duration) =>
        t.Bytes > 0 ? t.Bytes : t.BitRate > 0 && duration > 0 ? (long)(t.BitRate / 8.0 * duration) : 0;
}
