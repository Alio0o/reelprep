using System.Text.Json;
using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Scan;
using ReelPrep.Core.Subtitles;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Tasks;

/// <summary>A task and its options, as one step of a chain.</summary>
public sealed record ChainStep(IMediaTask Task, object Options);

/// <summary>
/// One or more tasks run on each file in order: the audio converter, then the light cleaner on the converted file.
/// A chain of one behaves exactly like the task alone.
/// <para>At Analyze, every step is planned up front so it can be reviewed: step 1 on the file as it is, step 2 on what
/// step 1 will leave (<see cref="PlanEffects.Apply"/>), and so on. At Run, each later step is planned again on the real
/// result of the step before, so it always works from the file as it really is.</para>
/// </summary>
public sealed class TaskChain
{
    public TaskChain(IEnumerable<ChainStep> steps)
    {
        Steps = steps.ToList();
        if (Steps.Count == 0) throw new ArgumentException("A chain needs at least one task.", nameof(steps));
    }

    public TaskChain(IMediaTask task, object options) : this([new ChainStep(task, options)]) { }

    public IReadOnlyList<ChainStep> Steps { get; }
    public bool IsSingle => Steps.Count == 1;
    public IMediaTask First => Steps[0].Task;

    public string Id => string.Join("+", Steps.Select(s => s.Task.Id));
    /// <summary>"Audio converter → Light cleaner".</summary>
    public string Name => string.Join(" → ", Steps.Select(s => s.Task.Name));
    /// <summary>For folder names: "Audio converter + Light cleaner".</summary>
    public string FileName => string.Join(" + ", Steps.Select(s => s.Task.Name));

    /// <summary>The name inside a sentence: "the audio converter", but "the Plex Direct Play" keeps its capitals.</summary>
    public static string InProse(string name) => name.StartsWith("Plex", StringComparison.Ordinal) ? name : name.ToLowerInvariant();

    /// <summary>"Plex Direct Play → audio converter → light cleaner", for sentences.</summary>
    public string ProseName => string.Join(" → ", Steps.Select(s => InProse(s.Task.Name)));

    /// <summary>Every step's file is read at Analyze, so every step's probe tool is needed.</summary>
    public IReadOnlyList<ToolId> AnalyzeTools => Steps.SelectMany(s => s.Task.AnalyzeTools).Distinct().ToList();
    /// <summary>A run probes between steps too.</summary>
    public IReadOnlyList<ToolId> RunTools => Steps.SelectMany(s => s.Task.RunTools.Concat(IsSingle ? [] : s.Task.AnalyzeTools)).Distinct().ToList();

    public string StepName(int i) => IsSingle ? Steps[i].Task.Name : $"Step {i + 1} of {Steps.Count} · {Steps[i].Task.Name}";

    // ---------- Analyze ----------

    /// <summary>Probes the file for every step (cached per task) and plans the chain. Reads only.</summary>
    /// <param name="files">Subtitle files that belong to the video.</param>
    public async Task<FilePlan> PlanFileAsync(ScannedFile f, ToolSet tools, CancellationToken ct, IReadOnlyList<LooseFile>? files = null)
    {
        var loose = files is { Count: > 0 } && Steps[0].Task is PlexCheckTask ? LooseSubtitle.Read(files) : [];
        if (IsSingle && !TakesSubtitles(loose))
        {
            var task = First;
            if (!task.Handles(Path.GetExtension(f.Path)))
                return TaskHelpers.NotHandled(f.Path, task.Id, $"{Ext(f.Path)} files aren't handled by the {InProse(task.Name)}", f.Size);
            var info = await ProbeCachedAsync(task, tools, f, ct);
            return info.Error != null ? TaskHelpers.Failed(f.Path, task.Id, info.Error, f.Size) : task.Plan(info.Info!, Steps[0].Options);
        }

        // Each step's own probe of the file as it is now; the plan works out what the earlier steps change.
        var sources = new MediaInfo?[Steps.Count];
        for (int i = 0; i < Steps.Count; i++)
        {
            var (info, error) = await ProbeCachedAsync(Steps[i].Task, tools, f, ct);
            if (error != null) return TaskHelpers.Failed(f.Path, Id, error, f.Size);
            sources[i] = info;
        }
        return Plan(f.Path, f.Size, sources, null, loose);
    }

    /// <summary>Loose subtitles are looked after with the Plex Direct Play step; such a file is planned as a chain, even of one.</summary>
    internal bool TakesSubtitles(IReadOnlyList<LooseSubtitle> loose) => loose.Count > 0 && Steps[0].Task is PlexCheckTask;

