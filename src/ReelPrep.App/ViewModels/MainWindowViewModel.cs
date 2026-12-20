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

/// <summary>A task in the sidebar. One is picked; it can take later tasks along (its <see cref="AddOns"/>).</summary>
public sealed partial class TaskCard(IMediaTask task, string icon, object options) : ObservableObject
{
    public IMediaTask Task { get; } = task;
    public object Options { get; } = options;
    public string Icon { get; } = icon;
    public string Name => Task.Name;
    public string Description => Task.Description;
    public bool IsCleaner => Icon == "broom";
    public bool IsAudio => Icon == "audio";
    public bool IsPlex => Icon == "plex";

    /// <summary>Tasks this one can run on each file after its own work ("Then run the light cleaner").</summary>
    public List<AddOnChoice> AddOns { get; } = [];
    public bool HasAddOns => AddOns.Count > 0;

    /// <summary>"Then: Light cleaner", under the name in the sidebar when an add-on is ticked.</summary>
    public string AlsoText => AddOns.Where(a => a.IsOn).Select(a => a.Card.Name).ToList() is { Count: > 0 } on ? "Then: " + string.Join(", then ", on) : "";

    internal void NotifyAlso() => OnPropertyChanged(nameof(AlsoText));
}

/// <summary>A tick box in a task's options: run another task on each file afterwards.</summary>
public sealed partial class AddOnChoice(TaskCard owner, TaskCard card) : ObservableObject
{
    public TaskCard Owner { get; } = owner;
    public TaskCard Card { get; } = card;
    public string Label => $"Then run the {Core.Tasks.TaskChain.InProse(Card.Name)} on each file";
    public string Hint => Card.Description + " Its options are below.";

    internal Action<AddOnChoice>? Changed { get; set; }

    [ObservableProperty] public partial bool IsOn { get; set; }

    partial void OnIsOnChanged(bool value) => Changed?.Invoke(this);
}

/// <summary>A language that can be ticked to keep.</summary>
public sealed partial class LanguageChoice(string code, string label) : ObservableObject
{
    public string Code { get; } = code;
    public string Label { get; } = label;
    internal Action<LanguageChoice>? Changed { get; set; }

    [ObservableProperty] public partial bool IsOn { get; set; }

