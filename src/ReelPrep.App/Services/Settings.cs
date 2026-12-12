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
    /// <summary>The task picked before chains existed; read once to fill <see cref="ChosenTasks"/>.</summary>
    public string? TaskId { get; set; }
    /// <summary>Ticked tasks (by id); they run in the order of <see cref="TaskOrder"/>.</summary>
    public List<string> ChosenTasks { get; set; } = [];
    /// <summary>The order the tasks are listed in, which is the order they run in.</summary>
    public List<string> TaskOrder { get; set; } = [];
    public CleanerOptions Cleaner { get; set; } = new();
    public AudioOptions Audio { get; set; } = new();
    public RunSettings Run { get; set; } = new();
    /// <summary>Kept originals older than this are deleted when the app starts (at most 14 days).</summary>
    public int KeepDays { get; set; } = 14;
    /// <summary>Folders where originals have been kept, so they can be listed and purged.</summary>
    public List<string> KeptRoots { get; set; } = [];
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
/// Widths of the results columns (the name column takes the rest). Shared by the header and every row, changed by
/// dragging the header edges, and remembered between runs.
/// </summary>
public sealed partial class ResultColumns : ObservableObject
{
    public const double Min = 48;

    // Before Current: static fields start in order, and the constructor reads these.
    public static readonly IReadOnlyDictionary<string, double> Defaults = new Dictionary<string, double>
    {
        [nameof(Size)] = 100, [nameof(After)] = 104, [nameof(Tracks)] = 300, [nameof(Action)] = 270,
    };

    public static ResultColumns Current { get; } = new();

    private ResultColumns() => Reset();

    /// <summary>Room the name column always keeps; the other columns shrink together to leave it.</summary>
    public const double NameMin = 220;

    [ObservableProperty] public partial double Size { get; set; }
    [ObservableProperty] public partial double After { get; set; }
    [ObservableProperty] public partial double Tracks { get; set; }
    [ObservableProperty] public partial double Action { get; set; }

    public double SizeShown => Size * Scale;
    public double AfterShown => After * Scale;
    public double TracksShown => Tracks * Scale;
    public double ActionShown => Action * Scale;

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

    public double Scale
    {
        get
        {
            double sum = Size + After + Tracks + Action;
            if (_available <= 0 || sum <= 0) return 1;
            return Math.Clamp((_available - NameMin) / sum, 0.45, 1);
        }
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (Defaults.ContainsKey(e.PropertyName ?? "")) NotifyShown();
    }

    private void NotifyShown()
    {
        foreach (var name in Defaults.Keys) OnPropertyChanged(name + "Shown");
    }

    public void Reset()
    {
        foreach (var (name, width) in Defaults) Set(name, width);
    }

    public double Get(string name) => name switch
    {
        nameof(Size) => Size, nameof(After) => After, nameof(Tracks) => Tracks, nameof(Action) => Action, _ => 0,
    };

    public void Set(string name, double width)
    {
        width = Math.Clamp(width, Min, 900);
        switch (name)
        {
            case nameof(Size): Size = width; break;
            case nameof(After): After = width; break;
            case nameof(Tracks): Tracks = width; break;
            case nameof(Action): Action = width; break;
        }
    }

    public void LoadFrom(LayoutSettings layout)
    {
        foreach (var (name, width) in layout.Columns)
            if (Defaults.ContainsKey(name) && width > 0) Set(name, width);
    }

    public void SaveTo(LayoutSettings layout) => layout.Columns = Defaults.Keys.ToDictionary(k => k, Get);
}
