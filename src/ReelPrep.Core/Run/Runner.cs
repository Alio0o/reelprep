using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Media;
using ReelPrep.Core.Subtitles;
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
    /// <summary>Changed files keep the original's created and modified dates; off, they get the current date.</summary>
    public bool KeepDates { get; set; } = true;

    public RunSettings Clone() => (RunSettings)MemberwiseClone();
}

public enum FileOutcome
{
    Replaced, Edited, Skipped, Failed, Stopped,
    /// <summary>The new file is made and checked, but the original is in use: it's kept safe and replaces it later (<see cref="Finished"/>).</summary>
    Waiting,
}

public sealed record FileResult(FileOutcome Outcome, string Message, string Output, long SizeAfter, string? KeptAt = null, string? KeptRoot = null)
{
    /// <summary>Loose subtitles kept with the originals.</summary>
    public IReadOnlyList<string> KeptSubtitles { get; init; } = [];
    /// <summary>Where the finished files of <see cref="FileOutcome.Waiting"/> are (the folder .reelprep is in).</summary>
    public string? WaitingRoot { get; init; }

    public static FileResult Waits(NotReplacedYetException ex, string root, string original, long size) =>
        new(FileOutcome.Waiting, $"The new file is finished and safe, but not in place yet. {ex.Message}", original, size) { WaitingRoot = root };
    public bool Ok => Outcome is FileOutcome.Replaced or FileOutcome.Edited;
}

/// <summary>
/// Carries out plans one file at a time, the same way for every task:
/// <list type="bullet">
/// <item>Header-only changes: the tool edits the file in place (seconds, even on a NAS), then it is read back and checked.</item>
/// <item>Rewrites: the new file is written in ReelPrep's own folder (<see cref="Workspace"/>), never beside the original,
/// checked against the plan, optionally read through end to end, then swapped in with two renames
/// (<see cref="SafeReplace"/>). Until the swap the original is untouched; a failure just deletes the new file.</item>
/// </list>
/// Each file is replaced as soon as it's checked: there's no waiting for the rest of the run.
/// </summary>
public sealed partial class Runner(TaskChain chain, ToolSet tools, string root, RunSettings settings, RunReport? report)
{
    public Runner(IMediaTask task, object options, ToolSet tools, string root, RunSettings settings, RunReport? report)
        : this(new TaskChain(task, options), tools, root, settings, report) { }

    public delegate void ProgressHandler(FilePlan plan, string stage, double percent);
    public delegate void StepHandler(FilePlan plan, int step, string name);

    public event ProgressHandler? Progress;
    /// <summary>A chain moved on to its next step (not raised for a single task).</summary>
    public event StepHandler? StepStarted;

    private readonly Workspace _workspace = Workspace.For(root);
    private bool _swapFailed;

    private FileResult Swap(FilePlan plan, string made, string final, string message)
    {
        long size = new FileInfo(made).Length;
        string? kept;
        try
        {
            kept = Finished.Replace(_workspace.Base, _workspace.Resolve(plan.Path), made, _workspace.Resolve(final), settings.KeepOriginals, DateTime.Now, settings.KeepDates);
        }
        catch (NotReplacedYetException ex)
        {
            _swapFailed = true;
            return FileResult.Waits(ex, _workspace.Base, plan.Path, plan.Size);
        }
        catch (Exception) { _swapFailed = true; throw; }
        return new FileResult(FileOutcome.Replaced, message, final, size, kept, kept == null ? null : _workspace.Base);
    }

