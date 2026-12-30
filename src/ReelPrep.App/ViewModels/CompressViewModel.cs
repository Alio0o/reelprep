using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReelPrep.App.Services;
using ReelPrep.Core;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Scan;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;
using Avalonia.Threading;

namespace ReelPrep.App.ViewModels;

/// <summary>One video in the Compress list.</summary>
public sealed partial class CompressRow(string path) : ObservableObject
{
    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(Path);
    public CompressPlan? Plan { get; set; }
    /// <summary>The trial measured for the settings now picked (a change of settings clears it).</summary>
    public Trial? Trial { get; set; }
    public Dictionary<string, Trial> Measured { get; } = [];
    /// <summary>The preset Library Check suggested for this video; null: the one picked at the top.</summary>
    public CompressPreset? Suggested { get; set; }
    /// <summary>The trial was measured on another video of the batch.</summary>
    public bool TrialShared { get; set; }
    /// <summary>A shared trial whose bitrate was measured on this video itself.</summary>
    public bool Sized { get; set; }
    public bool Finished { get; set; }
    /// <summary>"Medium, Fast p4" (or the day, for older ones) when ReelPrep made this file before; null when not (or not known).</summary>
    public string? Already { get; set; }
    /// <summary>The user wants it compressed once more all the same.</summary>
    public bool Again { get; set; }
    /// <summary>Its new file is finished and waits for the original to be free.</summary>
    public bool Held { get; set; }
    /// <summary>A batch passes it by, unless asked to do it again.</summary>
    public bool IsLeftOut => Already != null && !Again && !Finished && !Held;
    public bool IsPending => Plan != null && !Finished && !Held;

    [ObservableProperty] public partial string Now { get; set; } = "Reading…";
    [ObservableProperty] public partial string NowDetail { get; set; } = "";
    [ObservableProperty] public partial string After { get; set; } = "";
    [ObservableProperty] public partial string AfterDetail { get; set; } = "";
    [ObservableProperty] public partial string Quality { get; set; } = "";
    [ObservableProperty] public partial string QualityDetail { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "";
    /// <summary>"", "work", "ok", "warn" or "err".</summary>
    [ObservableProperty] public partial string State { get; set; } = "";
    [ObservableProperty] public partial double Percent { get; set; }

    public bool IsWorking => State == "work";
    public bool CanRetry => IsPending && State == "err";
    public bool CanCompare => IsPending && !IsLeftOut && !CanRetry;

    partial void OnStateChanged(string value) { OnPropertyChanged(nameof(IsWorking)); Refresh(); }
    internal void Refresh()
    {
        foreach (var n in new[] { nameof(CanCompare), nameof(CanRetry), nameof(IsLeftOut) }) OnPropertyChanged(n);
    }
}

/// <summary>The Compress screen: a list of videos, a preset, and one button that makes them small.</summary>
public sealed partial class CompressViewModel : ObservableObject
{
    private readonly MainWindowViewModel _main;
    private readonly CompressOptions _o;
    private CancellationTokenSource? _cts;
    private EncoderInfo? _encoder;
    private readonly List<string> _kept = [];
    private long _keptBytes;
    /// <summary>What the running batch still has to do. Plex Direct Play leaves these files alone.</summary>
    private readonly List<CompressRow> _batch = [];

    /// <summary>The running batch will replace this file. The same folder can be open under another name, so size counts too.</summary>
    internal bool WillReplace(string path, long size) => _batch.Any(r => MainWindowViewModel.SameFile(r.Path, r.Plan!.Info.Size, path, size));

    public CompressViewModel(MainWindowViewModel main)
    {
        _main = main;
        _o = main.Settings.Compress;
        Rows.CollectionChanged += (_, _) => Refresh();
        Waiting.Replaced += WaitingReplaced;
        Waiting.Discarded += () => { foreach (var r in Rows.Where(r => r.Held)) { r.Held = false; ShowPlan(r); r.Refresh(); } Refresh(); };
        LoadLanguages(AudioLanguages, _o.AudioLanguages);
        LoadLanguages(SubtitleLanguages, _o.SubtitleLanguages);
    }

    public ObservableCollection<CompressRow> Rows { get; } = [];
    public WaitingFilesViewModel Waiting => _main.Waiting;
    public ObservableCollection<LanguageChoice> AudioLanguages { get; } = [];
    public ObservableCollection<LanguageChoice> SubtitleLanguages { get; } = [];

    public Func<Task<IReadOnlyList<string>>>? PickFilesDialog { get; set; }
    public Func<string, Preview, Task>? CompareDialog { get; set; }

    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }
    /// <summary>Where the batch is, and when it ends.</summary>
    [ObservableProperty] public partial string BatchText { get; set; } = "";
    [ObservableProperty] public partial string Message { get; set; } = "";
    [ObservableProperty] public partial string EncoderText { get; set; } = "Checking the graphics card…";
    [ObservableProperty] public partial bool HasCard { get; set; } = true;

