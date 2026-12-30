using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReelPrep.App.Services;
using ReelPrep.Core;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Library;
using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Subtitles;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;
using Avalonia.Threading;

namespace ReelPrep.App.ViewModels;

/// <summary>A row of the Library Check list: a folder (show, season) or a video. The list shows them flattened, indented by depth.</summary>
public sealed partial class LibraryRow(LibraryViewModel owner, LibraryRow? parent, string name, string path) : ObservableObject
{
    public LibraryRow? Parent { get; } = parent;
    public string Name { get; } = name;
    public string Path { get; } = path;
    public List<LibraryRow> Children { get; } = [];
    public LibraryFile? File { get; init; }
    public Assessment? Facts { get; set; }

    public bool IsFolder => File == null;
    public bool IsFile => File != null;
    private int Depth => Parent == null ? -1 : Parent.Depth + 1;
    public Avalonia.Thickness Indent => new(4 + Math.Max(0, Depth) * 18, 0, 0, 0);

    [ObservableProperty] public partial bool IsExpanded { get; set; }
    partial void OnIsExpandedChanged(bool value) => owner.Rebuild();
    [RelayCommand] private void Toggle() => IsExpanded = !IsExpanded;

    public IEnumerable<LibraryRow> Videos => IsFile ? [this] : Children.SelectMany(c => c.Videos);

    // Worked out once per judging: a show can hold thousands of videos and the list asks often.
    public long Size { get; private set; }
    public long Saves { get; private set; }
    public double Kbps { get; private set; }
    public double Seconds { get; private set; }
    public Priority Priority { get; private set; }
    public int VideoCount { get; private set; }
    private int _high, _medium, _low, _plex, _loose;

    /// <summary>Something for Plex Direct Play: it won't play directly, or it has loose subtitles to look after.</summary>
    internal bool NeedsDirect => Facts!.PlexIssues.Count > 0 || File!.Loose + File.LooseToCheck > 0;

    internal void Sum()
    {
        if (Facts is { } a)
        {
            (Size, Saves, Kbps, Seconds, Priority, VideoCount) = (a.Size, a.WorthIt ? a.Saves : 0, a.VideoKbps, a.Info.DurationSeconds, a.Priority, 1);
            (_high, _medium, _low) = (a.Priority == Priority.High ? 1 : 0, a.Priority == Priority.Medium ? 1 : 0, a.Priority == Priority.Low ? 1 : 0);
            _loose = File!.Loose;
            _plex = NeedsDirect ? 1 : 0;
        }
        else
        {
            foreach (var c in Children) c.Sum();
            Size = Children.Sum(c => c.Size);
            Saves = Children.Sum(c => c.Saves);
            Seconds = Children.Sum(c => c.Seconds);
            Kbps = Seconds > 0 ? Children.Sum(c => c.Kbps * c.Seconds) / Seconds : 0;
            VideoCount = Children.Sum(c => c.VideoCount);
            (_high, _medium, _low, _plex) = (Children.Sum(c => c._high), Children.Sum(c => c._medium), Children.Sum(c => c._low), Children.Sum(c => c._plex));
            _loose = Children.Sum(c => c._loose);
            Priority = Children.Count == 0 ? Priority.Unknown : Children.Min(c => c.Priority);
        }
        Refresh();
    }

