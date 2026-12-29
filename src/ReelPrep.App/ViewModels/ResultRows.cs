using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Subtitles;
using ReelPrep.Core.Tasks;

namespace ReelPrep.App.ViewModels;

public enum RowStatus { Waiting, Working, Done, Failed, Skipped, Stopped }

/// <summary>A row of the results list: a folder, a file or a track. The list shows them flattened, indented by depth.</summary>
public abstract partial class ResultRow : ObservableObject
{
    protected ResultRow(ResultsViewModel owner, FolderRow? parent, string name)
    {
        Owner = owner;
        Parent = parent;
        Name = name;
        Depth = parent == null ? 0 : parent.Depth + 1;
    }

    public ResultsViewModel Owner { get; }
    public FolderRow? Parent { get; }
    public string Name { get; protected set; }
    public int Depth { get; }
    // The scanned folder itself is the hidden root (depth 0); what it holds starts at the left edge.
    public virtual Avalonia.Thickness Indent => new(4 + Math.Max(0, Depth - 1) * 18, 0, 0, 0);

    public virtual bool IsFolder => false;
    public virtual bool IsFile => false;
    public virtual bool IsTrack => false;
    public virtual bool HasChildren => false;

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    partial void OnIsExpandedChanged(bool value) => Owner.Rebuild();

    [RelayCommand]
    private void ToggleExpand() => IsExpanded = !IsExpanded;

    public abstract string SizeText { get; }
    public abstract string AfterText { get; }
    public abstract string TracksText { get; }
    public abstract string ActionText { get; }
    /// <summary>"rewrite", "inplace", "drop", "convert", "quiet", "done", "error": picks the action colour.</summary>
    public abstract string ActionClass { get; }

    public virtual bool ShowProgress => false;
    public virtual double Percent => 0;
    public virtual bool ProgressDone => false;

    /// <summary>Tick box state (files and folders); null for a folder with some files ticked.</summary>
    public virtual bool? IsChecked { get => null; set { } }
    public virtual bool CanCheck => false;

    // Detail panel
    public abstract string DetailTitle { get; }
    public abstract string DetailPath { get; }
    public abstract string DetailWhy { get; }
    public virtual IReadOnlyList<string> DetailChanges => [];
    public virtual string DetailResult => "";
    public virtual IReadOnlyList<TrackChoice> TrackChoices => [];

    internal void Refresh()
    {
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(AfterText));
        OnPropertyChanged(nameof(TracksText));
        OnPropertyChanged(nameof(ActionText));
        OnPropertyChanged(nameof(ActionClass));
        OnPropertyChanged(nameof(ShowProgress));
        OnPropertyChanged(nameof(Percent));
        OnPropertyChanged(nameof(ProgressDone));
        OnPropertyChanged(nameof(IsChecked));
        OnPropertyChanged(nameof(DetailWhy));
        OnPropertyChanged(nameof(DetailChanges));
        OnPropertyChanged(nameof(DetailResult));
        OnPropertyChanged(nameof(TrackChoices));
    }
}

/// <summary>A button in the detail panel that sets a track's action.</summary>
public sealed record TrackChoice(string Label, bool IsCurrent, IRelayCommand Command);

public sealed partial class FolderRow : ResultRow
{
    public FolderRow(ResultsViewModel owner, FolderRow? parent, string name, string path) : base(owner, parent, name)
    {
        Path = path;
    }

    public string Path { get; }
    public List<FolderRow> Folders { get; } = [];
    public List<FileRow> Files { get; } = [];

    public override bool IsFolder => true;
    public override bool HasChildren => Folders.Count > 0 || Files.Count > 0;

    public IEnumerable<FileRow> AllFiles => Files.Concat(Folders.SelectMany(f => f.AllFiles));

    public override string SizeText => Format.Size(AllFiles.Sum(f => f.Plan.Size));
    public override string AfterText
    {
        get
        {
            var changing = AllFiles.Where(f => f.WillRun).ToList();
            return changing.Count == 0 ? "" : Format.Size(AllFiles.Sum(f => f.WillRun ? f.Plan.EstimatedSize : f.Plan.Size));
        }
    }

    public override string TracksText
    {
        get
        {
            var files = AllFiles.ToList();
            return Format.Plural(files.Count, "video");
        }
    }

