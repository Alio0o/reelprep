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

    /// <summary>Why the last film couldn't be converted in parts.</summary>
    public string? WhyOnePiece { get; private set; }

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

    // ---------- finding the setting ----------

    public async Task<(Trial Best, List<Trial> All)> TestAsync(CompressPlan plan, CompressOptions o, ProgressHandler? progress, CancellationToken ct)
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
            var goal = PresetGoal.Of(o.Preset);
            goal = goal with { CapKbps = (int)Math.Min(goal.CapKbps * plan.SizeShare, plan.SourceVideoKbps > 0 ? plan.SourceVideoKbps * 0.9 : double.MaxValue) };
            while (QualitySearch.Next(goal, trials) is { } q)
            {
                progress?.Invoke($"Testing sample {trials.Count + 1}", 20 + trials.Count * 20);
                trials.Add(await TryAsync(plan, new(q), o, dir, reference, ct));
            }
            return (QualitySearch.Best(goal, trials), trials);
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
        await RunAsync(["-hide_banner", "-nostdin", "-y", "-v", "error", "-i", reference, .. CompressArgs.Encoder(s, encoder, encoder.UsesCard(o.Encoder)), "-an", "-f", "matroska", file],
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
                                        : ["-c:v", "libx265", "-preset", "ultrafast", "-crf", "8", "-x265-params", "log-level=error"], original], plan, "make the clip", dir, ct);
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
            if (!card || !await InPartsAsync(plan, s, o, estimate, temp, progress, ct))
            {
                var args = CompressArgs.Full(plan, s, encoder, card, temp);
                report?.Command(path, ProcessRunner.Show(Ffmpeg, args));
                var reader = new Runner.FfmpegProgressReader(plan.Duration, estimate);
                var r = await ProcessRunner.RunAsync(Ffmpeg, args, line => { if (reader.Read(line) is { } pct) progress?.Invoke("Compressing", pct); }, ct: ct, workingDir: root);
                if (!r.Ok) return Failed("ffmpeg failed: " + LastLines(r));
                if (!File.Exists(temp)) return Failed("ffmpeg finished but wrote nothing.");
                if (r.Errors.Length > 0) report?.ToolOutput(path, r.Errors);
            }

            progress?.Invoke("Checking", 100);
            if (await Layout.EnsureAsync(tools, temp, ct) is { } order) return Failed("The new file didn't pass the check, so the original was kept: " + order);
            // The poster inside the video. Losing it is no reason to throw a good conversion away, but it is said.
            var cover = await CoverArt.CopyAsync(tools, plan.Info, temp, work, ct);
            var made = await ProbeAsync(temp, ct);
            if (cover == null && made.Tracks.Count(t => t.AttachedPicture) != plan.Info.Tracks.Count(t => t.AttachedPicture)) cover = "it isn't in the new file";
            if (Check(plan, made) is { } problem) return Failed("The new file didn't pass the check, so the original was kept: " + problem);
            if (made.Chapters < plan.Info.Chapters) return Failed($"The new file didn't pass the check, so the original was kept: it has {made.Chapters} chapters instead of {plan.Info.Chapters}.");
            if (await Faithful.CompareAsync(tools, path, plan.Video.Id, [.. plan.Audio.Select(a => a.Track.Id)], temp, ct) is { } different) return Failed("The new file isn't like the original, so the original was kept: " + different);
            // Read it through: a file that replaces a film must be readable to its last second.
            var read = await ProcessRunner.RunAsync(Ffmpeg, ["-v", "error", "-nostdin", "-i", temp, "-map", "0:v", "-map", "0:a?", "-c", "copy", "-f", "null", "-"], ct: ct);
            if (!read.Ok || read.Errors.Length > 0) return Failed("Reading the new file through found a problem, so the original was kept: " + LastLines(read));
            long size = new FileInfo(temp).Length;
            if (size >= plan.Info.Size) return new FileResult(FileOutcome.Skipped, $"Kept the original: the new file would be bigger ({Runner.Size(size)}).", path, plan.Info.Size);

            ct.ThrowIfCancellationRequested();
            progress?.Invoke("Replacing", 100);
            var kept = await Task.Run(() => SafeReplace.Swap(workspace.Base, workspace.Resolve(path), temp, workspace.Resolve(plan.OutputPath), o.KeepOriginals, DateTime.Now, keepDates), CancellationToken.None);
            var files = loose.Any(c => c.Does) ? await Task.Run(() => LooseRunner.Apply(workspace, loose, o.KeepOriginals, DateTime.Now), CancellationToken.None) : null;
            return new FileResult(FileOutcome.Replaced, $"{Runner.Size(plan.Info.Size)} → {Runner.Size(size)}{(files is { Message.Length: > 0 } ? " · " + files.Message : "")}{(cover != null ? $" · the cover picture wasn't kept: {cover}" : "")}", plan.OutputPath, size, kept,
                kept != null || files is { Kept.Count: > 0 } ? workspace.Base : null) { KeptSubtitles = files?.Kept ?? [] };
        }
        catch (OperationCanceledException) { return new FileResult(FileOutcome.Stopped, "Stopped. The original wasn't touched.", path, plan.Info.Size); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ProbeException or InvalidOperationException or System.ComponentModel.Win32Exception) { return Failed(ex.Message); }
        finally { WorkFiles.DeleteRun(work); }

        FileResult Failed(string why) => new(FileOutcome.Failed, why, path, plan.Info.Size);
    }

    /// <summary>
    /// Converts two or three parts of the picture at the same time and joins them into <paramref name="temp"/>. False when
    /// that isn't possible or didn't work out for this file; the caller then converts it in one piece.
    /// </summary>
    internal async Task<bool> InPartsAsync(CompressPlan plan, EncodeSetting s, CompressOptions o, long estimate, string temp, ProgressHandler? progress, CancellationToken ct)
    {
        int count = Parts.CountFor(o.Speed, plan.Duration);
        if (count < 2) return false;
        var path = plan.Info.Path;
        var ffprobe = tools.PathOf(ToolId.Ffprobe);
        // The parts go on this PC's own drive: no extra writing to a NAS.
        var dir = NewWorkDir();
        try
        {
            if (Paths.FreeBytes(dir) is { } free && free < 3 * estimate + (1L << 30)) { Note($"not enough free space for the parts in {dir}"); return false; }
            if (await Parts.FindAsync(ffprobe, plan, count, ct) is not { } parts) { Note("no safe places to divide it were found"); return false; }

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var done = new double[parts.Count];
            var files = Enumerable.Range(0, parts.Count).Select(i => $"part{i}.mkv").ToList();
            string? rest = plan.Audio.Count + plan.Subtitles.Count > 0 ? Path.Join(dir, "rest.mkv") : null;
            string? problem = null;

            async Task Run(List<string> args, Action<string>? onOutput = null)
            {
                report?.Command(path, ProcessRunner.Show(Ffmpeg, args));
                try
                {
                    var r = await ProcessRunner.RunAsync(Ffmpeg, args, onOutput, ct: stop.Token, workingDir: dir);
                    if (r.Errors.Length > 0) report?.ToolOutput(path, r.Errors);
                    if (r.Ok) return;
                    Interlocked.CompareExchange(ref problem, LastLines(r), null);
                    stop.Cancel(); // the other parts are no use without this one
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }

            var work = files.Select((f, i) =>
            {
                double length = (parts.EndOf(i) ?? parts.Origin + plan.Duration) - parts.StartOf(i);
                var reader = new Runner.FfmpegProgressReader(length, (long)(estimate * length / plan.Duration));
                return Run(CompressArgs.Part(plan, s, encoder, parts, i, Path.Join(dir, f)), line =>
                {
                    if (reader.Read(line) is not { } pct) return;
                    lock (done) { done[i] = pct; progress?.Invoke("Compressing", done.Average() * 0.98); }
                });
            }).ToList();
            if (rest != null) work.Add(Run(CompressArgs.Rest(plan, rest)));
            await Task.WhenAll(work);
            ct.ThrowIfCancellationRequested();
            if (problem != null) { Note(problem); return false; }

            progress?.Invoke("Joining", 98);
            var list = Path.Join(dir, "parts.txt");
            await File.WriteAllTextAsync(list, CompressArgs.JoinList(parts, files), ct);
            bool order = tools.Has(ToolId.Mkvmerge);
            var joined = order ? Path.Join(dir, "joined.mkv") : temp;
            await Run(CompressArgs.Join(plan, parts, list, rest, joined, holdBack: !order));
            ct.ThrowIfCancellationRequested();
            if (order && problem == null) problem = await Layout.RewriteAsync(tools, joined, temp, ct);
            problem ??= await Parts.CheckJoinsAsync(ffprobe, plan, parts, temp, ct);
            if (problem == null) return true;
            Note(problem);
            return false;
        }
        finally { DeleteDir(dir); }

        void Note(string why) { WhyOnePiece = why; report?.ToolOutput(path, $"Converted in one piece: {why}"); }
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
