using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReelPrep.App.Services;
using ReelPrep.Core.Compare;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Media;
using ReelPrep.Core.Scan;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.App.ViewModels;

/// <summary>One version of the film in the Compare list.</summary>
public sealed partial class VersionRow(string path) : ObservableObject
{
    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(Path);
    public MediaInfo? Info { get; set; }

    [ObservableProperty] public partial string Size { get; set; } = "";
    [ObservableProperty] public partial string Picture { get; set; } = "Reading…";
    [ObservableProperty] public partial string Sound { get; set; } = "";
    [ObservableProperty] public partial string Plex { get; set; } = "";
    [ObservableProperty] public partial bool PlexOk { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }

    [ObservableProperty] public partial string Place { get; set; } = "";
    [ObservableProperty] public partial string Score { get; set; } = "";
    [ObservableProperty] public partial string ScoreDetail { get; set; } = "";
    [ObservableProperty] public partial double Bar { get; set; }
    [ObservableProperty] public partial bool BestQuality { get; set; }
    [ObservableProperty] public partial bool BestValue { get; set; }
    public bool IsPlaced => Place.Length > 0;
    partial void OnPlaceChanged(string value) => OnPropertyChanged(nameof(IsPlaced));

    internal void ClearPlace()
    {
        (Place, Score, ScoreDetail, Bar, BestQuality, BestValue) = ("", "", "", 0, false, false);
    }
}

/// <summary>The same moments from every version, for the side-by-side window. Pictures: [moment][version].</summary>
public sealed record SideBySide(IReadOnlyList<string> Names, IReadOnlyList<IReadOnlyList<string>> Pictures, IReadOnlyList<string> Captions);

/// <summary>The Compare screen: two to four versions of one film, which looks best, and by how much.</summary>
public sealed partial class VersionsViewModel : ObservableObject
{
    public const int Most = 4;
    private const int Moments = 8;
    private readonly MainWindowViewModel _main;
    private CancellationTokenSource? _cts;
    private EncoderInfo? _encoder;
    private LinedUp? _lined;
    /// <summary>The rows in the order <see cref="_lined"/> has them (the list itself is sorted by place).</summary>
    private List<VersionRow> _order = [];
    private bool _changing;

    public VersionsViewModel(MainWindowViewModel main)
    {
        _main = main;
        FillChoices();
    }

    public ObservableCollection<VersionRow> Rows { get; } = [];
    public ObservableCollection<string> Choices { get; } = [];
    public ObservableCollection<string> Notes { get; } = [];
    private readonly List<VersionRow> _choiceRows = [];

