using Avalonia;

namespace ReelPrep.App;

internal static class Program
{
    // Don't use any Avalonia or SynchronizationContext-reliant code before AppMain is called.
    [STAThread]
    public static int Main(string[] args)
    {
        // Scripted install (the menu's Tools → Install does the same and then opens the installed copy).
        if (args.Contains("--install"))
        {
            try { Services.Installer.Install(desktopShortcut: !args.Contains("--no-desktop-shortcut")); return 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        }
        // Settings → Apps → ReelPrep → Uninstall.
        if (args.Contains("--uninstall"))
            return Services.Installer.RunUninstall(quiet: args.Contains("--quiet"));

        if (!SingleInstance.TryBecomeFirst()) return 0; // the running copy shows its window instead
        int code;
        try
        {
            Services.Installer.CleanUpOldCopies();
            code = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            SingleInstance.Release();
        }
        if (Services.Installer.StartInstalledOnExit) Services.Installer.StartInstalled();
        return code;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}

/// <summary>One ReelPrep window per user: starting it again brings the running copy forward.</summary>
internal static class SingleInstance
{
    // A copy started with its own data folder (REELPREP_DATA, as tests and trial runs do) is a separate instance.
    private static readonly string Name = "ReelPrep.App.4C2A" +
        (Environment.GetEnvironmentVariable("REELPREP_DATA") is { Length: > 0 } data ? "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(data.ToUpperInvariant())))[..12] : "");
    private static Mutex? _mutex;
    private static EventWaitHandle? _showSignal;

    public static event Action? ShowRequested;

    public static bool TryBecomeFirst()
    {
        _mutex = new Mutex(initiallyOwned: true, Name + ".lock", out bool first);
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Name + ".show");
        if (!first)
        {
            _showSignal.Set();
            return false;
        }
        var listener = new Thread(() =>
        {
            while (_showSignal.WaitOne()) ShowRequested?.Invoke();
        }) { IsBackground = true, Name = "ReelPrep show listener" };
        listener.Start();
        return true;
    }

    public static void Release()
    {
        try { _mutex?.ReleaseMutex(); } catch (ApplicationException) { }
        _mutex?.Dispose();
        _mutex = null;
    }

    /// <summary>Another ReelPrep window is open for this user.</summary>
    public static bool IsRunning()
    {
        if (!Mutex.TryOpenExisting(Name + ".lock", out var existing)) return false;
        existing.Dispose();
        return true;
    }
}