    partial void OnIsOnChanged(bool value) => Changed?.Invoke(this);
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
        PlexCheck = Settings.PlexCheck.Clone();
        Run = Settings.Run.Clone();
        LoadTasks();
        Folder = Settings.LastFolder ?? "";
        foreach (var f in Settings.RecentFolders) RecentFolders.Add(f);
        RecentFolders.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasRecentFolders));
        Activity.Add($"{DateTime.Now:HH:mm:ss}  ReelPrep {Installer.Version} ready.");
        InitProgress();
    }

    private void LoadTasks()
    {
        _loadingTasks = true;
        var cards = new List<TaskCard>
        {
            new(new PlexCheckTask(), "plex", PlexCheck),
            new(new LightCleanerTask(), "broom", Cleaner),
            new(new AudioConverterTask(), "audio", Audio),
        };
        foreach (var c in cards)
        {
            foreach (var t in TaskCatalog.AddOnsFor(c.Task))
            {
                if (cards.FirstOrDefault(x => x.Task.Id == t.Id) is not { } other) continue;
                var addOn = new AddOnChoice(c, other)
                {
                    // Plex Direct Play does everything unless told otherwise: the audio converter and the cleaner are on.
                    IsOn = Settings.AddOns.TryGetValue(c.Task.Id, out var on) ? on.Contains(t.Id) : c.Task is PlexCheckTask,
                    Changed = AddOnChanged,
                };
                c.AddOns.Add(addOn);
            }
            Tasks.Add(c);
        }
        SelectedTask = Tasks.FirstOrDefault(c => c.Task.Id == Settings.TaskId) ?? Tasks[0];
        LoadLanguages(AudioLanguageChoices, Cleaner.AudioLanguages);
        LoadLanguages(SubtitleLanguageChoices, Cleaner.SubtitleLanguages);
        _loadingTasks = false;
    }

    public AppSettings Settings { get; }
    public ToolSet Tools { get; }
    public ObservableCollection<TaskCard> Tasks { get; } = [];
    public ObservableCollection<string> RecentFolders { get; } = [];
    public ObservableCollection<string> Activity { get; } = [];
    public CleanerOptions Cleaner { get; }
    public AudioOptions Audio { get; }
    public PlexCheckOptions PlexCheck { get; }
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

    /// <summary>The picked task, then the add-ons ticked in its options: what Analyze plans and Run carries out on each file.</summary>
    public TaskChain Chain => new(new[] { SelectedTask }.Concat(SelectedTask.AddOns.Where(a => a.IsOn).Select(a => a.Card)).Select(c => new ChainStep(c.Task, c.Options)));
    public bool IsBusy => IsAnalyzing || IsRunning;
    public bool HasFolder => !string.IsNullOrWhiteSpace(Folder);
    public bool FolderIsNetwork => HasFolder && Paths.IsNetwork(Folder);
    public string FolderLabel => HasFolder ? (Path.GetFileName(Folder.TrimEnd('\\')) is { Length: > 0 } n ? n : Folder) : "Choose a folder";
    public string FolderSubtitle => HasFolder ? Folder : "A drive, a USB disk or a NAS share (\\\\server\\share)";
    public bool HasResults => Results != null;
    public bool ShowEmptyState => Results == null && !IsBusy;
    public bool CanAnalyze => HasFolder && !IsBusy;
    public bool CanRun => Results != null && !IsBusy && Results.ToRun().Count > 0;
    /// <summary>Show a task's options: it's picked, or ticked to run after the picked one.</summary>
    public bool IsCleaner => Chain.Steps.Any(s => s.Task is LightCleanerTask);
    public bool IsAudio => Chain.Steps.Any(s => s.Task is AudioConverterTask);
    public bool IsPlexCheck => Chain.Steps.Any(s => s.Task is PlexCheckTask);
    public bool IsChain => !Chain.IsSingle;
    /// <summary>The light cleaner's heading, which says when it runs as an add-on.</summary>
    public string CleanerHeading => SelectedTask.IsCleaner ? "LIGHT CLEANER" : "LIGHT CLEANER · AFTERWARDS, ON EACH FILE";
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

    // ---------- which task, and what it takes along ----------

    /// <summary>The picked task. What runs is it, then its ticked add-ons (<see cref="Chain"/>).</summary>
    [ObservableProperty] public partial TaskCard SelectedTask { get; set; }

    partial void OnSelectedTaskChanged(TaskCard value)
    {
        if (!_loadingTasks) TasksChanged();
    }

    /// <summary>Picks the first task and ticks the others as its add-ons (the screenshot tool uses it).</summary>
    public void ChooseTasks(params Type[] order)
    {
        _loadingTasks = true;
        SelectedTask = Tasks.First(c => c.Task.GetType() == order[0]);
        foreach (var a in SelectedTask.AddOns) a.IsOn = order.Skip(1).Contains(a.Card.Task.GetType());
        _loadingTasks = false;
        TasksChanged();
    }

    private void AddOnChanged(AddOnChoice choice)
    {
        choice.Owner.NotifyAlso();
        if (!_loadingTasks) TasksChanged();
    }

    private void TasksChanged()
    {
        Settings.TaskId = SelectedTask.Task.Id;
        foreach (var c in Tasks.Where(c => c.HasAddOns)) Settings.AddOns[c.Task.Id] = c.AddOns.Where(a => a.IsOn).Select(a => a.Card.Task.Id).ToList();
        Settings.Save();
        // Other tasks plan differently: the files are planned again from what was read before (no file is read), or,
        // when a new step needs something never read, analyzed again (only new or changed files are read then).
        if (Results != null && Results.Chain.Id != Chain.Id)
        {
            var old = Results;
            Results = null;
            if (!IsBusy && !old.IsRunningOrRan) _ = RechainAsync(old);
            else BringBackAnalysis();
        }
        else if (Results == null) BringBackAnalysis();
        Notify(nameof(IsCleaner), nameof(IsAudio), nameof(IsPlexCheck), nameof(IsChain), nameof(ChainName), nameof(MissingToolsText), nameof(HasMissingTools), nameof(TaskSummary), nameof(CleanerHeading));
        NotifySections();
    }

    /// <summary>Plans the earlier results for the new chain from what was read before; analyzes when that isn't enough.</summary>
    private async Task RechainAsync(ResultsViewModel old)
    {
        var chain = Chain;
        IsAnalyzing = true;
        AnalyzeResult? again = null;
        try { again = await Task.Run(() => Analyzer.Rechain(old.Source, old.Files.Select(f => f.Plan).ToList(), old.Chain, chain)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { CrashLog.Write(ex); }
        finally { IsAnalyzing = false; }
        if (chain.Id != Chain.Id || Results != null) return; // changed again meanwhile
        if (again == null) { BringBackAnalysis(); return; }
        Results = new ResultsViewModel(again, chain);
        Log($"Planned {Format.Plural(again.Plans.Count, "video")} again for the {chain.ProseName}, from what was read before (no files read). {SummaryText}");
    }

    private void NotifyState() => Notify(nameof(IsBusy), nameof(HasResults), nameof(ShowEmptyState), nameof(CanAnalyze), nameof(CanRun), nameof(HasRunKept), nameof(RunKeptText));

    private void Notify(params string[] names)
    {
        foreach (var n in names) OnPropertyChanged(n);
    }

    private void ResultsChanged() => Notify(nameof(CanRun), nameof(SummaryText), nameof(SummaryDetail));

    public string TaskSummary => IsChain
        ? $"Each file goes through {Chain.Name}: each step works on the result of the one before, and the original is replaced once, at the end."
        : Chain.First.Description;

    // ---------- task options (changes re-plan the analyzed files at once) ----------

    public IReadOnlyList<string> AudioModes { get; } =
    [
        "Smart Plex: keeps AAC, AC3, E-AC3, MP3; converts Opus, DTS, TrueHD, FLAC… (stereo → AAC 256k, surround → AC3 640k)",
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

    /// <summary>Audio languages the light cleaner keeps (tick boxes in a drop-down).</summary>
    public ObservableCollection<LanguageChoice> AudioLanguageChoices { get; } = [];
    public ObservableCollection<LanguageChoice> SubtitleLanguageChoices { get; } = [];
    public string AudioLanguagesText => LanguagesText(Cleaner.AudioLanguages);
    public string SubtitleLanguagesText => LanguagesText(Cleaner.SubtitleLanguages);

    private static string LanguagesText(List<string> codes) =>
        codes.Count <= 3 ? string.Join(", ", codes.Select(Core.Media.Language.Label)) : $"{string.Join(", ", codes.Take(2).Select(Core.Media.Language.Label))} +{codes.Count - 2}";

    private void LoadLanguages(ObservableCollection<LanguageChoice> into, List<string> chosen)
    {
        foreach (var (code, label) in Core.Media.Language.Choices)
            into.Add(new LanguageChoice(code, label) { IsOn = chosen.Contains(code), Changed = LanguageChanged });
    }

    private void LanguageChanged(LanguageChoice choice)
    {
        if (_loadingTasks) return;
        bool audio = AudioLanguageChoices.Contains(choice);
        var list = audio ? AudioLanguageChoices : SubtitleLanguageChoices;
        if (!list.Any(c => c.IsOn))
        {
            // One language at least: tick it again once this change is through.
            Avalonia.Threading.Dispatcher.UIThread.Post(() => choice.IsOn = true);
            return;
        }
        var codes = list.Where(c => c.IsOn).Select(c => c.Code).ToList();
        if (audio) Cleaner.AudioLanguages = codes;
        else Cleaner.SubtitleLanguages = codes;
        Notify(nameof(AudioLanguagesText), nameof(SubtitleLanguagesText));
        OptionsChanged();
    }

    public bool KeepOriginalAudio
    {
        get => Cleaner.KeepOriginalAudio;
        set { Cleaner.KeepOriginalAudio = value; OptionsChanged(); }
    }

    // What the light cleaner does (all on by default). Removing tracks rewrites the whole file; the rest are quick
    // header edits.
    public bool CleanRemoveAudio
    {
        get => Cleaner.RemoveOtherAudio;
        set { Cleaner.RemoveOtherAudio = value; Notify(nameof(CleanRemoveAudio)); OptionsChanged(); }
    }

    public bool CleanRemoveSubtitles
    {
        get => Cleaner.RemoveOtherSubtitles;
        set { Cleaner.RemoveOtherSubtitles = value; Notify(nameof(CleanRemoveSubtitles)); OptionsChanged(); }
    }

    public bool CleanTrackNames
    {
        get => Cleaner.TidyTrackNames;
        set { Cleaner.TidyTrackNames = value; OptionsChanged(); }
    }

    public bool CleanTitle
    {
        get => Cleaner.SetTitle;
        set { Cleaner.SetTitle = value; OptionsChanged(); }
    }

    public bool CleanTags
    {
        get => Cleaner.RemoveTags;
        set { Cleaner.RemoveTags = value; OptionsChanged(); }
    }

    public bool FlagImageSubtitles
    {
        get => PlexCheck.FlagImageSubtitles;
        set { PlexCheck.FlagImageSubtitles = value; OptionsChanged(); }
    }

    public bool ConvertVideo
    {
        get => PlexCheck.ConvertVideo;
        set { PlexCheck.ConvertVideo = value; OptionsChanged(); if (value) OpenSection = "video"; }
    }

    public IReadOnlyList<string> PictureSubtitleModes { get; } =
    [
        "Leave them as they are",
        "Keep them, but not on by default (a quick header edit)",
        "Remove them where a text subtitle in that language is there",
        "Remove them all (writes the file again)",
    ];

    public int PictureSubtitleIndex
    {
        get => (int)PlexCheck.PictureSubtitles;
        set { PlexCheck.PictureSubtitles = (PictureSubtitles)Math.Clamp(value, 0, 3); OptionsChanged(); Notify(nameof(PictureSubtitleIndex), nameof(SubtitlesOn)); }
    }

    // ---------- option sections: Video, Audio, Subtitles, Cleaner (one open at a time) ----------

    /// <summary>"video", "audio", "subtitles", "cleaner", or null (all closed).</summary>
    [ObservableProperty] public partial string? OpenSection { get; set; }

    partial void OnOpenSectionChanged(string? value) => Notify(nameof(VideoOpen), nameof(AudioOpen), nameof(SubtitlesOpen), nameof(CleanerOpen));

    public bool VideoOpen => OpenSection == "video";
    public bool AudioOpen => OpenSection == "audio";
    public bool SubtitlesOpen => OpenSection == "subtitles";
    public bool CleanerOpen => OpenSection == "cleaner";

    [RelayCommand]
    private void ToggleSection(string name) => OpenSection = OpenSection == name ? null : name;

    private AddOnChoice? AddOnFor<T>() => SelectedTask.AddOns.FirstOrDefault(a => a.Card.Task is T);

    public bool ShowVideoSection => SelectedTask.IsPlex;
    public bool ShowSubtitlesSection => SelectedTask.IsPlex;
    public bool ShowAudioSection => SelectedTask.IsAudio || AddOnFor<AudioConverterTask>() != null;
    public bool ShowCleanerSection => SelectedTask.IsCleaner || AddOnFor<LightCleanerTask>() != null;
    /// <summary>The picked task itself is always on; a task it takes along can be ticked off.</summary>
    public bool AudioCanTurnOff => !SelectedTask.IsAudio;
    public bool CleanerCanTurnOff => !SelectedTask.IsCleaner;

    public bool AudioOn
    {
        get => SelectedTask.IsAudio || AddOnFor<AudioConverterTask>()?.IsOn == true;
        set { if (AddOnFor<AudioConverterTask>() is { } a) { a.IsOn = value; if (value) OpenSection = "audio"; } }
    }

    public bool CleanerOn
    {
        get => SelectedTask.IsCleaner || AddOnFor<LightCleanerTask>()?.IsOn == true;
        set { if (AddOnFor<LightCleanerTask>() is { } a) { a.IsOn = value; if (value) OpenSection = "cleaner"; } }
    }

    public bool SubtitlesOn
    {
        get => PlexCheck.PictureSubtitles != PictureSubtitles.Leave;
        set
        {
            if (value == SubtitlesOn) return;
            PictureSubtitleIndex = value ? (int)PictureSubtitles.NotDefault : (int)PictureSubtitles.Leave;
            if (value) OpenSection = "subtitles";
        }
    }

    public string VideoSummary => PlexCheck.ConvertVideo
        ? $"XviD/DivX, MPEG-2, VC-1, WMV, 10-bit H.264 and AV1 → {VideoEncode.FormatName(PlexCheck.VideoFormat)} (NVIDIA, same bitrate)"
        : "Off: video Plex can’t play is only listed";
    public string AudioSummary => !AudioOn ? "Off: audio is left as it is" : Audio.Mode switch
    {
        AudioMode.SmartPlex => "Opus, DTS, TrueHD, FLAC… → AAC 256k stereo or AC3 640k 5.1; AAC, AC3, E-AC3, MP3 kept",
        AudioMode.CustomAac => $"Everything → AAC {Audio.AacKbps}k{(Audio.ForceStereo ? " stereo" : "")}",
        AudioMode.CustomAc3 => $"Everything → AC3 {Audio.Ac3Kbps}k",
        _ => AudioModes[Math.Clamp(AudioModeIndex, 0, AudioModes.Count - 1)],
    };
    public string SubtitlesSummary
    {
        get
        {
            var s = "Picture subtitles (PGS, VobSub): " + PlexCheck.PictureSubtitles switch
            {
                PictureSubtitles.NotDefault => "kept, not on by default",
                PictureSubtitles.RemoveIfText => "removed where there's a text one",
                PictureSubtitles.Remove => "removed",
                _ => "left as they are",
            };
            var flags = new List<string>();
            if (FlagImageSubtitles) flags.Add("those on by default");
            if (FlagStyledSubtitles) flags.Add("styled ASS");
            return s + (flags.Count > 0 ? " · flags " + string.Join(" and ", flags) : "");
        }
    }
    public string CleanerSummary
    {
        get
        {
            if (!CleanerOn) return "Off: tracks, titles and tags are left as they are";
            var parts = new List<string>();
            parts.Add(Cleaner.RemoveOtherAudio ? $"keeps {AudioLanguagesText} audio" : "keeps all audio");
            parts.Add(Cleaner.RemoveOtherSubtitles ? $"{SubtitleLanguagesText} subtitles" : "all subtitles");
            var tidy = new List<string>();
            if (Cleaner.TidyTrackNames) tidy.Add("track names");
            if (Cleaner.SetTitle) tidy.Add("title");
            if (Cleaner.RemoveTags) tidy.Add("tags");
            if (tidy.Count > 0) parts.Add("tidies " + string.Join(", ", tidy));
            var s = string.Join("; ", parts);
            return char.ToUpperInvariant(s[0]) + s[1..];
        }
    }

    private void NotifySections() => Notify(nameof(ShowVideoSection), nameof(ShowSubtitlesSection), nameof(ShowAudioSection), nameof(ShowCleanerSection),
        nameof(AudioCanTurnOff), nameof(CleanerCanTurnOff), nameof(AudioOn), nameof(CleanerOn), nameof(SubtitlesOn), nameof(ConvertVideo),
        nameof(VideoSummary), nameof(AudioSummary), nameof(SubtitlesSummary), nameof(CleanerSummary));

    public IReadOnlyList<string> VideoFormats { get; } = ["H.264 (plays everywhere, browsers too)", "H.265 (smaller; some browsers transcode it)"];

    public int VideoFormatIndex
    {
        get => (int)PlexCheck.VideoFormat;
        set { PlexCheck.VideoFormat = (VideoFormat)Math.Clamp(value, 0, 1); OptionsChanged(); }
    }

    public bool FlagStyledSubtitles
    {
        get => PlexCheck.FlagStyledSubtitles;
        set { PlexCheck.FlagStyledSubtitles = value; OptionsChanged(); }
    }

    private void OptionsChanged()
    {
        Settings.PlexCheck = PlexCheck.Clone();
        Settings.Cleaner = Cleaner.Clone();
        Settings.Audio = Audio.Clone();
        Settings.Save();
        NotifySections();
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
            return missing.Count == 0 ? "" : $"The {Chain.ProseName} needs {string.Join(" and ", missing)}, which isn't installed.";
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
        _started = true;
        BringBackAnalysis();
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
    private void UseRecent(object? folder)
    {
        // Anything but a folder path (a menu item checking the command before it has its folder) is ignored.
        if (folder is string path && path.Length > 0) UseFolder(path);
    }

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
        if (changed) { Results = null; BringBackAnalysis(); }
        Error = null;
    }

    // ---------- analyze ----------

    [RelayCommand]
    private Task Analyze() => AnalyzeAsync(auto: false);

    /// <summary>Set once the window has opened: before that, nothing is analyzed by itself.</summary>
    private bool _started;

    /// <summary>
    /// Brings back the analysis of a folder analyzed before (when ReelPrep opens, the folder is picked again, or the task
    /// changes). It is a normal Analyze, but what is inside each file comes from what ReelPrep saved on this PC, so only
    /// new or changed files are read: new folders and videos show up, and deleted ones are gone.
    /// </summary>
    private void BringBackAnalysis()
    {
        if (!_started || IsBusy || !ProbeCache.Enabled || !Settings.WasAnalyzed(Folder) || !Directory.Exists(Folder)) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(async () => { if (!IsBusy) await AnalyzeAsync(auto: true); });
    }

    private async Task AnalyzeAsync(bool auto)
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
        Log(auto
            ? $"Bringing back the analysis of {Folder} for the {chain.ProseName}: only new or changed files are read…"
            : $"Analyzing {Folder} for the {chain.ProseName}…");
        try
        {
            var result = await Analyzer.AnalyzeAsync(Folder, chain, Tools, OnAnalyzeProgress, OnPlanned, _cts.Token);
            foreach (var line in result.Recovered) Log(line);
            foreach (var old in result.Scan.OldScriptFolders) Log($"Skipped a folder left by the old scripts: {old}");
            foreach (var err in result.Scan.Errors.Take(20)) Log("Couldn't read " + err);
            Results = new ResultsViewModel(result, chain);
            Settings.AnalyzedFolders[result.Root] = DateTime.UtcNow;
            Settings.Save();
            Log($"Analyzed {Format.Plural(result.Plans.Count, "video")} in {Format.Duration(DateTime.Now - started)}. {SummaryText}");
        }
        catch (OperationCanceledException) { Log("Analyze stopped."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ToolMissingException or ArgumentException)
        {
            // Never a blank banner: an error without text (a broken install, say) still says what it was and where the details are.
            CrashLog.Write(ex);
            Error = auto ? $"Couldn't bring back the analysis of {Folder}: {CrashLog.Describe(ex)} Press Analyze to try again." : CrashLog.Describe(ex);
            Log("Analyze failed: " + CrashLog.Describe(ex));
        }
        finally
        {
            EndProgress();
            IsAnalyzing = false;
            _cts.Dispose();
            _cts = null;
        }
        // The task was changed while this ran: show the analysis for the task picked now.
        if (Results != null && Results.Chain.Id != Chain.Id) { Results = null; BringBackAnalysis(); }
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
        _runKept.Clear();
        _runKeptBytes = 0;
        var start = DateTime.Now;
        using var report = new RunReport(chain.FileName, Folder, Runner.Describe(chain, Run), start);
        ReportDir = report.Dir;
        var runner = new Runner(chain, Tools, Results.RootPath, Run, report);
        BeginRunProgress(files);
        runner.Progress += OnRunProgress;
        runner.StepStarted += OnStepStarted;
        Log($"Running the {chain.ProseName} on {Format.Plural(files.Count, "file")}. Report: {report.Dir}");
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
                if (result.KeptAt != null)
                {
                    keptAny = true;
                    _runKept.Add(result.KeptAt);
                    _runKeptBytes += row.Plan.Size;
                }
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

    // ---------- saved analyses ----------

    /// <summary>What ReelPrep saved about the files it analyzed (on this PC), e.g. "15.6 MB".</summary>
    public string SavedAnalysesSize => Format.Size(ProbeCache.SizeOnDisk());

    /// <summary>
    /// Forgets every saved analysis (what's inside each file, and which folders were analyzed), then analyzes the open
    /// folder from scratch. Nothing on the NAS or in the videos changes; only the next analysis takes longer.
    /// </summary>
    [RelayCommand]
    private async Task ForgetAnalyses()
    {
        if (IsBusy) return;
        if (ConfirmDialog != null && !await ConfirmDialog("Forget saved analyses?",
                $"ReelPrep saves what's inside each file it analyzes ({SavedAnalysesSize}, on this PC in {ProbeCache.Dir}), so analyzing again only reads new or changed files, "
                + "and brings back a folder's analysis when you open it.\n\nForgetting it means the next analysis reads every file again, which takes a while on a big NAS folder. "
                + "Your videos, kept originals and run reports aren't touched."
                + (Folder.Length > 0 ? $"\n\n{Folder} is analyzed again from scratch afterwards." : ""), "Forget and analyze afresh"))
            return;
        await System.Threading.Tasks.Task.Run(ProbeCache.ForgetAll);
        Settings.AnalyzedFolders.Clear();
        Settings.Save();
        Results = null;
        OnPropertyChanged(nameof(SavedAnalysesSize));
        Log("Forgot all saved analyses.");
        if (Folder.Length > 0 && Directory.Exists(Folder)) await AnalyzeAsync(auto: false);
    }

    // ---------- recent folders ----------

    public bool HasRecentFolders => RecentFolders.Count > 0;

    /// <summary>Empties the recent folders list (the open folder stays open).</summary>
    [RelayCommand]
    private void ClearRecentFolders()
    {
        if (RecentFolders.Count == 0) return;
        int n = RecentFolders.Count;
        Settings.RecentFolders.Clear();
        Settings.Save();
        RecentFolders.Clear();
        OnPropertyChanged(nameof(HasRecentFolders));
        Log($"Cleared {Format.Plural(n, "recent folder")}.");
    }

    /// <summary>Takes one folder off the recent folders list.</summary>
    [RelayCommand]
    private void RemoveRecentFolder(object? folder)
    {
        if (folder is not string path) return;
        Settings.RecentFolders.RemoveAll(f => f.Equals(path, StringComparison.OrdinalIgnoreCase));
        Settings.Save();
        RecentFolders.Remove(path);
        OnPropertyChanged(nameof(HasRecentFolders));
    }

    /// <summary>Shown over the window while a folder is dragged onto it.</summary>
    [ObservableProperty] public partial bool IsDropTarget { get; set; }

    /// <summary>A folder (or a file: its folder) dropped on the window becomes the folder to analyze.</summary>
    public void UseDropped(string path)
    {
        if (IsBusy) { Error = "ReelPrep is busy; drop the folder again once it has finished."; return; }
        string folder = Directory.Exists(path) ? path : File.Exists(path) ? Path.GetDirectoryName(path)! : "";
        if (folder.Length == 0) { Error = $"Can't open {path}."; return; }
        UseFolder(folder);
        Log($"Folder dropped: {Folder}");
    }

    // ---------- the originals the last run kept ----------

    private readonly List<string> _runKept = [];
    private long _runKeptBytes;

    /// <summary>The originals the last run kept are still there to delete in one go.</summary>
    public bool HasRunKept => _runKept.Count > 0 && !IsBusy;
    public string RunKeptText => $"Delete this run's {Format.Plural(_runKept.Count, "original")} ({Format.Size(_runKeptBytes)})…";

    private void RunKeptChanged() => Notify(nameof(HasRunKept), nameof(RunKeptText));

    /// <summary>Deletes for good the originals the last run replaced, once the new files have been checked (in Plex, say).</summary>
    [RelayCommand]
    private async Task DeleteRunOriginals()
    {
        if (!HasRunKept) return;
        if (ConfirmDialog != null && !await ConfirmDialog($"Delete {Format.Plural(_runKept.Count, "original")} for good?",
                $"The originals this run replaced ({Format.Size(_runKeptBytes)}) are deleted from .reelprep\\originals in {Folder}.\n\n"
                + "They are deleted permanently, not moved to the Recycle Bin: Windows has no Recycle Bin for network shares, and on a local disk it would keep using the space. "
                + "Do this once you've checked the new files (in Plex, say). It can't be undone.", "Delete for good"))
            return;
        var files = _runKept.ToList();
        var (deleted, failed) = await System.Threading.Tasks.Task.Run(() => DeleteKept(files));
        _runKept.Clear();
        _runKeptBytes = 0;
        RunKeptChanged();
        Log($"Deleted {Format.Plural(deleted, "original")} kept by the last run." + (failed > 0 ? $" {failed} couldn't be deleted; see Kept originals…" : ""));
    }

    private static (int Deleted, int Failed) DeleteKept(List<string> files)
    {
        int deleted = 0, failed = 0;
        foreach (var file in files)
        {
            try
            {
                if (!File.Exists(file)) continue; // already deleted or put back from Kept originals
                Paths.ClearReadOnly(file);
                File.Delete(file);
                deleted++;
                // Empty folders up to the day folder go too.
                for (var dir = Path.GetDirectoryName(file); dir != null && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()
                     && !Path.GetFileName(dir).Equals(Originals.DirName, StringComparison.OrdinalIgnoreCase); dir = Path.GetDirectoryName(dir))
                    Directory.Delete(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed++; }
        }
        return (deleted, failed);
    }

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
            Error = "Couldn't install: " + CrashLog.Describe(ex);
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