    public bool IsIdle => !IsBusy;
    public bool HasRows => Rows.Count > 0;
    public bool CanStart => !IsBusy && Rows.Any(r => r.IsPending);
    public bool HasKept => _kept.Count > 0 && !IsBusy;
    public string KeptText => $"Delete this batch's {Format.Plural(_kept.Count, "original")} ({Format.Size(_keptBytes)})…";
    /// <summary>Videos sent here by Library Check that aren't done yet.</summary>
    public int WaitingCount => _main.Settings.CompressWaiting.Count;
    public string WaitingText => $"{WaitingCount:N0} waiting";
    public bool HasWaiting => WaitingCount > 0;
    public bool HasSuggested => Rows.Any(r => r is { Suggested: not null, Finished: false });
    public string SuggestedText => $"{Format.Plural(Rows.Count(r => r is { Suggested: not null, Finished: false }), "video")} from Library Check with the preset it suggested, shown under After.";
    public string HomeText => IsBusy ? "Working now" : HasWaiting && !HasRows ? Format.Plural(WaitingCount, "video") + " from Library Check" : HasRows ? Format.Plural(Rows.Count, "video") + " in the list" : "Add files or a folder";

    partial void OnIsBusyChanged(bool value) { Refresh(); _main.CompressBusyChanged(); }

    private void Refresh()
    {
        foreach (var n in new[] { nameof(IsIdle), nameof(HasRows), nameof(CanStart), nameof(HasKept), nameof(KeptText), nameof(HomeText), nameof(ShowTestFirst), nameof(WaitingCount), nameof(WaitingText), nameof(HasWaiting), nameof(HasSuggested), nameof(SuggestedText) }) OnPropertyChanged(n);
    }

    // ---------- settings ----------

    public bool IsSmall { get => _o.Preset == CompressPreset.Small; set => Pick(value, CompressPreset.Small); }
    public bool IsMedium { get => _o.Preset == CompressPreset.Medium; set => Pick(value, CompressPreset.Medium); }
    public bool IsHigh { get => _o.Preset == CompressPreset.High; set => Pick(value, CompressPreset.High); }
    public bool IsUltra { get => _o.Preset == CompressPreset.Ultra; set => Pick(value, CompressPreset.Ultra); }
    public bool IsCustom { get => _o.Preset == CompressPreset.Custom; set => Pick(value, CompressPreset.Custom); }

    private void Pick(bool on, CompressPreset p)
    {
        if (!on || _o.Preset == p) return;
        _o.Preset = p;
        foreach (var n in new[] { nameof(IsSmall), nameof(IsMedium), nameof(IsHigh), nameof(IsUltra), nameof(IsCustom), nameof(CanLimit) }) OnPropertyChanged(n);
        SettingsChanged();
    }

    public decimal? CustomKbps
    {
        get => _o.CustomKbps;
        set
        {
            int v = (int)Math.Clamp(value ?? 2500, 300, 40000);
            if (v == _o.CustomKbps) return;
            _o.CustomKbps = v;
            OnPropertyChanged();
            SettingsChanged();
        }
    }

    /// <summary>The graphics card when there is one, or always the processor.</summary>
    public bool UseCard
    {
        get => _o.Encoder != EncoderChoice.Processor;
        set
        {
            if (value == UseCard) return;
            var e = value ? EncoderChoice.Auto : EncoderChoice.Processor;
            _o.Encoder = e;
            OnPropertyChanged();
            ShowEncoder();
            SettingsChanged();
        }
    }

    public bool TestQuality { get => _o.TestQuality; set { _o.TestQuality = value; OnPropertyChanged(); OnPropertyChanged(nameof(ShowTestFirst)); Save(); } }

    /// <summary>Which videos get a test. Shown whenever the test is on, so it can be found before adding videos.</summary>
    public bool ShowTestFirst => _o.TestQuality;
    public bool TestFirstOnly
    {
        get => _o.TestFirstOnly;
        set { if (_o.TestFirstOnly == value) return; _o.TestFirstOnly = value; OnPropertyChanged(); OnPropertyChanged(nameof(TestEvery)); SettingsChanged(); }
    }
    public bool TestEvery { get => !TestFirstOnly; set => TestFirstOnly = !value; }

    private static readonly int[] Limits = [0, 2000, 2500, 3000, 3500];
    private bool _ownLimit;

    public IReadOnlyList<string> LimitNames { get; } = [.. Limits.Select(l => l == 0 ? "Automatic" : $"{l:N0} kb/s"), "My own number"];

    /// <summary>The place in <see cref="LimitNames"/>; the last one shows a box to type in.</summary>
    public int LimitIndex
    {
        get => _ownLimit || Array.IndexOf(Limits, _o.MaxKbps) < 0 ? Limits.Length : Array.IndexOf(Limits, _o.MaxKbps);
        set
        {
            if (value < 0 || value == LimitIndex) return;
            _ownLimit = value == Limits.Length;
            SetLimit(_ownLimit ? _o.MaxKbps > 0 ? _o.MaxKbps : 3000 : Limits[value]);
        }
    }
    public bool IsOwnLimit => LimitIndex == Limits.Length;
    /// <summary>Custom is a bitrate already.</summary>
    public bool CanLimit => !IsCustom;
    public decimal? OwnLimit
    {
        get => _o.MaxKbps;
        set { _ownLimit = true; SetLimit((int)Math.Clamp(value ?? 3000, 300, 40000)); }
    }

    private void SetLimit(int kbps)
    {
        bool changed = _o.MaxKbps != kbps;
        _o.MaxKbps = kbps;
        foreach (var n in new[] { nameof(LimitIndex), nameof(IsOwnLimit), nameof(OwnLimit) }) OnPropertyChanged(n);
        if (changed) SettingsChanged();
    }

