using Avalonia;
using Avalonia.Controls;
using ReelPrep.App.ViewModels;

namespace ReelPrep.App.Views;

/// <summary>The Compress screen.</summary>
public partial class CompressView : UserControl
{
    public CompressView() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && IsVisible && DataContext is CompressViewModel vm) _ = vm.OpenedAsync();
    }
}
