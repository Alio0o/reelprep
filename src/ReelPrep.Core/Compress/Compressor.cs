using System.Globalization;
using System.Text.Json;
using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Subtitles;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Compress;

/// <summary>A clip made to look at: the original and the compressed version, to play, and pairs of still frames to compare.</summary>
public sealed record Preview(string OriginalClip, string CompressedClip, IReadOnlyList<(string Original, string Compressed)> Frames, Trial Trial);

/// <summary>
/// Makes a big video small for Plex: H.265 10-bit at up to 1080p, AAC sound. Finds the setting by encoding short samples
/// and measuring them against the original (VMAF), then encodes the whole file in ReelPrep's own folder, checks it, and swaps
/// it in the same safe way as every other ReelPrep task.
/// </summary>
public sealed class Compressor(ToolSet tools, EncoderInfo encoder, RunReport? report = null)
{
    public delegate void ProgressHandler(string stage, double percent);

    public static string WorkDir => Path.Join(Paths.DataDir, "compress");

    private string Ffmpeg => tools.PathOf(ToolId.Ffmpeg);

    public Task<MediaInfo> ProbeAsync(string path, CancellationToken ct) => FfprobeProbe.ProbeAsync(tools.PathOf(ToolId.Ffprobe), path, ct);

    /// <summary>Deletes clips and samples left by earlier runs.</summary>
    public static void CleanUp()
    {
        try { if (Directory.Exists(WorkDir)) Directory.Delete(WorkDir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string NewWorkDir() => Directory.CreateDirectory(Path.Join(WorkDir, Guid.NewGuid().ToString("N")[..8])).FullName;

    private static void DeleteDir(string dir)
    {
        try { Directory.Delete(dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The setting without a test: the preset's usual one, or the typed bitrate.</summary>
    public static EncodeSetting Untested(CompressOptions o) =>
        o.Preset == CompressPreset.Custom ? new(0, o.CustomKbps) : new(PresetGoal.Of(o.Preset).StartQuality);

    // ---------- what the file really is ----------

    /// <summary>What <see cref="MeasureAsync"/> counted last.</summary>
    public Measured? LastMeasured { get; private set; }

    private (string Path, long Size, DateTime Changed, Faithful.Times Times)? _read;

    /// <summary>
    /// Reads the whole original once and plans with what is really in it: its length and bitrate are counted, not taken from
    /// labels that whatever made the file may have got wrong. The check at the end uses the same reading.
    /// </summary>
    public async Task<CompressPlan> MeasureAsync(CompressPlan plan, CompressOptions o, CancellationToken ct)
    {
        var times = await TimesAsync(plan.Info, ct);
        LastMeasured = null;
        if (Faithful.Measure(times, plan.Video.Id) is not { } real) return plan;
        double seconds = Math.Max(real.Seconds, times.Audio.Select(a => times.Of(a, times.Origin)).Where(t => t.Count > 1).Select(t => t[^1]).DefaultIfEmpty(0).Max());
        report?.ToolOutput(plan.Info.Path, string.Create(CultureInfo.InvariantCulture,
            $"Counted: {real.Pictures} pictures, {real.Rate:0.###} a second, {seconds:0.0} s, {real.Kbps:0} kb/s (the file says {plan.Duration:0.0} s, {plan.SourceVideoKbps:0} kb/s)"));
        LastMeasured = real;
        var info = plan.Info with
        {
            DurationSeconds = seconds,
            Tracks = [.. plan.Info.Tracks.Select(t => times.Bytes.TryGetValue(t.Id, out var b) && b > 0 && !t.AttachedPicture && t.Type is (TrackType.Video or TrackType.Audio)
                ? t with { Bytes = b, BitRate = (long)(b * 8 / (t.Id == plan.Video.Id ? real.Seconds : seconds)), DurationSeconds = t.Id == plan.Video.Id ? real.Seconds : t.DurationSeconds } : t)],
        };
        return CompressPlan.Make(info, o);
    }

    private async Task<Faithful.Times> TimesAsync(MediaInfo info, CancellationToken ct)
    {
        if (_read is { } r && r.Path == info.Path && r.Size == info.Size && r.Changed == info.ModifiedUtc) return r.Times;
        var times = await Faithful.ReadAsync(tools.PathOf(ToolId.Ffprobe), info.Path, ct);
        _read = (info.Path, info.Size, info.ModifiedUtc, times);
        return times;
    }

    // ---------- finding the setting ----------

    /// <summary>What the preset aims for in this video, with every limit on the bitrate. The search accepts a few percent over, so a limit
    /// that was picked by hand counts a little lower.</summary>
    internal static PresetGoal Goal(CompressPlan plan, CompressOptions o)
    {
        var goal = PresetGoal.Of(o.Preset);
        double cap = Math.Min(goal.CapKbps * plan.SizeShare, plan.SourceVideoKbps > 0 ? plan.SourceVideoKbps * 0.9 : double.MaxValue);
        if (o.MaxKbps > 0) cap = Math.Min(cap, o.MaxKbps * 0.97);
        return goal with { CapKbps = (int)cap };
    }

    /// <param name="startAt">The quality setting that fitted a similar video: starting there usually takes one trial instead of three.</param>
    public async Task<(Trial Best, List<Trial> All)> TestAsync(CompressPlan plan, CompressOptions o, ProgressHandler? progress, CancellationToken ct, double? startAt = null)
    {
        var dir = NewWorkDir();
        try
        {
            progress?.Invoke("Taking samples", 3);
            var pieces = CompressArgs.Pieces(plan.Duration);
            var reference = await ReferenceAsync(plan, pieces, dir, ct);
            var trials = new List<Trial>();
            if (o.Preset == CompressPreset.Custom)
            {
                progress?.Invoke("Testing the bitrate", 40);
                trials.Add(await TryAsync(plan, new(0, o.CustomKbps), o, dir, reference, ct));
                return (trials[0], trials);
            }
            var goal = Goal(plan, o);
            if (startAt is { } s) goal = goal with { StartQuality = Math.Clamp(s, QualitySearch.Lowest, QualitySearch.Highest) };
            while (QualitySearch.Next(goal, trials) is { } q)
            {
                progress?.Invoke($"Testing sample {trials.Count + 1}", 20 + trials.Count * 20);
                trials.Add(await TryAsync(plan, new(q), o, dir, reference, ct));
                // No sensible setting looks this bad: the pictures compared aren't the same ones. Going on would only add bitrate up to the limit.
                if (!trials[^1].Believable)
                    throw new InvalidOperationException($"The quality test gave an impossible score ({trials[^1].Score:0}/100), so it can't be trusted and this video was left as it is.");
            }
            var best = QualitySearch.Best(goal, trials);
            report?.ToolOutput(plan.Info.Path, string.Create(CultureInfo.InvariantCulture, $"Picked {best.Setting}: about {best.VideoKbps:0} kb/s, score {best.Score:0.0}"));
            return (best, trials);
        }
        finally { DeleteDir(dir); }
    }

    /// <summary>
    /// What this video's own size comes to with a setting found on another one of its season. The same quality takes a
    /// different bitrate in every episode, so the other's bitrate says little. Quick: samples are encoded but not scored.
    /// </summary>
    public async Task<Trial> SizeAsync(CompressPlan plan, Trial other, CompressOptions o, ProgressHandler? progress, CancellationToken ct)
    {
        if (other.Setting.Kbps != null) return other;
        var dir = NewWorkDir();
        try
        {
            progress?.Invoke("Checking its size", 20);
            var file = Path.Join(dir, "size.mkv");
            var own = other;
            for (int round = 1; ; round++)
            {
                await RunAsync(CompressArgs.Samples(plan, encoder, CompressArgs.Pieces(plan.Duration), own.Setting, encoder.UsesCard(o.Encoder), o.Speed, file), plan, "check the size", dir, ct);
                var length = (await ProbeAsync(file, ct)).DurationSeconds;
                if (length <= 0) return other;
                own = own with { VideoKbps = new FileInfo(file).Length / 125.0 / length };
                report?.ToolOutput(plan.Info.Path, string.Create(CultureInfo.InvariantCulture, $"Own size at {own.Setting}: {own.VideoKbps:0} kb/s (the tested video: {other.VideoKbps:0} kb/s)"));
                // The other video kept under the limit with this quality; this one may not.
                if (o.MaxKbps <= 0 || own.VideoKbps <= o.MaxKbps * 1.02 || round == 4 || own.Setting.Quality >= QualitySearch.Highest) return own;
                double quality = Math.Min(QualitySearch.Highest, Math.Round(own.Setting.Quality + Math.Max(0.2, Math.Log(own.VideoKbps / (o.MaxKbps * 0.97)) / 0.13), 1));
                own = own with { Setting = new(quality), Score = own.Score - (quality - own.Setting.Quality) * 0.5 };
            }
        }
        finally { DeleteDir(dir); }
    }

    private async Task<string> ReferenceAsync(CompressPlan plan, IReadOnlyList<(double, double)> pieces, string dir, CancellationToken ct)
    {
        var file = Path.Join(dir, "ref.mkv");
        await RunAsync(CompressArgs.Reference(plan, encoder, pieces, file), plan, "take samples", dir, ct);
        return file;
    }

    private async Task<Trial> TryAsync(CompressPlan plan, EncodeSetting s, CompressOptions o, string dir, string reference, CancellationToken ct)
    {
        var file = Path.Join(dir, "try.mkv");
        await RunAsync(["-hide_banner", "-nostdin", "-y", "-v", "error", "-i", reference, .. CompressArgs.Encoder(s, encoder, encoder.UsesCard(o.Encoder), o.Speed), .. CompressArgs.EveryPicture, "-an", "-f", "matroska", file],
            plan, "encode a sample", dir, ct);
        var length = (await ProbeAsync(reference, ct)).DurationSeconds;
        double kbps = length > 0 ? new FileInfo(file).Length / 125.0 / length : 0;
        await RunAsync(CompressArgs.Measure(file, reference, "score.json"), plan, "measure a sample", dir, ct);
        var (mean, low) = ReadScores(await File.ReadAllTextAsync(Path.Join(dir, "score.json"), ct));
        var trial = new Trial(s, kbps, mean, low);
        report?.ToolOutput(plan.Info.Path, string.Create(CultureInfo.InvariantCulture, $"Sample at {s}: {kbps:0} kb/s, score {mean:0.00}, worst moments {low:0.00}"));
        return trial;
    }

    internal static (double Mean, double Low) ReadScores(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var v = doc.RootElement.GetProperty("frames").EnumerateArray().Select(f => f.GetProperty("metrics").GetProperty("vmaf").GetDouble()).Order().ToList();
        if (v.Count == 0) throw new InvalidOperationException("The samples couldn't be compared.");
        return (v.Average(), v[v.Count / 20]);
    }

    private async Task RunAsync(List<string> args, CompressPlan plan, string what, string dir, CancellationToken ct)
    {
        report?.Command(plan.Info.Path, ProcessRunner.Show(Ffmpeg, args));
        var r = await ProcessRunner.RunAsync(Ffmpeg, args, ct: ct, workingDir: dir);
        if (!r.Ok) throw new InvalidOperationException($"Couldn't {what}: {LastLines(r)}");
    }

    private static string LastLines(ProcessResult r)
    {
        var lines = r.Errors.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        return lines.Count == 0 ? $"ffmpeg stopped with code {r.ExitCode}." : string.Join(" ", lines.Take(2));
    }

    // ---------- a clip to look at ----------

    /// <summary>30 seconds from the middle, original and compressed. The clips stay in <see cref="WorkDir"/> until ReelPrep opens again.</summary>
    public async Task<Preview> PreviewAsync(CompressPlan plan, EncodeSetting s, CompressOptions o, ProgressHandler? progress, CancellationToken ct)
    {
        var dir = NewWorkDir();
        try
        {
            double length = Math.Min(30, plan.Duration), start = Math.Max(0, plan.Duration * 0.42 - length / 2);
            progress?.Invoke("Cutting the clip", 5);
            var reference = await ReferenceAsync(plan, [(start, length)], dir, ct);
            progress?.Invoke("Encoding the clip", 35);
            var trial = await TryAsync(plan, s, o, dir, reference, ct);
            var compressed = Path.Join(dir, "Compressed.mkv");
            File.Move(Path.Join(dir, "try.mkv"), compressed);
            progress?.Invoke("Preparing the comparison", 75);
            // The original as a clip that plays smoothly: the lossless one is too heavy for most players.
            var original = Path.Join(dir, "Original.mkv");
            await RunAsync(["-hide_banner", "-nostdin", "-y", "-v", "error", "-i", reference,
                .. encoder.GraphicsCard ? (string[])["-c:v", "hevc_nvenc", "-preset", "p4", "-profile:v", "main10", "-rc", "vbr", "-b:v", "0", "-cq", "10"]
                                        : ["-c:v", "libx265", "-preset", "ultrafast", "-crf", "8", "-x265-params", "log-level=error"], .. CompressArgs.EveryPicture, original], plan, "make the clip", dir, ct);
            var frames = new List<(string, string)>();
            for (int i = 0; i < 6; i++)
            {
                double at = length * (i + 0.5) / 6;
                string a = Path.Join(dir, $"o{i}.png"), b = Path.Join(dir, $"c{i}.png");
                await Task.WhenAll(StillAsync(reference, at, a, plan, dir, ct), StillAsync(compressed, at, b, plan, dir, ct));
                frames.Add((a, b));
            }
            File.Delete(reference);
            return new Preview(original, compressed, frames, trial);
        }
        catch { DeleteDir(dir); throw; }
    }

    private Task StillAsync(string clip, double at, string png, CompressPlan plan, string dir, CancellationToken ct) =>
        RunAsync(["-hide_banner", "-nostdin", "-y", "-v", "error", "-ss", at.ToString("0.###", CultureInfo.InvariantCulture), "-i", clip, "-frames:v", "1",
            "-vf", "scale=in_color_matrix=bt709:out_range=pc,format=rgb24", "-update", "1", png], plan, "take a picture", dir, ct);

    // ---------- the whole file ----------

    public async Task<FileResult> EncodeAsync(CompressPlan plan, EncodeSetting s, CompressOptions o, ProgressHandler? progress, CancellationToken ct, bool keepDates = true)
    {
        var path = plan.Info.Path;
        var root = Path.GetDirectoryName(path)!;
        var workspace = Workspace.For(root);
        var work = WorkFiles.NewRun(workspace.Base);
        long estimate = plan.EstimateSize(s.Kbps ?? PresetGoal.Of(o.Preset).CapKbps * plan.SizeShare);

        try
        {
            await Task.Run(() => Workspace.CleanUp(root), ct); // finishes a swap a crash or power cut left half done
            var fi = new FileInfo(path);
            if (!fi.Exists) return Failed("The file isn't there any more.");
            if (fi.Length != plan.Info.Size || fi.LastWriteTimeUtc != plan.Info.ModifiedUtc) return Failed("The file changed after it was added. Remove it from the list and add it again.");
            if (!plan.OutputPath.Equals(path, StringComparison.OrdinalIgnoreCase) && File.Exists(plan.OutputPath))
                return Failed($"{Path.GetFileName(plan.OutputPath)} is already there; this file was left as it is.");
            if (Paths.FreeBytes(workspace.Base) is { } free && free < estimate + (64L << 20))
                return Failed($"Not enough free space: about {Runner.Size(estimate)} is needed, {Runner.Size(free)} is free.");

            var loose = o.LooseSubtitles ? await Task.Run(() => LoosePlanner.Make(plan.OutputPath, plan.Duration, LooseSubtitle.Read(LooseFinder.For(path)),
                plan.Subtitles.Select(s => s.Track), LooseSubtitles.Tidy, o.SubtitleLanguages, merging: true), ct) : [];
            plan.Merge = [.. loose.Where(c => c.Action == LooseAction.Merge)];

            var temp = WorkFiles.Partial(work, plan.OutputPath);
            bool card = encoder.UsesCard(o.Encoder);
            progress?.Invoke("Compressing", 0);
            var mark = CompressMark.Text(await CompressMark.FfmpegNameAsync(tools, ct), o.Preset, card ? $"{o.Speed} {CompressArgs.CardEffort(o.Speed, encoder.BestTune).Level}" : "processor", o.Preset == CompressPreset.Custom ? 0 : o.MaxKbps);
            var args = CompressArgs.Full(plan, s, encoder, card, temp, o.Speed, mark);
            report?.Command(path, ProcessRunner.Show(Ffmpeg, args));
            var reader = new Runner.FfmpegProgressReader(plan.Duration, estimate);
            var r = await ProcessRunner.RunAsync(Ffmpeg, args, line => { if (reader.Read(line) is { } pct) progress?.Invoke("Compressing", pct); }, ct: ct, workingDir: root);
            if (!r.Ok) return Failed("ffmpeg failed: " + LastLines(r));
            if (!File.Exists(temp)) return Failed("ffmpeg finished but wrote nothing.");
            if (r.Errors.Length > 0) report?.ToolOutput(path, r.Errors);

            progress?.Invoke("Checking", 100);
            if (await Layout.EnsureAsync(tools, temp, ct) is { } order) return Failed("The new file didn't pass the check, so the original was kept: " + order);
            // The poster inside the video. Losing it is no reason to throw a good conversion away, but it is said.
            var cover = await CoverArt.CopyAsync(tools, plan.Info, temp, work, ct);
            await CompressMark.WriteAsync(tools, temp, mark, ct);
            var made = await ProbeAsync(temp, ct);
            if (cover == null && made.Tracks.Count(t => t.AttachedPicture) != plan.Info.Tracks.Count(t => t.AttachedPicture)) cover = "it isn't in the new file";
            if (Check(plan, made) is { } problem) return Failed("The new file didn't pass the check, so the original was kept: " + problem);
            if (made.Chapters < plan.Info.Chapters) return Failed($"The new file didn't pass the check, so the original was kept: it has {made.Chapters} chapters instead of {plan.Info.Chapters}.");
            if (await Faithful.CompareAsync(tools, path, plan.Video.Id, [.. plan.Audio.Select(a => a.Track.Id)], temp, ct, newPicture: true, everyPicture: Faithful.Countable(plan.Video), known: await TimesAsync(plan.Info, ct)) is { } different) return Failed("The new file isn't like the original, so the original was kept: " + different);
            // Read it through: a file that replaces a film must be readable to its last second.
            var read = await ProcessRunner.RunAsync(Ffmpeg, ["-v", "error", "-nostdin", "-i", temp, "-map", "0:v", "-map", "0:a?", "-c", "copy", "-f", "null", "-"], ct: ct);
            if (!read.Ok || read.Errors.Length > 0) return Failed("Reading the new file through found a problem, so the original was kept: " + LastLines(read));
            long size = new FileInfo(temp).Length;
            if (size >= plan.Info.Size) return new FileResult(FileOutcome.Skipped, $"Kept the original: the new file would be bigger ({Runner.Size(size)}).", path, plan.Info.Size);

            ct.ThrowIfCancellationRequested();
            progress?.Invoke("Replacing", 100);
            var kept = await Task.Run(() => Finished.Replace(workspace.Base, workspace.Resolve(path), temp, workspace.Resolve(plan.OutputPath), o.KeepOriginals, DateTime.Now, keepDates), CancellationToken.None);
            var files = loose.Any(c => c.Does) ? await Task.Run(() => LooseRunner.Apply(workspace, loose, o.KeepOriginals, DateTime.Now), CancellationToken.None) : null;
            return new FileResult(FileOutcome.Replaced, $"{Runner.Size(plan.Info.Size)} → {Runner.Size(size)}{(files is { Message.Length: > 0 } ? " · " + files.Message : "")}{(cover != null ? $" · the cover picture wasn't kept: {cover}" : "")}", plan.OutputPath, size, kept,
                kept != null || files is { Kept.Count: > 0 } ? workspace.Base : null) { KeptSubtitles = files?.Kept ?? [] };
        }
        catch (OperationCanceledException) { return new FileResult(FileOutcome.Stopped, "Stopped. The original wasn't touched.", path, plan.Info.Size); }
        catch (NotReplacedYetException ex) { return FileResult.Waits(ex, workspace.Base, path, plan.Info.Size); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ProbeException or InvalidOperationException or System.ComponentModel.Win32Exception) { return Failed(ex.Message); }
        finally { WorkFiles.DeleteRun(work); }

        FileResult Failed(string why) => new(FileOutcome.Failed, why, path, plan.Info.Size);
    }

    internal static string? Check(CompressPlan plan, MediaInfo made)
    {
        if (LooseRunner.Without(made, plan.Merge) is not { } own) return "the loose subtitles aren't in it as they should be.";
        made = own;
        var v = made.Video.ToList();
        if (v.Count != 1 || Codecs.Key(v[0].Codec) != "hevc") return "the video isn't there.";
        if (v[0].Width != plan.Width || v[0].Height != plan.Height) return $"the picture is {v[0].Width}×{v[0].Height} instead of {plan.Width}×{plan.Height}.";
        if (made.Audio.Count() != plan.Audio.Count) return $"it has {made.Audio.Count()} audio tracks instead of {plan.Audio.Count}.";
        if (made.Subtitles.Count() != plan.Subtitles.Count) return $"it has {made.Subtitles.Count()} subtitles instead of {plan.Subtitles.Count}.";
        // A subtitle can outlast the film, so compare with the video's own length when the file says.
        double wanted = plan.Video.DurationSeconds > 0 ? plan.Video.DurationSeconds : plan.Duration;
        if (!TaskHelpers.DurationClose(wanted, made.DurationSeconds) && !TaskHelpers.DurationClose(plan.Duration, made.DurationSeconds))
            return $"it is {made.DurationSeconds:0} seconds long instead of {wanted:0}.";
        return null;
    }
}
