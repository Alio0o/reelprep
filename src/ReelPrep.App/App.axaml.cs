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
            Core.Compress.Compressor.CleanUp(); // clips left by a run that ended badly; only one ReelPrep runs at a time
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
            // A mistake in the window (a menu, a binding) is written to crash.log and shown, instead of closing the app.
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                CrashLog.Write(e.Exception);
                e.Handled = true;
                vm.Error = $"Something went wrong in ReelPrep: {e.Exception.Message} Details are in {CrashLog.FilePath}. Your files weren't touched by this.";
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) CrashLog.Write(ex); };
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

/// <summary>Unexpected errors, with the stack, in %LOCALAPPDATA%\ReelPrep\crash.log (newest last, kept small).</summary>
internal static class CrashLog
{
    public static string FilePath => Path.Join(Core.Paths.DataDir, "crash.log");

    /// <summary>The error's own text, or (when it has none) what kind of error it was and where the details are.</summary>
    public static string Describe(Exception ex) =>
        string.IsNullOrWhiteSpace(ex.Message)
            ? $"ReelPrep hit an error with no description ({ex.GetType().Name}). Close ReelPrep and open it again; details are in {FilePath}."
            : ex.Message;

    public static void Write(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Core.Paths.DataDir);
            if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 512 * 1024) File.Delete(FilePath);
            File.AppendAllText(FilePath, $"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss}  ReelPrep {Services.Installer.Version}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
