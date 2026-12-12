using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ReelPrep.App.ViewModels;
using ReelPrep.App.Views;

namespace ReelPrep.App;

public partial class App : Application
{
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private MainWindow? _window;
    private bool _quitting;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            var vm = new MainWindowViewModel { QuitApp = Quit };
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            _window = new MainWindow { DataContext = vm };
            desktop.MainWindow = _window;
            SingleInstance.ShowRequested += () => Dispatcher.UIThread.Post(() =>
            {
                if (_window == null) return;
                if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
                _window.Activate();
            });
            _window.Opened += async (_, _) => await vm.StartAsync();
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Closes the window, which ends the app (and asks first during a run). Never calls Shutdown from inside
    /// a Closing handler: that recursed in HomeSync.</summary>
    private void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        Dispatcher.UIThread.Post(() =>
        {
            _quitting = false;
            _window?.Close();
        });
    }
}
