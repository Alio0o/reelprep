using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReelPrep.App.Services;
using ReelPrep.Core.Tools;

namespace ReelPrep.App.ViewModels;

/// <summary>One package (MKVToolNix or FFmpeg) in Tools → External tools: what's found, and Install.</summary>
public sealed partial class ToolPackage : ObservableObject
{
    private readonly ToolsViewModel _owner;

    public ToolPackage(ToolsViewModel owner, string package, ToolId[] tools, string what)
    {
        _owner = owner;
        Package = package;
        Tools = tools;
        What = what;
        Status = "";
        Detail = "";
    }

    public string Package { get; }
    public string Name => ToolLocator.PackageName(Package);
    public ToolId[] Tools { get; }
    public string What { get; }

    [ObservableProperty] public partial string Status { get; set; }
    [ObservableProperty] public partial string Detail { get; set; }
    [ObservableProperty] public partial bool IsFound { get; set; }
    [ObservableProperty] public partial bool IsInstalling { get; set; }

    public bool CanInstall => !IsInstalling && !_owner.Busy;
    partial void OnIsInstallingChanged(bool value) => OnPropertyChanged(nameof(CanInstall));
    internal void NotifyCanInstall() => OnPropertyChanged(nameof(CanInstall));

    internal void Update(ToolSet set)
    {
        var infos = Tools.Select(t => set[t]).ToList();
        IsFound = infos.All(i => i.Found);
        Status = IsFound ? $"Installed · {infos[0].Version}" : infos.Any(i => i.Found) ? "Partly found" : "Not installed";
        Detail = string.Join("\n", infos.Select(i => $"{i.ExeName}: {i.Path ?? "not found"}"));
    }

    [RelayCommand]
    private Task Install() => _owner.InstallAsync(this);

    [RelayCommand]
    private Task Browse() => _owner.BrowseAsync(this);
}

public sealed partial class ToolsViewModel : ObservableObject
{
    private readonly ToolSet _tools;
    private readonly AppSettings _settings;

    public ToolsViewModel(ToolSet tools, AppSettings settings)
    {
        _tools = tools;
        _settings = settings;
        Packages.Add(new ToolPackage(this, "MoritzBunkus.MKVToolNix", [ToolId.Mkvmerge, ToolId.Mkvpropedit], "mkvmerge and mkvpropedit: used by the light cleaner"));
        Packages.Add(new ToolPackage(this, "Gyan.FFmpeg", [ToolId.Ffmpeg, ToolId.Ffprobe], "ffmpeg and ffprobe: used by the audio converter and the full read-through check"));
        foreach (var p in Packages) p.Update(tools);
        WingetMissing = WingetInstaller.FindWinget() == null;
    }

    public ObservableCollection<ToolPackage> Packages { get; } = [];
    public ObservableCollection<string> Log { get; } = [];
    public bool WingetMissing { get; }

    [ObservableProperty] public partial bool Busy { get; set; }
    partial void OnBusyChanged(bool value)
    {
        foreach (var p in Packages) p.NotifyCanInstall();
    }

    /// <summary>Set by the window: an exe picker.</summary>
    public Func<string, Task<string?>>? PickExe { get; set; }

    internal async Task InstallAsync(ToolPackage p)
    {
        if (Busy) return;
        Busy = true;
        p.IsInstalling = true;
        p.Status = "Installing…";
        Log.Clear();
        try
        {
            int code = await WingetInstaller.InstallAsync(p.Package, line => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                Log.Add(line);
                while (Log.Count > 300) Log.RemoveAt(0);
            }));
            Log.Add(WingetInstaller.Succeeded(code) ? "winget finished." : $"winget ended with code {code}.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            Log.Add(ex.Message);
        }
        finally
        {
            // Look again straight away: PATH is read fresh from the registry, and winget's folders are searched.
            await _tools.RefreshAsync();
            foreach (var x in Packages) x.Update(_tools);
            Log.Add(p.IsFound ? $"{p.Name} found: ready to use." : $"{p.Name} still isn't found. If winget asked for permission, try again, or use Browse.");
            p.IsInstalling = false;
            Busy = false;
        }
    }

    internal async Task BrowseAsync(ToolPackage p)
    {
        if (PickExe == null) return;
        var exe = await PickExe($"Choose {ToolLocator.ExeName(p.Tools[0])}");
        if (exe == null) return;
        var dir = Path.GetDirectoryName(exe)!;
        var chosen = new Dictionary<ToolId, string>(_tools.Chosen);
        foreach (var t in p.Tools)
        {
            var path = Path.Join(dir, ToolLocator.ExeName(t));
            if (File.Exists(path)) chosen[t] = path;
        }
        _tools.Chosen = chosen;
        _settings.ToolPaths = chosen;
        _settings.Save();
        await _tools.RefreshAsync();
        foreach (var x in Packages) x.Update(_tools);
    }

    [RelayCommand]
    private async Task Refresh()
    {
        await _tools.RefreshAsync();
        foreach (var x in Packages) x.Update(_tools);
    }
}
