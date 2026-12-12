using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReelPrep.App.Services;
using ReelPrep.Core;
using ReelPrep.Core.Run;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.App.ViewModels;

/// <summary>A task in the sidebar: ticked tasks run on each file, in the order they're listed.</summary>
public sealed partial class TaskCard(IMediaTask task, string icon, object options) : ObservableObject
{
    public IMediaTask Task { get; } = task;
    public object Options { get; } = options;
    public string Icon { get; } = icon;
    public string Name => Task.Name;
    public string Description => Task.Description;
    public bool IsCleaner => Icon == "broom";
    public bool IsAudio => Icon == "audio";

    internal MainWindowViewModel? Owner { get; set; }

    [ObservableProperty] public partial bool IsChosen { get; set; }
    /// <summary>"Step 1", shown when more than one task is ticked.</summary>
    [ObservableProperty] public partial string StepText { get; set; } = "";
    [ObservableProperty] public partial bool CanMoveUp { get; set; }
    [ObservableProperty] public partial bool CanMoveDown { get; set; }

    partial void OnIsChosenChanged(bool value) => Owner?.TaskChoiceChanged(this);

    [RelayCommand]
    private void MoveUp() => Owner?.MoveTask(this, -1);

    [RelayCommand]
    private void MoveDown() => Owner?.MoveTask(this, 1);
}

public sealed partial class MainWindowViewModel : ObservableObject
{
    private CancellationTokenSource? _cts;
    private bool _loadingTasks;

    public MainWindowViewModel()
    {
        Settings = AppSettings.Load();
        Tools = new ToolSet(Settings.ToolPaths);
        Cleaner = Settings.Cleaner.Clone();
        Audio = Settings.Audio.Clone();
        Run = Settings.Run.Clone();
        LoadTasks();
        Folder = Settings.LastFolder ?? "";
        foreach (var f in Settings.RecentFolders) RecentFolders.Add(f);
        Activity.Add($"{DateTime.Now:HH:mm:ss}  ReelPrep {Installer.Version} ready.");
        InitProgress();
    }

    private void LoadTasks()
    {
        _loadingTasks = true;
        var cards = new List<TaskCard>
        {
            new(new LightCleanerTask(), "broom", Cleaner),
            new(new AudioConverterTask(), "audio", Audio),
        };
        // Listed (and run) in the order last used; new tasks go at the end.
        cards = cards.OrderBy(c => Settings.TaskOrder.IndexOf(c.Task.Id) is var i && i >= 0 ? i : int.MaxValue).ToList();
        var chosen = Settings.ChosenTasks.Count > 0 ? Settings.ChosenTasks : [Settings.TaskId ?? cards[0].Task.Id];
        foreach (var c in cards)
        {
            c.Owner = this;
            c.IsChosen = chosen.Contains(c.Task.Id);
            Tasks.Add(c);
        }
        if (!Tasks.Any(c => c.IsChosen)) Tasks[0].IsChosen = true;
        _loadingTasks = false;
        UpdateSteps();
    }
    public AppSettings Settings { get; }
    public ToolSet Tools { get; }
    public ObservableCollection<TaskCard> Tasks { get; } = [];
    public ObservableCollection<string> RecentFolders { get; } = [];
    public ObservableCollection<string> Activity { get; } = [];
    public CleanerOptions Cleaner { get; }
    public AudioOptions Audio { get; }
    public RunSettings Run { get; }

    // ---------- dialogs (set by the window) ----------
    public Func<string, string, string, Task<bool>>? ConfirmDialog { get; set; }
    public Func<FolderPickerViewModel, Task<bool>>? FolderPickerDialog { get; set; }
    public Func<ToolsViewModel, Task>? ToolsDialog { get; set; }
    public Func<KeptOriginalsViewModel, Task>? KeptOriginalsDialog { get; set; }
    public Func<MainWindowViewModel, Task<bool>>? OptionsDialog { get; set; }
    public Action? QuitApp { get; set; }

    // ---------- folder and task ----------

