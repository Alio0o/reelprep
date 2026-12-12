namespace ReelPrep.Core.Tools;

/// <summary>
/// Installs MKVToolNix or FFmpeg with winget (Windows' own package manager), passing its output on line by line.
/// The install is the user's click: the app says beforehand that it accepts the package's licence.
/// </summary>
public static class WingetInstaller
{
    public static string? FindWinget()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var alias = Path.Join(local, "Microsoft", "WindowsApps", "winget.exe");
        if (File.Exists(alias)) return alias;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Join(dir.Trim('"'), "winget.exe");
                if (File.Exists(p)) return p;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    public static IReadOnlyList<string> Arguments(string package) =>
    [
        "install", "--id", package, "--exact", "--source", "winget",
        "--accept-source-agreements", "--accept-package-agreements", "--disable-interactivity",
    ];

    /// <summary>Returns winget's exit code (0: installed; -1978335189 / 0x8A15002B: already installed, no newer one).</summary>
    public static async Task<int> InstallAsync(string package, Action<string> line, CancellationToken ct = default)
    {
        var winget = FindWinget() ?? throw new InvalidOperationException(
            "winget (App Installer) isn't on this PC. Install it from the Microsoft Store, or install the tool yourself and use Browse.");
        line($"> winget {string.Join(' ', Arguments(package))}");
        var r = await ProcessRunner.RunAsync(winget, Arguments(package), l => Report(l, line), l => Report(l, line), ct);
        return r.ExitCode;
    }

    public static bool Succeeded(int exitCode) => exitCode is 0 or unchecked((int)0x8A15002B) or unchecked((int)0x8A150061);

    /// <summary>winget draws spinners and progress bars with carriage returns; keep only the readable text.</summary>
    private static void Report(string raw, Action<string> line)
    {
        var text = raw.Split('\r').Select(s => s.Trim()).LastOrDefault(s => s.Length > 0) ?? "";
        if (text.Length == 0 || text is "-" or "\\" or "|" or "/") return;
        if (text.All(c => c is '█' or '▒' or ' ' or '-' or '\\' or '|' or '/')) return;
        line(text);
    }
}