    public override string ActionText
    {
        get
        {
            var files = AllFiles.ToList();
            int rewrite = files.Count(f => f.WillRun && f.Plan.Action == FileAction.Rewrite);
            int header = files.Count(f => f.WillRun && f.Plan.Action == FileAction.InPlace);
            if (Owner.IsRunningOrRan)
            {
                int done = files.Count(f => f.Status == RowStatus.Done), failed = files.Count(f => f.Status == RowStatus.Failed);
                int todo = files.Count(f => f.WillRun);
                if (todo > 0) return $"{done} of {todo} done" + (failed > 0 ? $", {failed} failed" : "");
            }
            var parts = new List<string>();
            if (rewrite > 0) parts.Add($"{rewrite} to rewrite");
            if (header > 0) parts.Add($"{header} quick");
            return parts.Count == 0 ? "Nothing to do" : string.Join(" · ", parts);
        }
    }

    public override string ActionClass => AllFiles.Any(f => f.Status == RowStatus.Failed) ? "error"
        : AllFiles.Any(f => f.WillRun) ? Owner.IsRunningOrRan && AllFiles.Where(f => f.WillRun).All(f => f.Status == RowStatus.Done) ? "done" : "rewrite"
        : "quiet";

    public override bool ShowProgress => Owner.IsRunningOrRan && AllFiles.Any(f => f.WillRun);
    public override double Percent
    {
        get
        {
            var todo = AllFiles.Where(f => f.WillRun).ToList();
            if (todo.Count == 0) return 0;
            long total = todo.Sum(f => f.Weight);
            return total == 0 ? 0 : 100.0 * todo.Sum(f => f.Weight * f.Percent / 100) / total;
        }
    }
    public override bool ProgressDone => AllFiles.Where(f => f.WillRun).All(f => f.Status is RowStatus.Done);

    public override bool CanCheck => AllFiles.Any(f => f.CanCheck);
    public override bool? IsChecked
    {
        get
        {
            var files = AllFiles.Where(f => f.Plan.ChangesSomething).ToList();
            if (files.Count == 0) return false;
            int on = files.Count(f => f.Included);
            return on == 0 ? false : on == files.Count ? true : null;
        }
        set
        {
            if (Owner.IsRunningOrRan) return;
            bool to = value != false;
            foreach (var f in AllFiles.Where(f => f.CanCheck)) f.SetIncluded(to, notify: false);
            Owner.SelectionChanged();
        }
    }

    public override string DetailTitle => Name;
    public override string DetailPath => Path;
    public override string DetailWhy
    {
        get
        {
            var files = AllFiles.ToList();
            var groups = files.GroupBy(f => f.Plan.Action).OrderBy(g => g.Key).Select(g => $"{g.Count()} {ResultsViewModel.ActionName(g.Key).ToLowerInvariant()}");
            return string.Join(", ", groups);
        }
    }
}

public sealed partial class FileRow : ResultRow
{
    // The user's track choices, per step of the chain (one entry for a single task).
    private readonly List<Dictionary<int, TrackAction>> _overrides;

    public FileRow(ResultsViewModel owner, FolderRow parent, FilePlan plan) : base(owner, parent, System.IO.Path.GetFileName(plan.Path))
    {
        Plan = plan;
        _overrides = Enumerable.Range(0, Math.Max(1, plan.Stages.Count)).Select(_ => new Dictionary<int, TrackAction>()).ToList();
        Included = plan.ChangesSomething;
        BuildTracks();
    }

    public FilePlan Plan { get; private set; }
    /// <summary>Track rows; for a chain, each step's heading row followed by its tracks.</summary>
    public List<ResultRow> Tracks { get; } = [];
    /// <summary>While running a chain: "Step 2 of 2 · Light cleaner".</summary>
    public string StepText { get; private set; } = "";
    public bool Included { get; private set; }

    public override bool IsFile => true;
    public override bool HasChildren => Tracks.Count > 0;
    public bool WillRun => Included && Plan.ChangesSomething;

    /// <summary>How much this file counts in the progress: bytes written for a rewrite, a token amount for an edit.</summary>
    public long Weight => Plan.Action == FileAction.Rewrite ? Math.Max(Plan.Size, 1) : 4L << 20;

    [ObservableProperty] public partial RowStatus Status { get; set; }
    public string Stage { get; private set; } = "";
    private double _percent;
    public override double Percent => Status == RowStatus.Done ? 100 : _percent;
    public FileResult? Result { get; private set; }

    internal void SetIncluded(bool on, bool notify = true)
    {
        if (!Plan.ChangesSomething) on = false;
        if (Included == on) return;
        Included = on;
        Refresh();
        if (notify) Owner.SelectionChanged();
    }

    public override bool CanCheck => Plan.ChangesSomething && !Owner.IsRunningOrRan;
    public override bool? IsChecked
    {
        get => Included;
        set => SetIncluded(value == true);
    }