    [ObservableProperty] public partial string Folder { get; set; }
    [ObservableProperty] public partial ResultsViewModel? Results { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }
    [ObservableProperty] public partial bool IsAnalyzing { get; set; }
    [ObservableProperty] public partial bool IsRunning { get; set; }
    [ObservableProperty] public partial string? ReportDir { get; set; }

    /// <summary>The ticked tasks, in the order listed: what Analyze plans and Run carries out on each file.</summary>
    public TaskChain Chain => new((Tasks.Any(c => c.IsChosen) ? Tasks.Where(c => c.IsChosen) : Tasks.Take(1)).Select(c => new ChainStep(c.Task, c.Options)));
    public bool IsBusy => IsAnalyzing || IsRunning;
    public bool HasFolder => !string.IsNullOrWhiteSpace(Folder);
    public bool FolderIsNetwork => HasFolder && Paths.IsNetwork(Folder);
    public string FolderLabel => HasFolder ? (Path.GetFileName(Folder.TrimEnd('\\')) is { Length: > 0 } n ? n : Folder) : "Choose a folder";
    public string FolderSubtitle => HasFolder ? Folder : "A drive, a USB disk or a NAS share (\\\\server\\share)";
    public bool HasResults => Results != null;
    public bool ShowEmptyState => Results == null && !IsBusy;
    public bool CanAnalyze => HasFolder && !IsBusy;
    public bool CanRun => Results != null && !IsBusy && Results.ToRun().Count > 0;
    /// <summary>Show the light cleaner's options (it's ticked).</summary>
    public bool IsCleaner => Tasks.Any(c => c.IsChosen && c.Task is LightCleanerTask);
    public bool IsAudio => Tasks.Any(c => c.IsChosen && c.Task is AudioConverterTask);
    public bool IsChain => Tasks.Count(c => c.IsChosen) > 1;
    public string ChainName => Chain.Name;
    public bool HasReport => ReportDir != null;

    partial void OnFolderChanged(string value) => Notify(nameof(HasFolder), nameof(FolderIsNetwork), nameof(FolderLabel), nameof(FolderSubtitle), nameof(CanAnalyze), nameof(ReadThroughHint));
    partial void OnIsAnalyzingChanged(bool value) => NotifyState();
    partial void OnIsRunningChanged(bool value) => NotifyState();
    partial void OnReportDirChanged(string? value) => OnPropertyChanged(nameof(HasReport));

    partial void OnResultsChanged(ResultsViewModel? oldValue, ResultsViewModel? newValue)
    {
        if (oldValue != null) oldValue.Changed -= ResultsChanged;
        if (newValue != null) newValue.Changed += ResultsChanged;
        NotifyState();
        ResultsChanged();
    }

    // ---------- which tasks, in which order ----------

    /// <summary>Ticks exactly these tasks, in this order (the screenshot tool and tests use it).</summary>
    public void ChooseTasks(params Type[] order)
    {
        _loadingTasks = true;
        foreach (var c in Tasks) c.IsChosen = order.Contains(c.Task.GetType());
        for (int i = 0; i < order.Length; i++)
        {
            var card = Tasks.First(c => c.Task.GetType() == order[i]);
            Tasks.Move(Tasks.IndexOf(card), i);
        }
        _loadingTasks = false;
        TasksChanged();
    }

    internal void TaskChoiceChanged(TaskCard card)
    {
        if (_loadingTasks) return;
        if (!card.IsChosen && !Tasks.Any(c => c.IsChosen))
        {
            // One task at least: tick it again once this change is through (a change made inside it wouldn't reach the tick box).
            Avalonia.Threading.Dispatcher.UIThread.Post(() => card.IsChosen = true);
            return;
        }
        TasksChanged();
    }

    internal void MoveTask(TaskCard card, int by)
    {
        if (IsBusy) return;
        int from = Tasks.IndexOf(card), to = from + by;
        if (to < 0 || to >= Tasks.Count) return;
        Tasks.Move(from, to);
        TasksChanged();
    }

