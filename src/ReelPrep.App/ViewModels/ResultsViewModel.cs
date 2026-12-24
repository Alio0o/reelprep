using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReelPrep.Core.Run;
using ReelPrep.Core.Subtitles;
using ReelPrep.Core.Tasks;

namespace ReelPrep.App.ViewModels;

public enum ResultFilter { Changes, InPlace, Rewrite, NoChange, Skipped, Problems, WontDirectPlay, CheckSubtitles, All }

/// <summary>The analyzed folder as a tree (folders → files → tracks), filtered by the chips above it.</summary>
public sealed partial class ResultsViewModel : ObservableObject
{
    private readonly FolderRow _root;
    private bool _building;

    public ResultsViewModel(AnalyzeResult result, TaskChain chain)
    {
        Chain = chain;
        Source = result;
        RootPath = result.Root;
        _root = new FolderRow(this, null, System.IO.Path.GetFileName(result.Root), result.Root);
        _building = true;
        foreach (var plan in result.Plans) Add(plan);
        Sort(_root);
        _building = false;
        Filter = Count(f => f.Plan.ChangesSomething) > 0 ? ResultFilter.Changes : ResultFilter.All;
        Rebuild();
    }

    /// <summary>The task, or tasks in order, these results were analyzed for.</summary>
    public TaskChain Chain { get; }
    /// <summary>The analysis these results came from (its plans are the files as Analyze planned them).</summary>
    public AnalyzeResult Source { get; }
    public string RootPath { get; }
    public ObservableCollection<ResultRow> Rows { get; } = [];
    public IEnumerable<FileRow> Files => _root.AllFiles;

    [ObservableProperty] public partial ResultRow? Selected { get; set; }
    [ObservableProperty] public partial ResultFilter Filter { get; set; }