    private static readonly CompressSpeed[] Speeds = [CompressSpeed.Fast, CompressSpeed.Medium, CompressSpeed.Slow];

    /// <summary>Each speed with the effort level (p1 to p7) that is really passed to an NVIDIA card.</summary>
    public IReadOnlyList<string> SpeedNames { get; } = [.. Speeds.Select(s => $"{s} ({CompressArgs.CardEffort(s, bestTune: true).Level})")];

    /// <summary>The place in <see cref="SpeedNames"/>.</summary>
    public int SpeedIndex
    {
        get => Math.Max(0, Array.IndexOf(Speeds, _o.Speed)); // the older "Fastest" is Fast
        set
        {
            if (value < 0 || value == SpeedIndex) return;
            _o.Speed = Speeds[value];
            OnPropertyChanged();
            ShowEncoder();
            SettingsChanged();
        }
    }
    /// <summary>The levels are an NVIDIA card's own, and only cards with the "ultra high quality" mode gain from a lighter one.</summary>
    public bool CanPickSpeed => _encoder is { } e ? e.UsesCard(_o.Encoder) && e.BestTune : _o.Encoder != EncoderChoice.Processor;

    public bool KeepOriginals
    {
        get => _o.KeepOriginals;
        set { if (_o.KeepOriginals == value) return; _o.KeepOriginals = value; OnPropertyChanged(); Save(); }
    }

    public string AudioText => Language.Labels(_o.AudioLanguages);
    public string SubtitleText => _o.SubtitleLanguages.Count == 0 ? "None" : Language.Labels(_o.SubtitleLanguages);

    private void LoadLanguages(ObservableCollection<LanguageChoice> into, List<string> chosen)
    {
        foreach (var (code, label) in Language.Choices)
            into.Add(new LanguageChoice(code, label) { IsOn = chosen.Contains(code), Changed = LanguagesChanged });
    }

    private void LanguagesChanged(LanguageChoice changed)
    {
        if (!AudioLanguages.Any(l => l.IsOn)) { AudioLanguages.First(l => l.Code == "eng").IsOn = true; return; }
        _o.AudioLanguages = [.. AudioLanguages.Where(l => l.IsOn).Select(l => l.Code)];
        _o.SubtitleLanguages = [.. SubtitleLanguages.Where(l => l.IsOn).Select(l => l.Code)];
        OnPropertyChanged(nameof(AudioText));
        OnPropertyChanged(nameof(SubtitleText));
        foreach (var r in Rows.Where(r => r is { Plan: not null, Finished: false })) r.Plan = CompressPlan.Make(r.Plan!.Info, _o);
        SettingsChanged();
    }

    private CompressPreset PresetOf(CompressRow r) => r.Suggested ?? _o.Preset;
    private string Key(CompressRow r) => $"{PresetOf(r)}/{(PresetOf(r) == CompressPreset.Custom ? _o.CustomKbps : _o.MaxKbps)}/{_encoder?.UsesCard(_o.Encoder)}";

    /// <summary>The settings for one video: the picked ones, with its own preset when it has one.</summary>
    private static CompressOptions For(CompressRow r, CompressOptions o)
    {
        var own = o.Clone();
        if (r.Suggested is { } p) own.Preset = p;
        return own;
    }

    /// <summary>One test can stand for videos with the same kind of picture and preset, in the same folder.</summary>
    private string Like(CompressRow r) => $"{r.Plan!.Kind}|{Key(r)}|{Path.GetDirectoryName(r.Path)?.ToUpperInvariant()}";

    /// <summary>Uses the preset picked at the top for the videos that came with one of their own.</summary>
    [RelayCommand]
    private void DropSuggested()
    {
        if (IsBusy) return;
        foreach (var r in Rows.Where(r => !r.Finished)) r.Suggested = null;
        foreach (var w in _main.Settings.CompressWaiting) (w.Preset, w.Trial) = (_o.Preset, null);
        SettingsChanged();
        Refresh();
    }

    private void Save() => _main.Settings.Save();

    private void SettingsChanged()
    {
        Save();
        foreach (var r in Rows.Where(r => !r.Finished && !r.IsWorking)) { r.Trial = r.Measured.GetValueOrDefault(Key(r)); r.TrialShared = r.Sized = false; }
        foreach (var r in Rows.Where(r => !r.Finished && !r.IsWorking)) { Share(r); ShowPlan(r); }
    }

    /// <summary>With "test only the first", takes over the result of a video already tested, if it's the same kind of picture.</summary>
    private bool Share(CompressRow r)
    {
        if (!_o.TestFirstOnly || r.Plan == null || r.Trial != null) return false;
        if (Rows.FirstOrDefault(x => x != r && x.Plan != null && x.Measured.ContainsKey(Key(x)) && Like(x) == Like(r)) is not { } first) return false;
        r.Trial = first.Measured[Key(first)];
        r.TrialShared = true;
        return true;
    }