    private void TasksChanged()
    {
        UpdateSteps();
        Settings.ChosenTasks = Tasks.Where(c => c.IsChosen).Select(c => c.Task.Id).ToList();
        Settings.TaskOrder = Tasks.Select(c => c.Task.Id).ToList();
        Settings.TaskId = null;
        Settings.Save();
        // Different tasks, or another order, read and plan differently: the old results don't apply.
        if (Results != null && Results.Chain.Id != Chain.Id) Results = null;
        Notify(nameof(IsCleaner), nameof(IsAudio), nameof(IsChain), nameof(ChainName), nameof(MissingToolsText), nameof(HasMissingTools), nameof(TaskSummary));
    }

    private void UpdateSteps()
    {
        var chosen = Tasks.Where(c => c.IsChosen).ToList();
        foreach (var c in Tasks)
        {
            int i = chosen.IndexOf(c);
            c.StepText = chosen.Count > 1 && i >= 0 ? $"Step {i + 1}" : "";
            c.CanMoveUp = Tasks.IndexOf(c) > 0;
            c.CanMoveDown = Tasks.IndexOf(c) < Tasks.Count - 1;
        }
    }

    private void NotifyState() => Notify(nameof(IsBusy), nameof(HasResults), nameof(ShowEmptyState), nameof(CanAnalyze), nameof(CanRun));

    private void Notify(params string[] names)
    {
        foreach (var n in names) OnPropertyChanged(n);
    }

    private void ResultsChanged() => Notify(nameof(CanRun), nameof(SummaryText), nameof(SummaryDetail));

    public string TaskSummary => IsChain
        ? $"Each file goes through {Chain.Name}, in that order: every step works on the result of the one before, and the original is replaced once, at the end."
        : Chain.First.Description;

    // ---------- task options (changes re-plan the analyzed files at once) ----------

    public IReadOnlyList<string> AudioModes { get; } =
    [
        "Smart Plex: stereo → AAC 256k, surround → AC3 640k (7.1 → 5.1)",
        "Universal AAC stereo 256k (surround is mixed down)",
        "AC3 surround 640k (keeps up to 5.1)",
        "Custom AAC",
        "Custom AC3",
    ];

    public int AudioModeIndex
    {
        get => (int)Audio.Mode;
        set { Audio.Mode = (AudioMode)value; OptionsChanged(); Notify(nameof(IsCustomAac), nameof(IsCustomAc3)); }
    }

    public bool IsCustomAac => Audio.Mode == AudioMode.CustomAac;
    public bool IsCustomAc3 => Audio.Mode == AudioMode.CustomAc3;

    public decimal AacKbps
    {
        get => Audio.AacKbps;
        set { Audio.AacKbps = (int)Math.Clamp(value, 32, 1536); OptionsChanged(); }
    }

    public decimal Ac3Kbps
    {
        get => Audio.Ac3Kbps;
        set { Audio.Ac3Kbps = (int)Math.Clamp(value, 32, 640); OptionsChanged(); }
    }

    public bool ForceStereo
    {
        get => Audio.ForceStereo;
        set { Audio.ForceStereo = value; OptionsChanged(); }
    }

    public bool SkipCompatible
    {
        get => Audio.SkipCompatible;
        set { Audio.SkipCompatible = value; OptionsChanged(); }
    }

    public IReadOnlyList<string> Languages { get; } = ["English", "French", "German", "Spanish", "Italian", "Portuguese", "Japanese", "Russian", "Arabic", "Hindi"];
    private static readonly string[] LanguageCodes = ["eng", "fre", "ger", "spa", "ita", "por", "jpn", "rus", "ara", "hin"];

    public int LanguageIndex
    {
        get => Math.Max(0, Array.IndexOf(LanguageCodes, Cleaner.Language));
        set { Cleaner.Language = LanguageCodes[Math.Clamp(value, 0, LanguageCodes.Length - 1)]; OptionsChanged(); }
    }

    public bool KeepOriginalAudio
    {
        get => Cleaner.KeepOriginalAudio;
        set { Cleaner.KeepOriginalAudio = value; OptionsChanged(); }
    }

    private void OptionsChanged()
    {
        Settings.Cleaner = Cleaner.Clone();
        Settings.Audio = Audio.Clone();
        Settings.Save();
        if (Results != null && !IsBusy && !Results.IsRunningOrRan) Results.ReplanAll();
    }

    // ---------- what happens to originals ----------