    public string SizeText => Format.Size(Size);
    public string SavesText => Saves > 0 ? $"{Format.Size(Saves)} ({100.0 * Saves / Math.Max(1, Size):0}%)" : "";
    public string KbpsText => Kbps > 0 ? $"{Kbps:N0} kb/s" : "";
    public string LengthText => Seconds <= 0 ? "" : IsFolder ? $"{Format.Plural(VideoCount, "video")} · {Seconds / Math.Max(1, VideoCount) / 60:0} min" : Format.Duration(TimeSpan.FromSeconds(Seconds));
    public string PriorityText => LibraryViewModel.Label(Priority);
    /// <summary>Beside the label when it isn't true of everything inside: "3 of 21 seasons".</summary>
    public string PartText
    {
        get
        {
            if (IsFile || Priority is Priority.Leave or Priority.Unknown || Children.Count < 2) return "";
            int n = Children.Count(c => c.Priority == Priority);
            if (n == Children.Count) return "";
            string of = Children.All(c => c.IsFile) ? "videos" : Assessor.Seasons(Children.Where(c => c.IsFolder).Select(c => c.Name)) != null && Children.All(c => c.IsFolder) ? "seasons" : "folders";
            return $"{n:N0} of {Children.Count:N0} {of}";
        }
    }
    public string PriorityClass => Priority switch { Priority.High => "err", Priority.Medium => "warn", Priority.Low => "info", Priority.Leave => "ok", _ => "" };

    [ObservableProperty] public partial string Working { get; set; } = "";
    partial void OnWorkingChanged(string value) => OnPropertyChanged(nameof(Why));

    public string Why
    {
        get
        {
            if (Working.Length > 0) return Working;
            if (Facts is { } a)
            {
                var parts = new List<string>();
                if (File!.ToCompress) parts.Add(File.Changed ? "Changed since; press Check to look again" : "Sent to Compress");
                if (File.ToDirect) parts.Add("Sent to Plex Direct Play");
                parts.Add(a.Why);
                if (a.PlexIssues.Count > 0) parts.Add("Plex: " + a.PlexIssues[0]);
                if (File.Loose > 0) parts.Add(Format.Plural(File.Loose, "loose subtitle"));
                if (File.LooseToCheck > 0) parts.Add(Format.Plural(File.LooseToCheck, "loose subtitle") + " to check");
                return string.Join(" · ", parts);
            }
            var counts = new List<string>();
            foreach (var g in Children.Where(c => c.Priority is Priority.High or Priority.Medium or Priority.Low).GroupBy(c => c.Priority).OrderBy(g => g.Key))
            {
                var inside = g.ToList();
                var what = LibraryViewModel.Label(g.Key).ToLowerInvariant();
                counts.Add(inside.Count == Children.Count ? $"All {what}"
                    : inside.All(c => c.IsFolder) && Assessor.Seasons(inside.Select(c => c.Name)) is { } seasons ? $"{seasons} {what}"
                    : $"{inside.Count:N0} {what}");
            }
            if (_plex > 0) counts.Add($"{_plex:N0} for Plex Direct Play");
            if (_loose > 0) counts.Add(Format.Plural(_loose, "loose subtitle"));
            return counts.Count == 0 ? "Nothing to gain here" : string.Join(" · ", counts);
        }
    }

    /// <summary>What the buttons act on: the high and medium ones, or the low ones where there's nothing else.</summary>
    internal List<LibraryRow> Candidates()
    {
        var worth = Videos.Where(v => v.Facts!.WorthIt).ToList();
        var first = worth.Where(v => v.Priority is Priority.High or Priority.Medium).ToList();
        return first.Count > 0 ? first : worth;
    }
    internal List<LibraryRow> ToCompress() => [.. Candidates().Where(v => !v.File!.ToCompress)];
    /// <summary>Not the ones going to Compress: that makes them play directly as well, in the same go.</summary>
    internal List<LibraryRow> ToDirect() => [.. Videos.Where(v => v.NeedsDirect && v.File is { ToDirect: false, ToCompress: false })];

    private int CompressCount => ToCompress().Count;
    public bool CanCompress => _high + _medium + _low > 0 && CompressCount > 0;
    public bool CanDirect => _plex > 0 && ToDirect().Count > 0;
    public bool CanTest => _high + _medium + _low > 0;
    public string CompressText => IsFile ? "Add to Compress" : $"Add {CompressCount:N0} to Compress";
    public string DirectText => IsFile ? "Send to Direct Play" : $"Send {ToDirect().Count:N0} to Direct Play";

