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
    }

    // ---------- dropping a folder on the window ----------

    private static string? DroppedPath(DragEventArgs e) =>
        e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).FirstOrDefault(p => !string.IsNullOrEmpty(p));

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        bool ok = Vm is { IsBusy: false } && e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = ok ? DragDropEffects.Link : DragDropEffects.None;
        if (Vm != null) Vm.IsDropTarget = ok;
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (Vm == null) return;
        Vm.IsDropTarget = false;
        if (DroppedPath(e) is { } path) Vm.UseDropped(path);
        e.Handled = true;
    }

    private void OnRemoveRecent(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Control { DataContext: string folder }) Vm?.RemoveRecentFolderCommand.Execute(folder);
    }

    /// <summary>Closing during a run asks first. Never shuts the app down from in here (that recursed in HomeSync).</summary>
    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        SaveLayout();
        if (_closeConfirmed || Vm is not { IsBusy: true } vm) return;
        e.Cancel = true;
        if (!await vm.CanCloseAsync()) return;
        _closeConfirmed = true;
        // Let the stopped file finish cleaning up, then close for real.
        for (int i = 0; i < 100 && vm.IsBusy; i++) await Task.Delay(100);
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
        vm.OptionsDialog = main => OptionsWindow.Edit(this, main);
        vm.Activity.CollectionChanged += OnActivityChanged;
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