    public Func<Task<IReadOnlyList<string>>>? PickFilesDialog { get; set; }
    public Func<SideBySide, Task>? SideBySideDialog { get; set; }

    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }
    [ObservableProperty] public partial string Message { get; set; } = "";
    [ObservableProperty] public partial string Stage { get; set; } = "";
    [ObservableProperty] public partial double Percent { get; set; }

    public bool IsIdle => !IsBusy;
    public bool HasRows => Rows.Count > 0;
    public bool HasNotes => Notes.Count > 0;
    public bool CanAdd => !IsBusy && Rows.Count < Most;
    public bool CanStart => !IsBusy && Rows.Count(r => r.Info != null) >= 2;
    public bool HasResult => _lined != null && !IsBusy;
    public string HomeText => IsBusy ? "Working now" : HasRows ? Format.Plural(Rows.Count, "version") + " in the list" : "Add 2 to 4 versions of a film";

    private void Refresh()
    {
        foreach (var n in new[] { nameof(IsIdle), nameof(HasRows), nameof(HasNotes), nameof(CanAdd), nameof(CanStart), nameof(HasResult), nameof(HomeText) }) OnPropertyChanged(n);
    }

    partial void OnIsBusyChanged(bool value) { Refresh(); _main.CompressBusyChanged(); }

    // ---------- what they are measured against ----------

    private VersionRow? _original;
    /// <summary>0: ReelPrep works out which is best; else the version marked as the original.</summary>
    public int OriginalIndex
    {
        get => _changing ? -1 : _original == null ? 0 : _choiceRows.IndexOf(_original) + 1;
        set
        {
            if (_changing || value < 0) return;
            var row = value == 0 ? null : _choiceRows.ElementAtOrDefault(value - 1);
            if (row == _original) return;
            _original = row;
            OnPropertyChanged();
            if (_lined != null && !IsBusy) _ = WorkAsync(RankAsync);
        }
    }

    private void FillChoices()
    {
        _changing = true;
        OnPropertyChanged(nameof(OriginalIndex)); // -1 while the list is made again, or the box stays empty afterwards
        _choiceRows.Clear();
        _choiceRows.AddRange(_order.Count > 0 ? _order : Rows);
        if (_original != null && !_choiceRows.Contains(_original)) _original = null;
        Choices.Clear();
        Choices.Add("Work out which is best");
        foreach (var r in _choiceRows) Choices.Add("Original: " + r.Name);
        _changing = false;
        OnPropertyChanged(nameof(OriginalIndex));
    }

    // ---------- the list ----------

    private async Task<Comparer> ReadyAsync(CancellationToken ct = default)
    {
        if (!_main.Tools.Has(ToolId.Ffmpeg) || !_main.Tools.Has(ToolId.Ffprobe)) await _main.Tools.RefreshAsync(ct);
        if (!_main.Tools.Has(ToolId.Ffmpeg) || !_main.Tools.Has(ToolId.Ffprobe))
            throw new InvalidOperationException("FFmpeg isn't installed. Get it from Tools → External tools.");
        _encoder ??= await EncoderCheck.DetectAsync(_main.Tools, ct);
        return new Comparer(_main.Tools, _encoder);
    }

    private static bool Expected(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidOperationException or ProbeException
        or ToolMissingException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException;

    [RelayCommand]
    private async Task AddFiles()
    {
        if (PickFilesDialog != null && CanAdd) await AddAsync(await PickFilesDialog());
    }

    public async Task AddAsync(IReadOnlyList<string> paths)
    {
        if (IsBusy) { Error = "Compare is busy; add versions once it has finished."; return; }
        if (paths.Count == 0) return;
        Error = null;
        try
        {
            var files = await Task.Run(() => paths.SelectMany(p => Directory.Exists(p) ? Scanner.Scan(p).Files.Select(f => f.Path) : [p])
                .Where(f => Scanner.VideoExtensions.Contains(Path.GetExtension(f))).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
            if (files.Count == 0) { Error = "No videos were found there."; return; }
            var fresh = files.Where(f => !Rows.Any(r => r.Path.Equals(f, StringComparison.OrdinalIgnoreCase))).ToList();
            if (Rows.Count + fresh.Count > Most) { Error = $"Compare takes up to {Most} versions of one film; that would be {Rows.Count + fresh.Count}."; return; }
            if (fresh.Count == 0) return;
            Forget();
            var rows = fresh.Select(f => new VersionRow(f)).ToList();
            foreach (var r in rows) Rows.Add(r);
            FillChoices();
            Refresh();
            if (!_main.Tools.Has(ToolId.Ffprobe)) await _main.Tools.RefreshAsync();
            foreach (var r in rows) await ReadAsync(r);
        }
        catch (Exception ex) when (Expected(ex)) { Error = ex.Message; }
        Refresh();
    }

    private async Task ReadAsync(VersionRow r)
    {
        try
        {
            var info = await FfprobeProbe.ProbeAsync(_main.Tools.PathOf(ToolId.Ffprobe), r.Path, default);
            var v = info.Video.FirstOrDefault() ?? throw new ProbeException("There's no video in this file.");
            r.Info = info;
            r.Size = Format.Size(info.Size);
            double kbps = v.BitRate > 0 ? v.BitRate / 1000.0 : VideoEncode.SourceKbps(v, info);
            r.Picture = $"{v.Width}×{v.Height} {Codecs.Friendly(v.Codec)}{(v.IsHdr ? " HDR" : "")}" + (kbps > 0 ? $" · {kbps:N0} kb/s" : "");
            var sound = info.Audio.OrderByDescending(a => a.Channels).FirstOrDefault();
            int subs = info.Subtitles.Count();
            r.Sound = (sound == null ? "No sound" : $"{Codecs.Friendly(sound.Codec)} {sound.ChannelsText}" + (sound.BitRate > 0 ? $" {sound.BitRate / 1000:N0} kb/s" : ""))
                      + (info.Audio.Count() > 1 ? $" (+{info.Audio.Count() - 1})" : "") + " · " + (subs == 0 ? "no subtitles" : Format.Plural(subs, "subtitle"));
            var issues = PlexRules.Issues(info, _main.PlexCheck);
            r.PlexOk = issues.Count == 0;
            r.Plex = issues.Count == 0 ? "Plays directly in Plex" : issues[0] + (issues.Count > 1 ? $" (+{issues.Count - 1} more)" : "");
        }
        catch (Exception ex) when (Expected(ex)) { r.Picture = ""; r.Error = ex.Message; }
    }

    /// <summary>The list changed, so the last result doesn't stand for it any more.</summary>
    private void Forget()
    {
        if (_lined != null) Comparer.Discard(_lined);
        _lined = null;
        _order = [];
        Notes.Clear();
        Message = "";
        foreach (var r in Rows) r.ClearPlace();
    }

    [RelayCommand]
    private void Remove(VersionRow row)
    {
        if (IsBusy) return;
        Rows.Remove(row);
        Forget();
        FillChoices();
        Refresh();
    }

    [RelayCommand]
    private void Clear()
    {
        if (IsBusy) return;
        Rows.Clear();
        Forget();
        FillChoices();
        Error = null;
        Refresh();
    }

    /// <summary>When ReelPrep closes.</summary>
    public void Close() { if (_lined != null) Comparer.Discard(_lined); _lined = null; }

    // ---------- work ----------

    private async Task WorkAsync(Func<Comparer, CancellationToken, Task> job)
    {
        if (IsBusy) return;
        Error = null;
        Percent = 0;
        Stage = "Starting";
        _cts = new CancellationTokenSource();
        IsBusy = true;
        try { await job(await ReadyAsync(_cts.Token), _cts.Token); }
        catch (OperationCanceledException) { Message = "Stopped."; }
        catch (Exception ex) when (Expected(ex)) { Error = ex.Message; }
        finally
        {
            IsBusy = false;
            Stage = "";
            _cts.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private void Stop() => _cts?.Cancel();

    private void Progress(string stage, double percent) => Dispatcher.UIThread.Post(() => { if (IsBusy) (Stage, Percent) = (stage, percent); });

    [RelayCommand]
    private Task Start() => !CanStart ? Task.CompletedTask : WorkAsync(async (c, ct) =>
    {
        Forget();
        var rows = Rows.Where(r => r.Info != null).ToList();
        // On the thread pool: finding the scenes is heavy arithmetic.
        _lined = await Task.Run(() => c.LineUpAsync([.. rows.Select(r => r.Info!)], Progress, ct), ct);
        _order = rows;
        FillChoices();
        foreach (var n in _lined.Notes) Notes.Add(n);
        await RankAsync(c, ct);
    });

    private async Task RankAsync(Comparer c, CancellationToken ct)
    {
        var l = _lined!;
        int best;
        bool close = false;
        if (_original != null) best = _order.IndexOf(_original);
        else (best, close) = await Task.Run(() => c.PickBestAsync(l, Progress, ct), ct);
        var scores = new List<PairScore?>();
        for (int i = 0; i < _order.Count; i++)
        {
            Progress("Measuring the picture", 65 + 30.0 * i / _order.Count);
            scores.Add(i == best ? null : await Task.Run(() => c.MeasureAsync(l, i, best, ct), ct));
        }
        var placed = Ranking.Place(best, [.. scores.Select(s => s?.Score ?? 100)], [.. _order.Select(r => r.Info!.Size)]);
        long bestSize = _order[best].Info!.Size;
        foreach (var p in placed)
        {
            var r = _order[p.Index];
            r.Place = p.Place.ToString();
            r.Score = $"{p.Score:0.#}";
            r.Bar = p.Score;
            r.BestQuality = p.BestQuality;
            r.BestValue = p.BestValue;
            double smaller = 100 - 100.0 * r.Info!.Size / bestSize;
            r.ScoreDetail = p.BestQuality ? (_original != null ? "The original" : "Looks best")
                : (_lined!.IsFair(p.Index, best) ? $"{100 - p.Score:0.#} below the best: {Look(100 - p.Score)}" : "Different colours, so this number isn't fair: look side by side") + (smaller >= 1 ? $" · {smaller:0}% smaller" : smaller <= -1 ? $" · {-smaller:0}% bigger" : "")
                  + (scores[p.Index]!.Sharpened ? " · looks artificially sharpened" : "");
        }
        var sorted = placed.Select(p => _order[p.Index]).ToList();
        foreach (var (r, i) in Rows.Where(r => !sorted.Contains(r)).Concat(sorted).Select((r, i) => (r, i)).ToList()) Rows.Move(Rows.IndexOf(r), i);
        var value = _order[placed.First(p => p.BestValue).Index];
        Message = _order[best] == value ? $"{value.Name} is the best and none of the others is a close, smaller match."
            : $"Best quality: {_order[best].Name}. Best value: {value.Name}, {Format.Size(bestSize - value.Info!.Size)} smaller.";
        if (_original == null)
            Message += close ? " The top two are too close to call; look at them side by side." : " ReelPrep picked the best one itself; if you have the original disc copy, choose it above.";
    }

    internal static string Look(double lost) => lost switch
    {
        <= 1.5 => "looks the same",
        <= Ranking.Close => "very hard to tell apart",
        <= 6 => "a close look may show it",
        <= 12 => "softer, visible on a big screen",
        _ => "clearly worse",
    };

    /// <summary>The moments where the versions differ most, in the film's order, side by side.</summary>
    [RelayCommand]
    private Task ShowSideBySide() => _lined == null ? Task.CompletedTask : WorkAsync(async (c, ct) =>
    {
        var l = _lined!;
        Stage = "Taking pictures";
        var order = Rows.Where(_order.Contains).ToList();
        int best = _order.IndexOf(order[0]);
        var pairs = Enumerable.Range(0, _order.Count).Where(i => i != best && l.Known(i, best) != null).Select(i => l.Known(i, best)!).ToList();
        var moments = Enumerable.Range(0, l.Scenes.Count).OrderBy(s => pairs.Count == 0 ? 0 : pairs.Min(p => p.Scenes[s])).Take(Moments).ToList();
        var pictures = new List<IReadOnlyList<string>>();
        var captions = new List<string>();
        foreach (var s in moments)
        {
            Percent = 100.0 * pictures.Count / moments.Count;
            var files = await Task.Run(() => c.StillsAsync(l, s, ct), ct);
            pictures.Add([.. order.Select(r => files[_order.IndexOf(r)])]);
            captions.Add($"At {TimeSpan.FromSeconds(l.Scenes[s].At[best].Time):h\\:mm\\:ss}: " + string.Join(", ", order.Select((r, i) =>
                $"{i + 1}. scores {(i == 0 ? "100" : $"{Math.Min(100, l.Known(_order.IndexOf(r), best)?.Scenes[s] ?? 0):0}")}")));
        }
        if (SideBySideDialog != null) await SideBySideDialog(new SideBySide([.. order.Select((r, i) => $"{i + 1}. {r.Name}")], pictures, captions));
    });

    [RelayCommand]
    private void ShowInFolder(VersionRow row)
    {
        try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{row.Path}\""); }
        catch (Exception ex) when (Expected(ex)) { Error = ex.Message; }
    }

    [RelayCommand]
    private async Task Delete(VersionRow row)
    {
        if (IsBusy || Rows.Count < 2 || _main.ConfirmDialog == null) return;
        bool bin = RecycleBin.Has(row.Path);
        if (!await _main.ConfirmDialog(bin ? "Move this version to the Recycle Bin?" : "Delete this version for good?",
                $"{row.Path}\n{row.Size}\n\n" + (row.BestQuality ? "This is the one with the best quality.\n\n" : "")
                + (bin ? "You can take it back out of the Recycle Bin." : "It's on a network or removable drive, which has no Recycle Bin, so this can't be undone."), bin ? "Move to Recycle Bin" : "Delete for good")) return;
        if (await Task.Run(() => RecycleBin.Delete(row.Path)) is { } why) { Error = $"{row.Name} wasn't deleted: {why}"; return; }
        Rows.Remove(row);
        // The others keep their places, but there's nothing left to measure this one with.
        if (_lined != null) Comparer.Discard(_lined);
        _lined = null;
        _order = [];
        FillChoices();
        Refresh();
        Message = $"{row.Name} was {(bin ? "moved to the Recycle Bin" : "deleted")}.";
    }

    [RelayCommand]
    private void GoHome() => _main.Page = "home";
}
