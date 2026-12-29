using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using ReelPrep.Core;
using ReelPrep.Core.Run;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.App.Services;

/// <summary>What the app remembers between runs: folders, task options, how originals are handled, tool paths.</summary>
public sealed class AppSettings
{
    public List<string> RecentFolders { get; set; } = [];
    public string? LastFolder { get; set; }
    /// <summary>The steps ticked besides video and subtitles (by task id), under "plex-direct-play".</summary>
    public Dictionary<string, List<string>> AddOns { get; set; } = [];
    public CleanerOptions Cleaner { get; set; } = new();
    public AudioOptions Audio { get; set; } = new();
    public PlexCheckOptions PlexCheck { get; set; } = new();
    public RunSettings Run { get; set; } = new();
    public ReelPrep.Core.Compress.CompressOptions Compress { get; set; } = new();
    /// <summary>Library Check: the folder last checked, and the presets it suggests.</summary>
    public string? LibraryFolder { get; set; }
    public ReelPrep.Core.Compress.CompressPreset LibraryFilmPreset { get; set; } = ReelPrep.Core.Compress.CompressPreset.High;
    public ReelPrep.Core.Compress.CompressPreset LibraryEpisodePreset { get; set; } = ReelPrep.Core.Compress.CompressPreset.Medium;
    /// <summary>Videos sent on by Library Check and not dealt with yet, so they're still there after a restart.</summary>
    public List<WaitingVideo> CompressWaiting { get; set; } = [];
    public List<string> DirectWaiting { get; set; } = [];
    /// <summary>On a network share, keep ReelPrep's working folder at the top of the share instead of in the library folder.</summary>
    public bool WorkAtShare { get; set; }
    /// <summary>Kept originals older than this are deleted when the app starts (at most 14 days).</summary>
    public int KeepDays { get; set; } = 14;
    /// <summary>Folders where originals have been kept, so they can be listed and purged.</summary>
    public List<string> KeptRoots { get; set; } = [];
    /// <summary>Folders where finished files wait for their original to be free (<see cref="ReelPrep.Core.Run.Finished"/>).</summary>
    public List<string> FinishedRoots { get; set; } = [];
    /// <summary>Folders analyzed before (and when, UTC): their analysis comes back when ReelPrep opens, the folder is picked
    /// again, or the task changes, reading only new or changed files.</summary>
    public Dictionary<string, DateTime> AnalyzedFolders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool WasAnalyzed(string folder) => folder.Length > 0 && AnalyzedFolders.Keys.Any(k => k.Equals(folder, StringComparison.OrdinalIgnoreCase));
    public Dictionary<ToolId, string> ToolPaths { get; set; } = [];

    private static string FilePath => Path.Join(Paths.DataDir, "settings.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) is { } s)
            {
                s.KeepDays = Math.Clamp(s.KeepDays, 1, 14);
                return s;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* only a nicety */ }
    }

    public void Remember(string folder)
    {
        RecentFolders.RemoveAll(f => f.Equals(folder, StringComparison.OrdinalIgnoreCase));
        RecentFolders.Insert(0, folder);
        if (RecentFolders.Count > 12) RecentFolders.RemoveRange(12, RecentFolders.Count - 12);
        LastFolder = folder;
    }
}

/// <summary>A video waiting in Compress, with the preset Library Check suggested and its quality test, if there was one.</summary>
public sealed class WaitingVideo
{
    public required string Path { get; set; }
    public ReelPrep.Core.Compress.CompressPreset Preset { get; set; }
    public ReelPrep.Core.Compress.Trial? Trial { get; set; }
}

/// <summary>Window placement and column widths, saved next to the settings.</summary>
public sealed class LayoutSettings
{
    public double? X { get; set; }
    public double? Y { get; set; }
    public double? Width { get; set; }
    public double? Height { get; set; }
    public bool Maximized { get; set; }
    public Dictionary<string, double> Columns { get; set; } = [];

    private static string FilePath => Path.Join(Paths.DataDir, "layout.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static LayoutSettings Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<LayoutSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* only a nicety */ }
    }
}

