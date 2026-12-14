using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using ReelPrep.Core.Run;
using ReelPrep.Core.Tasks;

namespace ReelPrep.App.ViewModels;

/// <summary>
/// The live progress card. Background threads (the probes, the tools' output readers) only write counters; a timer on
/// the UI thread turns them into text four times a second, so a busy tool never floods the window.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private DispatcherTimer? _timer;
    private readonly object _gate = new();

    // Analyze
    private string _stage = "", _current = "";
    private int _found, _read, _total, _folders, _planHeader, _planRewrite, _planFine, _planOther;
    private long _foundBytes;

    // Run
    private List<FileRow> _runFiles = [];
    private FileRow? _runCurrent;
    private string _runStage = "", _runStepText = "";
    private int _runStep;
    private double _runPercent;
    private long _weightDone, _weightTotal, _dataDone, _dataTotal;
    private int _filesDone, _filesFailed;
    private DateTime _runStart;

    [ObservableProperty] public partial string ProgressTitle { get; set; }
    [ObservableProperty] public partial string ProgressText { get; set; }
    [ObservableProperty] public partial double ProgressValue { get; set; }
    [ObservableProperty] public partial bool ProgressIndeterminate { get; set; }
    [ObservableProperty] public partial string ProgressPercentText { get; set; }

    // Analyze card: found, read, and what's been planned so far
    [ObservableProperty] public partial string FoundText { get; set; }
    [ObservableProperty] public partial string FoundFolder { get; set; }
    [ObservableProperty] public partial bool FoundDone { get; set; }
    [ObservableProperty] public partial string ReadText { get; set; }
    [ObservableProperty] public partial double ReadValue { get; set; }
    [ObservableProperty] public partial string TallyHeader { get; set; }
    [ObservableProperty] public partial string TallyRewrite { get; set; }
    [ObservableProperty] public partial string TallyFine { get; set; }
    [ObservableProperty] public partial string TallyOther { get; set; }

    // Run card
    [ObservableProperty] public partial string FilesText { get; set; }
    [ObservableProperty] public partial string DataText { get; set; }
    [ObservableProperty] public partial string SpeedText { get; set; }
    [ObservableProperty] public partial string EtaText { get; set; }
    [ObservableProperty] public partial string CurrentFileText { get; set; }
    [ObservableProperty] public partial string CurrentStageText { get; set; }
    [ObservableProperty] public partial double CurrentPercent { get; set; }
    [ObservableProperty] public partial bool CurrentHasBar { get; set; }

    private void InitProgress()
    {
        ProgressTitle = ProgressText = ProgressPercentText = "";
        FoundText = FoundFolder = ReadText = TallyHeader = TallyRewrite = TallyFine = TallyOther = "";
        FilesText = DataText = SpeedText = EtaText = CurrentFileText = CurrentStageText = "";
    }

    private void StartTimer()
    {
        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Tick());
        _timer.Start();
    }

    // ---------- analyze ----------

    private void BeginAnalyzeProgress()
    {
        lock (_gate)
        {
            _stage = "Looking for videos";
            _current = "";
            _found = _read = _total = _folders = _planHeader = _planRewrite = _planFine = _planOther = 0;
            _foundBytes = 0;
        }
        FoundDone = false;
        ProgressTitle = "Analyzing";
        Tick();
        StartTimer();
    }

    private void OnAnalyzeProgress(AnalyzeProgress p)
    {
        lock (_gate)
        {
            _stage = p.Stage;
            _current = p.Current;
            if (p.Scan != null)
            {
                _found = p.Scan.Files;
                _foundBytes = p.Scan.Bytes;
                _folders = p.Scan.Folders;
            }
            else
            {
                _read = p.Done;
                _total = p.Total;
            }
        }
    }

    private void OnPlanned(FilePlan plan)
    {
        switch (plan.Action)
        {
            case FileAction.InPlace: Interlocked.Increment(ref _planHeader); break;
            case FileAction.Rewrite: Interlocked.Increment(ref _planRewrite); break;
            case FileAction.NoChange: Interlocked.Increment(ref _planFine); break;
            default: Interlocked.Increment(ref _planOther); break;
        }
    }

    // ---------- run ----------

    private void BeginRunProgress(List<FileRow> files)
    {
        lock (_gate)
        {
            _runFiles = files;
            _runCurrent = null;
            _runStage = "";
            _runPercent = 0;
            _weightDone = 0;
            _weightTotal = files.Sum(f => f.Weight);
            _dataDone = 0;
            _dataTotal = files.Where(f => f.Plan.Action == FileAction.Rewrite).Sum(f => f.Plan.Size);
            _filesDone = _filesFailed = 0;
            _runStart = DateTime.Now;
        }
        ProgressTitle = $"Running the {Results?.Chain.Name.ToLowerInvariant()}";
        Tick();
        StartTimer();
    }

    private void FileStarted(FileRow row)
    {
        lock (_gate)
        {
            _runCurrent = row;
            _runStage = "Starting";
            _runPercent = 0;
            _runStep = 0;
            _runStepText = "";
        }
        row.SetProgress("Starting", 0);
        Results?.RefreshParents(row);
        RunFileStarted?.Invoke(row);
    }

    /// <summary>A run moved on to this file; the window scrolls it into the middle of the list.</summary>
    public event Action<FileRow>? RunFileStarted;

    /// <summary>From the runner (any thread).</summary>
    private void OnRunProgress(FilePlan plan, string stage, double percent)
    {
        FileRow? row;
        lock (_gate)
        {
            row = _runCurrent;
            if (row == null || row.Plan != plan) return;
            _runStage = stage;
            _runPercent = percent;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (row.Status != RowStatus.Working && row.Status != RowStatus.Waiting) return;
            row.SetProgress(stage, percent);
            Results?.RefreshParents(row);
        }, DispatcherPriority.Background);
    }

    /// <summary>From the runner (any thread): a chain moved on to its next step.</summary>
    private void OnStepStarted(FilePlan plan, int step, string name)
    {
        FileRow? row;
        lock (_gate)
        {
            row = _runCurrent;
            if (row == null || row.Plan != plan) return;
            _runStep = step;
            _runStepText = name;
        }
        Dispatcher.UIThread.Post(() => row.SetStep(name), DispatcherPriority.Background);
    }

    private void FileFinished(FileRow row, FileResult result)
    {
        lock (_gate)
        {
            _weightDone += row.Weight;
            if (row.Plan.Action == FileAction.Rewrite) _dataDone += row.Plan.Size;
            if (result.Ok) _filesDone++;
            if (result.Outcome == FileOutcome.Failed) _filesFailed++;
            _runCurrent = null;
        }
        Tick();
    }

    private void EndProgress()
    {
        _timer?.Stop();
        Tick();
    }

    // ---------- the timer ----------

    /// <summary>Turns the counters into text. Called by the timer (and directly by the screenshot tool, whose headless
    /// platform doesn't run timers).</summary>
    internal void Tick()
    {
        lock (_gate)
        {
            if (IsAnalyzing) TickAnalyze();
            else if (IsRunning) TickRun();
        }
    }

    private void TickAnalyze()
    {
        bool scanning = _total == 0;
        FoundText = $"{Format.Plural(_found, "video")} · {Format.Size(_foundBytes)}";
        FoundFolder = scanning ? (_current.Length == 0 ? "Opening the folder…" : _current) : $"in {Format.Plural(_folders, "folder")}";
        FoundDone = !scanning;
        ReadText = scanning ? "Waiting for the list of files" : $"{_read:N0} of {_total:N0} read";
        ReadValue = _total == 0 ? 0 : 100.0 * _read / _total;
        TallyHeader = _planHeader.ToString("N0");
        TallyRewrite = _planRewrite.ToString("N0");
        TallyFine = _planFine.ToString("N0");
        TallyOther = _planOther.ToString("N0");
        ProgressText = scanning ? "Looking for video files" : _current;
        ProgressIndeterminate = scanning;
        ProgressValue = scanning ? 0 : ReadValue;
        ProgressPercentText = scanning ? "" : $"{ReadValue:0}%";
    }

    /// <summary>How far the current file is (0–1). A chain counts each of its steps as an equal share.</summary>
    private double FileFraction()
    {
        int steps = Math.Max(1, Results?.Chain.Steps.Count ?? 1);
        double inStep = _runStage switch
        {
            "Writing" or "Editing the header" or "Copying" => _runPercent / 100.0,
            "Checking" => 1,
            "Reading through" or "Replacing" or "Done" => -1, // after the last step
            _ => 0,
        };
        return inStep < 0 ? 0.98 : Math.Min(0.98, (_runStep + inStep) / steps);
    }

    private void TickRun()
    {
        var cur = _runCurrent;
        double curWeight = cur == null ? 0 : cur.Weight * FileFraction();
        double overall = _weightTotal == 0 ? 0 : 100.0 * (_weightDone + curWeight) / _weightTotal;
        ProgressValue = Math.Min(100, overall);
        ProgressPercentText = $"{ProgressValue:0}%";
        ProgressIndeterminate = false;

        int finished = _runFiles.Count(f => f.Status is RowStatus.Done or RowStatus.Failed or RowStatus.Stopped or RowStatus.Skipped);
        FilesText = $"{finished:N0} of {_runFiles.Count:N0}" + (_filesFailed > 0 ? $" · {_filesFailed} failed" : "");
        long data = _dataDone + (cur != null && cur.Plan.Action == FileAction.Rewrite && _runStage is "Writing" or "Checking" or "Reading through" or "Replacing" ? (long)(cur.Plan.Size * FileFraction()) : 0);
        DataText = _dataTotal == 0 ? "header edits only" : $"{Format.Size(data)} of {Format.Size(_dataTotal)}";
        var elapsed = DateTime.Now - _runStart;
        if (data > 0 && elapsed.TotalSeconds > 2)
        {
            double speed = data / elapsed.TotalSeconds;
            SpeedText = $"{Format.Size((long)speed)}/s";
            var left = TimeSpan.FromSeconds((_dataTotal - data) / Math.Max(speed, 1));
            EtaText = left.TotalSeconds < 5 ? "almost done" : $"about {Format.Duration(left)} left";
        }
        else
        {
            SpeedText = "";
            EtaText = Format.Duration(elapsed) + " so far";
        }
        CurrentFileText = cur == null ? "" : Core.Paths.Relative(Results?.RootPath ?? "", cur.Plan.Path);
        CurrentStageText = cur == null ? "" : (_runStepText.Length > 0 ? _runStepText + ": " : "") + _runStage switch
        {
            "Writing" => cur.Plan.Action == FileAction.Rewrite ? $"Writing the new file · {_runPercent:0}%" : "Writing",
            "Reading through" => $"Reading the new file through · {_runPercent:0}%",
            "Checking" => "Checking the result against the plan",
            "Replacing" => "Putting it in place of the original",
            "Editing the header" => "Editing the header in place",
            _ => _runStage,
        };
        CurrentHasBar = cur != null && _runStage is "Writing" or "Reading through";
        CurrentPercent = _runPercent;
        ProgressText = cur == null ? "" : $"{cur.Name}";
    }
}
