using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReelPrep.App.Services;
using ReelPrep.Core;

namespace ReelPrep.App.ViewModels;

/// <summary>Choose the folder to work on: drives (USB disks marked), NAS boxes found on the network with their
/// shared folders, mapped drives, and recently used folders. A path can also be typed.</summary>
public sealed partial class FolderPickerViewModel : ObservableObject
{
    private readonly LocationNode _network;

    public FolderPickerViewModel(string path, IEnumerable<string> recent)
    {
        Info = "";
        Path = path;
        NewPath = path;

        var pc = new LocationNode("This PC", null, LocationKind.Group) { IsExpanded = true };
        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType == DriveType.Network) continue; // shown under Network
            string name = d.Name.TrimEnd('\\'), subtitle;
            try
            {
                if (!d.IsReady) continue;
                name = string.IsNullOrWhiteSpace(d.VolumeLabel) ? $"Local disk ({name})" : $"{d.VolumeLabel} ({name})";
                subtitle = $"{Format.Size(d.AvailableFreeSpace)} free" + (d.DriveType == DriveType.Removable ? " · removable" : "");
            }
            catch (IOException) { continue; }
            pc.Children.Add(new LocationNode(name, d.RootDirectory.FullName, d.DriveType == DriveType.Removable ? LocationKind.Removable : LocationKind.Drive, subtitle, lazy: true));
        }

        _network = new LocationNode("Network", null, LocationKind.Group) { IsExpanded = true };
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Network))
        {
            string subtitle = "mapped drive";
            try { if (d.IsReady) subtitle = $"mapped drive · {Format.Size(d.AvailableFreeSpace)} free"; } catch (IOException) { }
            _network.Children.Add(new LocationNode(d.Name.TrimEnd('\\'), d.RootDirectory.FullName, LocationKind.Drive, subtitle, lazy: true));
        }
        IEnumerable<string> mapped;
        try { mapped = NetShares.MappedServers().ToList(); } catch (Exception) { mapped = []; }
        foreach (var s in mapped.Concat(recent.Where(r => r.StartsWith(@"\\", StringComparison.Ordinal)).Select(r => r.TrimStart('\\').Split('\\')[0]))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
            _network.Children.Add(Server(s));
        SearchNetwork();

        Locations.Add(pc);
        Locations.Add(_network);
        var recentList = recent.ToList();
        if (recentList.Count > 0)
        {
            var group = new LocationNode("Recently used", null, LocationKind.Group) { IsExpanded = true };
            foreach (var r in recentList) group.Children.Add(new LocationNode(r, r, LocationKind.Folder, "", lazy: true));
            Locations.Add(group);
        }
    }

    public ObservableCollection<LocationNode> Locations { get; } = [];

    [ObservableProperty] public partial string Path { get; set; }
    /// <summary>The path box text: typed paths take effect on Enter or Go.</summary>
    [ObservableProperty] public partial string NewPath { get; set; }
    [ObservableProperty] public partial LocationNode? Selected { get; set; }
    [ObservableProperty] public partial string Info { get; set; }

    public bool HasInfo => Info.Length > 0;
    public bool CanApply => !string.IsNullOrWhiteSpace(Path) && Exists(Path);
    partial void OnInfoChanged(string value) => OnPropertyChanged(nameof(HasInfo));

    partial void OnPathChanged(string value)
    {
        NewPath = value;
        Info = string.IsNullOrWhiteSpace(value) || Exists(value) ? "" : "This folder can't be opened.";
        OnPropertyChanged(nameof(CanApply));
    }

    partial void OnSelectedChanged(LocationNode? value)
    {
        if (value?.Path != null) Path = value.Path;
    }

    /// <summary>Use the typed path. "\\server" on its own adds the server to Network and lists its shares.</summary>
    [RelayCommand]
    private void Go()
    {
        var p = NewPath.Trim().Trim('"');
        if (p.Length == 0) return;
        if (p.StartsWith(@"\\", StringComparison.Ordinal) && p.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries).Length == 1)
        {
            var name = p.TrimStart('\\').TrimEnd('\\');
            var node = _network.Children.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (node == null) _network.Children.Insert(0, node = Server(name));
            foreach (var m in _network.Children.Where(c => c.Kind == LocationKind.Message).ToList()) _network.Children.Remove(m);
            node.IsExpanded = true;
            Info = $"Pick a shared folder on {name} below.";
            return;
        }
        Path = p;
    }

    private static LocationNode Server(string name, string subtitle = "network server") => new(name, null, LocationKind.Server, subtitle, lazy: true);

    /// <summary>Adds the computers and NAS boxes that answer on the local network under Network, as they answer.</summary>
    private void SearchNetwork()
    {
        var searching = new LocationNode("Searching the network…", null, LocationKind.Message);
        _network.Children.Add(searching);
        NetworkBrowser.Search(
            d => Dispatcher.UIThread.Post(() =>
            {
                var subtitle = d.Address?.ToString() ?? "found on the network";
                var existing = _network.Children.FirstOrDefault(c => c.Kind == LocationKind.Server && c.Name.Equals(d.Name, StringComparison.OrdinalIgnoreCase));
                if (existing != null) existing.Subtitle = subtitle;
                else _network.Children.Insert(_network.Children.IndexOf(searching) is var i and >= 0 ? i : _network.Children.Count, Server(d.Name, subtitle));
            }),
            () => Dispatcher.UIThread.Post(() =>
            {
                _network.Children.Remove(searching);
                if (!_network.Children.Any(c => c.Kind is LocationKind.Server or LocationKind.Drive))
                    _network.Children.Add(new LocationNode(@"Nothing found. Type \\name above and press Go.", null, LocationKind.Message));
            }));
    }

    private static bool Exists(string path)
    {
        try { return Directory.Exists(path); } catch (Exception) { return false; }
    }
}

