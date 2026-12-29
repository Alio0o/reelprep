using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReelPrep.App.Services;
using ReelPrep.Core;
using ReelPrep.Core.Run;
using ReelPrep.Core.Subtitles;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.App.ViewModels;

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
    private readonly PlexCheckTask _video = new();
    private readonly AudioConverterTask _audioTask = new();
    private readonly LightCleanerTask _cleanerTask = new();
    private bool _audioOn, _cleanerOn;

    public MainWindowViewModel()
    {
        Settings = AppSettings.Load();
        Workspace.AtShare = Settings.WorkAtShare;
        Tools = new ToolSet(Settings.ToolPaths);
        Cleaner = Settings.Cleaner.Clone();
        Audio = Settings.Audio.Clone();
        PlexCheck = Settings.PlexCheck.Clone();
        PlexCheck.LooseLanguages = [.. Cleaner.SubtitleLanguages];
        Run = Settings.Run.Clone();
        LoadSteps();
        Folder = Settings.LastFolder ?? "";
        foreach (var f in Settings.RecentFolders) RecentFolders.Add(f);
        RecentFolders.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasRecentFolders));
        Activity.Add($"{DateTime.Now:HH:mm:ss}  ReelPrep {Installer.Version} ready.");
        InitProgress();
        Waiting = new WaitingFilesViewModel(this);
        Waiting.Replaced += WaitingReplaced;
        Compress = new CompressViewModel(this);
        Versions = new VersionsViewModel(this);
        Library = new LibraryViewModel(this);
    }

    // ---------- the start screen and the three features ----------

    public CompressViewModel Compress { get; }
    public WaitingFilesViewModel Waiting { get; }

    public VersionsViewModel Versions { get; }

    public LibraryViewModel Library { get; }

    /// <summary>"home", "direct" (Plex Direct Play), "compress", "compare" or "library" (Library Check).</summary>
    [ObservableProperty] public partial string Page { get; set; } = "home";

    public bool IsHome => Page == "home";
    public bool IsDirect => Page == "direct";
    public bool IsCompress => Page == "compress";
    public bool IsCompare => Page == "compare";
    public bool IsLibrary => Page == "library";
    /// <summary>Any feature is working on files.</summary>
    public bool AnyBusy => IsBusy || Compress.IsBusy || Versions.IsBusy || Library.IsBusy;
    public string DirectLastText => IsRunning ? "Running now" : IsAnalyzing ? "Analyzing now" : HasFolder ? $"Last: {FolderLabel}" : "Choose a folder to begin";

    internal void CompressBusyChanged() => Notify(nameof(AnyBusy));

    partial void OnPageChanged(string value)
    {
        Notify(nameof(IsHome), nameof(IsDirect), nameof(IsCompress), nameof(IsCompare), nameof(IsLibrary), nameof(DirectLastText));
        if (IsLibrary) Library.Opened();
    }

    // ---------- videos sent here by Library Check ----------

    public bool HasDirectWaiting => Settings.DirectWaiting.Count > 0;
    public string DirectWaitingShort => $"{Settings.DirectWaiting.Count:N0} waiting";
    public string DirectWaitingText => $"{Format.Plural(Settings.DirectWaiting.Count, "video")} from Library Check {(Settings.DirectWaiting.Count == 1 ? "is" : "are")} waiting to be looked at.";

    internal void WaitForDirect(IReadOnlyList<string> paths)
    {
        Settings.DirectWaiting = [.. Settings.DirectWaiting.Union(paths, StringComparer.OrdinalIgnoreCase)];
        DirectWaitingChanged();
    }

    private void DirectWaitingChanged()
    {
        Settings.Save();
        Notify(nameof(HasDirectWaiting), nameof(DirectWaitingShort), nameof(DirectWaitingText));
    }

    /// <summary>Opens the waiting videos (those of one drive at a time) in the list. Nothing is changed until Run.</summary>
    [RelayCommand]
    private void OpenDirectWaiting()
    {
        if (IsBusy || !HasDirectWaiting) return;
        var first = Path.GetPathRoot(Settings.DirectWaiting[0]);
        var paths = Settings.DirectWaiting.Where(p => string.Equals(Path.GetPathRoot(p), first, StringComparison.OrdinalIgnoreCase)).ToList();
        UseOnly(paths);
        if (Only.Count == 0) return;
        Settings.DirectWaiting = [.. Settings.DirectWaiting.Except(paths)];
        DirectWaitingChanged();
    }

    [RelayCommand]
    private void DropDirectWaiting() { Settings.DirectWaiting = []; DirectWaitingChanged(); }

    [RelayCommand]
    private void GoTo(string page) => Page = page;

    /// <summary>F5, F7 and Esc belong to the screen that's open.</summary>
    [RelayCommand]
    private async Task KeyAnalyze() { if (IsDirect) await AnalyzeAsync(auto: false); else if (IsLibrary) await Library.CheckCommand.ExecuteAsync(null); }

    [RelayCommand]
    private async Task KeyRun()
    {
        if (IsDirect) await RunTask();
        else if (IsCompress) await Compress.StartCommand.ExecuteAsync(null);
        else if (IsCompare) await Versions.StartCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void KeyStop()
    {
        if (IsCompress) Compress.StopCommand.Execute(null);
        else if (IsCompare) Versions.StopCommand.Execute(null);
        else if (IsLibrary) Library.StopCommand.Execute(null);
        else Stop();
    }

    private void LoadSteps()
    {
        _loadingTasks = true;
        // Everything is on unless told otherwise.
        bool saved = Settings.AddOns.TryGetValue(_video.Id, out var on);
        _audioOn = !saved || on!.Contains(_audioTask.Id);
        _cleanerOn = !saved || on!.Contains(_cleanerTask.Id);
        LoadLanguages(AudioLanguageChoices, Cleaner.AudioLanguages);
        LoadLanguages(SubtitleLanguageChoices, Cleaner.SubtitleLanguages);
        _loadingTasks = false;
    }

    public AppSettings Settings { get; }
    public ToolSet Tools { get; }
    public ObservableCollection<string> RecentFolders { get; } = [];
    public ObservableCollection<string> Activity { get; } = [];
    public CleanerOptions Cleaner { get; }
    public AudioOptions Audio { get; }
    public PlexCheckOptions PlexCheck { get; }
    public RunSettings Run { get; }

    // ---------- dialogs (set by the window) ----------
    public Func<string, string, string, Task<bool>>? ConfirmDialog { get; set; }
    public Func<FolderPickerViewModel, Task<bool>>? FolderPickerDialog { get; set; }
    public Func<Task<IReadOnlyList<string>>>? PickVideosDialog { get; set; }
    public Func<ToolsViewModel, Task>? ToolsDialog { get; set; }
    public Func<KeptOriginalsViewModel, Task>? KeptOriginalsDialog { get; set; }
    public Func<MainWindowViewModel, Task<bool>>? OptionsDialog { get; set; }
    public Action? QuitApp { get; set; }

    // ---------- folder and task ----------

    [ObservableProperty] public partial string Folder { get; set; }

    /// <summary>The videos (or folders) picked one by one inside <see cref="Folder"/>; empty: everything in it.</summary>
    [ObservableProperty] public partial IReadOnlyList<string> Only { get; set; } = [];
    private bool _onlyAnalyzed;
    partial void OnOnlyChanged(IReadOnlyList<string> value) { _onlyAnalyzed = false; Notify(nameof(FolderLabel), nameof(FolderSubtitle)); }

    /// <summary>"3 videos" or "2 folders", or "4 items" when it's a bit of both.</summary>
    private string OnlyText => Format.Plural(Only.Count, Only.All(IsVideo) ? "video" : Only.Any(IsVideo) ? "item" : "folder");
    private static bool IsVideo(string path) => ReelPrep.Core.Scan.Scanner.VideoExtensions.Contains(Path.GetExtension(path));

    [ObservableProperty] public partial ResultsViewModel? Results { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }
    [ObservableProperty] public partial bool IsAnalyzing { get; set; }
    [ObservableProperty] public partial bool IsRunning { get; set; }
    [ObservableProperty] public partial string? ReportDir { get; set; }

    /// <summary>What Analyze plans and Run carries out on each file: video and picture subtitles, then the audio and the cleaner when they're on.</summary>
    public TaskChain Chain
    {
        get
        {
            var steps = new List<ChainStep> { new(_video, PlexCheck) };
            if (_audioOn) steps.Add(new(_audioTask, Audio));
            if (_cleanerOn) steps.Add(new(_cleanerTask, Cleaner));
            return new TaskChain(steps);
        }
    }
    public bool IsBusy => IsAnalyzing || IsRunning;
    public bool HasFolder => !string.IsNullOrWhiteSpace(Folder);
    public bool FolderIsNetwork => HasFolder && Paths.IsNetwork(Folder);
    public string FolderLabel => Only.Count == 1 ? Path.GetFileName(Only[0]) : Only.Count > 1 ? OnlyText : HasFolder ? (Path.GetFileName(Folder.TrimEnd('\\')) is { Length: > 0 } n ? n : Folder) : "Choose a folder";
    public string FolderSubtitle => Only.Count > 0 ? $"Only {(Only.Count == 1 ? "this video" : "these")}, in {Folder}" : HasFolder ? Folder : "A drive, a USB disk or a NAS share (\\\\server\\share)";
    public bool HasResults => Results != null;
    public bool ShowEmptyState => Results == null && !IsBusy;
    public bool CanAnalyze => HasFolder && !IsBusy;
    public bool CanRun => Results != null && !IsBusy && Results.ToRun().Count > 0;
    public bool HasReport => ReportDir != null;

    partial void OnFolderChanged(string value) => Notify(nameof(HasFolder), nameof(FolderIsNetwork), nameof(FolderLabel), nameof(FolderSubtitle), nameof(CanAnalyze), nameof(CanClear), nameof(ReadThroughHint), nameof(OriginalsText));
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

    // ---------- which steps are on ----------

    /// <summary>Turns the audio and cleaner steps on or off together (the screenshot tool uses it).</summary>
    public void ChooseSteps(bool audio, bool cleaner)
    {
        if (audio == _audioOn && cleaner == _cleanerOn) return;
        (_audioOn, _cleanerOn) = (audio, cleaner);
        TasksChanged();
    }

    private void TasksChanged()
    {
        var on = new List<string>();
        if (_audioOn) on.Add(_audioTask.Id);
        if (_cleanerOn) on.Add(_cleanerTask.Id);
        Settings.AddOns[_video.Id] = on;
        Settings.Save();
        // Other steps plan differently: the files are planned again from what was read before (no file is read), or,
        // when a new step needs something never read, analyzed again (only new or changed files are read then).
        if (Results != null && Results.Chain.Id != Chain.Id)
        {
            var old = Results;
            Results = null;
            if (!IsBusy && !old.IsRunningOrRan) _ = RechainAsync(old);
            else BringBackAnalysis();
        }
        else if (Results == null) BringBackAnalysis();
        Notify(nameof(MissingToolsText), nameof(HasMissingTools));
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

    private void NotifyState() => Notify(nameof(IsBusy), nameof(HasResults), nameof(ShowEmptyState), nameof(CanAnalyze), nameof(CanClear), nameof(CanRun), nameof(HasRunKept), nameof(RunKeptText), nameof(AnyBusy), nameof(DirectLastText));

    private void Notify(params string[] names)
    {
        foreach (var n in names) OnPropertyChanged(n);
    }

    private void ResultsChanged() => Notify(nameof(CanRun), nameof(SummaryText), nameof(SummaryDetail));

    // ---------- task options (changes re-plan the analyzed files at once) ----------

    public IReadOnlyList<string> AudioModes { get; } =
    [
        "Smart Plex: keeps AAC, AC3, E-AC3, MP3; converts Opus, DTS, TrueHD, FLAC… (stereo → AAC 256k, 5.1 → AC3 640k, 7.1 → AAC 448k)",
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

    public IReadOnlyList<string> LooseSubtitleModes { get; } =
    [
        "Leave them alone",
        "Put them inside when the video is written again anyway, otherwise move them beside it",
        "Always put them inside (writes the video again)",
    ];

    public int LooseSubtitleIndex
    {
        get => (int)PlexCheck.LooseSubtitles;
        set { if (value < 0) return; PlexCheck.LooseSubtitles = (LooseSubtitles)Math.Clamp(value, 0, 2); OptionsChanged(); Notify(nameof(LooseSubtitleIndex), nameof(SubtitlesOn)); }
    }

    public string LooseSubtitlesNote => $"Subtitle files beside a video or in its Subs folder: one {SubtitleLanguagesText} subtitle is kept (the languages under Cleaner), other languages and duplicates are removed. "
        + "One that may not belong to the video is left for you to check.";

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

    public bool AudioOn
    {
        get => _audioOn;
        set { if (value == _audioOn) return; ChooseSteps(value, _cleanerOn); if (value) OpenSection = "audio"; }
    }

    public bool CleanerOn
    {
        get => _cleanerOn;
        set { if (value == _cleanerOn) return; ChooseSteps(_audioOn, value); if (value) OpenSection = "cleaner"; }
    }

    public bool SubtitlesOn
    {
        get => PlexCheck.PictureSubtitles != PictureSubtitles.Leave || PlexCheck.LooseSubtitles != LooseSubtitles.Leave;
        set
        {
            if (value == SubtitlesOn) return;
            PlexCheck.LooseSubtitles = value ? LooseSubtitles.Tidy : LooseSubtitles.Leave;
            Notify(nameof(LooseSubtitleIndex));
            PictureSubtitleIndex = value ? (int)PictureSubtitles.NotDefault : (int)PictureSubtitles.Leave;
            if (value) OpenSection = "subtitles";
        }
    }

    public string VideoSummary => PlexCheck.ConvertVideo
        ? $"XviD/DivX, MPEG-2, VC-1, WMV, 10-bit H.264 and AV1 → {VideoEncode.FormatName(PlexCheck.VideoFormat)} (NVIDIA, same bitrate)"
        : "Off: video Plex can’t play is only listed";
    public string AudioSummary => !AudioOn ? "Off: audio is left as it is" : Audio.Mode switch
    {
        AudioMode.SmartPlex => "Opus, DTS, TrueHD, FLAC… → AAC stereo, AC3 5.1 or AAC 7.1; AAC, AC3, E-AC3, MP3 kept",
        AudioMode.CustomAac => $"Everything → AAC {Audio.AacKbps}k{(Audio.ForceStereo ? " stereo" : "")}",
        AudioMode.CustomAc3 => $"Everything → AC3 {Audio.Ac3Kbps}k",
        _ => AudioModes[Math.Clamp(AudioModeIndex, 0, AudioModes.Count - 1)],
    };
    public string SubtitlesSummary
    {
        get
        {
            var s = "Picture subtitles: " + PlexCheck.PictureSubtitles switch
            {
                PictureSubtitles.NotDefault => "kept, not on by default",
                PictureSubtitles.RemoveIfText => "removed where there's a text one",
                PictureSubtitles.Remove => "removed",
                _ => "left as they are",
            };
            s += " · loose files: " + PlexCheck.LooseSubtitles switch { LooseSubtitles.Tidy => "tidied", LooseSubtitles.Merge => "put inside", _ => "left alone" };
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

    private void NotifySections() => Notify(nameof(AudioOn), nameof(CleanerOn), nameof(SubtitlesOn), nameof(ConvertVideo),
        nameof(VideoSummary), nameof(AudioSummary), nameof(SubtitlesSummary), nameof(LooseSubtitlesNote), nameof(CleanerSummary));

    /// <summary>What video Plex can't play is converted to: H.264, or H.265.</summary>
    public bool ToH264
    {
        get => PlexCheck.VideoFormat == VideoFormat.H264;
        set { PlexCheck.VideoFormat = value ? VideoFormat.H264 : VideoFormat.Hevc; OptionsChanged(); Notify(nameof(ToH264)); }
    }

    public bool FlagStyledSubtitles
    {
        get => PlexCheck.FlagStyledSubtitles;
        set { PlexCheck.FlagStyledSubtitles = value; OptionsChanged(); }
    }

    private void OptionsChanged()
    {
        PlexCheck.LooseLanguages = [.. Cleaner.SubtitleLanguages];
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
        set { Run.KeepOriginals = value; SaveRun(); Notify(nameof(KeepOriginals), nameof(OriginalsText), nameof(SummaryDetail)); }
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
        ? $"Originals are kept in {OriginalsPlace}, and deleted after {Settings.KeepDays} days or when you empty them."
        : "Originals are deleted as soon as the new file is checked and in place.";

    /// <summary>Where the open folder's originals go, e.g. "\\NAS\Media\.reelprep\originals".</summary>
    private string OriginalsPlace => HasFolder && Workspace.For(Folder) is { IsAtShare: true } w ? Originals.Dir(w.Base) : ".reelprep\\originals in this folder";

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
            return missing.Count == 0 ? "" : $"ReelPrep needs {string.Join(" and ", missing)}, which isn't installed.";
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
        await Waiting.RefreshAsync();
        _started = true;
        BringBackAnalysis();
    }

    /// <summary>Rows of the last runs whose new file still waits.</summary>
    private readonly List<FileRow> _waitingRows = [];

    private void WaitingReplaced(string root, FinishedFile file, string? kept, long size)
    {
        Log($"{file.Name}: the original is free again, so the finished file took its place.");
        if (_waitingRows.Find(r => SameFile(r.Plan.Path, r.Plan.Size, file.Original, file.OriginalSize)) is not { } row) return;
        _waitingRows.Remove(row);
        row.SetResult(new FileResult(FileOutcome.Replaced, "Replaced once the original was free.", file.Final, size, kept, kept == null ? null : root));
        Results?.RefreshParents(row);
        if (kept != null) { _runKept.Add(kept); _runKeptBytes += file.OriginalSize; RunKeptChanged(); }
    }

    /// <summary>Remembers a place where originals are kept, so they can be listed and purged.</summary>
    internal void KeptAt(string root)
    {
        if (Settings.KeptRoots.Contains(root, StringComparer.OrdinalIgnoreCase)) return;
        Settings.KeptRoots.Add(root);
        Settings.Save();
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

    public void UseFolder(string folder)
    {
        if (IsBusy) return;
        try { folder = Paths.Normalize(folder); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { Error = ex.Message; return; }
        Page = "direct";
        bool changed = Only.Count > 0 || !folder.Equals(Folder, StringComparison.OrdinalIgnoreCase);
        Only = [];
        Folder = folder;
        Settings.Remember(folder);
        Settings.Save();
        RecentFolders.Clear();
        foreach (var f in Settings.RecentFolders) RecentFolders.Add(f);
        if (changed) { Results = null; BringBackAnalysis(); }
        Error = null;
    }

    /// <summary>Works on just these videos (or several folders), not on everything around them. The recent folders stay as they are.</summary>
    public void UseOnly(IReadOnlyList<string> paths)
    {
        if (IsBusy) return;
        if (ReelPrep.Core.Scan.Scanner.CommonFolder(paths) is not { } folder) { Error = "These are on different drives. Add the ones from one drive at a time."; return; }
        Page = "direct";
        Results = null;
        Folder = folder;
        Only = paths;
        Error = null;
        // Straight into the list: nothing is changed, and reading a few files is quick.
        _ = AnalyzeAsync(auto: false);
    }

    public bool CanClear => HasFolder && !IsBusy;

    /// <summary>Empties the screen: the list and the picked folder or videos. No file is touched, and what was read stays saved.</summary>
    [RelayCommand]
    private void ClearList()
    {
        if (!CanClear) return;
        Results = null;
        Only = [];
        Folder = "";
        Error = null;
        ReportDir = null;
        LastRunText = null;
        Settings.LastFolder = null;
        Settings.Save();
        Log("Cleared the list. No file was changed.");
    }

    [RelayCommand]
    private async Task ChooseVideos()
    {
        if (PickVideosDialog == null || IsBusy) return;
        var picked = await PickVideosDialog();
        if (picked.Count > 0) UseDropped(picked);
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
        if (!_started || IsBusy || !ProbeCache.Enabled || !(Only.Count > 0 ? _onlyAnalyzed : Settings.WasAnalyzed(Folder)) || !Directory.Exists(Folder)) return;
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
        var only = Only;
        var what = only.Count == 0 ? Folder : only.Count == 1 ? only[0] : $"{OnlyText} in {Folder}";
        Log(auto
            ? $"Bringing back the analysis of {what} for the {chain.ProseName}: only new or changed files are read…"
            : $"Analyzing {what} for the {chain.ProseName}…");
        try
        {
            var result = await Analyzer.AnalyzeAsync(Folder, chain, Tools, OnAnalyzeProgress, OnPlanned, _cts.Token, only);
            foreach (var line in result.Recovered) Log(line);
            foreach (var old in result.Scan.OldScriptFolders) Log($"Skipped a folder another tool left: {old}");
            foreach (var err in result.Scan.Errors.Take(20)) Log("Couldn't read " + err);
            Results = new ResultsViewModel(result, chain);
            // Picked one by one: show each of them, also the ones that are fine already.
            if (only.Count > 0) Results.Filter = ResultFilter.All;
            if (only.Count > 0) _onlyAnalyzed = true;
            else
            {
                Settings.AnalyzedFolders[result.Root] = DateTime.UtcNow;
                Settings.Save();
            }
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
        // The steps were changed while this ran: show the analysis for the ones picked now.
        if (Results != null && Results.Chain.Id != Chain.Id) { Results = null; BringBackAnalysis(); }
    }

    // ---------- run ----------

    /// <summary>What the run still has to do. Compress leaves these files alone.</summary>
    private readonly List<FileRow> _toReplace = [];
    internal bool WillReplace(string path, long size) => _toReplace.Any(f => SameFile(f.Plan.Path, f.Plan.Size, path, size));

    /// <summary>The same path, or the same name and size: Z:\ and \\NAS\share can be one folder.</summary>
    internal static bool SameFile(string a, long sizeA, string b, long sizeB) => Paths.Cmp.Equals(a, b)
        || (sizeA == sizeB && Paths.Cmp.Equals(Path.GetFileName(a), Path.GetFileName(b)));

    [RelayCommand]
    private async Task RunTask()
    {
        if (!CanRun || Results == null) return;
        var files = Results.ToRun();
        int others = files.RemoveAll(f => Compress.WillReplace(f.Plan.Path, f.Plan.Size));
        if (files.Count == 0) { Error = "These files are in the batch Compress is working on; run this once it has finished."; return; }
        files.RemoveAll(f => Waiting.Has(f.Plan.Path));
        if (files.Count == 0) { Error = "These files are finished already and wait until their originals are free."; return; }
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
            if (others > 0) lines.Add($"• {Format.Plural(others, "file")} left out: Compress is working on {(others == 1 ? "it" : "them")}. Analyze again once it has finished.");
            if (!chain.IsSingle) lines.Add($"• Each file goes through {chain.Name}, in that order. Every step works on the result of the one before, on a copy in ReelPrep's working folder; the original is replaced once, after the last step's check.");
            if (header > 0) lines.Add($"• {Format.Plural(header, "file")} edited in place: only the header changes, nothing is copied.");
            if (rewrite > 0) lines.Add($"• {Format.Plural(rewrite, "file")} rewritten (about {Format.Size(written)} written). Each new file is checked, then replaces its original straight away.");
            lines.Add(Run.KeepOriginals
                ? $"• Replaced originals are kept in {Originals.Dir(Workspace.For(Folder).Base)} (deleted after {Settings.KeepDays} days, or when you empty them)."
                : "• Replaced originals are deleted as soon as the new file is checked and in place.");
            if (FolderIsNetwork && rewrite > 0) lines.Add("• This folder is on the network: every rewritten file travels to this PC and back.");
            if (!await ConfirmDialog($"Change {Format.Plural(files.Count, "file")}?", string.Join("\n", lines), "Run")) return;
            // Compress may have been started meanwhile.
            files.RemoveAll(f => Compress.WillReplace(f.Plan.Path, f.Plan.Size));
            if (files.Count == 0 || IsBusy) return;
        }
        var folder = Results.RootPath;
        if (rewrite > 0 && await System.Threading.Tasks.Task.Run(() => Workspace.Problem(folder)) is { } problem) { Error = problem; return; }
        if (IsBusy) return;

        Error = null;
        _toReplace.AddRange(files);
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
        int ok = 0, failed = 0, stopped = 0, waiting = 0;
        string? keptRoot = null;
        try
        {
            foreach (var row in files)
            {
                if (_cts.IsCancellationRequested) { row.SetResult(new FileResult(FileOutcome.Stopped, "Not started: the run was stopped.", row.Plan.Path, row.Plan.Size)); stopped++; continue; }
                if (Waiting.HasAny) await Waiting.RefreshAsync();
                FileStarted(row);
                var result = await runner.RunFileAsync(row.Plan, _cts.Token);
                _toReplace.Remove(row);
                row.SetResult(result);
                Results.RefreshParents(row);
                FileFinished(row, result);
                // The new file can have another name (AVI becomes MKV): analyzing again finds it.
                if (result.Ok && result.Output is { } output && !Paths.Cmp.Equals(output, row.Plan.Path) && Only.Contains(row.Plan.Path, StringComparer.OrdinalIgnoreCase))
                {
                    Only = [.. Only.Select(p => p.Equals(row.Plan.Path, StringComparison.OrdinalIgnoreCase) ? output : p)];
                    _onlyAnalyzed = true;
                }
                if (result.Ok) ok++;
                else if (result.WaitingRoot is { } place) { waiting++; _waitingRows.Add(row); Log($"{row.Name}: {result.Message}"); await Waiting.AddAsync(place); }
                else if (result.Outcome == FileOutcome.Stopped) stopped++;
                else if (result.Outcome == FileOutcome.Failed) { failed++; Log($"Failed: {row.Name}: {result.Message}"); }
                if (result.KeptSubtitles.Count > 0)
                {
                    keptRoot = result.KeptRoot;
                    _runKept.AddRange(result.KeptSubtitles);
                    _runKeptBytes += row.Plan.Loose.Where(c => c.Action is LooseAction.Remove or LooseAction.Merge).Sum(c => c.Subtitle.Name.File.Size);
                }
                if (result.KeptAt != null)
                {
                    keptRoot = result.KeptRoot;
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
            _toReplace.Clear();
            IsRunning = false;
            _cts.Dispose();
            _cts = null;
            if (keptRoot != null && !Settings.KeptRoots.Contains(keptRoot, StringComparer.OrdinalIgnoreCase))
            {
                Settings.KeptRoots.Add(keptRoot);
                Settings.Save();
            }
            Results.RefreshAll();
            ResultsChanged();
        }
        LastRunText = $"{Format.Plural(ok, "file")} done" + (waiting > 0 ? $", {waiting} finished but waiting for the original to be free" : "") + (failed > 0 ? $", {failed} failed" : "") + (stopped > 0 ? $", {stopped} not done (stopped)" : "")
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

    /// <summary>Shown over the window while a folder is dragged onto it.</summary>
    [ObservableProperty] public partial bool IsDropTarget { get; set; }

    public string DropTitle => IsCompress ? "Drop to compress" : IsCompare ? "Drop to compare" : IsLibrary ? "Drop to check" : IsHome ? "Drop a folder or videos" : "Drop to open";
    public string DropHint => IsCompress ? "Videos, or a folder of them" : IsCompare ? "2 to 4 versions of the same film" : IsLibrary ? "One folder" : IsHome ? "A folder opens in Plex Direct Play, videos open in Compress" : "A folder, or only the videos you want";

    partial void OnIsDropTargetChanged(bool value) => Notify(nameof(DropTitle), nameof(DropHint));

    /// <summary>What was dropped goes to the open screen; on the start screen, folders to Plex Direct Play and videos to Compress.</summary>
    public void Drop(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        if (IsLibrary) { if (Directory.Exists(paths[0])) _ = Library.UseFolderAsync(paths[0]); else Library.Error = "Drop a folder here, not a video."; }
        else if (IsCompare) _ = Versions.AddAsync(paths);
        else if (IsCompress || (IsHome && !Directory.Exists(paths[0]))) { Page = "compress"; _ = Compress.AddAsync(paths); }
        else UseDropped(paths);
    }

    /// <summary>One folder dropped on the window becomes the folder to analyze; videos (or several folders) are analyzed on their own.</summary>
    public void UseDropped(IReadOnlyList<string> paths)
    {
        if (IsBusy) { Page = "direct"; Error = "ReelPrep is busy; drop it again once it has finished."; return; }
        List<string> found;
        try { found = [.. paths.Select(Paths.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).Where(p => Directory.Exists(p) || (IsVideo(p) && File.Exists(p)))]; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { Error = ex.Message; return; }
        if (found.Count == 0)
        {
            Page = "direct";
            Error = paths.Count == 1 ? $"Can't open {paths[0]}: it isn't a folder or a video." : "None of these is a folder or a video.";
            return;
        }
        if (found.Count == 1 && Directory.Exists(found[0])) { UseFolder(found[0]); Log($"Folder opened: {Folder}"); return; }
        UseOnly(found);
        if (Only.Count > 0 && Error == null) Log($"Opened only {(Only.Count == 1 ? Only[0] : $"{OnlyText} in {Folder}")}");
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
                $"The originals this run replaced ({Format.Size(_runKeptBytes)}) are deleted from ReelPrep's originals folder.\n\n"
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

    internal static (int Deleted, int Failed) DeleteKept(List<string> files)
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
        if (!AnyBusy) return true;
        if (ConfirmDialog != null && !await ConfirmDialog("Stop and close?", IsRunning || Compress.IsBusy
                ? "A file is being processed. Closing stops it: the unfinished new file is deleted and its original stays as it was. Files already done stay done."
                : Versions.IsBusy ? "Compare is still measuring. It only reads your files, so nothing is lost." : Library.IsBusy ? "Library Check is still working. It only reads your files, so nothing is lost." : "Analyze is still reading files.", "Stop and close"))
            return false;
        Stop();
        Compress.StopCommand.Execute(null);
        Versions.StopCommand.Execute(null);
        Library.StopCommand.Execute(null);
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
            if (r.InPlaceCount > 0) parts.Add($"{r.InPlaceCount} quick {(r.InPlaceCount == 1 ? "edit" : "edits")}");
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
        if (HasFolder)
            foreach (var r in new[] { Folder, Workspace.For(Folder).Base })
                if (!roots.Contains(r, StringComparer.OrdinalIgnoreCase)) roots.Insert(0, r);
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
            Notify(nameof(OriginalsText), nameof(KeepOriginals), nameof(ReadThroughIndex), nameof(ReadThroughHint));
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
