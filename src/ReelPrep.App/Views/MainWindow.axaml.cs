using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using ReelPrep.App.Services;
using ReelPrep.App.ViewModels;

namespace ReelPrep.App.Views;

public partial class MainWindow : Window
{
    private readonly LayoutSettings _layout = LayoutSettings.Load();
    private PixelPoint _normalPosition;
    private Size _normalSize;
    private bool _closeConfirmed;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Wire();
        RestoreLayout();
        Opened += (_, _) => KeepOnScreen();
        PositionChanged += (_, _) => RememberNormalBounds();
        Resized += (_, _) => RememberNormalBounds();
        Closing += OnClosing;
        // A folder dragged from Explorer onto any part of the window opens it.
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => { if (Vm != null) Vm.IsDropTarget = false; });
        AddHandler(DragDrop.DropEvent, OnDrop);
        // Scrolling or clicking in the list yourself pauses the following for a while, so it doesn't pull the list
        // away from what you're reading.
        ResultsList.AddHandler(PointerWheelChangedEvent, (_, _) => PauseFollowing(), Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        ResultsList.AddHandler(PointerPressedEvent, (_, _) => PauseFollowing(), Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        ResultsList.AddHandler(KeyDownEvent, (_, _) => PauseFollowing(), Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.F1) { e.Handled = true; _ = AboutWindow.Open(this); } };
    }

    // ---------- dropping a folder on the window ----------

    private static List<string> DroppedPaths(DragEventArgs e) =>
        e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().Where(p => p.Length > 0).ToList() ?? [];

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        bool ok = Vm is { } vm && !(vm.IsDirect && vm.IsBusy) && !(vm.IsCompress && vm.Compress.IsBusy) && !(vm.IsCompare && vm.Versions.IsBusy) && !(vm.IsLibrary && vm.Library.IsBusy) && e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = ok ? DragDropEffects.Link : DragDropEffects.None;
        if (Vm != null) Vm.IsDropTarget = ok;
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (Vm == null) return;
        Vm.IsDropTarget = false;
        Vm.Drop(DroppedPaths(e));
        e.Handled = true;
    }

    /// <summary>File → Recent folders: one item per folder, then Clear. Plain items with click handlers, made again when the list changes.</summary>
    private void FillRecentMenu()
    {
        if (Vm is not { } vm) return;
        RecentMenu.Items.Clear();
        foreach (var folder in vm.RecentFolders)
        {
            // A TextBlock, so an underscore in a folder's name isn't taken for a shortcut key.
            var item = new MenuItem { Header = new TextBlock { Text = folder }, Tag = folder };
            item.Click += (_, _) => vm.UseFolder(folder);
            RecentMenu.Items.Add(item);
        }
        if (vm.HasRecentFolders) RecentMenu.Items.Add(new Separator());
        var clear = new MenuItem { Header = "Clear recent folders" };
        clear.Click += (_, _) => vm.ClearRecentFoldersCommand.Execute(null);
        RecentMenu.Items.Add(clear);
        RecentMenu.IsEnabled = vm.HasRecentFolders;
    }

    /// <summary>Closing during a run asks first. Never shuts the app down from in here (that recursed).</summary>
    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        SaveLayout();
        if (_closeConfirmed || Vm is not { AnyBusy: true } vm) return;
        e.Cancel = true;
        if (!await vm.CanCloseAsync()) return;
        _closeConfirmed = true;
        // Let the stopped file finish cleaning up, then close for real.
        for (int i = 0; i < 100 && vm.AnyBusy; i++) await Task.Delay(100);
        Close();
    }

    // ---------- window size, position and column widths, remembered between runs ----------

    private void RestoreLayout()
    {
        ResultColumns.Current.LoadFrom(_layout);
        if (_layout is { Width: > 300, Height: > 200 })
        {
            Width = _layout.Width.Value;
            Height = _layout.Height.Value;
        }
        if (_layout is { X: { } x, Y: { } y })
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint((int)x, (int)y);
        }
        if (_layout.Maximized) WindowState = WindowState.Maximized;
        _normalPosition = Position;
        _normalSize = new Size(Width, Height);
    }

    /// <summary>A monitor that was unplugged since last time: start centred on the main screen instead.</summary>
    private void KeepOnScreen()
    {
        if (_layout.X == null || Screens.All.Count == 0) return;
        var title = new PixelPoint(Position.X + 40, Position.Y + 10);
        if (!Screens.All.Any(s => s.WorkingArea.Contains(title)) && Screens.Primary is { } main)
        {
            var area = main.WorkingArea;
            Position = new PixelPoint(area.X + Math.Max(0, (area.Width - (int)(Width * main.Scaling)) / 2),
                                      area.Y + Math.Max(0, (area.Height - (int)(Height * main.Scaling)) / 2));
        }
    }

    private void RememberNormalBounds()
    {
        if (WindowState != WindowState.Normal) return;
        _normalPosition = Position;
        _normalSize = new Size(Width, Height);
    }

    private void SaveLayout()
    {
        RememberNormalBounds();
        _layout.Maximized = WindowState == WindowState.Maximized;
        _layout.X = _normalPosition.X;
        _layout.Y = _normalPosition.Y;
        _layout.Width = _normalSize.Width;
        _layout.Height = _normalSize.Height;
        ResultColumns.Current.SaveTo(_layout);
        _layout.Save();
    }

    // ---------- resizing the results columns ----------

    private void OnColumnDrag(object? sender, VectorEventArgs e)
    {
        // The edge follows the pointer: the column on its left changes by as much, the ones on its right move along.
        if (sender is Control { Tag: string column })
            ResultColumns.Current.Drag(column, e.Vector.X);
    }

    private void OnTreeHeaderSizeChanged(object? sender, SizeChangedEventArgs e) =>
        ResultColumns.Current.Available = e.NewSize.Width;

    private void OnColumnDragDone(object? sender, VectorEventArgs e)
    {
        ResultColumns.Current.SaveTo(_layout);
        _layout.Save();
    }

    private void OnColumnsReset(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { Tag: string }) return;
        ResultColumns.Current.Reset();
        OnColumnDragDone(sender, new VectorEventArgs());
    }

    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    private void Wire()
    {
        if (Vm is not { } vm) return;
        vm.ConfirmDialog = (title, message, ok) => ConfirmWindow.Ask(this, title, message, ok);
        vm.FolderPickerDialog = picker => new FolderPickerWindow { DataContext = picker }.ShowDialog<bool>(this);
        vm.ToolsDialog = tools =>
        {
            tools.PickExe = PickExe;
            return new ToolsWindow(tools).ShowDialog(this);
        };
        vm.KeptOriginalsDialog = kept => new KeptOriginalsWindow(kept).ShowDialog(this);
        vm.PickVideosDialog = () => PickVideos("Choose the videos to check");
        vm.Compress.PickFilesDialog = () => PickVideos("Choose videos to compress");
        vm.Versions.PickFilesDialog = () => PickVideos("Choose 2 to 4 versions of the same film");
        vm.Versions.SideBySideDialog = pictures => { CompareWindow.Open(this, pictures); return Task.CompletedTask; };
        Closed += (_, _) => vm.Versions.Close();
        vm.Compress.CompareDialog = (name, preview) => { CompareWindow.Open(this, name, preview); return Task.CompletedTask; };
        vm.OptionsDialog = main => OptionsWindow.Edit(this, main);
        vm.Activity.CollectionChanged += OnActivityChanged;
        // Afterwards, not at once: the list changes while an item of this very menu is being clicked.
        vm.RecentFolders.CollectionChanged += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(FillRecentMenu);
        FillRecentMenu();
        vm.RunFileStarted += row => Avalonia.Threading.Dispatcher.UIThread.Post(() => FollowRow(row));
    }

    // ---------- Help ----------

    private void OnAbout(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _ = AboutWindow.Open(this);
    private void OnProjectPage(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => OpenUrl(AboutWindow.RepoUrl);
    private void OnReleases(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => OpenUrl(AboutWindow.RepoUrl + "/releases/latest");

    private static void OpenUrl(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    // ---------- following the file being worked on ----------

    internal static readonly TimeSpan FollowPause = TimeSpan.FromSeconds(30);
    private DateTime _followPausedUntil;

    private void PauseFollowing() => _followPausedUntil = DateTime.UtcNow + FollowPause;
    internal void ResumeFollowing() => _followPausedUntil = default;

    /// <summary>Scrolls the list so the file being worked on (or its folder, when that's collapsed) sits in the
    /// middle: finished files above it, the next ones below.</summary>
    internal void FollowRow(FileRow row)
    {
        if (DateTime.UtcNow < _followPausedUntil || Vm?.Results is not { } results) return;
        ResultRow? target = row;
        while (target != null && !results.Rows.Contains(target)) target = target.Parent;
        if (target == null) return;
        int index = results.Rows.IndexOf(target);
        ResultsList.ScrollIntoView(index);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (Avalonia.VisualTree.VisualExtensions.FindDescendantOfType<ScrollViewer>(ResultsList) is not { } sv) return;
            if (ResultsList.ContainerFromIndex(index) is not { } item || item.TranslatePoint(default, sv) is not { } at) return;
            double y = sv.Offset.Y + at.Y - (sv.Viewport.Height - item.Bounds.Height) / 2;
            sv.Offset = new Vector(sv.Offset.X, Math.Clamp(y, 0, Math.Max(0, sv.Extent.Height - sv.Viewport.Height)));
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private async Task<IReadOnlyList<string>> PickVideos(string title)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title, AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Videos") { Patterns = [.. ReelPrep.Core.Scan.Scanner.VideoExtensions.Select(x => "*" + x)] }],
        });
        return [.. files.Select(f => f.TryGetLocalPath()).OfType<string>()];
    }

    private async Task<string?> PickExe(string title)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Programs") { Patterns = ["*.exe"] }],
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    /// <summary>Keeps the Activity tab scrolled to the newest line.</summary>
    private void OnActivityChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems?[0] is { } item)
            ActivityList.ScrollIntoView(item);
    }

    private void OnFolderCardPressed(object? sender, PointerPressedEventArgs e) => Vm?.ChooseFolderCommand.Execute(null);

    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ResultRow { HasChildren: true } row) row.ToggleExpandCommand.Execute(null);
    }
}