public enum LocationKind { Group, Drive, Removable, Server, Share, Folder, Message }

/// <summary>A row in the location tree. Drives, servers and folders load their children when first expanded.</summary>
public sealed partial class LocationNode : ObservableObject
{
    private readonly bool _lazy;
    private bool _loaded;

    public LocationNode(string name, string? path, LocationKind kind, string subtitle = "", bool lazy = false)
    {
        Name = name;
        Path = path;
        Kind = kind;
        Subtitle = subtitle;
        _lazy = lazy;
        if (lazy) Children.Add(new LocationNode("…", null, LocationKind.Message));
    }

    public string Name { get; }
    public string? Path { get; }
    public LocationKind Kind { get; }
    public string Subtitle
    {
        get;
        set
        {
            if (SetProperty(ref field, value)) OnPropertyChanged(nameof(HasSubtitle));
        }
    }
    public ObservableCollection<LocationNode> Children { get; } = [];

    public bool IsGroup => Kind == LocationKind.Group;
    public bool IsDrive => Kind is LocationKind.Drive;
    public bool IsRemovable => Kind is LocationKind.Removable;
    public bool IsServer => Kind is LocationKind.Server;
    public bool IsFolder => Kind is LocationKind.Folder or LocationKind.Share;
    public bool IsMessage => Kind == LocationKind.Message;
    public bool HasSubtitle => Subtitle.Length > 0;

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    partial void OnIsExpandedChanged(bool value)
    {
        if (value && _lazy && !_loaded)
        {
            _loaded = true;
            _ = LoadAsync();
        }
    }

    private async Task LoadAsync()
    {
        List<LocationNode> items;
        try
        {
            items = await Task.Run(() => Kind == LocationKind.Server
                ? NetShares.List(Name).Select(s => new LocationNode(s.Name, $@"\\{Name}\{s.Name}", LocationKind.Share, s.Remark, lazy: true)).ToList()
                : new DirectoryInfo(Path!).EnumerateDirectories("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.Hidden })
                    .Where(d => !d.Name.StartsWith('.') && d.Name is not ("#recycle" or "@eaDir" or "#snapshot" or "$RECYCLE.BIN"))
                    .OrderBy(d => d.Name, NaturalOrder.Cmp)
                    .Select(d => new LocationNode(d.Name, d.FullName, LocationKind.Folder, "", lazy: true)).ToList());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            items = [new LocationNode(ex.Message, null, LocationKind.Message)];
        }
        Dispatcher.UIThread.Post(() =>
        {
            Children.Clear();
            foreach (var i in items) Children.Add(i);
            if (items.Count == 0) Children.Add(new LocationNode(Kind == LocationKind.Server ? "No shared folders found" : "(no folders inside)", null, LocationKind.Message));
        });
    }
}