    /// <summary>Set while running and after: tick boxes and track choices are locked, progress shows.</summary>
    public bool IsRunningOrRan
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            RefreshAll();
        }
    }

    private void Add(FilePlan plan)
    {
        var rel = System.IO.Path.GetRelativePath(RootPath, plan.Path);
        var parts = rel.Split('\\');
        var folder = _root;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            var next = folder.Folders.FirstOrDefault(f => f.Name.Equals(parts[i], StringComparison.OrdinalIgnoreCase));
            if (next == null)
            {
                next = new FolderRow(this, folder, parts[i], System.IO.Path.Join(folder.Path, parts[i]));
                next.IsExpanded = true;
                folder.Folders.Add(next);
            }
            folder = next;
        }
        folder.Files.Add(new FileRow(this, folder, plan));
    }

    private static void Sort(FolderRow f)
    {
        f.Folders.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        f.Files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        foreach (var sub in f.Folders) Sort(sub);
    }

    // ---------- filter chips ----------

    public bool Matches(FileRow f) => Filter switch
    {
        ResultFilter.Changes => f.Plan.ChangesSomething,
        ResultFilter.InPlace => f.Plan.Action == FileAction.InPlace,
        ResultFilter.Rewrite => f.Plan.Action == FileAction.Rewrite,
        ResultFilter.NoChange => f.Plan.Action == FileAction.NoChange,
        ResultFilter.Skipped => f.Plan.Action == FileAction.NotHandled,
        ResultFilter.Problems => f.Plan.Action == FileAction.Failed || f.Status is RowStatus.Failed,
        ResultFilter.WontDirectPlay => f.Plan.WontDirectPlay,
        ResultFilter.CheckSubtitles => HasDoubt(f),
        _ => true,
    };

    private int Count(Func<FileRow, bool> p) => _root.AllFiles.Count(p);

    public int ChangesCount => Count(f => f.Plan.ChangesSomething);
    public int InPlaceCount => Count(f => f.Plan.Action == FileAction.InPlace);
    public int RewriteCount => Count(f => f.Plan.Action == FileAction.Rewrite);
    public int NoChangeCount => Count(f => f.Plan.Action == FileAction.NoChange);
    public int SkippedCount => Count(f => f.Plan.Action == FileAction.NotHandled);
    public int ProblemsCount => Count(f => f.Plan.Action == FileAction.Failed || f.Status == RowStatus.Failed);
    public int AllCount => Count(_ => true);
    public int WontDirectPlayCount => Count(f => f.Plan.WontDirectPlay);
    private static bool HasDoubt(FileRow f) => f.Plan.Loose.Any(c => c.Action == LooseAction.Check);
    public int CheckSubtitlesCount => Count(HasDoubt);
    public bool HasCheckSubtitles => CheckSubtitlesCount > 0;
    public bool IsCheckSubtitles { get => Filter == ResultFilter.CheckSubtitles; set { if (value) Filter = ResultFilter.CheckSubtitles; } }
    public bool HasWontDirectPlay => WontDirectPlayCount > 0;
    public bool IsWontDirectPlay { get => Filter == ResultFilter.WontDirectPlay; set { if (value) Filter = ResultFilter.WontDirectPlay; } }

    public bool IsChanges { get => Filter == ResultFilter.Changes; set { if (value) Filter = ResultFilter.Changes; } }
    public bool IsInPlace { get => Filter == ResultFilter.InPlace; set { if (value) Filter = ResultFilter.InPlace; } }
    public bool IsRewrite { get => Filter == ResultFilter.Rewrite; set { if (value) Filter = ResultFilter.Rewrite; } }
    public bool IsNoChange { get => Filter == ResultFilter.NoChange; set { if (value) Filter = ResultFilter.NoChange; } }
    public bool IsSkipped { get => Filter == ResultFilter.Skipped; set { if (value) Filter = ResultFilter.Skipped; } }
    public bool IsProblems { get => Filter == ResultFilter.Problems; set { if (value) Filter = ResultFilter.Problems; } }
    public bool IsAll { get => Filter == ResultFilter.All; set { if (value) Filter = ResultFilter.All; } }

    partial void OnFilterChanged(ResultFilter value)
    {
        foreach (var n in new[] { nameof(IsChanges), nameof(IsInPlace), nameof(IsRewrite), nameof(IsNoChange), nameof(IsSkipped), nameof(IsProblems), nameof(IsWontDirectPlay), nameof(IsCheckSubtitles), nameof(IsAll) })
            OnPropertyChanged(n);
        Rebuild();
    }

    public string EmptyText => Filter switch
    {
        ResultFilter.Changes => "Nothing to change here: every file is already as it should be.",
        ResultFilter.Problems => "No problems.",
        ResultFilter.WontDirectPlay => "Every file plays directly in Plex.",
        _ => "No files in this view.",
    };

    public bool HasRows => Rows.Count > 0;

    // ---------- the flattened list ----------

    public void Rebuild()
    {
        if (_building) return;
        var selected = Selected;
        var list = new List<ResultRow>();
        foreach (var f in _root.Folders) AddFolder(f, list);
        foreach (var f in _root.Files) AddFile(f, list);
        Rows.Clear();
        foreach (var r in list) Rows.Add(r);
        if (selected != null && list.Contains(selected)) Selected = selected;
        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(EmptyText));
    }

    private void AddFolder(FolderRow folder, List<ResultRow> list)
    {
        if (!folder.AllFiles.Any(Matches)) return;
        list.Add(folder);
        if (!folder.IsExpanded) return;
        foreach (var f in folder.Folders) AddFolder(f, list);
        foreach (var f in folder.Files) AddFile(f, list);
    }

    private void AddFile(FileRow file, List<ResultRow> list)
    {
        if (!Matches(file)) return;
        list.Add(file);
        if (file.IsExpanded) list.AddRange(file.Tracks);
    }

    [RelayCommand]
    private void ExpandAll() => SetExpanded(true, files: true);

    [RelayCommand]
    private void CollapseAll() => SetExpanded(false, files: true);

    private void SetExpanded(bool open, bool files)
    {
        _building = true;
        foreach (var f in AllFolders(_root)) f.IsExpanded = open || f.Depth == 0;
        if (files) foreach (var f in _root.AllFiles) f.IsExpanded = open && f.Plan.ChangesSomething;
        _building = false;
        Rebuild();
    }

    private static IEnumerable<FolderRow> AllFolders(FolderRow f) => f.Folders.Concat(f.Folders.SelectMany(AllFolders));

    [RelayCommand]
    private void ClearSelection() => Selected = null;

    [RelayCommand]
    private void IncludeAll() => SetAll(true);

    [RelayCommand]
    private void IncludeNone() => SetAll(false);

    private void SetAll(bool on)
    {
        foreach (var f in _root.AllFiles) f.SetIncluded(on, notify: false);
        SelectionChanged();
    }

    // ---------- changes ----------

    /// <summary>A file's tick box or plan changed: update the folder rows, counts and summary.</summary>
    internal void SelectionChanged()
    {
        RefreshAll();
        Changed?.Invoke();
    }

    internal void FileReplanned(FileRow row)
    {
        if (_building) return; // planning every file again: refreshed once, at the end (not once per file)
        Rebuild();
        if (Selected is TrackRow t && t.File == row)
            Selected = row.Tracks.OfType<TrackRow>().FirstOrDefault(x => x.Stage == t.Stage && x.Change.Track.Id == t.Change.Track.Id) ?? (ResultRow)row;
        SelectionChanged();
    }

    /// <summary>The task options changed: plan every file again (no re-reading needed).</summary>
    public void ReplanAll()
    {
        _building = true;
        foreach (var f in _root.AllFiles) f.Replan();
        _building = false;
        Rebuild();
        SelectionChanged();
    }

    public void RefreshAll()
    {
        foreach (var f in AllFolders(_root)) f.Refresh();
        foreach (var f in _root.AllFiles)
        {
            f.Refresh();
            foreach (var t in f.Tracks) t.Refresh();
        }
        foreach (var n in new[] { nameof(ChangesCount), nameof(InPlaceCount), nameof(RewriteCount), nameof(NoChangeCount), nameof(SkippedCount), nameof(ProblemsCount), nameof(AllCount), nameof(CheckSubtitlesCount), nameof(HasCheckSubtitles) })
            OnPropertyChanged(n);
    }

    /// <summary>Refreshes the folders above a file (progress bars while running).</summary>
    internal void RefreshParents(FileRow f)
    {
        for (var p = f.Parent; p != null; p = p.Parent) p.Refresh();
    }

    public event Action? Changed;

    /// <summary>Ticked files with something to do that are not done yet (after a run: the failed and stopped ones).</summary>
    public List<FileRow> ToRun() => _root.AllFiles.Where(f => f.WillRun && f.Status is not (RowStatus.Done or RowStatus.Skipped)).ToList();

    public static string ActionName(FileAction a) => a switch
    {
        FileAction.InPlace => "Quick edit",
        FileAction.Rewrite => "Rewrite",
        FileAction.NoChange => "Already fine",
        FileAction.NotHandled => "Skipped",
        _ => "Problem",
    };

    partial void OnSelectedChanged(ResultRow? value) => OnPropertyChanged(nameof(HasSelection));
    public bool HasSelection => Selected != null;
}