/// <summary>
/// Widths of the results columns, as in Explorer: Name, Size, After and Tracks have a width each, set by dragging the
/// edge to their right, and "What happens" takes the rest. Dragging an edge moves it with the pointer: the column
/// on its left grows or shrinks, the ones on its right move along, and the last column gives or takes the room.
/// Shared by the header and every row, and remembered between runs.
/// </summary>
public sealed partial class ResultColumns : ObservableObject
{
    public const double Min = 48;
    public const double NameMinWidth = 140;
    /// <summary>Room the last column ("What happens") always keeps.</summary>
    public const double ActionMin = 160;

    // Before Current: static fields start in order, and the constructor reads these.
    public static readonly IReadOnlyDictionary<string, double> Defaults = new Dictionary<string, double>
    {
        [nameof(Name)] = 280, [nameof(Size)] = 90, [nameof(After)] = 90, [nameof(Tracks)] = 220,
    };

    public static ResultColumns Current { get; } = new();

    private ResultColumns() => Reset();

    [ObservableProperty] public partial double Name { get; set; }
    [ObservableProperty] public partial double Size { get; set; }
    [ObservableProperty] public partial double After { get; set; }
    [ObservableProperty] public partial double Tracks { get; set; }

    public double NameShown => Name * Scale;
    public double SizeShown => Size * Scale;
    public double AfterShown => After * Scale;
    public double TracksShown => Tracks * Scale;
    /// <summary>The Name column's width for the grids (a ColumnDefinition takes a GridLength).</summary>
    public Avalonia.Controls.GridLength NameColumn => new(NameShown);

    private double _available;

    /// <summary>The width of the list, set by the window as it changes.</summary>
    public double Available
    {
        get => _available;
        set
        {
            if (Math.Abs(_available - value) < 0.5) return;
            _available = value;
            NotifyShown();
        }
    }

    private double Sum => Name + Size + After + Tracks;

    /// <summary>1 while everything fits; below 1 when the window is too narrow, so all columns shrink together.</summary>
    public double Scale => _available <= 0 || Sum <= 0 ? 1 : Math.Clamp((_available - ActionMin) / Sum, 0.3, 1);

    /// <summary>Moves the edge right of <paramref name="name"/> by <paramref name="dx"/> pixels on screen.</summary>
    public void Drag(string name, double dx)
    {
        double scale = Scale;
        // Growing stops where the last column would get narrower than its minimum.
        if (dx > 0 && _available > 0) dx = Math.Min(dx, Math.Max(0, _available - ActionMin - Sum * scale));
        Set(name, Get(name) + dx / scale);
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (Defaults.ContainsKey(e.PropertyName ?? "")) NotifyShown();
    }

    private void NotifyShown()
    {
        foreach (var name in Defaults.Keys) OnPropertyChanged(name + "Shown");
        OnPropertyChanged(nameof(NameColumn));
    }

    public void Reset()
    {
        foreach (var (name, width) in Defaults) Set(name, width);
    }

    public double Get(string name) => name switch
    {
        nameof(Name) => Name, nameof(Size) => Size, nameof(After) => After, nameof(Tracks) => Tracks, _ => 0,
    };

    public void Set(string name, double width)
    {
        width = Math.Clamp(width, name == nameof(Name) ? NameMinWidth : Min, 1200);
        switch (name)
        {
            case nameof(Name): Name = width; break;
            case nameof(Size): Size = width; break;
            case nameof(After): After = width; break;
            case nameof(Tracks): Tracks = width; break;
        }
    }

    public void LoadFrom(LayoutSettings layout)
    {
        // Widths saved before the Name column had one of its own are left at the defaults: they were set the old way.
        if (!layout.Columns.ContainsKey(nameof(Name))) return;
        foreach (var (name, width) in layout.Columns)
            if (Defaults.ContainsKey(name) && width > 0) Set(name, width);
    }

    public void SaveTo(LayoutSettings layout) => layout.Columns = Defaults.Keys.ToDictionary(k => k, Get);
}