    /// <summary>The tracks a step works on (the file's own for a single task).</summary>
    public FilePlan StagePlan(int stage) => Plan.IsChain ? Plan.Stages[stage] : Plan;

    internal void SetOverride(int stage, int trackId, TrackAction action)
    {
        if (Plan.Info == null) return;
        var rec = StagePlan(stage).Tracks.FirstOrDefault(t => t.Track.Id == trackId)?.Recommended;
        if (rec == action) _overrides[stage].Remove(trackId); else _overrides[stage][trackId] = action;
        Replan();
    }

    internal void ResetOverrides()
    {
        foreach (var o in _overrides) o.Clear();
        Replan();
    }

    internal void Replan()
    {
        if (Plan.Info == null) return;
        bool was = Plan.ChangesSomething;
        Plan = Owner.Chain.Replan(Plan, _overrides);
        if (!was && Plan.ChangesSomething) Included = true;
        if (!Plan.ChangesSomething) Included = false;
        BuildTracks();
        Refresh();
        Owner.FileReplanned(this);
    }

    public bool HasOverrides => _overrides.Any(o => o.Count > 0);

    private void BuildTracks()
    {
        Tracks.Clear();
        if (!Plan.IsChain)
        {
            foreach (var t in Plan.Tracks) Tracks.Add(new TrackRow(Owner, this, t, 0));
            return;
        }
        for (int i = 0; i < Plan.Stages.Count; i++)
        {
            Tracks.Add(new StageRow(Owner, this, i));
            // A step with nothing to do shows only its heading; its tracks would just repeat the file.
            if (!Plan.Stages[i].ChangesSomething && _overrides[i].Count == 0) continue;
            foreach (var t in Plan.Stages[i].Tracks) Tracks.Add(new TrackRow(Owner, this, t, i));
        }
        foreach (var c in Plan.Loose) Tracks.Add(new LooseRow(Owner, this, c));
    }

    internal void SetStep(string text)
    {
        StepText = text;
        Refresh();
    }

    internal void SetProgress(string stage, double percent)
    {
        Status = RowStatus.Working;
        Stage = stage;
        _percent = percent;
        Refresh();
    }

    internal void SetResult(FileResult r)
    {
        Result = r;
        Status = r.Outcome switch
        {
            FileOutcome.Replaced or FileOutcome.Edited => RowStatus.Done,
            FileOutcome.Skipped or FileOutcome.Waiting => RowStatus.Skipped,
            FileOutcome.Stopped => RowStatus.Stopped,
            _ => RowStatus.Failed,
        };
        _percent = Status == RowStatus.Done ? 100 : 0;
        Refresh();
    }

    public override string SizeText => Format.Size(Plan.Size);
    public override string AfterText => Status == RowStatus.Done && Result != null ? Format.Size(Result.SizeAfter)
        : WillRun && Plan.Action == FileAction.Rewrite ? "≈ " + Format.Size(Plan.EstimatedSize) : "";

    public override string TracksText
    {
        get
        {
            var info = Plan.Info;
            if (info == null) return "";
            var parts = new List<string>();
            int v = info.Video.Count(), a = info.Audio.Count(), s = info.Subtitles.Count();
            // After every step: the last step that lists tracks sees what the earlier ones left.
            var steps = Plan.IsChain ? Plan.Stages.ToList() : [Plan];
            var last = steps.LastOrDefault(p => p.Tracks.Count > 0) ?? Plan;
            int a2 = last.Tracks.Count == 0 ? a : last.Tracks.Count(t => t.Track.Type == TrackType.Audio && t.Kept);
            int s2 = last.Tracks.Count == 0 ? s : last.Tracks.Count(t => t.Track.Type == TrackType.Subtitle && t.Kept);
            int conv = steps.Sum(p => p.Tracks.Count(t => t.Action == TrackAction.Convert));
            if (v > 0) parts.Add(v == 1 ? "video" : $"{v} video");
            parts.Add(a2 == a ? Format.Plural(a, "audio", "audio") : $"audio {a}→{a2}");
            if (s > 0 || s2 > 0) parts.Add(s2 == s ? Format.Plural(s, "sub") : $"subs {s}→{s2}");
            if (conv > 0) parts.Add($"{conv} to convert");
            if (Plan.Loose.Count > 0) parts.Add(Format.Plural(Plan.Loose.Count, "loose sub"));
            return string.Join(" · ", parts);
        }
    }