    internal void Refresh()
    {
        foreach (var n in new[] { nameof(SizeText), nameof(SavesText), nameof(KbpsText), nameof(LengthText), nameof(PriorityText), nameof(PartText), nameof(PriorityClass), nameof(Why),
                     nameof(CanCompress), nameof(CanDirect), nameof(CanTest), nameof(CompressText), nameof(DirectText) }) OnPropertyChanged(n);
    }
}

/// <summary>The Library Check screen: looks through a folder and says which videos are worth compressing. Changes nothing itself.</summary>
public sealed partial class LibraryViewModel : ObservableObject
{
    private readonly MainWindowViewModel _main;
    private CancellationTokenSource? _cts;
    private LibraryReport? _report;
    private LibraryRow? _root;
    private readonly PlexCheckTask _probe = new();

    public LibraryViewModel(MainWindowViewModel main)
    {
        _main = main;
        Folder = main.Settings.LibraryFolder ?? "";
    }

    [ObservableProperty] public partial string Folder { get; set; }
    /// <summary>The visible rows, replaced as a whole: one by one is too slow for a library.</summary>
    [ObservableProperty] public partial IReadOnlyList<LibraryRow> Rows { get; set; } = [];
    [ObservableProperty] public partial LibraryRow? Selected { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }
    [ObservableProperty] public partial string Message { get; set; } = "";
    [ObservableProperty] public partial string Stage { get; set; } = "";
    [ObservableProperty] public partial double Percent { get; set; }

    public bool IsIdle => !IsBusy;
    public bool HasFolder => Folder.Length > 0;
    public string FolderLabel => HasFolder ? (Path.GetFileName(Folder.TrimEnd('\\')) is { Length: > 0 } n ? n : Folder) : "Choose a library folder";
    public string FolderSubtitle => _report is { } r && HasReport ? $"Checked {r.CheckedUtc.ToLocalTime():d MMM yyyy, HH:mm}" : HasFolder ? Folder : "Films, series, anime: anything with videos";
    public bool HasReport => _root != null;
    public bool ShowEmpty => _root == null && !IsBusy;
    public bool CanCheck => HasFolder && !IsBusy;
    public bool CanTest => !IsBusy && Selected?.CanTest == true;
    public string HomeText => IsBusy ? "Working now" : HasFolder ? $"Last: {FolderLabel}" : "Choose a library folder";
    public string Summary
    {
        get
        {
            if (_root == null) return "";
            var worth = _root.Videos.Where(v => v.Facts!.WorthIt).ToList();
            return $"{Format.Plural(_root.VideoCount, "video")}, {Format.Size(_root.Size)}. "
                   + (worth.Count == 0 ? "Nothing here is worth compressing." : $"{worth.Count:N0} could be smaller, saving about {Format.Size(worth.Sum(v => v.Saves))}.");
        }
    }

    partial void OnFolderChanged(string value) => Refresh();
    partial void OnSelectedChanged(LibraryRow? value) => OnPropertyChanged(nameof(CanTest));
    partial void OnIsBusyChanged(bool value) { Refresh(); _main.CompressBusyChanged(); }

    private void Refresh()
    {
        foreach (var n in new[] { nameof(IsIdle), nameof(HasFolder), nameof(FolderLabel), nameof(FolderSubtitle), nameof(HasReport), nameof(ShowEmpty), nameof(CanCheck), nameof(CanTest), nameof(HomeText), nameof(Summary) })
            OnPropertyChanged(n);
        for (int i = 0; i < Views.Length; i++) OnPropertyChanged(Views[i] + "Text");
    }

    // ---------- which preset is suggested ----------