    private void ShowPlan(CompressRow r)
    {
        if (r.Plan is not { } p || r.Held) return;
        if (r.IsLeftOut)
        {
            (r.After, r.AfterDetail, r.Quality, r.QualityDetail) = ("", "", "", "");
            r.State = "ok";
            r.Status = $"Already compressed by ReelPrep ({r.Already})";
            return;
        }
        r.State = "";
        r.Status = "";
        var sound = string.Join(", ", p.Audio.Select(a => a.Describe()));
        r.AfterDetail = $"{(r.Suggested is { } own ? own + " preset · " : "")}{Pixels(p.Width, p.Height)}{(p.Video.IsHdr ? ", HDR to normal colour" : "")} · {(sound.Length > 0 ? sound : "no sound")}";
        if (r.Trial is { } t)
        {
            r.After = "about " + Format.Size(p.EstimateSize(t.VideoKbps));
            r.Quality = r.TrialShared ? $"about {t.Score:0}/100" : $"{t.Score:0}/100";
            r.QualityDetail = r.TrialShared ? "from the first video's test" : $"about {t.Lost:0.#}% lost · {t.VideoKbps:N0} kb/s{(Limited(r, t) ? " (limit)" : "")}";
            if (!TooSmallToHelp(p, t)) return;
            // The tested video's bitrate says little about this one's size: that's checked before it's skipped.
            if (r.TrialShared && t.Setting.Kbps == null && !r.Sized) { r.After = "Checked first"; return; }
            r.State = "warn";
            r.Status = "Already small: compressing it saves little";
        }
        else
        {
            r.After = PresetOf(r) == CompressPreset.Custom ? "about " + Format.Size(p.EstimateSize(_o.CustomKbps)) : "Known after the test";
            r.Quality = "Not tested";
            r.QualityDetail = "";
        }
    }

    /// <summary>The picked limit kept it below what the preset aims for.</summary>
    private bool Limited(CompressRow r, Trial t) => _o.MaxKbps > 0 && t.Setting.Kbps == null && PresetGoal.Of(PresetOf(r)) is var goal && t.Score < goal.Score - goal.Slack && t.VideoKbps > _o.MaxKbps * 0.85;

    private static bool TooSmallToHelp(CompressPlan p, Trial t) => p.EstimateSize(t.VideoKbps) > p.Info.Size * 0.88;

    private static string Pixels(int w, int h) => w > 2600 || h > 1500 ? "4K" : w > 1300 || h > 740 ? "1080p" : w > 1000 || h > 600 ? "720p" : $"{w}×{h}";

    // ---------- the encoder ----------

    internal async Task<Compressor> ReadyAsync(RunReport? report = null, CancellationToken ct = default)
    {
        if (!_main.Tools.Has(ToolId.Ffmpeg) || !_main.Tools.Has(ToolId.Ffprobe)) await _main.Tools.RefreshAsync(ct);
        if (!_main.Tools.Has(ToolId.Ffmpeg) || !_main.Tools.Has(ToolId.Ffprobe))
            throw new InvalidOperationException("FFmpeg isn't installed. Get it from Tools → External tools.");
        _encoder ??= await EncoderCheck.DetectAsync(_main.Tools, ct);
        ShowEncoder();
        return new Compressor(_main.Tools, _encoder, report);
    }

    private void ShowEncoder()
    {
        if (_encoder == null) return;
        EncoderText = _encoder.Describe(_o.Encoder) + (!_encoder.UsesCard(_o.Encoder) ? ""
            : !_encoder.BestTune ? $" · Uses level {CompressArgs.CardEffort(_o.Speed, false).Level}, the best one for this card."
            : _o.Speed switch
            {
                CompressSpeed.Slow => " · Slow: same quality, about 5% smaller than Fast, takes about twice as long.",
                CompressSpeed.Medium => " · Medium: same quality, about 2% smaller than Fast, takes nearly twice as long.",
                _ => " · Fast: same quality, about 5% bigger than Slow, in about half the time.",
            });
        OnPropertyChanged(nameof(CanPickSpeed));
        HasCard = _encoder.GraphicsCard;
    }

    /// <summary>Called when the screen is opened: finds the graphics card so the choice is right from the start.</summary>
    public async Task OpenedAsync()
    {
        try { if (_encoder == null) await ReadyAsync(); }
        catch (Exception ex) when (Expected(ex)) { Error = ex.Message; }
        await ShowWaitingAsync();
    }