    public override string ActionText => Status switch
    {
        RowStatus.Working => (StepText.Length > 0 ? StepText + ": " : "") + $"{Stage}{(Stage is "Writing" or "Reading through" ? $" {_percent:0}%" : "")}",
        RowStatus.Done => Result?.Outcome == FileOutcome.Edited ? "Edited in place ✓" : "Replaced ✓",
        RowStatus.Failed => "Failed: " + Result?.Message,
        RowStatus.Stopped => "Stopped (original kept)",
        RowStatus.Skipped when Result?.Outcome == FileOutcome.Waiting => "Finished: takes its place when the original is free",
        RowStatus.Skipped when Plan.ChangesSomething => "Skipped",
        _ when Plan.ChangesSomething && !Included => "Left out: " + Plan.Why,
        _ when Plan.WontDirectPlay && !Plan.ChangesSomething => "Won't direct play: " + string.Join("; ", Plan.PlexIssues),
        _ when Plan.WontDirectPlay => Plan.Why + " · still won't direct play",
        _ => Plan.Why,
    };

    public override string ActionClass => Status switch
    {
        RowStatus.Done => "done",
        RowStatus.Failed => "error",
        _ when Plan.Action == FileAction.Failed => "error",
        _ when Plan.Action == FileAction.NotHandled => "quiet",
        _ when Plan.WontDirectPlay && !Plan.ChangesSomething => "warn",
        _ when !WillRun => "quiet",
        _ when Plan.Action == FileAction.InPlace => "inplace",
        _ => "rewrite",
    };

    public override bool ShowProgress => Status is RowStatus.Working or RowStatus.Done && WillRun;
    public override bool ProgressDone => Status == RowStatus.Done;

    public override string DetailTitle => Name;
    public override string DetailPath => Plan.Path;
    public override string DetailWhy => ResultsViewModel.ActionName(Plan.Action) + ": " + Plan.Why
        + (Plan.OnlyLoose ? ". The video itself isn't touched; only the subtitle files beside it are." : Plan.RewriteForLoose ? ". The video is written again to put the subtitles inside; the picture and sound are copied as they are." : "")
        + (Plan.Action == FileAction.InPlace && !Plan.OnlyLoose ? (Plan.IsChain ? ". Every step only edits the file's header — nothing is copied." : ". Only the file's header is rewritten — a few kilobytes, nothing is copied.") : "")
        + (Plan.Action == FileAction.Rewrite && !Plan.RewriteForLoose ? (Plan.IsChain
            ? ". The steps work one after the other on a copy in ReelPrep's working folder; the original is replaced once, after the last step's result is checked."
            : ". A new file is made in ReelPrep's working folder, checked, then swapped in.") : "");
    public override IReadOnlyList<string> DetailChanges =>
        [.. Plan.PlexIssues.Select(i => "Won't direct play: " + i), .. Plan.Changes(), .. Plan.Notes.Select(n => "Note: " + n)];
    public override string DetailResult => Result == null ? "" : Result.Message + (Result.KeptAt != null ? $" The original is kept at {Result.KeptAt}." : "");
}

public sealed partial class TrackRow : ResultRow
{
    public TrackRow(ResultsViewModel owner, FileRow file, TrackChange change, int stage)
        : base(owner, file.Parent, Label(change))
    {
        File = file;
        Change = change;
        Stage = stage;
    }

    /// <summary>Which step of the chain this track belongs to (0 for a single task).</summary>
    public int Stage { get; }

    public FileRow File { get; }
    public TrackChange Change { get; }
    public override bool IsTrack => true;
    public override Avalonia.Thickness Indent => new(4 + File.Depth * 18 + 17 + (File.Plan.IsChain ? 18 : 0), 0, 0, 0);

    public string TypeIcon => Change.Track.Type switch { TrackType.Audio => "audio", TrackType.Subtitle => "sub", TrackType.Video => "video", _ => "other" };
    public bool IsAudio => Change.Track.Type == TrackType.Audio;
    public bool IsSubtitle => Change.Track.Type == TrackType.Subtitle;
    public bool IsVideo => Change.Track.Type is TrackType.Video or TrackType.Other;

    private static string Label(TrackChange c) => $"{FilePlan.TypeName(c.Track)} {c.Track.TypeIndex + 1}";

    public override string SizeText => Change.Track.Bytes > 0 ? Format.Size(Change.Track.Bytes) : "";
    public override string AfterText => "";
    public override string TracksText => Change.Track.Describe();
    public override string ActionText => Change.ActionText + (Change.UserSet ? " (your choice)" : "");
    public override string ActionClass => Change.Action switch
    {
        TrackAction.Drop => "drop",
        TrackAction.Convert => "convert",
        _ when Change.Relabels => "inplace",
        _ => "quiet",
    };

    public bool CanChange => Change.Choices.Count > 1 && !Owner.IsRunningOrRan;

