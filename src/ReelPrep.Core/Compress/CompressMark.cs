using System.Text;
using System.Text.RegularExpressions;
using ReelPrep.Core.Media;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Compress;

/// <summary>
/// How a video that Compress made is recognised later: "ReelPrep (Lavf63.16.100: Medium, Fast p4)" in the file's
/// "writing application" field, where HandBrake and others put their name too (Windows shows it as Tool name). It names
/// the ffmpeg that did the work, as ffmpeg itself would. It isn't a tag, so cleaning tags leaves it.
/// </summary>
public static partial class CompressMark
{
    private const int Look = 256 << 10;

    /// <param name="how">The effort, e.g. "Fast p4" or "processor".</param>
    /// <param name="ffmpeg">From <see cref="FfmpegNameAsync"/>.</param>
    public static string Text(string ffmpeg, CompressPreset preset, string how, int maxKbps = 0) =>
        $"ReelPrep ({ffmpeg}: {preset}, {how}{(maxKbps > 0 ? $", max {maxKbps} kbps" : "")})";

    /// <summary>"Lavf63.16.100": the name this ffmpeg writes in the files it makes. Just "ffmpeg" when it doesn't say.</summary>
    public static async Task<string> FfmpegNameAsync(ToolSet tools, CancellationToken ct) =>
        NameIn((await ProcessRunner.RunAsync(tools.PathOf(ToolId.Ffmpeg), ["-hide_banner", "-version"], ct: ct)).Output);

    internal static string NameIn(string version) =>
        Libavformat().Match(version) is { Success: true } m ? $"Lavf{m.Groups[1].Value}.{m.Groups[2].Value}.{m.Groups[3].Value}" : "ffmpeg";

    [GeneratedRegex(@"libavformat\s+(\d+)\.\s*(\d+)\.\s*(\d+)")] private static partial Regex Libavformat();

    // 1.6.0 wrote "ReelPrep 1.6.0 (compressed: Medium, Fast p4)".
    [GeneratedRegex(@"ReelPrep (?:[\d.]+ \(compressed|\((?:Lavf[\d.]+|ffmpeg)): ([\w ,.]+)\)")] private static partial Regex Pattern();

