using System.Text.RegularExpressions;

namespace ReelPrep.Core.Tools;

public enum ToolId { Mkvmerge, Mkvpropedit, Ffmpeg, Ffprobe }

/// <summary>A tool ReelPrep runs, where it was found (null: not found) and its version.</summary>
public sealed record ToolInfo(ToolId Id, string? Path, string? Version)
{
    public bool Found => Path != null;
    public string ExeName => ToolLocator.ExeName(Id);
    public string Package => ToolLocator.Package(Id);
}

/// <summary>
/// Finds mkvmerge, mkvpropedit, ffmpeg and ffprobe: a path chosen in Options first, then PATH as Windows has it now
/// (read again from the registry, so a tool installed a minute ago is found without restarting), then the usual
/// install folders, including winget's.
/// </summary>
public static partial class ToolLocator
{
    public static string ExeName(ToolId id) => id switch
    {
        ToolId.Mkvmerge => "mkvmerge.exe",
        ToolId.Mkvpropedit => "mkvpropedit.exe",
        ToolId.Ffmpeg => "ffmpeg.exe",
        _ => "ffprobe.exe",
    };

    /// <summary>The winget package that brings the tool.</summary>
    public static string Package(ToolId id) => id is ToolId.Mkvmerge or ToolId.Mkvpropedit ? "MoritzBunkus.MKVToolNix" : "Gyan.FFmpeg";

    public static string PackageName(string package) => package == "Gyan.FFmpeg" ? "FFmpeg" : "MKVToolNix";

    public static string? Find(ToolId id, string? chosen = null)
    {
        if (!string.IsNullOrWhiteSpace(chosen) && File.Exists(chosen)) return Path.GetFullPath(chosen);
        var exe = ExeName(id);
        foreach (var dir in SearchFolders(id))
        {
            try
            {
                var p = Path.Join(dir, exe);
                if (File.Exists(p)) return p;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    internal static IEnumerable<string> SearchFolders(ToolId id)
    {
        foreach (var dir in CurrentPath()) yield return dir;

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var winget = Path.Join(local, "Microsoft", "WinGet");
        if (id is ToolId.Mkvmerge or ToolId.Mkvpropedit)
        {
            yield return Path.Join(pf, "MKVToolNix");
            if (pf86.Length > 0) yield return Path.Join(pf86, "MKVToolNix");
            yield return Path.Join(local, "Programs", "MKVToolNix");
        }
        else
        {
            yield return @"C:\ffmpeg\bin";
            yield return Path.Join(pf, "ffmpeg", "bin");
        }
        yield return Path.Join(winget, "Links");
        foreach (var dir in WingetPackageBins(Path.Join(winget, "Packages"), id)) yield return dir;
        // Machine-wide winget installs, scoop and Chocolatey.
        foreach (var dir in WingetPackageBins(Path.Join(pf, "WinGet", "Packages"), id)) yield return dir;
        yield return Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "shims");
        var choco = Environment.GetEnvironmentVariable("ChocolateyInstall");
        yield return Path.Join(string.IsNullOrEmpty(choco) ? @"C:\ProgramData\chocolatey" : choco, "bin");
    }

    private static IEnumerable<string> WingetPackageBins(string packages, ToolId id)
    {
        if (!Directory.Exists(packages)) yield break;
        var prefix = id is ToolId.Mkvmerge or ToolId.Mkvpropedit ? "MoritzBunkus.MKVToolNix" : "Gyan.FFmpeg";
        string[] dirs;
        try { dirs = Directory.GetDirectories(packages, prefix + "*"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var pkg in dirs.OrderDescending())
        {
            yield return pkg;
            string[] subs;
            try { subs = Directory.GetDirectories(pkg); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var sub in subs.OrderDescending())
            {
                yield return Path.Join(sub, "bin");
                yield return sub;
            }
        }
    }

    /// <summary>PATH as Windows has it now (machine + user, from the registry), then this process's own.</summary>
    private static IEnumerable<string> CurrentPath()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in new[]
                 {
                     Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine),
                     Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User),
                     Environment.GetEnvironmentVariable("PATH"),
                 })
        {
            if (string.IsNullOrEmpty(source)) continue;
            foreach (var raw in source.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var dir = Environment.ExpandEnvironmentVariables(raw.Trim('"'));
                if (seen.Add(dir)) yield return dir;
            }
        }
    }

    public static async Task<string?> VersionAsync(ToolId id, string path, CancellationToken ct = default)
    {
        try
        {
            var arg = id is ToolId.Ffmpeg or ToolId.Ffprobe ? "-version" : "--version";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var r = await ProcessRunner.RunAsync(path, [arg], ct: timeout.Token);
            var first = r.Output.Split('\n').FirstOrDefault()?.Trim() ?? "";
            var m = VersionPattern().Match(first);
            return m.Success ? m.Groups[1].Value : first.Length > 0 ? first : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    [GeneratedRegex(@"(?:version|v)\s*([0-9][\w.\-]*)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionPattern();
}

/// <summary>The tools as last found. Shared by the app; refreshed after an install or a change in Options.</summary>
public sealed class ToolSet
{
    private readonly Dictionary<ToolId, ToolInfo> _tools = [];

    public ToolSet(IReadOnlyDictionary<ToolId, string>? chosen = null)
    {
        Chosen = chosen ?? new Dictionary<ToolId, string>();
        foreach (var id in Enum.GetValues<ToolId>()) _tools[id] = new ToolInfo(id, null, null);
    }

    public IReadOnlyDictionary<ToolId, string> Chosen { get; set; }

    public ToolInfo this[ToolId id] => _tools[id];

    public IEnumerable<ToolInfo> All => Enum.GetValues<ToolId>().Select(id => _tools[id]);

    public string PathOf(ToolId id) => _tools[id].Path ?? throw new ToolMissingException(id);

    public bool Has(ToolId id) => _tools[id].Found;

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var found = await Task.Run(() => Enum.GetValues<ToolId>().ToDictionary(id => id, id => ToolLocator.Find(id, Chosen.GetValueOrDefault(id))), ct);
        var versions = await Task.WhenAll(found.Select(async kv => (kv.Key, kv.Value, kv.Value == null ? null : await ToolLocator.VersionAsync(kv.Key, kv.Value, ct))));
        lock (_tools)
            foreach (var (id, path, version) in versions) _tools[id] = new ToolInfo(id, path, version);
    }

    /// <summary>For tests: use these paths as found.</summary>
    public void Set(ToolId id, string? path, string? version = null)
    {
        lock (_tools) _tools[id] = new ToolInfo(id, path, version);
    }
}

public sealed class ToolMissingException(ToolId id)
    : Exception($"{ToolLocator.ExeName(id)} isn't installed. Install {ToolLocator.PackageName(ToolLocator.Package(id))} from Tools → External tools.")
{
    public ToolId Tool { get; } = id;
}
