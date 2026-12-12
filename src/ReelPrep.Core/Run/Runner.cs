using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ReelPrep.Core.Media;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Run;

public enum ReadThroughMode { Off, LocalOnly, Always }

public sealed class RunSettings
{
    /// <summary>Keep each replaced original in the kept-originals folder (deleted in one go later) instead of deleting it.</summary>
    public bool KeepOriginals { get; set; } = true;
    /// <summary>After the structure check, read the whole new file once more to be sure every part of it is readable.</summary>
    public ReadThroughMode ReadThrough { get; set; } = ReadThroughMode.LocalOnly;
    /// <summary>Give the new file the original's modified date, so Plex's "Recently added" order doesn't change.</summary>
    public bool KeepDates { get; set; } = true;

    public RunSettings Clone() => (RunSettings)MemberwiseClone();
}

public enum FileOutcome { Replaced, Edited, Skipped, Failed, Stopped }

public sealed record FileResult(FileOutcome Outcome, string Message, string Output, long SizeAfter, string? KeptAt = null)
{
    public bool Ok => Outcome is FileOutcome.Replaced or FileOutcome.Edited;
}

/// <summary>
/// Carries out plans one file at a time, the same way for every task:
/// <list type="bullet">
/// <item>Header-only changes: the tool edits the file in place (seconds, even on a NAS), then it is read back and checked.</item>
/// <item>Rewrites: a hidden ".name.reelprep-partial" is written next to the original (no video extension, so Plex
/// ignores it), checked against the plan, optionally read through end to end, then swapped in with two renames
/// (<see cref="SafeReplace"/>). Until the swap the original is untouched; a failure just deletes the partial.</item>
/// </list>
/// Each file is replaced as soon as it's checked: there's no waiting for the rest of the run.
/// </summary>
public sealed partial class Runner(IMediaTask task, object options, ToolSet tools, string root, RunSettings settings, RunReport? report)
{
    public delegate void ProgressHandler(FilePlan plan, string stage, double percent);

    public event ProgressHandler? Progress;

    public async Task<FileResult> RunFileAsync(FilePlan plan, CancellationToken ct)
    {
        var rel = Paths.Relative(root, plan.Path);
        FileResult result;
        string? temp = null;
        try
        {
            if (!plan.ChangesSomething) result = new FileResult(FileOutcome.Skipped, plan.Why, plan.Path, plan.Size);
            else if (!File.Exists(plan.Path)) result = new FileResult(FileOutcome.Failed, "The file isn't there any more.", plan.Path, 0);
            else if (Changed(plan)) result = new FileResult(FileOutcome.Failed, "The file changed after it was analyzed. Analyze again.", plan.Path, plan.Size);
            else if (plan.Action == FileAction.InPlace) result = await EditInPlaceAsync(plan, rel, ct);
            else
            {
                temp = SafeReplace.TempPath(plan.OutputPath);
                result = await RewriteAsync(plan, rel, temp, ct);
            }
        }
        catch (OperationCanceledException)
        {
            result = new FileResult(FileOutcome.Stopped, "Stopped. The original wasn't touched.", plan.Path, plan.Size);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ToolMissingException or ProbeException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            result = new FileResult(FileOutcome.Failed, ex.Message, plan.Path, plan.Size);
        }
        if (temp != null && result.Outcome != FileOutcome.Replaced) DeleteQuietly(temp);
        if (result.Ok) ProbeCache.For(task.Id).Forget(plan.Path);
        report?.Row(result.Outcome switch
        {
            FileOutcome.Replaced => "OK",
            FileOutcome.Edited => "EDITED",
            FileOutcome.Skipped => "SKIPPED",
            FileOutcome.Stopped => "STOPPED",
            _ => "FAILED",
        }, rel, plan, result.Output, result.SizeAfter, result.Message);
        return result;
    }

    private static bool Changed(FilePlan plan)
    {
        if (plan.Info == null) return false;
        var fi = new FileInfo(plan.Path);
        return fi.Length != plan.Info.Size || (plan.Info.ModifiedUtc != default && fi.LastWriteTimeUtc != plan.Info.ModifiedUtc);
    }

    // ---------- header-only edits ----------