    /// <summary>The whole mark, or null. Reads a little of the file's start and end, where that field is.</summary>
    public static string? Read(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // The field sits in the first few KB, unless an edit moved it to the end of the file.
            var start = Bytes(f, 0, 64 << 10);
            if (Find(start) is { } mark) return mark;
            int info = start.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x15, 0x49, 0xA9, 0x66]);
            if (info >= 0 && start.AsSpan(info, Math.Min(4096, start.Length - info)).IndexOf((ReadOnlySpan<byte>)[0x57, 0x41]) >= 0) return null; // it's there and says something else
            return Find(Bytes(f, 0, Look)) ?? (f.Length > Look ? Find(Bytes(f, f.Length - Look, Look)) : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        static byte[] Bytes(FileStream f, long at, int count)
        {
            f.Position = at;
            var part = new byte[count];
            int n = f.ReadAtLeast(part, count, throwOnEndOfStream: false);
            return n == count ? part : part[..n];
        }
        static string? Find(byte[] part) => Pattern().Match(Encoding.Latin1.GetString(part)) is { Success: true } m ? m.Value : null;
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
    private readonly HashSet<string> _waited = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Path, CompressPreset Preset), (Trial Trial, DateTime Day)> _trials = [];

    [GeneratedRegex("^\"OK\",.*?\"Rewrite\",\"((?:[^\"]|\"\")*)\",.*?,\"\\d+\",\"(\\d+)\",\"[^\"]*(?:\"\"[^\"]*)*\"$")] private static partial Regex Done();

    [GeneratedRegex("^\"WAITING\",.*?\"Rewrite\",\"((?:[^\"]|\"\")*)\"")] private static partial Regex Waited();
    [GeneratedRegex(@"^=+ (.+?) =+$")] private static partial Regex Header();
    [GeneratedRegex(@"^(?:Picked|Own size at) quality ([\d.]+): (?:about )?(\d+) kb/s(?:, score ([\d.]+))?")] private static partial Regex Picked();

    private static CompressHistory? _here;
    private static CompressHistory Here => _here ??= Load(Paths.DataDir);
    /// <summary>Reads the reports again the next time they're needed: Compress has written new ones.</summary>
    public static void Renew() => _here = null;

    /// <summary>
    /// "Medium, Fast p4" when Compress made this file: by the mark inside it, or (made by 1.5 or older) the day, by the
    /// reports on this PC. Null when it didn't.
    /// </summary>
    /// <param name="open">Look inside the file too. On a NAS that takes far longer than reading the few KB.</param>
    public static string? MadeHere(MediaInfo info, bool open = true)
    {
        if (!MayBe(info)) return null;
        if (open && CompressMark.Read(info.Path) is { } mark) return CompressMark.SettingsOf(mark);
        if (Here.Find(info.Size) is { } day) return day;
        // It was finished while the original was in use and put in place later, so no report knows its size. These few are asked.
        return !open && Here._waited.Contains(info.Path) && CompressMark.Read(info.Path) is { } late ? CompressMark.SettingsOf(late) : null;
    }

    /// <summary>Compress only makes H.265 in MKV.</summary>
    public static bool MayBe(MediaInfo info) => info.IsMatroska && info.Video.FirstOrDefault() is { } v && Codecs.Key(v.Codec) == "hevc";

    /// <summary>What Compress measured on this video with a preset, when the video hasn't changed since; also when it then left it alone.</summary>
    public static Trial? Measured(MediaInfo info, CompressPreset preset) => Here.Test(info, preset);

    public Trial? Test(MediaInfo info, CompressPreset preset) =>
        _trials.TryGetValue((info.Path.ToUpperInvariant(), preset), out var t) && info.ModifiedUtc < t.Day ? t.Trial : null;

    public static CompressHistory Load(string dataDir)
    {
        var h = new CompressHistory();
        var runs = Path.Join(dataDir, "runs");
        if (!Directory.Exists(runs)) return h;
        foreach (var dir in Directory.EnumerateDirectories(runs, "* Compress*").Order(StringComparer.Ordinal))
        {
            h.ReadTests(dir);
            try
            {
                using var csv = new StreamReader(new FileStream(Path.Join(dir, "summary.csv"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                while (csv.ReadLine() is { } line)
                    if (Waited().Match(line) is { Success: true } w) h._waited.Add(w.Groups[1].Value.Replace("\"\"", "\""));
                    else if (Done().Match(line) is { Success: true } m) h._sizes[long.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)] = Path.GetFileName(dir)[..10];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return h;
    }

    private void ReadTests(string dir)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (!DateTime.TryParseExact(Path.GetFileName(dir).Split(' ') is [var d, var t, ..] ? $"{d} {t}" : "", "yyyy-MM-dd HHmmss", inv, System.Globalization.DateTimeStyles.AssumeLocal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var day)) return;
        try
        {
            using var log = new StreamReader(new FileStream(Path.Join(dir, "tool-output.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            CompressPreset? preset = null;
            string? file = null;
            while (log.ReadLine() is { } line)
            {
                if (preset == null && line.StartsWith("Preset: ", StringComparison.Ordinal))
                {
                    if (!Enum.TryParse<CompressPreset>(line[8..], out var p) || p == CompressPreset.Custom) return;
                    preset = p;
                }
                else if (Header().Match(line) is { Success: true } h) file = h.Groups[1].Value.ToUpperInvariant();
                else if (preset is { } known && file != null && Picked().Match(line) is { Success: true } m)
                {
                    double score = m.Groups[3].Success ? double.Parse(m.Groups[3].Value, inv) : PresetGoal.Of(known).Score;
                    var trial = new Trial(new(double.Parse(m.Groups[1].Value, inv)), double.Parse(m.Groups[2].Value, inv), score, score);
                    if (trial.Believable) _trials[(file, known)] = (trial, day);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The day it was compressed ("2026-12-29"), or null.</summary>
    public string? Find(long size) => _sizes.GetValueOrDefault(size);
}