    public async Task<FileResult> RunFileAsync(FilePlan plan, CancellationToken ct)
    {
        var rel = Paths.Relative(root, plan.Path);
        FileResult result;
        string? work = null;
        try
        {
            if (_swapFailed)
            {
                // A swap was cut short (the network dropped, say): put that file right before going on.
                foreach (var line in await Task.Run(() => SafeReplace.Recover(_workspace.Base), ct)) report?.ToolOutput(rel, line);
                _swapFailed = false;
            }
            if (!plan.ChangesSomething) result = new FileResult(FileOutcome.Skipped, plan.Why, plan.Path, plan.Size);
            else if (!File.Exists(plan.Path)) result = new FileResult(FileOutcome.Failed, "The file isn't there any more.", plan.Path, 0);
            else if (Changed(plan)) result = new FileResult(FileOutcome.Failed, "The file changed after it was analyzed. Analyze again.", plan.Path, plan.Size);
            else if (plan.IsChain)
            {
                work = WorkFiles.NewRun(_workspace.Base);
                bool merged = false;
                result = await RunChainAsync(plan, rel, work, () => merged = true, ct);
                if (result.Ok && plan.Loose.Any(c => c.Does)) result = await SubtitlesAsync(plan, result, merged);
            }
            else if (plan.Action == FileAction.InPlace) result = await EditInPlaceAsync(chain.Steps[0], plan, plan, rel, ct);
            else
            {
                work = WorkFiles.NewRun(_workspace.Base);
                result = await RewriteAsync(plan, rel, work, ct);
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
        if (work != null) WorkFiles.DeleteRun(work);
        if (result.Ok && !plan.OnlyLoose)
            foreach (var s in chain.Steps) { ProbeCache.For(s.Task.Id).Forget(plan.Path); ProbeCache.For(s.Task.Id).Forget(plan.OutputPath); }
        report?.Row(result.Outcome switch
        {
            FileOutcome.Replaced => "OK",
            FileOutcome.Edited => "EDITED",
            FileOutcome.Skipped => "SKIPPED",
            FileOutcome.Stopped => "STOPPED",
            FileOutcome.Waiting => "WAITING",
            _ => "FAILED",
        }, rel, plan, result.Output, result.SizeAfter, result.Message);
        return result;
    }

    /// <summary>The loose subtitles' own files, now that the video is as it should be.</summary>
    private async Task<FileResult> SubtitlesAsync(FilePlan plan, FileResult result, bool merged)
    {
        Progress?.Invoke(plan, "Subtitles", 100);
        // Planned to go inside, but the video turned out not to need writing: they stay where they are, for the next time.
        var changes = merged ? plan.Loose : [.. plan.Loose.Where(c => c.Action != LooseAction.Merge)];
        var done = await Task.Run(() => LooseRunner.Apply(_workspace, changes, settings.KeepOriginals, DateTime.Now));
        return result with
        {
            Outcome = plan.OnlyLoose && done is { Done: 0, Failed: > 0 } ? FileOutcome.Failed : result.Outcome,
            Message = $"{result.Message} {done.Message}".Trim(), KeptRoot = result.KeptRoot ?? (done.Kept.Count > 0 ? _workspace.Base : null), KeptSubtitles = done.Kept,
        };
    }

    private static bool Changed(FilePlan plan)
    {
        if (plan.Info == null) return false;
        var fi = new FileInfo(plan.Path);
        return fi.Length != plan.Info.Size || (plan.Info.ModifiedUtc != default && fi.LastWriteTimeUtc != plan.Info.ModifiedUtc);
    }

    // ---------- header-only edits ----------

    /// <summary>Edits <paramref name="plan"/>.Path in place. <paramref name="row"/> is the plan the progress belongs to.</summary>
    private async Task<FileResult> EditInPlaceAsync(ChainStep step, FilePlan plan, FilePlan row, string rel, CancellationToken ct)
    {
        Progress?.Invoke(row, "Editing the header", 10);
        var fi = new FileInfo(plan.Path);
        var modified = fi.LastWriteTimeUtc;
        bool readOnly = Paths.ClearReadOnly(plan.Path);
        try
        {
            foreach (var tool in step.Task.Steps(plan, step.Options, plan.Path))
            {
                // An edit takes a moment and can't be undone half-way; it isn't cancelled once started.
                var r = await RunToolAsync(row, plan, rel, tool, "Editing the header", CancellationToken.None);
                if (r.ExitCode >= 2) return new FileResult(FileOutcome.Failed, ToolError(tool.Tool, r), plan.Path, plan.Size);
            }
        }
        finally
        {
            if (settings.KeepDates) TrySetModified(plan.Path, modified);
            if (readOnly) Paths.SetReadOnly(plan.Path);
        }
        Progress?.Invoke(row, "Checking", 70);
        var after = await step.Task.ProbeAsync(tools, plan.Path, ct);
        var check = step.Task.Verify(plan, after);
        Progress?.Invoke(row, check.Ok ? "Done" : "Check failed", 100);
        return check.Ok
            ? new FileResult(FileOutcome.Edited, "Edited in place. " + check.Message, plan.Path, new FileInfo(plan.Path).Length)
            : new FileResult(FileOutcome.Failed, "Edited, but the check found a problem: " + check.Message, plan.Path, new FileInfo(plan.Path).Length);
    }

    // ---------- new file, check, swap ----------

    private async Task<FileResult> RewriteAsync(FilePlan plan, string rel, string work, CancellationToken ct)
    {
        var final = plan.OutputPath;
        if (CheckRoom(plan, final) is { } problem) return problem;
        var temp = WorkFiles.Partial(work, final);

        var (fail, check) = await WriteAsync(chain.Steps[0], plan, plan, rel, temp, ct);
        if (fail != null) return fail;

        var (readFail, extra) = await ReadThroughIfWantedAsync(plan.Tracks.Any(t => t.Action == TrackAction.Convert), plan, rel, temp, check!.Duration, ct);
        if (readFail != null) return readFail;

        Progress?.Invoke(plan, "Replacing", 100);
        var result = Swap(plan, temp, final, check.Message + extra);
        Progress?.Invoke(plan, "Done", 100);
        return result;
    }

    private FileResult? CheckRoom(FilePlan plan, string final)
    {
        if (!final.Equals(plan.Path, StringComparison.OrdinalIgnoreCase) && File.Exists(final))
            return new FileResult(FileOutcome.Failed, $"{Path.GetFileName(final)} is already there; this file was left as it is.", plan.Path, plan.Size);
        long need = Math.Max(plan.EstimatedSize, plan.Size) + Math.Max(plan.Size / 50, 64L << 20);
        if (Paths.FreeBytes(_workspace.Base) is { } free && free < need)
            return new FileResult(FileOutcome.Failed, $"Not enough free space: about {Size(need)} is needed, {Size(free)} is free.", plan.Path, plan.Size);
        return null;
    }

    private sealed record Checked(string Message, double Duration);

    /// <summary>Runs a step's tools from <paramref name="plan"/>.Path into <paramref name="target"/>, then checks the result.</summary>
    private async Task<(FileResult? Fail, Checked? Ok)> WriteAsync(ChainStep step, FilePlan plan, FilePlan row, string rel, string target, CancellationToken ct,
        IReadOnlyList<LooseChange>? merge = null)
    {
        DeleteQuietly(target);
        merge ??= [];
        int kept = plan.Info!.Subtitles.Count(s => !plan.Tracks.Any(c => c.Track.Id == s.Id && c.Action == TrackAction.Drop));
        var toolSteps = LooseRunner.AddTo(step.Task.Steps(plan, step.Options, target), plan.Path, target, merge, kept);
        try
        {
            foreach (var tool in toolSteps)
            {
                if (tool.Optional && !tools.Has(tool.Tool)) continue;
                var r = await RunToolAsync(row, plan, rel, tool, "Writing", ct);
                // MKVToolNix's exit code 1 means "done, with warnings".
                bool ok = tool.Tool is ToolId.Mkvmerge or ToolId.Mkvpropedit ? r.ExitCode is 0 or 1 : r.ExitCode == 0;
                if (!ok && tool.Fallback is { } fb && tool.FallbackOn is { } on && on.Any(e => r.Errors.Contains(e, StringComparison.OrdinalIgnoreCase)))
                {
                    // The NVIDIA encoder couldn't be used: the CPU's does the same job, slower.
                    report?.Command(rel, "(The NVIDIA encoder couldn't be used; encoding with the CPU instead.)");
                    DeleteQuietly(target);
                    r = await RunToolAsync(row, plan, rel, fb, "Writing (CPU)", ct);
                    ok = r.ExitCode == 0;
                }
                if (!ok) return (new FileResult(FileOutcome.Failed, ToolError(tool.Tool, r), row.Path, row.Size), null);
            }
        }
        finally
        {
            foreach (var f in toolSteps.SelectMany(t => t.Leftovers ?? [])) DeleteQuietly(f);
        }
        if (!File.Exists(target) || new FileInfo(target).Length == 0)
            return (new FileResult(FileOutcome.Failed, "The tool finished but wrote nothing.", row.Path, row.Size), null);

        Progress?.Invoke(row, "Checking", 100);
        if (toolSteps.Any(t => t.Tool == ToolId.Ffmpeg) && await Layout.EnsureAsync(tools, target, ct) is { } order)
            return (new FileResult(FileOutcome.Failed, "The new file didn't pass the check, so the original was kept: " + order, row.Path, row.Size), null);
        var after = await step.Task.ProbeAsync(tools, target, ct);
        if (LooseRunner.Without(after, merge) is not { } own)
            return (new FileResult(FileOutcome.Failed, "The new file didn't pass the check, so the original was kept: the loose subtitles aren't in it as they should be.", row.Path, row.Size), null);
        var check = step.Task.Verify(plan, own);
        if (!check.Ok) return (new FileResult(FileOutcome.Failed, "The new file didn't pass the check, so the original was kept: " + check.Message, row.Path, row.Size), null);
        if (plan.Info.Video.FirstOrDefault(v => !v.AttachedPicture) is { } picture)
        {
            bool ffmpeg = toolSteps.Any(t => t.Tool == ToolId.Ffmpeg);
            var sound = plan.Info.Audio.Where(a => !plan.Tracks.Any(c => c.Track.Id == a.Id && c.Action == TrackAction.Drop)).Select(a => a.Id).ToList();
            bool newPicture = plan.Tracks.Any(c => c.Track.Id == picture.Id && c.Action == TrackAction.Convert);
            if (ffmpeg && await Faithful.CompareAsync(tools, plan.Path, picture.Id, sound, target, ct, newPicture, newPicture && Faithful.Countable(picture)) is { } different)
                return (new FileResult(FileOutcome.Failed, "The new file isn't like the original, so the original was kept: " + different, row.Path, row.Size), null);
        }
        // A video Compress made stays recognisable, whatever is done to it afterwards.
        if (CompressMark.Read(plan.Path) is { } mark) await CompressMark.WriteAsync(tools, target, mark, ct);
        return (null, new Checked(check.Message, after.DurationSeconds));
    }

    private async Task<(FileResult? Fail, string Extra)> ReadThroughIfWantedAsync(bool decodeAudio, FilePlan row, string rel, string file, double duration, CancellationToken ct)
    {
        bool readThrough = settings.ReadThrough == ReadThroughMode.Always || (settings.ReadThrough == ReadThroughMode.LocalOnly && !Paths.IsNetwork(root));
        if (!readThrough) return (null, "");
        if (!tools.Has(ToolId.Ffmpeg)) return (null, " (Full read-through skipped: ffmpeg isn't installed.)");
        var problem = await ReadThroughAsync(decodeAudio, row, rel, file, duration, ct);
        return problem != null
            ? (new FileResult(FileOutcome.Failed, "Reading the new file through found a problem, so the original was kept: " + problem, row.Path, row.Size), "")
            : (null, " Read through end to end without errors.");
    }

    // ---------- a chain of tasks ----------

    /// <summary>
    /// Runs every step on its own copy in .reelprep\working: the original isn't touched until the last step's result has
    /// passed its check, then it's replaced in one go (and kept, if that's the choice). Later steps are planned again on
    /// the real result of the step before. When nothing in the chain rewrites the file, the steps edit it in place.
    /// </summary>
    private async Task<FileResult> RunChainAsync(FilePlan plan, string rel, string work, Action merged, CancellationToken ct)
    {
        bool anyRewrite = plan.Stages.Any(s => s.Action == FileAction.Rewrite);
        if (anyRewrite && CheckRoom(plan, plan.OutputPath) is { } problem) return problem;

        string current = plan.Path;
        bool copied = false;               // current is a work file, not the original
        bool editedOriginal = false;
        var messages = new List<string>();
        bool decodeAudio = false;
        double duration = plan.Info?.DurationSeconds ?? 0;

        List<LooseChange> merge = [.. plan.Loose.Where(c => c.Action == LooseAction.Merge)];
        if (merge.Any(c => new FileInfo(c.Subtitle.Path) is not { Exists: true } f || f.Length != c.Subtitle.Name.File.Size))
            return new FileResult(FileOutcome.Failed, "A loose subtitle changed after it was analyzed. Analyze again.", plan.Path, plan.Size);
        // They go in with the last step that writes the file, so the file isn't written once more for them.
        int mergeAt = plan.Stages.ToList().FindLastIndex(s => s.Action == FileAction.Rewrite);
        if (merge.Count > 0 && mergeAt < 0)
        {
            if (CheckRoom(plan, plan.OutputPath) is { } full) return full;
            var copy = new FilePlan { Path = plan.Path, TaskId = chain.First.Id, Info = plan.StageSources[0], Action = FileAction.Rewrite, Why = "", OutputPath = plan.Path, Size = plan.Size, EstimatedSize = plan.Size };
            var target = WorkFiles.For(work, chain.Steps.Count, Path.GetFileName(plan.Path));
            var (fail, check) = await WriteAsync(chain.Steps[0], copy, plan, rel, target, ct, merge);
            if (fail != null) return fail;
            current = target;
            copied = true;
            duration = check!.Duration;
            merged();
        }

        for (int i = 0; i < chain.Steps.Count; i++)
        {
            var step = chain.Steps[i];
            var predicted = plan.Stages[i];
            var name = step.Task.Name;
            FilePlan p;
            if (i == 0 && !copied) p = predicted;
            else if (!step.Task.Handles(Path.GetExtension(current))) p = predicted;
            else
            {
                // What the earlier steps really left: plan this step on it, with the user's choices carried over.
                StepStarted?.Invoke(plan, i, chain.StepName(i));
                Progress?.Invoke(plan, "Reading the result", 0);
                var real = await step.Task.ProbeAsync(tools, current, ct);
                p = step.Task.Plan(real, step.Options, TaskChain.MapOverrides(predicted, real, TaskChain.ChoicesOf(predicted)));
                if (TaskChain.Difference(predicted, p) is { } diff) messages.Add($"{name}: {diff}.");
            }
            if (!p.ChangesSomething) continue;
            StepStarted?.Invoke(plan, i, chain.StepName(i));
            if (p.Tracks.Any(t => t.Action == TrackAction.Convert)) decodeAudio = true;

            bool laterRewrite = plan.Stages.Skip(i + 1).Any(s => s.Action == FileAction.Rewrite);
            if (p.Action == FileAction.InPlace)
            {
                if (!copied && laterRewrite)
                {
                    // A later step rewrites: edit a copy, so the original stays as it was until the end.
                    var copy = WorkFiles.For(work, i, Path.GetFileName(current));
                    Progress?.Invoke(plan, "Copying", 0);
                    await Task.Run(() => File.Copy(current, copy), ct);
                    var copyInfo = await step.Task.ProbeAsync(tools, copy, ct);
                    p = step.Task.Plan(copyInfo, step.Options, TaskChain.MapOverrides(p, copyInfo, TaskChain.ChoicesOf(p)));
                    current = copy;
                    copied = true;
                    if (!p.ChangesSomething) continue;
                }
                var r = await EditInPlaceAsync(step, p, plan, rel, ct);
                if (!r.Ok) return Partial(plan, r, i, editedOriginal);
                if (!copied) editedOriginal = true;
                messages.Add($"{name}: {r.Message}");
            }
            else
            {
                var target = WorkFiles.For(work, i, Path.GetFileName(p.OutputPath));
                var (fail, check) = await WriteAsync(step, p, plan, rel, target, ct, i == mergeAt ? merge : null);
                if (fail != null) return Partial(plan, fail, i, editedOriginal);
                if (i == mergeAt && merge.Count > 0) merged();
                if (copied) DeleteQuietly(current);
                current = target;
                copied = true;
                duration = check!.Duration;
                messages.Add($"{name}: {check.Message}");
            }
        }

        if (!copied)
        {
            // Every step edited the file in place.
            return new FileResult(FileOutcome.Edited, string.Join(" ", messages), plan.Path, new FileInfo(plan.Path).Length);
        }

        var (readFail, extra) = await ReadThroughIfWantedAsync(decodeAudio, plan, rel, current, duration, ct);
        if (readFail != null) return readFail;

        var final = Path.Join(Path.GetDirectoryName(plan.Path), Path.GetFileName(current));
        if (!final.Equals(plan.Path, StringComparison.OrdinalIgnoreCase) && File.Exists(final))
            return new FileResult(FileOutcome.Failed, $"{Path.GetFileName(final)} is already there; this file was left as it is.", plan.Path, plan.Size);
        Progress?.Invoke(plan, "Replacing", 100);
        var result = Swap(plan, current, final, string.Join(" ", messages) + extra);
        Progress?.Invoke(plan, "Done", 100);
        return result;
    }

    private FileResult Partial(FilePlan plan, FileResult r, int step, bool editedOriginal)
    {
        var name = chain.Steps[step].Task.Name;
        var where = editedOriginal
            ? " The header edits of the earlier steps are already in the file."
            : step > 0 ? " Nothing was changed: the earlier steps' work is thrown away and the original stays as it was." : "";
        return r with { Message = $"{name}: {r.Message}{where}", Output = plan.Path };
    }

    /// <summary>Reads every packet of the new file (and decodes converted audio). Returns null when it's clean.</summary>
    private async Task<string?> ReadThroughAsync(bool decodeAudio, FilePlan row, string rel, string file, double duration, CancellationToken ct)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-v", "error", "-i", file, "-map", "0:v?", "-map", "0:a?", "-c", "copy" };
        if (decodeAudio) args.AddRange(["-c:a", "pcm_s16le"]);
        args.AddRange(["-progress", "pipe:1", "-nostats", "-f", "null", "-"]);
        var step = new ToolStep(ToolId.Ffmpeg, args, ProgressKind.Ffmpeg);
        var r = await RunToolAsync(row, row, rel, step, "Reading through", ct, duration);
        if (r.ExitCode != 0) return ToolError(ToolId.Ffmpeg, r);
        var errors = r.Errors.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        return errors.Count == 0 ? null : string.Join("; ", errors.Take(3));
    }

    /// <summary>Runs one tool for <paramref name="plan"/>; progress is reported against <paramref name="row"/> (the file in the list).</summary>
    private async Task<ProcessResult> RunToolAsync(FilePlan row, FilePlan plan, string rel, ToolStep step, string stage, CancellationToken ct, double? duration = null)
    {
        var exe = tools.PathOf(step.Tool);
        report?.Command(rel, ProcessRunner.Show(exe, step.Args));
        double length = duration ?? plan.Info?.DurationSeconds ?? 0;
        Progress?.Invoke(row, stage, 0);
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
            if (pct != null) Progress?.Invoke(row, stage, pct.Value);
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
    public static string Describe(IMediaTask task, object options, RunSettings s) => Describe(new TaskChain(task, options), s);

    public static string Describe(TaskChain chain, RunSettings s)
    {
        var sb = new StringBuilder();
        sb.Append(chain.IsSingle ? "Task: " : "Tasks, in this order: ").AppendLine(chain.Name);
        foreach (var (_, options) in chain.Steps) Options(sb, options);
        Settings(sb, s);
        return sb.ToString();
    }

    private static void Options(StringBuilder sb, object options)
    {
        if (options is PlexCheckOptions p) sb.Append(p.ConvertVideo ? $"Plex Direct Play: video Plex can't play is converted to {VideoEncode.FormatName(p.VideoFormat)} (NVENC); check: video, audio" : "Plex Direct Play check: video, audio").Append(p.FlagImageSubtitles ? ", image subtitles" : "").AppendLine(p.FlagStyledSubtitles ? ", styled subtitles" : "");
        if (options is PlexCheckOptions { LooseSubtitles: not LooseSubtitles.Leave } l) sb.Append("Loose subtitles: ").AppendLine($"{(l.LooseSubtitles == LooseSubtitles.Merge ? "always put inside the video" : "put inside when the video is written anyway, otherwise moved beside it")}; {Language.Labels(l.LooseLanguages)} kept, the rest removed");
        if (options is AudioOptions a) sb.Append("Mode: ").AppendLine(a.ModeName).Append("Copy tracks already in the target format: ").AppendLine(a.SkipCompatible ? "yes" : "no");
        if (options is CleanerOptions c) sb.Append("Keep audio in: ").AppendLine(Language.Labels(c.AudioLanguages)).Append("Keep subtitles in: ").AppendLine(Language.Labels(c.SubtitleLanguages)).Append("Keep original-language audio too: ").AppendLine(c.KeepOriginalAudio ? "yes" : "no")
            .Append("Cleaning: ").AppendLine(string.Join(", ", new[] { (c.RemoveOtherAudio, "remove other audio"), (c.RemoveOtherSubtitles, "remove other subtitles"), (c.TidyTrackNames, "track names"), (c.SetTitle, "title"), (c.RemoveTags, "tags") }.Select(x => x.Item2 + (x.Item1 ? "" : " (off)"))));
    }

    private static void Settings(StringBuilder sb, RunSettings s)
    {
        sb.Append("Originals: ").AppendLine(s.KeepOriginals ? "kept in .reelprep\\originals until deleted" : "deleted once the new file is checked and in place");
        sb.Append("Full read-through: ").AppendLine(s.ReadThrough switch { ReadThroughMode.Always => "always", ReadThroughMode.LocalOnly => "local drives only", _ => "off" });
    }
}