    private async Task<FileResult> EditInPlaceAsync(FilePlan plan, string rel, CancellationToken ct)
    {
        Progress?.Invoke(plan, "Editing the header", 10);
        var fi = new FileInfo(plan.Path);
        var modified = fi.LastWriteTimeUtc;
        bool readOnly = Paths.ClearReadOnly(plan.Path);
        try
        {
            foreach (var step in task.Steps(plan, options, plan.Path))
            {
                // An edit takes a moment and can't be undone half-way; it isn't cancelled once started.
                var r = await RunToolAsync(plan, rel, step, "Editing the header", CancellationToken.None);
                if (r.ExitCode >= 2) return new FileResult(FileOutcome.Failed, ToolError(step.Tool, r), plan.Path, plan.Size);
            }
        }
        finally
        {
            if (settings.KeepDates) TrySetModified(plan.Path, modified);
            if (readOnly) Paths.SetReadOnly(plan.Path);
        }
        Progress?.Invoke(plan, "Checking", 70);
        var after = await task.ProbeAsync(tools, plan.Path, ct);
        var check = task.Verify(plan, after);
        Progress?.Invoke(plan, check.Ok ? "Done" : "Check failed", 100);
        return check.Ok
            ? new FileResult(FileOutcome.Edited, "Edited in place. " + check.Message, plan.Path, new FileInfo(plan.Path).Length)
            : new FileResult(FileOutcome.Failed, "Edited, but the check found a problem: " + check.Message, plan.Path, new FileInfo(plan.Path).Length);
    }

    // ---------- new file, check, swap ----------

