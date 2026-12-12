using Avalonia.Controls;
using Avalonia.Interactivity;
using ReelPrep.App.ViewModels;

namespace ReelPrep.App.Views;

public partial class ToolsWindow : Window
{
    public ToolsWindow() => InitializeComponent();

    public ToolsWindow(ToolsViewModel vm) : this()
    {
        DataContext = vm;
        vm.Log.CollectionChanged += (_, e) =>
        {
            if (e.NewItems?[0] is { } item) LogList.ScrollIntoView(item);
        };
        // Closing while winget runs would leave the install going with nobody watching: wait for it.
        Closing += (_, e) => { if (vm.Busy) e.Cancel = true; };
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
