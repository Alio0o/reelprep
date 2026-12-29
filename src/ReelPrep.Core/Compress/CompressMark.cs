using System.Text;
using System.Text.RegularExpressions;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Compress;

/// <summary>
/// How a video that Compress made is recognised later: "ReelPrep 1.6.0 (compressed: Medium, Fast p4)" in the file's
/// "writing application" field, where HandBrake and others put their name too. It isn't a tag, so cleaning tags leaves it.
/// </summary>
public static partial class CompressMark
{
    private const int Look = 256 << 10;

    /// <param name="how">The effort, e.g. "Fast p4" or "processor".</param>
    public static string Text(CompressPreset preset, string how) =>
        $"ReelPrep {typeof(CompressMark).Assembly.GetName().Version?.ToString(3)} (compressed: {preset}, {how})";

    [GeneratedRegex(@"ReelPrep [\d.]+ \(compressed: ([\w ,.]+)\)")] private static partial Regex Pattern();

    /// <summary>The whole mark, or null. Reads a little of the file's start and end, where that field is.</summary>
    public static string? Read(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Find(f, 0) ?? (f.Length > Look ? Find(f, f.Length - Look) : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        static string? Find(FileStream f, long at)
        {
            f.Position = at;
            var part = new byte[Look];
            int n = f.ReadAtLeast(part, part.Length, throwOnEndOfStream: false);
            return Pattern().Match(Encoding.Latin1.GetString(part, 0, n)) is { Success: true } m ? m.Value : null;
        }
    }

    /// <summary>"Medium, Fast p4" from a mark.</summary>
    public static string SettingsOf(string mark) => Pattern().Match(mark).Groups[1].Value;

    /// <summary>Puts the mark in a file that doesn't have it (MKVToolNix writes its own name there). Never a reason to fail.</summary>
    public static async Task WriteAsync(ToolSet tools, string path, string mark, CancellationToken ct)
    {
        if (!Path.GetExtension(Path.GetFileName(path).Replace(Paths.PartialSuffix, "", StringComparison.OrdinalIgnoreCase)).Equals(".mkv", StringComparison.OrdinalIgnoreCase)
            || !tools.Has(ToolId.Mkvpropedit) || Read(path) != null) return;
        await ProcessRunner.RunAsync(tools.PathOf(ToolId.Mkvpropedit), [path, "--edit", "info", "--set", "writing-application=" + mark], ct: ct);
    }
}

/// <summary>Videos compressed before the mark existed (up to 1.5), from the reports on this PC: by their exact size.</summary>
public sealed partial class CompressHistory
{
    private readonly Dictionary<long, string> _sizes = [];

    [GeneratedRegex("^\"OK\",.*?\"Rewrite\",\"((?:[^\"]|\"\")*)\",.*?,\"\\d+\",\"(\\d+)\",\"[^\"]*(?:\"\"[^\"]*)*\"$")] private static partial Regex Done();

    public static CompressHistory Load(string dataDir)
    {
        var h = new CompressHistory();
        var runs = Path.Join(dataDir, "runs");
        if (!Directory.Exists(runs)) return h;
        foreach (var dir in Directory.EnumerateDirectories(runs, "* Compress*"))
        {
            try
            {
                using var csv = new StreamReader(new FileStream(Path.Join(dir, "summary.csv"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                while (csv.ReadLine() is { } line)
                    if (Done().Match(line) is { Success: true } m) h._sizes[long.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)] = Path.GetFileName(dir)[..10];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return h;
    }

    /// <summary>The day it was compressed ("2026-12-29"), or null.</summary>
    public string? Find(long size) => _sizes.GetValueOrDefault(size);
}
