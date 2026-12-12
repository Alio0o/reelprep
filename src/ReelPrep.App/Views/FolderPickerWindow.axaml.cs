using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ReelPrep.App.ViewModels;

namespace ReelPrep.App.Views;

public partial class FolderPickerWindow : Window
{
    public FolderPickerWindow() => InitializeComponent();

    private FolderPickerViewModel? Vm => DataContext as FolderPickerViewModel;

    private void OnApply(object? sender, RoutedEventArgs e)
    {
        if (Vm?.CanApply == true) Close(true);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    private void OnPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Vm == null) return;
        Vm.GoCommand.Execute(null);
        e.Handled = true;
    }

    /// <summary>Double-clicking a folder chooses it.</summary>
    private void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is { Selected.Path: not null, CanApply: true }) Close(true);
    }
}
