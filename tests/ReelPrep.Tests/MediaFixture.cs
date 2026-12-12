using System.Diagnostics;
using ReelPrep.Core.Tools;

namespace ReelPrep.Tests;

/// <summary>
/// Makes the test videos once per test run (tools\make-test-media.ps1, into a temp folder) and finds the tools.
/// Each test works on its own copy. Real media is never used.
/// </summary>
public sealed class MediaFixture : IDisposable
{
    public string Source { get; }
    public ToolSet Tools { get; } = new();
    public string? Missing { get; }
    private readonly string _work;

    public MediaFixture()
    {
        _work = Path.Join(Path.GetTempPath(), "reelprep-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Environment.SetEnvironmentVariable("REELPREP_DATA", Path.Join(_work, "appdata"));
        Tools.RefreshAsync().GetAwaiter().GetResult();
        var missing = Tools.All.Where(t => !t.Found).Select(t => t.ExeName).ToList();
        if (missing.Count > 0) { Missing = string.Join(", ", missing); Source = ""; return; }

        Source = Path.Join(_work, "media");
        var script = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tools", "make-test-media.ps1"));
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        foreach (var a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-Out", Source }) psi.ArgumentList.Add(a);
        // The script finds the tools on PATH; give it the folders found here.
        psi.Environment["PATH"] = string.Join(';', Tools.All.Select(t => Path.GetDirectoryName(t.Path)!).Distinct()) + ";" + Environment.GetEnvironmentVariable("PATH");
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException("make-test-media.ps1 failed: " + err.Result);
    }

    /// <summary>A fresh copy of the test videos for one test.</summary>
    public string Copy()
    {
        var dest = Path.Join(_work, "case-" + Guid.NewGuid().ToString("N")[..8]);
        foreach (var f in Directory.EnumerateFiles(Source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(Source, f);
            if (rel.StartsWith("_sources", StringComparison.OrdinalIgnoreCase)) continue;
            var to = Path.Join(dest, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(f, to);
            File.SetAttributes(to, File.GetAttributes(f));
        }
        return dest;
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_work, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_work, true);
        }
        catch (Exception) { }
    }
}

[CollectionDefinition("media")]
public sealed class MediaCollection : ICollectionFixture<MediaFixture>;