    /// <summary>Click on the action: the next choice (Keep ↔ Remove, Convert ↔ Copy).</summary>
    [RelayCommand]
    private void Cycle()
    {
        if (!CanChange) return;
        var choices = Change.Choices;
        var next = choices[(choices.ToList().IndexOf(Change.Action) + 1) % choices.Count];
        File.SetOverride(Stage, Change.Track.Id, next);
    }

    public override string DetailTitle => $"{Name} of {File.Name}" + (File.Plan.IsChain ? $" ({File.Plan.StageNames[Stage]})" : "");
    public override string DetailPath => Change.Track.Describe();
    public override string DetailWhy => Change.Why;
    public override IReadOnlyList<string> DetailChanges => Change.Action == TrackAction.Keep && !Change.Relabels ? ["Kept as it is"] : [Change.ActionText];

    public override IReadOnlyList<TrackChoice> TrackChoices => !CanChange ? [] : Change.Choices.Select(a => new TrackChoice(
        a switch { TrackAction.Drop => "Remove this track", TrackAction.Convert => "Convert this track", _ => Change.Choices.Contains(TrackAction.Convert) ? "Copy it as it is" : "Keep this track" },
        a == Change.Action,
        new RelayCommand(() => File.SetOverride(Stage, Change.Track.Id, a)))).ToList();
}

/// <summary>A subtitle file beside the video, under the video's tracks.</summary>
public sealed class LooseRow(ResultsViewModel owner, FileRow file, LooseChange change) : ResultRow(owner, file.Parent, change.Subtitle.Label)
{
    public override Avalonia.Thickness Indent => new(4 + file.Depth * 18 + 17, 0, 0, 0);
    public override string SizeText => Format.Size(change.Subtitle.Name.File.Size);
    public override string AfterText => "";
    public override string TracksText => "Loose · " + (change.Code == "und" ? "language unknown" : Language.Label(change.Code)) + (change.Forced ? " · forced" : change.Sdh ? " · SDH" : "")
        + (change.Subtitle.Facts is { Lines: > 0 } f ? $" · {f.Lines:N0} lines" : "");
    public override string ActionText => change.ActionText;
    public override string ActionClass => change.Action switch
    {
        LooseAction.Remove => "drop", LooseAction.Merge => "convert", LooseAction.Rename => "inplace", LooseAction.Check => "warn", _ => "quiet",
    };
    public override string DetailTitle => $"{Name}, beside {file.Name}";
    public override string DetailPath => change.Subtitle.Path;
    public override string DetailWhy => char.ToUpperInvariant(change.Why[0]) + change.Why[1..];
    public override IReadOnlyList<string> DetailChanges => change.Action == LooseAction.Check ? ["Left alone. Open it next to the video to see whether it fits."] : [change.ActionText];
}

/// <summary>For a chain: the heading of one step under a file ("Step 2 · Light cleaner"), above that step's tracks.</summary>
public sealed partial class StageRow : ResultRow
{
    public StageRow(ResultsViewModel owner, FileRow file, int index)
        : base(owner, file.Parent, $"Step {index + 1} · {file.Plan.StageNames[index]}")
    {
        File = file;
        Index = index;
    }

    public FileRow File { get; }
    public int Index { get; }
    public FilePlan Plan => File.Plan.Stages[Index];

    public bool IsStage => true;
    public override Avalonia.Thickness Indent => new(4 + File.Depth * 18 + 17, 0, 0, 0);

    public override string SizeText => "";
    public override string AfterText => Plan.Action == FileAction.Rewrite ? "≈ " + Format.Size(Plan.EstimatedSize) : "";
    public override string TracksText => Index == 0 ? "on the file as it is" : "on the result of step " + Index;
    public override string ActionText => Plan.ChangesSomething ? Plan.Why : Plan.Action == FileAction.NoChange ? "Nothing to do: " + Plan.Why : Plan.Why;
    public override string ActionClass => Plan.Action switch
    {
        FileAction.Rewrite => "rewrite",
        FileAction.InPlace => "inplace",
        FileAction.Failed => "error",
        _ => "quiet",
    };

    public override string DetailTitle => $"{Name} for {File.Name}";
    public override string DetailPath => File.Plan.Path;
    public override string DetailWhy => ResultsViewModel.ActionName(Plan.Action) + ": " + Plan.Why
        + (Index > 0 ? ". Planned on what the steps before it will leave; when the run gets here it is planned again on the real result." : ".");
    public override IReadOnlyList<string> DetailChanges => Plan.ChangesSomething ? [.. Plan.Changes(), .. Plan.Notes.Select(n => "Note: " + n)] : [];
}
