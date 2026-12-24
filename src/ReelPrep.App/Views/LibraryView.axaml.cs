using Avalonia.Controls;
using Avalonia.Input;
using ReelPrep.App.ViewModels;

namespace ReelPrep.App.Views;

/// <summary>The Library Check screen.</summary>
public partial class LibraryView : UserControl
{
    public LibraryView() => InitializeComponent();

    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: LibraryRow { IsFolder: true } row }) row.IsExpanded = !row.IsExpanded;
    }
}