    private async Task<FileResult> RewriteAsync(FilePlan plan, string rel, string temp, CancellationToken ct)
    {
        var final = plan.OutputPath;
        if (!final.Equals(plan.Path, StringComparison.OrdinalIgnoreCase) && File.Exists(final))
            return new FileResult(FileOutcome.Failed, $"{Path.GetFileName(final)} is already there; this file was left as it is.", plan.Path, plan.Size);

        long need = Math.Max(plan.EstimatedSize, plan.Size) + Math.Max(plan.Size / 50, 64L << 20);
        if (Paths.FreeBytes(Path.GetDirectoryName(final)!) is { } free && free < need)
            return new FileResult(FileOutcome.Failed, $"Not enough free space: about {Size(need)} is needed next to the file, {Size(free)} is free.", plan.Path, plan.Size);

        DeleteQuietly(temp);
        foreach (var step in task.Steps(plan, options, temp))
        {
            if (step.Optional && !tools.Has(step.Tool)) continue;
            var r = await RunToolAsync(plan, rel, step, "Writing", ct);
            // MKVToolNix's exit code 1 means "done, with warnings".
            bool ok = step.Tool is ToolId.Mkvmerge or ToolId.Mkvpropedit ? r.ExitCode is 0 or 1 : r.ExitCode == 0;
            if (!ok) return new FileResult(FileOutcome.Failed, ToolError(step.Tool, r), plan.Path, plan.Size);
        }
        if (!File.Exists(temp) || new FileInfo(temp).Length == 0)
            return new FileResult(FileOutcome.Failed, "The tool finished but wrote nothing.", plan.Path, plan.Size);
        try { File.SetAttributes(temp, File.GetAttributes(temp) | FileAttributes.Hidden); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        Progress?.Invoke(plan, "Checking", 100);
        var after = await task.ProbeAsync(tools, temp, ct);
        var check = task.Verify(plan, after);
        if (!check.Ok) return new FileResult(FileOutcome.Failed, "The new file didn't pass the check, so the original was kept: " + check.Message, plan.Path, plan.Size);

        bool readThrough = settings.ReadThrough == ReadThroughMode.Always || (settings.ReadThrough == ReadThroughMode.LocalOnly && !Paths.IsNetwork(root));
        string extra = "";
        if (readThrough)
        {
            if (!tools.Has(ToolId.Ffmpeg)) extra = " (Full read-through skipped: ffmpeg isn't installed.)";
            else
            {
                var problem = await ReadThroughAsync(plan, rel, temp, after.DurationSeconds, ct);
                if (problem != null) return new FileResult(FileOutcome.Failed, "Reading the new file through found a problem, so the original was kept: " + problem, plan.Path, plan.Size);
                extra = " Read through end to end without errors.";
            }
        }

        Progress?.Invoke(plan, "Replacing", 100);
        long sizeAfter = new FileInfo(temp).Length;
        var kept = SafeReplace.Swap(root, plan.Path, temp, final, settings.KeepOriginals, DateTime.Now, settings.KeepDates);
        Progress?.Invoke(plan, "Done", 100);
        return new FileResult(FileOutcome.Replaced, check.Message + extra, final, sizeAfter, kept);
    }

    /// <summary>Reads every packet of the new file (and decodes converted audio). Returns null when it's clean.</summary>
    private async Task<string?> ReadThroughAsync(FilePlan plan, string rel, string file, double duration, CancellationToken ct)
    {
        bool decodeAudio = plan.Tracks.Any(t => t.Action == TrackAction.Convert);
        var args = new List<string> { "-hide_banner", "-nostdin", "-v", "error", "-i", file, "-map", "0:v?", "-map", "0:a?", "-c", "copy" };
        if (decodeAudio) args.AddRange(["-c:a", "pcm_s16le"]);
        args.AddRange(["-progress", "pipe:1", "-nostats", "-f", "null", "-"]);
        var step = new ToolStep(ToolId.Ffmpeg, args, ProgressKind.Ffmpeg);
        var r = await RunToolAsync(plan, rel, step, "Reading through", ct, duration);
        if (r.ExitCode != 0) return ToolError(ToolId.Ffmpeg, r);
        var errors = r.Errors.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        return errors.Count == 0 ? null : string.Join("; ", errors.Take(3));
    }

    private async Task<ProcessResult> RunToolAsync(FilePlan plan, string rel, ToolStep step, string stage, CancellationToken ct, double? duration = null)
    {
        var exe = tools.PathOf(step.Tool);
        report?.Command(rel, ProcessRunner.Show(exe, step.Args));
        double length = duration ?? plan.Info?.DurationSeconds ?? 0;
        Progress?.Invoke(plan, stage, 0);
        // Writing a file: its expected size is the fallback measure. A read-through writes nothing.
        var ffmpeg = new FfmpegProgressReader(length, duration == null ? plan.EstimatedSize : 0);
        var r = await ProcessRunner.RunAsync(exe, step.Args, line =>
        {
            var pct = step.Progress switch
            {
                ProgressKind.Mkvmerge => MkvmergeProgress(line),
                ProgressKind.Ffmpeg => ffmpeg.Read(line),
                _ => null,
            };
            if (pct != null) Progress?.Invoke(plan, stage, pct.Value);
        }, ct: ct, workingDir: Path.GetDirectoryName(plan.Path));
        // ffmpeg's -progress lines are noise in the log.
        var output = step.Progress == ProgressKind.Ffmpeg ? FilterProgress(r.Output) : r.Output;
        report?.ToolOutput(rel, (output + Environment.NewLine + r.Errors).Trim());
        return r;
    }

    internal static double? MkvmergeProgress(string line)
    {
        var m = MkvProgress().Match(line);
        return m.Success ? double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    /// <summary>
    /// Follows ffmpeg's -progress lines. The position (out_time_us) is the measure when ffmpeg knows it; with
    /// subtitle tracks and fonts in the file it often says "N/A" for the whole run, so the bytes written so far
    /// (total_size) against the size expected are used instead.
    /// </summary>
    internal sealed class FfmpegProgressReader(double duration, long expectedBytes)
    {
        private bool _timeKnown;

        public double? Read(string line)
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal))
            {
                if (duration <= 0 || !long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) || us <= 0) return null;
                _timeKnown = true;
                return Math.Clamp(us / 1e6 / duration * 100, 0, 100);
            }
            if (!_timeKnown && expectedBytes > 0 && line.StartsWith("total_size=", StringComparison.Ordinal)
                && long.TryParse(line.AsSpan(11), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) && bytes > 0)
                return Math.Clamp(100.0 * bytes / expectedBytes, 0, 99); // the estimate can be low: 100 only when it's done
            return null;
        }
    }

    private static string FilterProgress(string output) =>
        string.Join(Environment.NewLine, output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => !l.Contains('=') || l.StartsWith("progress=end", StringComparison.Ordinal)));

    [GeneratedRegex(@"#GUI#progress\s+(\d+(?:\.\d+)?)%")]
    private static partial Regex MkvProgress();

    private static string ToolError(ToolId tool, ProcessResult r)
    {
        var lines = (r.Errors + "\n" + r.Output).Split('\n').Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.Contains("#GUI#progress") && !l.Contains('=')).ToList();
        var interesting = lines.Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)).ToList();
        var shown = (interesting.Count > 0 ? interesting : lines).TakeLast(3).Select(l => l.Replace("#GUI#error ", "").Replace("#GUI#warning ", ""));
        return $"{ToolLocator.ExeName(tool)} failed (exit code {r.ExitCode}): {string.Join(" ", shown)}".Trim();
    }

    private static void TrySetModified(string path, DateTime utc)
    {
        Paths.SetTimes(path, utc);
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            Paths.ClearReadOnly(path);
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes:N0} B",
        < 1024 * 1024 => $"{bytes / 1024.0:N0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):N1} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):N1} GB",
    };

    /// <summary>The run's settings in words, for the top of the report.</summary>
    public static string Describe(IMediaTask task, object options, RunSettings s)
    {
        var sb = new StringBuilder();
        sb.Append("Task: ").AppendLine(task.Name);
        if (options is AudioOptions a) sb.Append("Mode: ").AppendLine(a.ModeName).Append("Copy tracks already in the target format: ").AppendLine(a.SkipCompatible ? "yes" : "no");
        if (options is CleanerOptions c) sb.Append("Keep language: ").AppendLine(Language.Label(c.Language)).Append("Keep original-language audio too: ").AppendLine(c.KeepOriginalAudio ? "yes" : "no");
        sb.Append("Originals: ").AppendLine(s.KeepOriginals ? "kept in .reelprep\\originals until deleted" : "deleted once the new file is checked and in place");
        sb.Append("Full read-through: ").AppendLine(s.ReadThrough switch { ReadThroughMode.Always => "always", ReadThroughMode.LocalOnly => "local drives only", _ => "off" });
        return sb.ToString();
    }
}
