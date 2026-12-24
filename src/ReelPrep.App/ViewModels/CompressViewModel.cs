using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
    /// <summary>The trial was measured on another video of the batch.</summary>
    public bool TrialShared { get; set; }
    public bool Finished { get; set; }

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
    public bool CanCompare => Plan != null && !Finished;

    partial void OnStateChanged(string value) => OnPropertyChanged(nameof(IsWorking));
    internal void Refresh() => OnPropertyChanged(nameof(CanCompare));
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
        LoadLanguages(AudioLanguages, _o.AudioLanguages);
        LoadLanguages(SubtitleLanguages, _o.SubtitleLanguages);
    }

    public ObservableCollection<CompressRow> Rows { get; } = [];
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
    public bool CanStart => !IsBusy && Rows.Any(r => r is { Plan: not null, Finished: false });
    public bool HasKept => _kept.Count > 0 && !IsBusy;
    public string KeptText => $"Delete this batch's {Format.Plural(_kept.Count, "original")} ({Format.Size(_keptBytes)})…";
    public string HomeText => IsBusy ? "Working now" : HasRows ? Format.Plural(Rows.Count, "video") + " in the list" : "Add files or a folder";

    partial void OnIsBusyChanged(bool value) { Refresh(); _main.CompressBusyChanged(); }

    private void Refresh()
    {
        foreach (var n in new[] { nameof(IsIdle), nameof(HasRows), nameof(CanStart), nameof(HasKept), nameof(KeptText), nameof(HomeText), nameof(ShowTestFirst) }) OnPropertyChanged(n);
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
        foreach (var n in new[] { nameof(IsSmall), nameof(IsMedium), nameof(IsHigh), nameof(IsUltra), nameof(IsCustom) }) OnPropertyChanged(n);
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

    /// <summary>0: graphics card when there is one; 1: processor.</summary>
    public int EncoderIndex
    {
        get => _o.Encoder == EncoderChoice.Processor ? 1 : 0;
        set
        {
            var e = value == 1 ? EncoderChoice.Processor : EncoderChoice.Auto;
            if (value < 0 || e == _o.Encoder) return;
            _o.Encoder = e;
            OnPropertyChanged();
            ShowEncoder();
            SettingsChanged();
        }
    }

    public bool TestQuality { get => _o.TestQuality; set { _o.TestQuality = value; OnPropertyChanged(); OnPropertyChanged(nameof(ShowTestFirst)); Save(); } }

    /// <summary>A season from one source: one test is enough. Only offered when there's more than one video.</summary>
    public bool ShowTestFirst => Rows.Count > 1 && _o.TestQuality;
    public bool TestFirstOnly
    {
        get => _o.TestFirstOnly;
        set { if (_o.TestFirstOnly == value) return; _o.TestFirstOnly = value; OnPropertyChanged(); SettingsChanged(); }
    }

    /// <summary>0: normal, 1: fast, 2: fastest.</summary>
    public int SpeedIndex
    {
        get => Math.Clamp((int)_o.Speed, 1, 3) - 1;
        set
        {
            if (value < 0 || value == SpeedIndex) return;
            _o.Speed = (CompressSpeed)(value + 1);
            OnPropertyChanged();
            ShowEncoder();
            Save();
        }
    }
    /// <summary>The processor already uses all of its cores for one film.</summary>
    public bool CanPickSpeed => _encoder?.UsesCard(_o.Encoder) ?? _o.Encoder != EncoderChoice.Processor;

    public bool KeepOriginals
    {
        get => _o.KeepOriginals;
        set { if (_o.KeepOriginals == value) return; _o.KeepOriginals = value; OnPropertyChanged(); OnPropertyChanged(nameof(ReplaceDirectly)); Save(); }
    }
    public bool ReplaceDirectly { get => !_o.KeepOriginals; set => KeepOriginals = !value; }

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

    private string Key => $"{_o.Preset}/{(_o.Preset == CompressPreset.Custom ? _o.CustomKbps : 0)}/{_encoder?.UsesCard(_o.Encoder)}";

    private void Save() => _main.Settings.Save();

    private void SettingsChanged()
    {
        Save();
        foreach (var r in Rows.Where(r => !r.Finished && !r.IsWorking)) { r.Trial = r.Measured.GetValueOrDefault(Key); r.TrialShared = false; }
        foreach (var r in Rows.Where(r => !r.Finished && !r.IsWorking)) { Share(r); ShowPlan(r); }
    }

    /// <summary>With "test only the first", takes over the result of a video already tested, if it's the same kind of picture.</summary>
    private bool Share(CompressRow r)
    {
        if (!_o.TestFirstOnly || r.Plan == null || r.Trial != null) return false;
        if (Rows.FirstOrDefault(x => x != r && x.Plan?.Kind == r.Plan.Kind && x.Measured.ContainsKey(Key)) is not { } first) return false;
        r.Trial = first.Measured[Key];
        r.TrialShared = true;
        return true;
    }

    private void ShowPlan(CompressRow r)
    {
        if (r.Plan is not { } p) return;
        r.State = "";
        r.Status = "";
        var sound = string.Join(", ", p.Audio.Select(a => a.Describe()));
        r.AfterDetail = $"{Pixels(p.Width, p.Height)}{(p.Video.IsHdr ? ", HDR to normal colour" : "")} · {(sound.Length > 0 ? sound : "no sound")}";
        if (r.Trial is { } t)
        {
            r.After = "about " + Format.Size(p.EstimateSize(t.VideoKbps));
            r.Quality = r.TrialShared ? $"about {t.Score:0}/100" : $"{t.Score:0}/100";
            r.QualityDetail = r.TrialShared ? "from the first video's test" : $"about {t.Lost:0.#}% lost · {t.VideoKbps:N0} kb/s";
            if (TooSmallToHelp(p, t)) { r.State = "warn"; r.Status = "Already small: compressing it saves little"; }
        }
        else
        {
            r.After = _o.Preset == CompressPreset.Custom ? "about " + Format.Size(p.EstimateSize(_o.CustomKbps)) : "Known after the test";
            r.Quality = "Not tested";
            r.QualityDetail = "";
        }
    }

    private static bool TooSmallToHelp(CompressPlan p, Trial t) => p.EstimateSize(t.VideoKbps) > p.Info.Size * 0.88;

    private static string Pixels(int w, int h) => w > 2600 || h > 1500 ? "4K" : w > 1300 || h > 740 ? "1080p" : w > 1000 || h > 600 ? "720p" : $"{w}×{h}";

    // ---------- the encoder ----------

    private async Task<Compressor> ReadyAsync(RunReport? report = null, CancellationToken ct = default)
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
        EncoderText = _encoder.Describe(_o.Encoder) + (!_encoder.UsesCard(_o.Encoder) ? "" : _o.Speed switch
        {
            CompressSpeed.Fastest => " · Fastest: 3 parts at once, about 30% quicker. Uses all of the card's video encoder; best when you're away.",
            CompressSpeed.Fast => " · Fast: 2 parts at once, about 20% quicker. Leaves a little room for other work.",
            _ => " · Normal: one piece at a time. Leaves the most room for other work.",
        });
        OnPropertyChanged(nameof(CanPickSpeed));
        HasCard = _encoder.GraphicsCard;
    }

    /// <summary>Called when the screen is opened: finds the graphics card so the choice is right from the start.</summary>
    public async Task OpenedAsync()
    {
        if (_encoder != null) return;
        try { await ReadyAsync(); }
        catch (Exception ex) when (Expected(ex)) { Error = ex.Message; }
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
                .Where(f => Scanner.VideoExtensions.Contains(Path.GetExtension(f))).ToList());
            var fresh = files.Where(f => !Rows.Any(r => !r.Finished && r.Path.Equals(f, StringComparison.OrdinalIgnoreCase))).Select(f => new CompressRow(f)).ToList();
            if (files.Count == 0) { Error = "No videos were found there."; return; }
            foreach (var r in fresh) Rows.Add(r);
            foreach (var r in fresh) await ReadAsync(compressor, r);
        }
        catch (Exception ex) when (Expected(ex)) { Error = ex.Message; }
        Refresh();
    }

    private async Task ReadAsync(Compressor compressor, CompressRow r)
    {
        try
        {
            var plan = CompressPlan.Make(await compressor.ProbeAsync(r.Path, default), _o);
            r.Plan = plan;
            r.Now = Format.Size(plan.Info.Size);
            r.NowDetail = $"{Pixels(plan.Video.Width, plan.Video.Height)} {Codecs.Friendly(plan.Video.Codec)}{(plan.Video.IsHdr ? " HDR" : "")} · {plan.SourceVideoKbps:N0} kb/s";
            ShowPlan(r);
        }
        catch (Exception ex) when (Expected(ex)) { r.Now = ""; r.State = "err"; r.Status = ex.Message; }
        r.Refresh();
        Refresh();
    }

    [RelayCommand]
    private void Remove(CompressRow row) { if (!IsBusy) Rows.Remove(row); }

    [RelayCommand]
    private void Clear() { if (!IsBusy) { Rows.Clear(); Message = ""; Error = null; } }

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

    private async Task<Trial> TestRowAsync(Compressor c, CompressRow r, CancellationToken ct, BatchClock? batch = null)
    {
        if (r.Trial is { } known) return known;
        if (Share(r)) { ShowPlan(r); return r.Trial!; }
        Begin(r, "Testing quality");
        var (best, _) = await c.TestAsync(r.Plan!, _o.Clone(), Progress(r, batch), ct);
        r.Trial = r.Measured[Key] = best;
        ShowPlan(r);
        return best;
    }

    /// <summary>Measures every video without converting any.</summary>
    [RelayCommand]
    private Task TestAll() => WorkAsync(async ct =>
    {
        var c = await ReadyAsync(ct: ct);
        foreach (var r in Rows.Where(r => r is { Plan: not null, Finished: false }).ToList()) await TestRowAsync(c, r, ct);
        Message = "Tested. Nothing was changed.";
    });

    /// <summary>Fills in the bitrate the app would pick for the first video, as a starting point for typing one.</summary>
    [RelayCommand]
    private Task Suggest() => WorkAsync(async ct =>
    {
        if (Rows.FirstOrDefault(r => r is { Plan: not null, Finished: false }) is not { } r) { Message = "Add a video first."; return; }
        var c = await ReadyAsync(ct: ct);
        Begin(r, "Working out a bitrate");
        var o = _o.Clone();
        o.Preset = CompressPreset.Medium;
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
        var setting = _o.Preset == CompressPreset.Custom ? Compressor.Untested(_o) : (await TestRowAsync(c, r, ct)).Setting;
        Begin(r, "Making a 30-second clip");
        var preview = await c.PreviewAsync(r.Plan, setting, _o.Clone(), Progress(r), ct);
        ShowPlan(r);
        if (CompareDialog != null) await CompareDialog(r.Name, preview);
    });

    /// <summary>What the batch will do, for its clock: which videos get a test of their own is known beforehand.</summary>
    private List<BatchClock.Job> Jobs(IReadOnlyList<CompressRow> rows, CompressOptions o)
    {
        var known = Rows.Where(r => r.Plan != null && r.Measured.ContainsKey(Key)).Select(r => r.Plan!.Kind).ToHashSet();
        return [.. rows.Select(r => new BatchClock.Job(Math.Max(1, r.Plan!.Info.DurationSeconds) * (r.Plan.Width * (double)r.Plan.Height + 0.25 * r.Plan.Video.Width * r.Plan.Video.Height),
            o.TestQuality && r.Trial == null && (known.Add(r.Plan.Kind) || !o.TestFirstOnly)))];
    }

    [RelayCommand]
    private async Task Start()
    {
        if (!CanStart) return;
        var rows = Rows.Where(r => r is { Plan: not null, Finished: false }).ToList();
        if (_main.ConfirmDialog != null && !await _main.ConfirmDialog($"Compress {Format.Plural(rows.Count, "video")}?",
                (_o.TestQuality ? (_o.TestFirstOnly && rows.Count > 1 ? "The first video is tested on short samples; the others like it use the same setting.\n" : "Each video is tested on short samples first, then the whole file is converted.\n") : "The whole files are converted without a quality test.\n")
                + "The new file is checked before it takes the original's place.\n\n"
                + (_o.KeepOriginals ? "The originals are kept until you delete them with the button at the bottom (or for " + _main.Settings.KeepDays + " days)."
                                    : "The originals are deleted for good as soon as each new file is in place. This can't be undone."), "Start")) return;
        _kept.Clear();
        _keptBytes = 0;
        await WorkAsync(async ct =>
        {
            int before = rows.Count;
            rows.RemoveAll(r => _main.WillReplace(r.Path, r.Plan!.Info.Size));
            int others = before - rows.Count;
            if (rows.Count == 0) { Error = "Plex Direct Play is working on these files; start this once it has finished."; return; }
            if (others > 0) Error = $"{Format.Plural(others, "video")} left out: Plex Direct Play is working on {(others == 1 ? "it" : "them")}. Start again once it has finished.";
            var folders = rows.Select(r => Path.GetDirectoryName(r.Path)!).Distinct(StringComparer.OrdinalIgnoreCase).DistinctBy(f => Workspace.For(f).Base, StringComparer.OrdinalIgnoreCase).ToList();
            if (await Task.Run(() => folders.Select(Workspace.Problem).FirstOrDefault(p => p != null), ct) is { } problem) { Error = problem; return; }
            _batch.AddRange(rows);
            // One setting for the whole batch, whatever is clicked meanwhile.
            var o = _o.Clone();
            var folder = Path.GetDirectoryName(rows[0].Path)!;
            using var report = new RunReport("Compress", folder, $"Preset: {o.Preset}{(o.Preset == CompressPreset.Custom ? $" {o.CustomKbps} kb/s" : "")}{Environment.NewLine}Speed: {o.Speed}{Environment.NewLine}Originals: {(o.KeepOriginals ? "kept until deleted" : "deleted once the new file is in place")}", DateTime.Now);
            var c = await ReadyAsync(report, ct);
            int ok = 0, failed = 0, skipped = 0;
            long saved = 0;
            var batch = new BatchClock(Jobs(rows, o));
            foreach (var r in rows)
            {
                if (rows.IndexOf(r) is > 0 and var n) _batch.Remove(rows[n - 1]);
                batch.Next();
                BatchText = batch.Describe();
                EncodeSetting setting = Compressor.Untested(o);
                try
                {
                    if (o.TestQuality)
                    {
                        var t = await TestRowAsync(c, r, ct, batch);
                        setting = t.Setting;
                        if (TooSmallToHelp(r.Plan!, t)) { r.Status = "Skipped: already small, compressing it saves little"; skipped++; continue; }
                    }
                }
                catch (Exception ex) when (Expected(ex)) { r.State = "err"; r.Status = ex.Message; failed++; continue; }
                Begin(r, "Compressing");
                batch.Compressing();
                BatchText = batch.Describe();
                var plan = r.Plan!;
                var result = await c.EncodeAsync(plan, setting, o, Progress(r, batch), ct, _main.Run.KeepDates);
                report.Row(result.Outcome switch { FileOutcome.Replaced => "OK", FileOutcome.Skipped => "SKIPPED", FileOutcome.Stopped => "STOPPED", _ => "FAILED" }, r.Name,
                    new FilePlan { Path = r.Path, TaskId = "compress", Action = FileAction.Rewrite, Why = $"Compress at {setting}", OutputPath = plan.OutputPath, Size = plan.Info.Size }, result.Output, result.SizeAfter, result.Message);
                if (result.Outcome == FileOutcome.Stopped) { ShowPlan(r); throw new OperationCanceledException(); }
                if (result.Ok)
                {
                    ok++;
                    batch.Converted();
                    saved += plan.Info.Size - result.SizeAfter;
                    r.Finished = true;
                    r.Refresh();
                    r.After = Format.Size(result.SizeAfter);
                    r.State = "ok";
                    r.Status = $"Done: {100 - 100.0 * result.SizeAfter / plan.Info.Size:0}% smaller";
                    if (result.KeptAt is { } kept)
                    {
                        _kept.Add(kept);
                        _keptBytes += plan.Info.Size;
                        if (result.KeptRoot is { } root && !_main.Settings.KeptRoots.Contains(root, StringComparer.OrdinalIgnoreCase)) { _main.Settings.KeptRoots.Add(root); Save(); }
                    }
                }
                else if (result.Outcome == FileOutcome.Skipped) { r.State = "warn"; r.Status = result.Message; skipped++; }
                else { r.State = "err"; r.Status = result.Message; failed++; }
            }
            Message = $"{Format.Plural(ok, "video")} compressed, {Format.Size(saved)} saved" + (skipped > 0 ? $" · {skipped} skipped" : "") + (failed > 0 ? $" · {failed} failed" : "") + ".";
        });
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
