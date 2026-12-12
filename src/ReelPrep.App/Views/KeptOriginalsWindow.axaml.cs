using Avalonia.Controls;
using Avalonia.Interactivity;
using ReelPrep.App.ViewModels;

namespace ReelPrep.App.Views;

public partial class KeptOriginalsWindow : Window
{
    public KeptOriginalsWindow() => InitializeComponent();

    public KeptOriginalsWindow(KeptOriginalsViewModel vm) : this() => DataContext = vm;

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