    private static readonly CompressPreset[] Presets = [CompressPreset.Small, CompressPreset.Medium, CompressPreset.High, CompressPreset.Ultra];
    public IReadOnlyList<string> PresetNames { get; } = [.. Presets.Select(p => p.ToString())];
    public int FilmPresetIndex
    {
        get => Math.Max(0, Array.IndexOf(Presets, _main.Settings.LibraryFilmPreset));
        set { if (value < 0 || value == FilmPresetIndex) return; _main.Settings.LibraryFilmPreset = Presets[value]; PresetChanged(nameof(FilmPresetIndex)); }
    }
    public int EpisodePresetIndex
    {
        get => Math.Max(0, Array.IndexOf(Presets, _main.Settings.LibraryEpisodePreset));
        set { if (value < 0 || value == EpisodePresetIndex) return; _main.Settings.LibraryEpisodePreset = Presets[value]; PresetChanged(nameof(EpisodePresetIndex)); }
    }

    private void PresetChanged(string name)
    {
        _main.Settings.Save();
        OnPropertyChanged(name);
        Judge();
    }

    // ---------- filter and order ----------

    private static readonly string[] Views = ["Worth", "High", "Medium", "Low", "Leave", "Plex", "All"];
    private string _view = "Worth";
    private string _sort = "Priority";
    private bool _reverse;

    /// <summary>What the priorities are called on screen. Not "High" or "Medium": those are the names of Compress's presets.</summary>
    internal static string Label(Priority p) => p switch
    {
        Priority.High => "Much too big", Priority.Medium => "Too big", Priority.Low => "A bit big", Priority.Leave => "Good size", _ => "Can't tell",
    };

    private static bool Shown(string view, LibraryRow v) => view switch
    {
        "Worth" => v.Facts!.WorthIt, "High" => v.Priority == Priority.High, "Medium" => v.Priority == Priority.Medium, "Low" => v.Priority == Priority.Low,
        "Leave" => v.Priority is Priority.Leave or Priority.Unknown, "Plex" => v.NeedsDirect, _ => true,
    };
    private string Count(string label, string view) => $"{label} {(_root?.Videos.Count(v => Shown(view, v)) ?? 0):N0}";
    public string WorthText => Count("Worth compressing", "Worth");
    public string HighText => Count(Label(Priority.High), "High");
    public string MediumText => Count(Label(Priority.Medium), "Medium");
    public string LowText => Count(Label(Priority.Low), "Low");
    public string LeaveText => Count(Label(Priority.Leave), "Leave");
    public string PlexText => Count("For Plex Direct Play", "Plex");
    public string AllText => Count("Everything", "All");

    public string View
    {
        get => _view;
        set { _view = value; OnPropertyChanged(); Rebuild(); }
    }
    [RelayCommand] private void Show(string view) => View = view;

    /// <summary>A click on a column title: orders by it, a second click turns it round. Shows, seasons and episodes stay under each other.</summary>
    [RelayCommand]
    private void Sort(string by)
    {
        _reverse = by == _sort && !_reverse;
        _sort = by;
        foreach (var n in new[] { nameof(NameHead), nameof(PriorityHead), nameof(SizeHead), nameof(SavesHead), nameof(KbpsHead) }) OnPropertyChanged(n);
        Rebuild();
    }
    private string Head(string label, string by) => label + (_sort != by ? "" : _reverse == (by is "Name" or "Priority") ? "  ▾" : "  ▴");
    public string NameHead => Head("Name", "Name");
    public string PriorityHead => Head("Rating", "Priority");
    public string SizeHead => Head("Size", "Size");
    public string SavesHead => Head("Could save", "Saves");
    public string KbpsHead => Head("Video bitrate", "Kbps");

    private IEnumerable<LibraryRow> Ordered(IEnumerable<LibraryRow> rows)
    {
        var byName = rows.OrderBy(r => r.Name, NaturalOrder.Cmp);
        IEnumerable<LibraryRow> o = _sort switch
        {
            "Name" => byName, "Size" => byName.OrderByDescending(r => r.Size), "Saves" => byName.OrderByDescending(r => r.Saves), "Kbps" => byName.OrderByDescending(r => r.Kbps),
            _ => byName.OrderBy(r => r.Priority).ThenByDescending(r => r.IsFolder ? r.Saves : 0),
        };
        return _reverse ? o.Reverse() : o;
    }