    public bool KeepOriginals
    {
        get => Run.KeepOriginals;
        set { Run.KeepOriginals = value; SaveRun(); Notify(nameof(DeleteOriginals), nameof(OriginalsText), nameof(SummaryDetail)); }
    }

    public bool DeleteOriginals
    {
        get => !Run.KeepOriginals;
        set => KeepOriginals = !value;
    }

    public IReadOnlyList<string> ReadThroughModes { get; } = ["Off", "Local and USB drives only", "Always (also network shares)"];

    public int ReadThroughIndex
    {
        get => (int)Run.ReadThrough;
        set { Run.ReadThrough = (ReadThroughMode)value; SaveRun(); OnPropertyChanged(nameof(ReadThroughHint)); }
    }

    public string ReadThroughHint => Run.ReadThrough switch
    {
        ReadThroughMode.Off => "Each new file gets the structure check only (tracks, codecs, names, length).",
        ReadThroughMode.LocalOnly when FolderIsNetwork => "This folder is on the network: the full read-through is skipped (it would read every file a second time).",
        _ => "After the structure check, each new file is read once end to end before it replaces the original.",
    };

    public string OriginalsText => Run.KeepOriginals
        ? $"Originals are kept in .reelprep\\originals next to your videos, and deleted after {Settings.KeepDays} days or when you empty them."
        : "Originals are deleted as soon as the new file is checked and in place.";

    private void SaveRun()
    {
        Settings.Run = Run.Clone();
        Settings.Save();
    }

    // ---------- tools ----------

    public bool HasMissingTools => Chain.AnalyzeTools.Concat(Chain.RunTools).Any(t => !Tools.Has(t)) && ToolsChecked;
    public string MissingToolsText
    {
        get
        {
            var missing = Chain.AnalyzeTools.Concat(Chain.RunTools).Distinct().Where(t => !Tools.Has(t)).Select(t => ToolLocator.Package(t)).Distinct()
                .Select(ToolLocator.PackageName).ToList();
            return missing.Count == 0 ? "" : $"The {Chain.Name.ToLowerInvariant()} needs {string.Join(" and ", missing)}, which isn't installed.";
        }
    }

    [ObservableProperty] public partial bool ToolsChecked { get; set; }

    public async Task StartAsync()
    {
        await Tools.RefreshAsync();
        ToolsChecked = true;
        Notify(nameof(HasMissingTools), nameof(MissingToolsText));
        foreach (var t in Tools.All.Where(t => t.Found).GroupBy(t => t.Package).Select(g => g.First()))
            Log($"{ToolLocator.PackageName(t.Package)} {t.Version}: {Path.GetDirectoryName(t.Path)}");
        // Kept originals past their time go now.
        await System.Threading.Tasks.Task.Run(PurgeOldOriginals);
    }