    private static bool Expected(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidOperationException or ProbeException
        or ToolMissingException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException;

    // ---------- the list ----------

    [RelayCommand]
    private async Task AddFiles()
    {
        if (PickFilesDialog != null && !IsBusy) await AddAsync(await PickFilesDialog());
    }

    [RelayCommand]
    private async Task AddFolder()
    {
        if (_main.FolderPickerDialog == null || IsBusy) return;
        var picker = new FolderPickerViewModel(_main.Folder, _main.Settings.RecentFolders);
        if (await _main.FolderPickerDialog(picker) && !string.IsNullOrWhiteSpace(picker.Path)) await AddAsync([picker.Path]);
    }

    public async Task AddAsync(IReadOnlyList<string> paths)
    {
        if (IsBusy) { Error = "Compress is busy; add videos once it has finished."; return; }
        if (paths.Count == 0) return;
        Error = null;
        try
        {
            var compressor = await ReadyAsync();
            var files = await Task.Run(() => paths.SelectMany(p => Directory.Exists(p) ? Scanner.Scan(p).Files.Select(f => f.Path) : [p])
                .Where(f => Scanner.VideoExtensions.Contains(Path.GetExtension(f)))
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(NaturalOrder.Cmp).ToList());
            var fresh = files.Where(f => !Rows.Any(r => !r.Finished && r.Path.Equals(f, StringComparison.OrdinalIgnoreCase))).Select(f => new CompressRow(f)).ToList();
            if (files.Count == 0) { Error = "No videos were found there."; return; }
            foreach (var r in fresh) Rows.Add(r);
            foreach (var r in fresh) await ReadAsync(compressor, r);
        }
        catch (Exception ex) when (Expected(ex)) { Error = ex.Message; }
        Refresh();
    }

    // ---------- videos sent here by Library Check ----------

    /// <summary>Puts videos on the list to be compressed; they wait there, also through a restart, until they're done or taken off.</summary>
    internal void AddFromLibrary(IReadOnlyList<WaitingVideo> videos)
    {
        var waiting = _main.Settings.CompressWaiting;
        var known = waiting.Select(w => w.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        waiting.AddRange(videos.Where(v => known.Add(v.Path)));
        Save();
        Refresh();
        if (_encoder != null) _ = ShowWaitingAsync(); // the list was open before; otherwise it's filled when it opens
    }

    private bool _showing;

    private async Task ShowWaitingAsync()
    {
        if (_showing) return;
        _showing = true;
        try
        {
            while (true)
            {
                var there = Rows.Where(r => !r.Finished).Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var fresh = _main.Settings.CompressWaiting.Where(w => !there.Contains(w.Path)).ToList();
                if (fresh.Count == 0) return;
                var compressor = await ReadyAsync();
                var gone = await Task.Run(() => fresh.Where(w => !File.Exists(w.Path) && Directory.Exists(Path.GetPathRoot(w.Path))).ToHashSet());
                _main.Settings.CompressWaiting.RemoveAll(gone.Contains);
                var rows = new List<CompressRow>();
                foreach (var w in fresh.Where(w => !gone.Contains(w)).OrderBy(w => w.Path, NaturalOrder.Cmp))
                {
                    var r = new CompressRow(w.Path) { Suggested = w.Preset };
                    if (w.Trial is { Believable: true } && (_o.MaxKbps == 0 || w.Trial.VideoKbps <= _o.MaxKbps)) r.Trial = r.Measured[Key(r)] = w.Trial;
                    rows.Add(r);
                    Rows.Add(r);
                }
                if (gone.Count > 0) { Save(); Message = $"{Format.Plural(gone.Count, "video")} from Library Check left out: moved or deleted since."; }
                foreach (var r in rows) await ReadAsync(compressor, r);
            }
        }
        catch (Exception ex) when (Expected(ex)) { Error = ex.Message; }
        finally { _showing = false; Refresh(); }
    }

    private void StopWaiting(IEnumerable<CompressRow> rows)
    {
        var paths = rows.Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_main.Settings.CompressWaiting.RemoveAll(w => paths.Contains(w.Path)) > 0) Save();
    }

    /// <summary>What's inside the file: from an analysis on this PC when the file hasn't changed since, else read now.</summary>
    private static async Task<MediaInfo> InfoAsync(Compressor compressor, string path)
    {
        var known = await Task.Run(() => new FileInfo(path) is { Exists: true } f ? ProbeCache.For("plex-direct-play").Peek(path, f.Length, f.LastWriteTimeUtc) : null);
        return known ?? await compressor.ProbeAsync(path, default);
    }

    private async Task ReadAsync(Compressor compressor, CompressRow r)
    {
        try
        {
            var plan = CompressPlan.Make(await InfoAsync(compressor, r.Path), _o);
            r.Plan = plan;
            r.Already = await Task.Run(() => CompressHistory.MadeHere(plan.Info));
            if (Waiting.Has(r.Path)) Hold(r, "Finished already: it takes the original's place as soon as that is free.");
            r.Now = Format.Size(plan.Info.Size);
            r.NowDetail = $"{Pixels(plan.Video.Width, plan.Video.Height)} {Codecs.Friendly(plan.Video.Codec)}{(plan.Video.IsHdr ? " HDR" : "")} · {plan.SourceVideoKbps:N0} kb/s";
            ShowPlan(r);
        }
        catch (Exception ex) when (Expected(ex)) { r.Now = ""; r.State = "err"; r.Status = ex.Message; }
        r.Refresh();
        Refresh();
    }

    private static void Hold(CompressRow r, string status)
    {
        r.Held = true;
        r.State = "warn";
        r.Status = status;
        r.Refresh();
    }

    /// <summary>Puts a video that was compressed before back in the batch.</summary>
    [RelayCommand]
    private void Again(CompressRow row)
    {
        if (IsBusy) return;
        row.Again = true;
        ShowPlan(row);
        row.Refresh();
        Refresh();
    }

    [RelayCommand]
    private void Remove(CompressRow row) { if (!IsBusy) { StopWaiting([row]); Rows.Remove(row); } }

    [RelayCommand]
    private void Clear() { if (!IsBusy) { StopWaiting(Rows); Rows.Clear(); Message = ""; Error = null; } }

    // ---------- work ----------

    /// <summary>Runs one job with Stop, errors and the busy state taken care of.</summary>
    private async Task WorkAsync(Func<CancellationToken, Task> job)
    {
        if (IsBusy) return;
        Error = null;
        Message = "";
        _cts = new CancellationTokenSource();
        IsBusy = true;
        try { await job(_cts.Token); }
        catch (OperationCanceledException) { Message = "Stopped."; }
        catch (Exception ex) when (Expected(ex)) { Error = ex.Message; }
        finally
        {
            foreach (var r in Rows.Where(r => r.IsWorking)) ShowPlan(r);
            _batch.Clear();
            IsBusy = false;
            BatchText = "";
            _cts.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private void Stop() => _cts?.Cancel();

    private Compressor.ProgressHandler Progress(CompressRow r, BatchClock? batch = null)
    {
        DateTime started = DateTime.Now, shown = default;
        string last = "";
        return (stage, pct) =>
        {
            var now = DateTime.Now;
            if (stage != last) (started, last) = (now, stage);
            else if (now - shown < TimeSpan.FromMilliseconds(400)) return;
            shown = now;
            var elapsed = now - started;
            var left = stage == "Compressing" && pct is > 1 and < 100 && elapsed.TotalSeconds > 8 ? TimeSpan.FromSeconds(elapsed.TotalSeconds * (100 - pct) / pct) : (TimeSpan?)null;
            Dispatcher.UIThread.Post(() =>
            {
                if (!r.IsWorking) return;
                if (batch != null) { batch.Progress(pct); BatchText = batch.Describe(); }
                r.Percent = pct;
                r.Status = stage + (stage == "Compressing" ? $" {pct:0}%" : "") + (left is { } l ? $" · {(l.TotalMinutes < 1 ? "under a minute" : $"{Math.Ceiling(l.TotalMinutes):0} min")} left" : "");
            });
        };
    }

    private static void Begin(CompressRow r, string status) { r.State = "work"; r.Percent = 0; r.Status = status; }

    private sealed record Tested(string Key, string? Folder, double Quality);
    private readonly List<Tested> _tested = [];

    private async Task<Trial> TestRowAsync(Compressor c, CompressRow r, CancellationToken ct, BatchClock? batch = null)
    {
        if (r.Trial is { } known) return known;
        if (Share(r)) { ShowPlan(r); return r.Trial!; }
        Begin(r, "Testing quality");
        // Start from what fitted the video tested last with this preset, in the same folder if there is one.
        var folder = Path.GetDirectoryName(r.Path);
        var near = _tested.LastOrDefault(x => x.Key == Key(r) && string.Equals(x.Folder, folder, StringComparison.OrdinalIgnoreCase))
                   ?? _tested.LastOrDefault(x => x.Key == Key(r));
        var (best, _) = await c.TestAsync(r.Plan!, For(r, _o), Progress(r, batch), ct, near?.Quality);
        r.Trial = r.Measured[Key(r)] = best;
        if (best.Setting.Kbps == null) _tested.Add(new(Key(r), folder, best.Setting.Quality));
        ShowPlan(r);
        return best;
    }

    /// <summary>Measures every video without converting any.</summary>
    [RelayCommand]
    private Task TestAll() => WorkAsync(async ct =>
    {
        var c = await ReadyAsync(ct: ct);
        foreach (var r in Rows.Where(r => r.IsPending && !r.IsLeftOut).ToList()) await TestRowAsync(c, r, ct);
        Message = "Tested. Nothing was changed.";
    });

    /// <summary>Fills in the bitrate the app would pick for the first video, as a starting point for typing one.</summary>
    [RelayCommand]
    private Task Suggest() => WorkAsync(async ct =>
    {
        if (Rows.FirstOrDefault(r => r.IsPending) is not { } r) { Message = "Add a video first."; return; }
        var c = await ReadyAsync(ct: ct);
        Begin(r, "Working out a bitrate");
        var o = _o.Clone();
        (o.Preset, o.MaxKbps) = (CompressPreset.Medium, 0);
        var (best, _) = await c.TestAsync(r.Plan!, o, Progress(r), ct);
        ShowPlan(r);
        CustomKbps = (int)Math.Round(best.VideoKbps / 50) * 50;
        Message = $"{CustomKbps:N0} kb/s should keep about {best.Score:0}% of the quality of {r.Name}.";
    });

    /// <summary>A 30-second clip, original against compressed.</summary>
    [RelayCommand]
    private Task Compare(CompressRow r) => WorkAsync(async ct =>
    {
        if (r.Plan == null) return;
        var c = await ReadyAsync(ct: ct);
        var setting = PresetOf(r) == CompressPreset.Custom ? Compressor.Untested(_o) : (await TestRowAsync(c, r, ct)).Setting;
        Begin(r, "Making a 30-second clip");
        var preview = await c.PreviewAsync(r.Plan, setting, For(r, _o), Progress(r), ct);
        ShowPlan(r);
        if (CompareDialog != null) await CompareDialog(r.Name, preview);
    });

    /// <summary>What the batch will do, for its clock: which videos get a test of their own is known beforehand.</summary>
    private List<BatchClock.Job> Jobs(IReadOnlyList<CompressRow> rows, CompressOptions o)
    {
        var known = Rows.Where(r => r.Plan != null && r.Measured.ContainsKey(Key(r))).Select(Like).ToHashSet();
        return [.. rows.Select(r => new BatchClock.Job(Math.Max(1, r.Plan!.Info.DurationSeconds) * (r.Plan.Width * (double)r.Plan.Height + 0.25 * r.Plan.Video.Width * r.Plan.Video.Height),
            o.TestQuality && r.Trial == null && (known.Add(Like(r)) || !o.TestFirstOnly)))];
    }

    [RelayCommand]
    private async Task Start()
    {
        if (!CanStart) return;
        var rows = Rows.Where(r => r.IsPending && !r.IsLeftOut).ToList();
        var before = Rows.Where(r => r.IsPending && r.IsLeftOut).ToList();
        if (rows.Count == 0)
        {
            if (await AskAgainAsync(before)) { _kept.Clear(); _keptBytes = 0; await RunAsync(before); }
            return;
        }
        if (_main.ConfirmDialog != null && !await _main.ConfirmDialog($"Compress {Format.Plural(rows.Count, "video")}?",
                (_o.TestQuality ? (_o.TestFirstOnly && rows.Count > 1 ? "The first video in each folder is tested on short samples; the others like it use the same setting.\n" : "Each video is tested on short samples first, then the whole file is converted.\n") : "The whole files are converted without a quality test.\n")
                + "The new file is checked before it takes the original's place.\n\n"
                + (before.Count > 0 ? $"{Format.Plural(before.Count, "video")} compressed by ReelPrep before {(before.Count == 1 ? "is" : "are")} left out; you're asked about {(before.Count == 1 ? "it" : "them")} at the end.\n\n" : "")
                + (_o.KeepOriginals ? "The originals are kept until you delete them with the button at the bottom (or for " + _main.Settings.KeepDays + " days)."
                                    : "The originals are deleted for good as soon as each new file is in place. This can't be undone."), "Start")) return;
        _kept.Clear();
        _keptBytes = 0;
        if (await RunAsync(rows) && before.Count > 0 && await AskAgainAsync(before)) await RunAsync(before);
    }

    /// <summary>Videos ReelPrep compressed before are only done once more when the user says so.</summary>
    private async Task<bool> AskAgainAsync(List<CompressRow> rows)
    {
        if (rows.Count == 0 || _main.ConfirmDialog == null) return false;
        if (!await _main.ConfirmDialog($"Compress {Format.Plural(rows.Count, "video")} again?",
                $"ReelPrep compressed {(rows.Count == 1 ? "this one" : "these")} before:\n" + string.Join("\n", rows.Take(8).Select(r => "• " + r.Name)) + (rows.Count > 8 ? $"\n• and {rows.Count - 8} more" : "")
                + "\n\nDoing it again costs some more quality and usually saves little. Cancel leaves them as they are.", "Compress again")) return false;
        foreach (var r in rows) { r.Again = true; ShowPlan(r); r.Refresh(); }
        return true;
    }

    /// <summary>Does one video that failed once more.</summary>
    [RelayCommand]
    private Task Retry(CompressRow row) => row.IsPending ? RunAsync([row]) : Task.CompletedTask;

    /// <summary>Compresses these videos. False when it was stopped or couldn't start.</summary>
    private async Task<bool> RunAsync(List<CompressRow> rows)
    {
        bool completed = false;
        await WorkAsync(async ct =>
        {
            int all = rows.Count;
            rows.RemoveAll(r => _main.WillReplace(r.Path, r.Plan!.Info.Size));
            int others = all - rows.Count;
            if (rows.Count == 0) { Error = "Plex Direct Play is working on these files; start this once it has finished."; return; }
            if (others > 0) Error = $"{Format.Plural(others, "video")} left out: Plex Direct Play is working on {(others == 1 ? "it" : "them")}. Start again once it has finished.";
            var folders = rows.Select(r => Path.GetDirectoryName(r.Path)!).Distinct(StringComparer.OrdinalIgnoreCase).DistinctBy(f => Workspace.For(f).Base, StringComparer.OrdinalIgnoreCase).ToList();
            if (await Task.Run(() => folders.Select(Workspace.Problem).FirstOrDefault(p => p != null), ct) is { } problem) { Error = problem; return; }
            _batch.AddRange(rows);
            // One setting for the whole batch, whatever is clicked meanwhile.
            var o = _o.Clone();
            o.LooseSubtitles = _main.PlexCheck.LooseSubtitles != ReelPrep.Core.Subtitles.LooseSubtitles.Leave;
            var folder = Path.GetDirectoryName(rows[0].Path)!;
            using var report = new RunReport("Compress", folder, $"Preset: {o.Preset}{(o.Preset == CompressPreset.Custom ? $" {o.CustomKbps} kb/s" : o.MaxKbps > 0 ? $", at most {o.MaxKbps} kb/s" : "")}{Environment.NewLine}Speed: {o.Speed}{Environment.NewLine}Originals: {(o.KeepOriginals ? "kept until deleted" : "deleted once the new file is in place")}", DateTime.Now);
            var c = await ReadyAsync(report, ct);
            int ok = 0, failed = 0, skipped = 0, waiting = 0;
            long saved = 0;
            var batch = new BatchClock(Jobs(rows, o));
            foreach (var r in rows)
            {
                if (rows.IndexOf(r) is > 0 and var n) _batch.Remove(rows[n - 1]);
                if (Waiting.HasAny) await Waiting.RefreshAsync(); // one that was playing may be free now
                batch.Next();
                BatchText = batch.Describe();
                var own = For(r, o);
                EncodeSetting setting = Compressor.Untested(own);
                try
                {
                    Begin(r, "Measuring the original");
                    r.Plan = await c.MeasureAsync(r.Plan!, own, ct);
                    if (o.TestQuality)
                    {
                        var t = await TestRowAsync(c, r, ct, batch);
                        setting = t.Setting;
                        if (r.TrialShared && !r.Sized && (o.MaxKbps > 0 || TooSmallToHelp(r.Plan!, t)))
                        {
                            Begin(r, "Checking its size");
                            t = r.Trial = await c.SizeAsync(r.Plan!, t, own, Progress(r, batch), ct);
                            r.Sized = true;
                            setting = t.Setting;
                            ShowPlan(r);
                        }
                        if (TooSmallToHelp(r.Plan!, t)) { r.Status = "Skipped: already small, compressing it saves little"; skipped++; continue; }
                    }
                    else if (own.MaxKbps > 0 && own.Preset != CompressPreset.Custom)
                    {
                        // Without a test the usual setting could go over the limit.
                        Begin(r, "Checking its size");
                        setting = (await c.SizeAsync(r.Plan!, new Trial(setting, 0, PresetGoal.Of(own.Preset).Score, 0), own, Progress(r, batch), ct)).Setting;
                    }
                }
                catch (Exception ex) when (Expected(ex)) { r.State = "err"; r.Status = ex.Message; failed++; continue; }
                Begin(r, "Compressing");
                batch.Compressing();
                BatchText = batch.Describe();
                var plan = r.Plan!;
                var result = await c.EncodeAsync(plan, setting, own, Progress(r, batch), ct, _main.Run.KeepDates);
                report.Row(result.Outcome switch { FileOutcome.Replaced => "OK", FileOutcome.Skipped => "SKIPPED", FileOutcome.Stopped => "STOPPED", FileOutcome.Waiting => "WAITING", _ => "FAILED" }, r.Name,
                    new FilePlan { Path = r.Path, TaskId = "compress", Action = FileAction.Rewrite, Why = $"Compress at {setting}", OutputPath = plan.OutputPath, Size = plan.Info.Size }, result.Output, result.SizeAfter, result.Message);
                if (result.Outcome == FileOutcome.Stopped) { ShowPlan(r); throw new OperationCanceledException(); }
                if (result.Ok)
                {
                    ok++;
                    batch.Converted();
                    saved += plan.Info.Size - result.SizeAfter;
                    Done(r, result.SizeAfter);
                    if (result.KeptSubtitles.Count > 0)
                    {
                        _kept.AddRange(result.KeptSubtitles);
                        if (result.KeptRoot is { } place && !_main.Settings.KeptRoots.Contains(place, StringComparer.OrdinalIgnoreCase)) { _main.Settings.KeptRoots.Add(place); Save(); }
                    }
                    if (result.KeptAt is { } kept)
                    {
                        _kept.Add(kept);
                        _keptBytes += plan.Info.Size;
                        if (result.KeptRoot is { } root && !_main.Settings.KeptRoots.Contains(root, StringComparer.OrdinalIgnoreCase)) { _main.Settings.KeptRoots.Add(root); Save(); }
                    }
                }
                else if (result.WaitingRoot is { } held)
                {
                    waiting++;
                    batch.Converted();
                    Hold(r, result.Message);
                    await Waiting.AddAsync(held);
                }
                else if (result.Outcome == FileOutcome.Skipped) { r.State = "warn"; r.Status = result.Message; skipped++; }
                else { r.State = "err"; r.Status = result.Message; failed++; }
            }
            Message = $"{Format.Plural(ok, "video")} compressed, {Format.Size(saved)} saved" + (waiting > 0 ? $" · {waiting} finished, waiting for the original to be free" : "") + (skipped > 0 ? $" · {skipped} skipped" : "") + (failed > 0 ? $" · {failed} failed" : "") + ".";
            completed = true;
        });
        if (Waiting.HasAny) await Waiting.RefreshAsync();
        Refresh();
        return completed;
    }

    private void Done(CompressRow r, long size)
    {
        r.Finished = true;
        r.Held = false;
        StopWaiting([r]);
        r.After = Format.Size(size);
        r.State = "ok";
        r.Status = $"Done: {100 - 100.0 * size / r.Plan!.Info.Size:0}% smaller";
        r.Refresh();
    }

    private void WaitingReplaced(string root, FinishedFile file, string? kept, long size)
    {
        if (Rows.FirstOrDefault(r => r.Held && MainWindowViewModel.SameFile(r.Path, r.Plan!.Info.Size, file.Original, file.OriginalSize)) is not { } row) return;
        Done(row, size);
        if (kept != null) { _kept.Add(kept); _keptBytes += file.OriginalSize; }
        if (!IsBusy) Message = $"{row.Name} is in place now.";
        Refresh();
    }

    // ---------- originals ----------

    [RelayCommand]
    private async Task DeleteKept()
    {
        if (!HasKept) return;
        if (_main.ConfirmDialog != null && !await _main.ConfirmDialog($"Delete {Format.Plural(_kept.Count, "original")} for good?",
                $"The originals this batch replaced ({Format.Size(_keptBytes)}) are deleted permanently, not moved to the Recycle Bin. Do this once you've checked the new files. It can't be undone.", "Delete for good")) return;
        var files = _kept.ToList();
        var (deleted, failed) = await Task.Run(() => MainWindowViewModel.DeleteKept(files));
        _kept.Clear();
        _keptBytes = 0;
        Refresh();
        Message = $"Deleted {Format.Plural(deleted, "original")}." + (failed > 0 ? $" {failed} couldn't be deleted; see Tools → Kept originals." : "");
    }

    [RelayCommand]
    private void GoHome() => _main.Page = "home";
}