    private static async Task<(MediaInfo? Info, string? Error)> ProbeCachedAsync(IMediaTask task, ToolSet tools, ScannedFile f, CancellationToken ct)
    {
        var cache = ProbeCache.For(task.Id);
        try
        {
            return (cache.Get(f) ?? cache.Put(f, await task.ProbeAsync(tools, f.Path, ct)), null);
        }
        catch (ProbeException ex) { return (null, "Couldn't read: " + ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception)
        {
            return (null, "Couldn't read: " + ex.Message);
        }
    }

    /// <summary>
    /// Pure: plans every step. <paramref name="sources"/> holds each step's probe of the file as it is now;
    /// <paramref name="overrides"/> the user's track choices per step (by the track ids that step shows).
    /// </summary>
    public FilePlan Plan(string path, long size, IReadOnlyList<MediaInfo?> sources, IReadOnlyList<IReadOnlyDictionary<int, TrackAction>?>? overrides,
        IReadOnlyList<LooseSubtitle>? loose = null)
    {
        var stages = new List<FilePlan>();
        var currentPath = path;
        for (int i = 0; i < Steps.Count; i++)
        {
            var (task, options) = Steps[i];
            if (!task.Handles(Path.GetExtension(currentPath)))
            {
                stages.Add(TaskHelpers.NotHandled(currentPath, task.Id, $"{Ext(currentPath)} files aren't handled by the {InProse(task.Name)}", size));
                continue;
            }
            var info = sources[i];
            if (info == null)
            {
                stages.Add(TaskHelpers.Failed(currentPath, task.Id, "Couldn't read the file", size));
                continue;
            }
            // What this step will find once the earlier ones are done.
            foreach (var done in stages) info = PlanEffects.Apply(info, done);
            var ov = overrides != null && i < overrides.Count ? overrides[i] : null;
            var plan = task.Plan(info, options, ov is { Count: > 0 } ? ov : null);
            stages.Add(plan);
            if (plan.ChangesSomething) currentPath = plan.OutputPath;
        }
        return Combine(path, size, sources, stages, loose ?? []);
    }

    /// <summary>Plans again with new track choices (no files read).</summary>
    public FilePlan Replan(FilePlan plan, IReadOnlyList<IReadOnlyDictionary<int, TrackAction>?>? overrides)
    {
        if (!plan.IsChain)
            return plan.Info == null ? plan : First.Plan(plan.Info, Steps[0].Options, overrides is { Count: > 0 } && overrides[0] is { Count: > 0 } o ? o : null);
        return Plan(plan.Path, plan.Size, plan.StageSources, overrides, plan.LooseFiles);
    }

    private FilePlan Combine(string path, long size, IReadOnlyList<MediaInfo?> sources, List<FilePlan> stages, IReadOnlyList<LooseSubtitle> loose)
    {
        var info = sources.FirstOrDefault(s => s != null);
        var changing = stages.Select((s, i) => (s, i)).Where(x => x.s.ChangesSomething).ToList();
        FileAction action;
        string why;
        if (changing.Count > 0)
        {
            action = changing.Any(x => x.s.Action == FileAction.Rewrite) ? FileAction.Rewrite : FileAction.InPlace;
            why = string.Join(", then ", changing.Select(x => $"{Steps[x.i].Task.Name}: {Lower(x.s.Why)}"));
            why = char.ToUpperInvariant(why[0]) + why[1..];
        }
        else if (stages.All(s => s.Action == FileAction.NotHandled))
        {
            action = FileAction.NotHandled;
            why = stages[0].Why;
        }
        else if (stages.FirstOrDefault(s => s.Action == FileAction.Failed) is { } failed)
        {
            action = FileAction.Failed;
            why = failed.Why;
        }
        else
        {
            action = FileAction.NoChange;
            why = "Nothing to do";
        }
        var last = changing.Count > 0 ? changing[^1].s : null;
        // The Plex check looks at the file as it will be once every step is done: audio the converter fixes, or
        // subtitles the cleaner removes, are no reason to flag it.
        var issues = new List<string>();
        var output = last == null ? path : Path.Join(Path.GetDirectoryName(path), Path.GetFileName(last.OutputPath));
        List<LooseChange> subtitles = [];
        if (Steps[0].Task is PlexCheckTask && Steps[0].Options is PlexCheckOptions pco && sources[0] is { } src && stages[0].Action is not (FileAction.Failed or FileAction.NotHandled))
        {
            var final = src;
            foreach (var s in stages) final = PlanEffects.Apply(final, s);
            issues = PlexRules.Issues(final, pco);
            if (loose.Count > 0 && action is not (FileAction.Failed or FileAction.NotHandled))
            {
                List<LooseChange> Subtitles(bool merging) => LoosePlanner.Make(output, src.DurationSeconds, loose, final.Subtitles, pco.LooseSubtitles, pco.LooseLanguages, merging);
                bool rewrite = action == FileAction.Rewrite;
                // An AVI or the like isn't turned into another format just for a subtitle.
                bool forThem = !rewrite && pco.LooseSubtitles == LooseSubtitles.Merge && (src.IsMatroska || PlexCheckTask.KeepsMp4(src));
                subtitles = Subtitles(rewrite || forThem);
                if (forThem && subtitles.Any(c => c.Action == LooseAction.Merge)) action = FileAction.Rewrite;
                if (LoosePlanner.Describe(subtitles) is { Length: > 0 } what)
                {
                    why = action == FileAction.NoChange || changing.Count == 0 ? char.ToUpperInvariant(what[0]) + what[1..] : $"{why}; {what}";
                    if (action == FileAction.NoChange) action = FileAction.InPlace;
                }
                if (subtitles.Count(c => c.Action == LooseAction.Check) is > 0 and var check) why += $"; {check} loose subtitle{(check == 1 ? "" : "s")} to check yourself";
            }
        }
        return new FilePlan
        {
            Path = path, TaskId = Id, Info = info, Action = action, Why = why, OutputPath = output,
            Size = info?.Size ?? size, EstimatedSize = last?.EstimatedSize ?? info?.Size ?? size,
            Notes = [.. changing.SelectMany(x => x.s.Notes.Select(n => $"{Steps[x.i].Task.Name}: {n}")).Distinct(), .. OrderNotes(stages, output)],
            PlexIssues = issues, LooseFiles = loose, Loose = subtitles,
            Stages = stages, StageSources = sources.ToList(), StageNames = Steps.Select(s => s.Task.Name).ToList(),
        };
    }

    /// <summary>A step skipped the file for its format, which a later step changes: the other order would do both.</summary>
    private IEnumerable<string> OrderNotes(List<FilePlan> stages, string output)
    {
        for (int i = 0; i < stages.Count; i++)
            if (stages[i].Action == FileAction.NotHandled && Steps[i].Task.Handles(Path.GetExtension(output))
                && stages.Skip(i + 1).Any(s => s.ChangesSomething))
                yield return $"The {InProse(Steps[i].Task.Name)} skips {Ext(stages[i].Path)} files, so it leaves this one alone. Put it after the steps that make it {Ext(output)} to do it too.";
    }

    private static string Lower(string s) => s.Length > 1 && char.IsUpper(s[0]) && !char.IsUpper(s[1]) ? char.ToLowerInvariant(s[0]) + s[1..] : s;
    private static string Ext(string path) => Path.GetExtension(path).TrimStart('.').ToUpperInvariant();

    // ---------- Run: later steps are planned again on the real file ----------

    /// <summary>
    /// The user's choices for a step were made on the predicted tracks; the real file numbers its tracks its own way.
    /// Tracks are matched by type and position ("the 2nd audio track"), which both agree on.
    /// </summary>
    public static IReadOnlyDictionary<int, TrackAction>? MapOverrides(FilePlan predicted, MediaInfo real, IReadOnlyDictionary<int, TrackAction>? overrides)
    {
        if (overrides is not { Count: > 0 }) return null;
        var map = new Dictionary<int, TrackAction>();
        foreach (var (id, action) in overrides)
        {
            var t = predicted.Tracks.FirstOrDefault(c => c.Track.Id == id)?.Track;
            if (t == null) continue;
            var r = real.Tracks.FirstOrDefault(x => x.Type == t.Type && x.TypeIndex == t.TypeIndex);
            if (r != null) map[r.Id] = action;
        }
        return map;
    }

    /// <summary>The user's choices per step, as the plan carries them (a track the user changed differs from its recommendation).</summary>
    public static IReadOnlyDictionary<int, TrackAction> ChoicesOf(FilePlan stage) =>
        stage.Tracks.Where(t => t.UserSet).ToDictionary(t => t.Track.Id, t => t.Action);

    /// <summary>"Same as planned" or what's different, for the report.</summary>
    public static string? Difference(FilePlan predicted, FilePlan real)
    {
        var a = Effects(predicted);
        var b = Effects(real);
        if (a.SequenceEqual(b)) return null;
        var expected = predicted.ChangesSomething ? Lower(predicted.Why) : "nothing to do";
        var extra = a.Except(b).Select(x => "- " + x).Concat(b.Except(a).Select(x => "+ " + x)).ToList();
        return (real.ChangesSomething ? $"planned again on the real file: {Lower(real.Why)}" : "on the real file there was nothing left to do")
               + $" (expected: {expected}" + (extra.Count > 0 ? "; differs in: " + string.Join("; ", extra) : "") + ")";
    }

    /// <summary>What a plan does, without how the tracks happen to be described (one probe knows a bitrate, another doesn't).</summary>
    private static List<string> Effects(FilePlan p)
    {
        if (!p.ChangesSomething) return [];
        var list = new List<string> { p.Action.ToString(), $"title {p.NewTitle}", $"tags {p.RemoveTags}", Path.GetExtension(p.OutputPath).ToLowerInvariant() };
        foreach (var t in p.Tracks.Where(t => t.Action != TrackAction.Keep || t.Relabels))
            list.Add($"{FilePlan.TypeName(t.Track)} {t.Track.TypeIndex + 1}: {t.ActionText}");
        return list;
    }
}

/// <summary>What a plan does to a file, applied to a probe of it: the file as the next step will find it.</summary>
public static class PlanEffects
{
    public static MediaInfo Apply(MediaInfo info, FilePlan plan)
    {
        if (!plan.ChangesSomething) return info;
        var changes = new Dictionary<(TrackType, int), TrackChange>();
        foreach (var c in plan.Tracks) changes[(c.Track.Type, c.Track.TypeIndex)] = c;

        var tracks = new List<Track>();
        var counts = new Dictionary<TrackType, int>();
        foreach (var t in info.Tracks)
        {
            var n = t;
            if (changes.TryGetValue((t.Type, t.TypeIndex), out var c))
            {
                if (c.Action == TrackAction.Drop) continue;
                if (c.Action == TrackAction.Convert && t.Type == TrackType.Video)
                {
                    long rate = c.TargetKbps * 1000L;
                    bool tenBit = c.TargetCodec == "hevc" && PlexRules.TenBit(t);
                    n = n with
                    {
                        Codec = c.TargetCodec ?? t.Codec, CodecId = null, Profile = null, PixelFormat = tenBit ? "p010le" : "yuv420p",
                        Width = t.Width / 2 * 2, Height = t.Height / 2 * 2,
                        BitRate = rate, Bytes = rate > 0 && info.DurationSeconds > 0 ? (long)(rate / 8.0 * info.DurationSeconds) : 0,
                    };
                }
                else if (c.Action == TrackAction.Convert)
                {
                    int ch = c.TargetChannels > 0 ? c.TargetChannels : t.Channels;
                    long rate = c.TargetKbps * 1000L;
                    n = n with
                    {
                        Codec = c.TargetCodec ?? t.Codec, CodecId = null, Channels = ch, ChannelLayout = null,
                        BitRate = rate, Bytes = rate > 0 && info.DurationSeconds > 0 ? (long)(rate / 8.0 * info.DurationSeconds) : 0,
                    };
                }
                if (c.NewName != null) n = n with { Name = c.NewName.Length == 0 ? null : c.NewName };
                if (c.NewLanguage != null) n = n with { Language = c.NewLanguage, LanguageIetf = null };
                if (c.ClearDefault) n = n with { Default = false };
            }
            counts.TryGetValue(n.Type, out int k);
            counts[n.Type] = k + 1;
            tracks.Add(n with { TypeIndex = k });
        }

        var output = Path.Join(Path.GetDirectoryName(info.Path), Path.GetFileName(plan.OutputPath));
        bool toMkv = Path.GetExtension(output).Equals(".mkv", StringComparison.OrdinalIgnoreCase) && !info.IsMatroska;
        return new MediaInfo
        {
            Path = output,
            Size = plan.EstimatedSize > 0 ? plan.EstimatedSize : info.Size,
            ModifiedUtc = info.ModifiedUtc,
            // Each probe names containers its own way: keep to the style of the one given.
            Container = toMkv ? (info.Container.Any(char.IsUpper) ? "Matroska" : "matroska,webm") : info.Container,
            DurationSeconds = info.DurationSeconds,
            Title = plan.NewTitle == null ? info.Title : plan.NewTitle.Length == 0 ? null : plan.NewTitle,
            GlobalTagEntries = plan.RemoveTags || plan.TagsAfter == false ? 0 : info.GlobalTagEntries,
            TrackTagEntries = plan.RemoveTags || plan.TagsAfter == false ? 0 : plan.TagsAfter == true && !info.HasTags ? 1 : info.TrackTagEntries,
            Attachments = info.Attachments,
            Chapters = info.Chapters,
            Tracks = tracks,
        };
    }
}