    private void PurgeOldOriginals()
    {
        foreach (var root in Settings.KeptRoots.ToList())
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                int n = Originals.Delete(root, olderThanDays: Settings.KeepDays);
                if (n > 0) Avalonia.Threading.Dispatcher.UIThread.Post(() => Log($"Deleted {Format.Plural(n, "kept original")} older than {Settings.KeepDays} days in {root}."));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    [RelayCommand]
    private async Task OpenTools()
    {
        if (ToolsDialog == null) return;
        var vm = new ToolsViewModel(Tools, Settings);
        await ToolsDialog(vm);
        Settings.ToolPaths = new Dictionary<ToolId, string>(Tools.Chosen);
        Settings.Save();
        Notify(nameof(HasMissingTools), nameof(MissingToolsText));
    }

    // ---------- folder ----------

    [RelayCommand]
    private async Task ChooseFolder()
    {
        if (FolderPickerDialog == null || IsBusy) return;
        var picker = new FolderPickerViewModel(Folder, Settings.RecentFolders);
        if (!await FolderPickerDialog(picker) || string.IsNullOrWhiteSpace(picker.Path)) return;
        UseFolder(picker.Path);
    }

    [RelayCommand]
    private void UseRecent(string folder) => UseFolder(folder);

    public void UseFolder(string folder)
    {
        if (IsBusy) return;
        try { folder = Paths.Normalize(folder); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { Error = ex.Message; return; }
        bool changed = !folder.Equals(Folder, StringComparison.OrdinalIgnoreCase);
        Folder = folder;
        Settings.Remember(folder);
        Settings.Save();
        RecentFolders.Clear();
        foreach (var f in Settings.RecentFolders) RecentFolders.Add(f);
        if (changed) Results = null;
        Error = null;
    }

    // ---------- analyze ----------

    [RelayCommand]
    private async Task Analyze()
    {
        if (!CanAnalyze) return;
        Error = null;
        ReportDir = null;
        LastRunText = null;
        if (Chain.AnalyzeTools.Any(t => !Tools.Has(t)))
        {
            await Tools.RefreshAsync();
            Notify(nameof(HasMissingTools), nameof(MissingToolsText));
            if (Chain.AnalyzeTools.Any(t => !Tools.Has(t))) { Error = MissingToolsText + " Install it from the banner above, or Tools → External tools."; return; }
        }
        _cts = new CancellationTokenSource();
        IsAnalyzing = true;
        Results = null;
        BeginAnalyzeProgress();
        var started = DateTime.Now;
        var chain = Chain;
        Log($"Analyzing {Folder} for the {chain.Name.ToLowerInvariant()}…");
        try
        {
            var result = await Analyzer.AnalyzeAsync(Folder, chain, Tools, OnAnalyzeProgress, OnPlanned, _cts.Token);
            foreach (var line in result.Recovered) Log(line);
            foreach (var old in result.Scan.OldScriptFolders) Log($"Skipped a folder left by the old scripts: {old}");
            foreach (var err in result.Scan.Errors.Take(20)) Log("Couldn't read " + err);
            Results = new ResultsViewModel(result, chain);
            Log($"Analyzed {Format.Plural(result.Plans.Count, "video")} in {Format.Duration(DateTime.Now - started)}. {SummaryText}");
        }
        catch (OperationCanceledException) { Log("Analyze stopped."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ToolMissingException or ArgumentException)
        {
            Error = ex.Message;
            Log("Analyze failed: " + ex.Message);
        }
        finally
        {
            EndProgress();
            IsAnalyzing = false;
            _cts.Dispose();
            _cts = null;
        }
    }

    // ---------- run ----------

    [RelayCommand]
    private async Task RunTask()
    {
        if (!CanRun || Results == null) return;
        var files = Results.ToRun();
        int header = files.Count(f => f.Plan.Action == FileAction.InPlace);
        int rewrite = files.Count(f => f.Plan.Action == FileAction.Rewrite);
        long written = files.Where(f => f.Plan.Action == FileAction.Rewrite).Sum(f => f.Plan.EstimatedSize);
        var chain = Results.Chain;

        if (chain.RunTools.Any(t => !Tools.Has(t)))
        {
            await Tools.RefreshAsync();
            Notify(nameof(HasMissingTools), nameof(MissingToolsText));
            if (chain.RunTools.Any(t => !Tools.Has(t))) { Error = MissingToolsText; return; }
        }

        if (ConfirmDialog != null)
        {
            var lines = new List<string>();
            if (!chain.IsSingle) lines.Add($"• Each file goes through {chain.Name}, in that order. Every step works on the result of the one before, on a copy in .reelprep\\work; the original is replaced once, after the last step's check.");
            if (header > 0) lines.Add($"• {Format.Plural(header, "file")} edited in place: only the header changes, nothing is copied.");
            if (rewrite > 0) lines.Add($"• {Format.Plural(rewrite, "file")} rewritten (about {Format.Size(written)} written). Each new file is checked, then replaces its original straight away.");
            lines.Add(Run.KeepOriginals
                ? $"• Replaced originals are kept in .reelprep\\originals in {Folder} (deleted after {Settings.KeepDays} days, or when you empty them)."
                : "• Replaced originals are deleted as soon as the new file is checked and in place.");
            if (FolderIsNetwork && rewrite > 0) lines.Add("• This folder is on the network: every rewritten file travels to this PC and back.");
            if (!await ConfirmDialog($"{chain.Name}: change {Format.Plural(files.Count, "file")}?", string.Join("\n", lines), "Run")) return;
        }

        Error = null;
        _cts = new CancellationTokenSource();
        IsRunning = true;
        Results.IsRunningOrRan = true;
        var start = DateTime.Now;
        using var report = new RunReport(chain.FileName, Folder, Runner.Describe(chain, Run), start);
        ReportDir = report.Dir;
        var runner = new Runner(chain, Tools, Results.RootPath, Run, report);
        BeginRunProgress(files);
        runner.Progress += OnRunProgress;
        runner.StepStarted += OnStepStarted;
        Log($"Running the {chain.Name.ToLowerInvariant()} on {Format.Plural(files.Count, "file")}. Report: {report.Dir}");
        int ok = 0, failed = 0, stopped = 0;
        bool keptAny = false;
        try
        {
            foreach (var row in files)
            {
                if (_cts.IsCancellationRequested) { row.SetResult(new FileResult(FileOutcome.Stopped, "Not started: the run was stopped.", row.Plan.Path, row.Plan.Size)); stopped++; continue; }
                FileStarted(row);
                var result = await runner.RunFileAsync(row.Plan, _cts.Token);
                row.SetResult(result);
                Results.RefreshParents(row);
                FileFinished(row, result);
                if (result.Ok) ok++;
                else if (result.Outcome == FileOutcome.Stopped) stopped++;
                else if (result.Outcome == FileOutcome.Failed) { failed++; Log($"Failed: {row.Name}: {result.Message}"); }
                if (result.KeptAt != null) keptAny = true;
            }
        }
        finally
        {
            runner.Progress -= OnRunProgress;
            runner.StepStarted -= OnStepStarted;
            EndProgress();
            IsRunning = false;
            _cts.Dispose();
            _cts = null;
            if (keptAny && !Settings.KeptRoots.Contains(Results.RootPath, StringComparer.OrdinalIgnoreCase))
            {
                Settings.KeptRoots.Add(Results.RootPath);
                Settings.Save();
            }
            Results.RefreshAll();
            ResultsChanged();
        }
        LastRunText = $"{Format.Plural(ok, "file")} done" + (failed > 0 ? $", {failed} failed" : "") + (stopped > 0 ? $", {stopped} not done (stopped)" : "")
                      + $" in {Format.Duration(DateTime.Now - start)}.";
        Log(LastRunText);
        if (failed > 0) Results.Filter = ResultFilter.Problems;
    }

    [ObservableProperty] public partial string? LastRunText { get; set; }

    partial void OnLastRunTextChanged(string? value) => ResultsChanged();

    [RelayCommand]
    private void Stop()
    {
        if (_cts == null || _cts.IsCancellationRequested) return;
        _cts.Cancel();
        Log(IsRunning ? "Stopping: the file being written is thrown away, its original stays as it was." : "Stopping…");
    }

    /// <summary>Asked when the window is closed during a run.</summary>
    public async Task<bool> CanCloseAsync()
    {
        if (!IsBusy) return true;
        if (ConfirmDialog != null && !await ConfirmDialog("Stop and close?", IsRunning
                ? "A file is being processed. Closing stops it: the unfinished new file is deleted and its original stays as it was. Files already done stay done."
                : "Analyze is still reading files.", "Stop and close"))
            return false;
        Stop();
        return true;
    }

    // ---------- summary ----------

    public string SummaryText
    {
        get
        {
            if (Results == null) return "";
            var r = Results;
            var parts = new List<string>();
            if (r.InPlaceCount > 0) parts.Add($"{r.InPlaceCount} header-only");
            if (r.RewriteCount > 0) parts.Add($"{r.RewriteCount} to rewrite");
            if (r.NoChangeCount > 0) parts.Add($"{r.NoChangeCount} already fine");
            if (r.SkippedCount > 0) parts.Add($"{r.SkippedCount} skipped");
            if (r.ProblemsCount > 0) parts.Add($"{r.ProblemsCount} unreadable");
            return $"{Format.Plural(r.AllCount, "video")}: " + string.Join(", ", parts) + ".";
        }
    }

    public string SummaryDetail
    {
        get
        {
            if (Results == null) return "";
            var run = Results.ToRun();
            if (Results.IsRunningOrRan && LastRunText != null)
                return "Last run: " + LastRunText + (run.Count > 0 ? $" {Format.Plural(run.Count, "file")} can be run again." : " Analyze again (F5) to check the folder.");
            if (run.Count == 0) return "Nothing selected to change.";
            var rewrites = run.Where(f => f.Plan.Action == FileAction.Rewrite).ToList();
            long before = rewrites.Sum(f => f.Plan.Size), after = rewrites.Sum(f => f.Plan.EstimatedSize);
            var s = $"Selected: {Format.Plural(run.Count, "file")}";
            if (rewrites.Count > 0)
            {
                s += $" · {Format.Size(after)} to write";
                long diff = before - after;
                if (Math.Abs(diff) > 1 << 20) s += diff > 0 ? $" · saves ≈ {Format.Size(diff)}" : $" · grows ≈ {Format.Size(-diff)}";
                if (Paths.FreeBytes(Folder) is { } free)
                {
                    long biggest = rewrites.Max(f => Math.Max(f.Plan.Size, f.Plan.EstimatedSize));
                    s += $" · {Format.Size(free)} free (needs {Format.Size(biggest)} at a time)";
                }
            }
            return s;
        }
    }

    // ---------- other menu commands ----------

    [RelayCommand]
    private void OpenReport()
    {
        if (ReportDir != null) OpenInExplorer(ReportDir);
    }

    [RelayCommand]
    private void OpenReports() => OpenInExplorer(Directory.CreateDirectory(Path.Join(Paths.DataDir, "runs")).FullName);

    [RelayCommand]
    private void OpenFolder()
    {
        if (HasFolder) OpenInExplorer(Folder);
    }

    [RelayCommand]
    private void ShowInExplorer(ResultRow? row)
    {
        var path = row switch { FileRow f => f.Result?.Output ?? f.Plan.Path, FolderRow d => d.Path, TrackRow t => t.File.Plan.Path, _ => null };
        if (path == null) return;
        if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        else if (Directory.Exists(path)) OpenInExplorer(path);
    }

    private static void OpenInExplorer(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    [RelayCommand]
    private async Task OpenKeptOriginals()
    {
        if (KeptOriginalsDialog == null) return;
        var roots = Settings.KeptRoots.ToList();
        if (HasFolder && !roots.Contains(Folder, StringComparer.OrdinalIgnoreCase)) roots.Insert(0, Folder);
        var vm = new KeptOriginalsViewModel(roots, ConfirmDialog, Settings.KeepDays);
        await KeptOriginalsDialog(vm);
    }

    [RelayCommand]
    private async Task ProgramOptions()
    {
        if (OptionsDialog == null) return;
        if (await OptionsDialog(this))
        {
            Settings.Save();
            Notify(nameof(OriginalsText), nameof(KeepOriginals), nameof(DeleteOriginals), nameof(ReadThroughIndex), nameof(ReadThroughHint));
        }
    }

    public string InstallMenuText => Installer.RunningInstalled ? "Installed (reinstall shortcuts)" : "Install ReelPrep on this PC…";

    [RelayCommand]
    private async Task Install()
    {
        if (!Installer.IsSupported) return;
        if (!Installer.RunningInstalled && ConfirmDialog != null &&
            !await ConfirmDialog("Install ReelPrep?", $"ReelPrep will be copied to {Installer.InstallDir}, with Start menu and desktop shortcuts and an entry in Settings → Apps (to uninstall). No admin rights needed. The installed copy opens when this one closes.", "Install"))
            return;
        try
        {
            Installer.Install(desktopShortcut: true);
            Log($"Installed to {Installer.InstallDir}.");
            if (!Installer.RunningInstalled && !IsBusy)
            {
                Installer.StartInstalledOnExit = true;
                QuitApp?.Invoke();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Error = "Couldn't install: " + ex.Message;
        }
    }

    [RelayCommand]
    private void Quit() => QuitApp?.Invoke();

    public void Log(string line)
    {
        Activity.Add($"{DateTime.Now:HH:mm:ss}  {line}");
        while (Activity.Count > 500) Activity.RemoveAt(0);
    }
}