    internal void Rebuild()
    {
        var rows = new List<LibraryRow>();
        void Add(LibraryRow folder)
        {
            foreach (var r in Ordered(folder.Children.Where(c => c.Videos.Any(v => Shown(_view, v)))))
            {
                rows.Add(r);
                if (r is { IsFolder: true, IsExpanded: true }) Add(r);
            }
        }
        if (_root != null) Add(_root);
        Rows = rows;
    }

    // ---------- the folder ----------

    /// <summary>Called when the screen is opened: brings back the last check, without reading any video.</summary>
    public void Opened()
    {
        if (IsBusy || !HasFolder) return;
        CompressHistory.Renew();
        _ = _root == null ? BringBackAsync() : SyncSentAsync();
    }

    /// <summary>Videos sent to Compress that aren't waiting there any more: taken off the list (they can be sent again), or done (the file changed).</summary>
    private async Task SyncSentAsync()
    {
        if (_report is not { } report) return;
        var waiting = _main.Settings.CompressWaiting.Select(w => w.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var left = report.Files.Where(f => f.ToCompress && !waiting.Contains(f.Path)).ToList();
        if (left.Count == 0) return;
        var changed = await Task.Run(() => left.Where(f => new FileInfo(f.Path) is not { Exists: true } i || i.Length != f.Size).ToHashSet());
        if (_report != report || IsBusy) return;
        foreach (var f in left) (f.Changed, f.ToCompress) = (changed.Contains(f), changed.Contains(f));
        report.Save();
        _root?.Sum();
    }

    [RelayCommand]
    private async Task ChooseFolder()
    {
        if (_main.FolderPickerDialog == null || IsBusy) return;
        var picker = new FolderPickerViewModel(Folder, _main.Settings.RecentFolders);
        if (await _main.FolderPickerDialog(picker) && !string.IsNullOrWhiteSpace(picker.Path)) await UseFolderAsync(picker.Path);
    }

    public async Task UseFolderAsync(string folder)
    {
        if (IsBusy) return;
        try { folder = Paths.Normalize(folder); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { Error = ex.Message; return; }
        if (!Directory.Exists(folder)) { Error = $"{folder} isn't a folder that can be opened."; return; }
        Error = null;
        Message = "";
        (_report, _root, Rows) = (null, null, []);
        Folder = folder;
        _main.Settings.LibraryFolder = folder;
        _main.Settings.Save();
        await BringBackAsync();
        if (_root == null) await CheckAsync();
    }

    private async Task BringBackAsync()
    {
        var root = Folder;
        var found = await Task.Run(() =>
        {
            if (LibraryReport.Load(root) is not { } r) return default;
            var cache = ProbeCache.For(_probe.Id);
            var infos = r.Files.Select(f => cache.Peek(f.Path, f.Size, f.ModifiedUtc)).ToList();
            return infos.Any(i => i == null) ? default : (Report: r, Infos: infos);
        });
        if (found.Report == null || IsBusy || root != Folder) return;
        Fill(found.Report, found.Infos!);
        await SyncSentAsync();
    }

    // ---------- check ----------

    [RelayCommand] private Task Check() => CheckAsync();

    private Task CheckAsync() => !CanCheck ? Task.CompletedTask : WorkAsync(async ct =>
    {
        if (!_main.Tools.Has(ToolId.Ffprobe)) await _main.Tools.RefreshAsync(ct);
        Stage = "Looking for videos";
        DateTime shown = default;
        var result = await Analyzer.AnalyzeAsync(Folder, new TaskChain(_probe, _main.PlexCheck.Clone()), _main.Tools, p =>
        {
            var now = DateTime.UtcNow;
            if (now - shown < TimeSpan.FromMilliseconds(150)) return;
            shown = now;
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsBusy) return;
                Stage = p.Total > 0 ? $"Reading {p.Done:N0} of {p.Total:N0}: {p.Current}" : $"Looking for videos: {p.Done:N0} found";
                Percent = p.Total > 0 ? 100.0 * p.Done / p.Total : 0;
            });
        }, null, ct);
        var infos = result.Plans.Where(p => p.Info != null).Select(p => p.Info!).ToList();
        var loose = result.Plans.Where(p => p.Loose.Count > 0).ToDictionary(p => p.Path, p => (Does: p.Loose.Count(c => c.Does), Check: p.Loose.Count(c => c.Action == LooseAction.Check)), StringComparer.OrdinalIgnoreCase);
        var report = new LibraryReport
        {
            Root = Folder, CheckedUtc = DateTime.UtcNow,
            Files = [.. infos.Select(i => new LibraryFile { Path = i.Path, Size = i.Size, ModifiedUtc = i.ModifiedUtc, Loose = loose.GetValueOrDefault(i.Path).Does, LooseToCheck = loose.GetValueOrDefault(i.Path).Check })],
        };
        if ((_report ?? LibraryReport.Load(Folder)) is { } earlier) report.TakeOver(earlier);
        // Which ones Compress made: from the reports on this PC only. No file is opened for it, as a NAS opens few a second.
        // Compress itself looks inside the videos it is given.
        CompressHistory.Renew();
        await Task.Run(() =>
        {
            foreach (var (f, i) in report.Files.Zip(infos))
                if (f.Made is not { Length: > 0 }) f.Made = CompressHistory.MadeHere(i, open: false);
        }, ct);
        var compress = _main.Settings.CompressWaiting.Select(w => w.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var direct = _main.Settings.DirectWaiting.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in report.Files) (f.ToCompress, f.ToDirect) = (f.ToCompress && compress.Contains(f.Path), f.ToDirect && direct.Contains(f.Path));
        report.Save();
        Fill(report, infos);
        int unread = result.Plans.Count - infos.Count;
        Message = "Checked. Nothing was changed." + (unread > 0 ? $" {Format.Plural(unread, "video")} couldn't be read." : "");
    });

    private void Fill(LibraryReport report, IReadOnlyList<MediaInfo> infos)
    {
        var open = _root == null ? [] : Folders(_root).Where(f => f.IsExpanded).Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var root = new LibraryRow(this, null, "", report.Root);
        var folders = new Dictionary<string, LibraryRow>(StringComparer.OrdinalIgnoreCase) { [report.Root.TrimEnd('\\')] = root };
        LibraryRow FolderOf(string dir)
        {
            if (folders.TryGetValue(dir.TrimEnd('\\'), out var f)) return f;
            var parent = Path.GetDirectoryName(dir) is { } up ? FolderOf(up) : root;
            f = new LibraryRow(this, parent, Path.GetFileName(dir), dir);
            parent.Children.Add(f);
            return folders[dir] = f;
        }
        _infos.Clear();
        for (int i = 0; i < infos.Count; i++)
        {
            var file = report.Files[i];
            var dir = FolderOf(Path.GetDirectoryName(file.Path)!);
            var row = new LibraryRow(this, dir, Path.GetFileName(file.Path), file.Path) { File = file };
            dir.Children.Add(row);
            _infos[row] = infos[i];
        }
        (_report, _root) = (report, root);
        Judge();
        if (open.Count > 0) foreach (var f in Folders(root).Where(f => open.Contains(f.Path)).ToList()) f.IsExpanded = true;
    }

    private readonly Dictionary<LibraryRow, MediaInfo> _infos = [];
    private static IEnumerable<LibraryRow> Folders(LibraryRow r) => r.Children.Where(c => c.IsFolder).SelectMany(c => Folders(c).Prepend(c));

    /// <summary>Works out every priority again, from what was read and tested. No file is read.</summary>
    private void Judge()
    {
        if (_root == null) return;
        foreach (var folder in Folders(_root).Prepend(_root)) JudgeFolder(folder);
        _root.Sum();
        Rebuild();
        Refresh();
    }

    /// <summary>The video with its length and bitrate as counted, when it was.</summary>
    private MediaInfo Counted(LibraryRow f) => f.File!.Real is not { } r ? _infos[f] : _infos[f] with
    {
        DurationSeconds = r.Seconds,
        Tracks = [.. _infos[f].Tracks.Select(t => t == _infos[f].Video.FirstOrDefault() ? t with { BitRate = (long)(r.Kbps * 1000), Bytes = r.Bytes, DurationSeconds = r.Seconds } : t)],
    };

    /// <summary>A test done here, or by Compress on the same video.</summary>
    private static Trial? Known(LibraryRow f, MediaInfo info, CompressPreset preset) =>
        f.File!.Trials?.GetValueOrDefault(preset) is { Believable: true } t ? t : CompressHistory.Measured(info, preset);

    private void JudgeFolder(LibraryRow folder)
    {
        var files = folder.Children.Where(c => c.IsFile).ToList();
        if (files.Count == 0) return;
        var s = _main.Settings;
        var facts = files.Select(f =>
        {
            var info = Counted(f);
            bool episode = Assessor.IsEpisode(f.Path, info.DurationSeconds, files.Count);
            var preset = episode ? s.LibraryEpisodePreset : s.LibraryFilmPreset;
            return f.Facts = Assessor.Assess(info, episode, s.Compress, preset, _main.PlexCheck, Known(f, info, preset), made: string.IsNullOrEmpty(f.File.Made) ? null : f.File.Made);
        }).ToList();
        // The tested episodes speak for the others of the season, when they agree.
        var tested = facts.Where(a => a is { IsEpisode: true, Trial: not null, Made: null }).ToList();
        if (tested.Count > 0 && !Assessor.Disagree([.. tested.Select(a => a.SavesShare)]))
        {
            var average = Assessor.Average([.. tested.Select(a => a.Trial!)]);
            foreach (var f in files.Where(f => f.Facts is { IsEpisode: true, Trial: null, Plan: not null, Made: null } a && tested.Any(t => t.Plan!.Kind == a.Plan!.Kind)))
                f.Facts = Assessor.Assess(Counted(f), true, s.Compress, f.Facts!.Preset, _main.PlexCheck, average, shared: true);
        }
        Assessor.Rank([.. files.Select(f => f.Facts!)]);
    }

    // ---------- quality tests ----------

    /// <summary>Measures the selected video, or 3 episodes of each selected season and every film, instead of estimating.</summary>
    [RelayCommand]
    private Task Test()
    {
        if (!CanTest || Selected is not { } row) return Task.CompletedTask;
        var chosen = row.Candidates();
        return WorkAsync(async ct =>
        {
            var c = await _main.Compress.ReadyAsync(ct: ct);
            var groups = chosen.GroupBy(v => v.Facts!.IsEpisode && row.IsFolder ? v.Parent!.Path : v.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.ToList()).ToList();
            int planned = groups.Sum(g => Assessor.Sample(g).Count), done = 0, failed = 0;
            async Task Measure(LibraryRow v)
            {
                var a = v.Facts!;
                if (v.File!.Trials?.ContainsKey(a.Preset) == true) { done++; return; }
                Stage = $"Testing {done + 1:N0} of {planned:N0}: {v.Name}";
                Percent = 100.0 * done / planned;
                v.Working = "Testing quality…";
                try
                {
                    var o = _main.Settings.Compress.Clone();
                    (o.Preset, o.MaxKbps) = (a.Preset, 0); // what the preset itself needs: kept, and used with any limit
                    var plan = await c.MeasureAsync(a.Plan!, o, ct);
                    v.File.Real = c.LastMeasured;
                    var (best, _) = await c.TestAsync(plan, o, null, ct);
                    (v.File.Trials ??= [])[a.Preset] = best;
                    _report!.Save();
                }
                catch (Exception ex) when (Expected(ex)) { failed++; CrashSafe(ex); }
                finally { v.Working = ""; done++; }
            }
            foreach (var g in groups)
            {
                var first = Assessor.Sample(g);
                foreach (var v in first) await Measure(v);
                if (first.Count < g.Count)
                {
                    var shares = first.Where(v => v.File!.Trials?.ContainsKey(v.Facts!.Preset) == true)
                        .Select(v => Assessor.Assess(Counted(v), true, _main.Settings.Compress, v.Facts!.Preset, _main.PlexCheck, v.File!.Trials![v.Facts.Preset]).SavesShare).ToList();
                    if (Assessor.Disagree(shares))
                    {
                        var rest = g.Except(first).ToList();
                        planned += rest.Count;
                        foreach (var v in rest) await Measure(v);
                    }
                }
                Judge();
            }
            Message = $"Tested {Format.Plural(done - failed, "video")}. Nothing was changed." + (failed > 0 ? $" {failed} couldn't be tested." : "");
        });
    }

    private void CrashSafe(Exception ex) => _main.Log($"Library Check couldn't test a video: {ex.Message}");

    private static bool Expected(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidOperationException or ProbeException
        or ToolMissingException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException;

    private async Task WorkAsync(Func<CancellationToken, Task> job)
    {
        if (IsBusy) return;
        Error = null;
        Message = "";
        Percent = 0;
        _cts = new CancellationTokenSource();
        IsBusy = true;
        try { await job(_cts.Token); }
        catch (OperationCanceledException) { Message = "Stopped. What was read or tested so far is kept."; }
        catch (Exception ex) when (Expected(ex)) { Error = ex.Message; }
        finally
        {
            IsBusy = false;
            Stage = "";
            _cts.Dispose();
            _cts = null;
            Judge();
        }
    }

    [RelayCommand] private void Stop() => _cts?.Cancel();

    // ---------- sending videos on ----------

    [RelayCommand]
    private void AddToCompress(LibraryRow row)
    {
        var videos = row.ToCompress();
        if (videos.Count == 0) return;
        _main.Compress.AddFromLibrary([.. videos.Select(v => new WaitingVideo { Path = v.Path, Preset = v.Facts!.Preset, Trial = v.File!.Trials?.GetValueOrDefault(v.Facts.Preset) })]);
        Mark(videos, f => f.ToCompress = true);
        Message = $"{Format.Plural(videos.Count, "video")} added to Compress. Nothing starts until you press Start there.";
    }

    [RelayCommand]
    private void SendToDirect(LibraryRow row)
    {
        var videos = row.ToDirect();
        if (videos.Count == 0) return;
        _main.WaitForDirect([.. videos.Select(v => v.Path)]);
        Mark(videos, f => f.ToDirect = true);
        Message = $"{Format.Plural(videos.Count, "video")} sent to Plex Direct Play. Open it to look them over and run.";
    }

    private void Mark(List<LibraryRow> videos, Action<LibraryFile> mark)
    {
        foreach (var v in videos) mark(v.File!);
        _report!.Save();
        foreach (var v in videos)
            for (var r = v; r != null; r = r.Parent) if (r == v || r.Children.Count > 0) _touched.Add(r);
        foreach (var r in _touched) r.Refresh();
        _touched.Clear();
    }
    private readonly HashSet<LibraryRow> _touched = [];

    [RelayCommand] private void ExpandAll() => Expand(true);
    [RelayCommand] private void CollapseAll() => Expand(false);
    private void Expand(bool on)
    {
        if (_root == null) return;
        var root = _root;
        _root = null; // one rebuild at the end, not one per folder
        foreach (var f in Folders(root)) f.IsExpanded = on;
        _root = root;
        Rebuild();
    }

    [RelayCommand] private void GoHome() => _main.Page = "home";
}
