using ReelPrep.Core;
using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Tests;

/// <summary>Several tasks run on each file in one go: the audio converter, then the light cleaner on its result.</summary>
[Collection("media")]
public sealed class ChainTests(MediaFixture media)
{
    private readonly LightCleanerTask _cleaner = new();
    private readonly AudioConverterTask _audio = new();

    private bool NoTools() => media.Missing != null && (Environment.GetEnvironmentVariable("REELPREP_SKIP_MEDIA_TESTS") == "1"
        ? true : throw new InvalidOperationException("Tools not found: " + media.Missing));

    private TaskChain Chain(params IMediaTask[] tasks) =>
        new(tasks.Select(t => new ChainStep(t, t is AudioConverterTask ? new AudioOptions() : new CleanerOptions())));

    private static FilePlan Plan(AnalyzeResult r, string name) => r.Plans.Single(p => Path.GetFileName(p.Path) == name);

    private async Task<Dictionary<string, FileResult>> RunAll(string root, TaskChain chain, AnalyzeResult r, RunSettings? settings = null)
    {
        var runner = new Runner(chain, media.Tools, root, settings ?? new RunSettings { ReadThrough = ReadThroughMode.Always }, null);
        var results = new Dictionary<string, FileResult>();
        foreach (var plan in r.Plans) results[Path.GetFileName(plan.Path)] = await runner.RunFileAsync(plan, CancellationToken.None);
        return results;
    }

    /// <summary>After the chain, neither task finds anything left to do: each step really worked on the one before.</summary>
    [Theory]
    [InlineData("audio,cleaner")]
    [InlineData("cleaner,audio")]
    public async Task After_a_chain_each_task_alone_finds_nothing_to_do(string order)
    {
        if (NoTools()) return;
        var root = media.Copy();
        var tasks = order.Split(',').Select(n => n == "audio" ? (IMediaTask)_audio : _cleaner).ToArray();
        var chain = Chain(tasks);
        var r = await Analyzer.AnalyzeAsync(root, chain, media.Tools);
        Assert.All(r.Plans.Where(p => p.ChangesSomething), p => Assert.Equal(2, p.Stages.Count));

        var results = await RunAll(root, chain, r);
        foreach (var (name, res) in results.Where(x => x.Value.Outcome == FileOutcome.Failed))
            Assert.Fail($"{name}: {res.Message}");
        // What was shown at Analyze is what happened: no step had to be planned differently on the real file.
        Assert.All(results, x => Assert.DoesNotContain("planned again", x.Value.Message));

        // A step that skips a format the later steps make (audio first, then an AVI turned MKV) is told about in a note.
        var skipped = r.Plans.Where(p => p.Notes.Any(n => n.Contains("Put it after"))).Select(p => p.OutputPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(order == "audio,cleaner" ? 1 : 0, skipped.Count);
        foreach (var task in new IMediaTask[] { _audio, _cleaner })
        {
            var again = await Analyzer.AnalyzeAsync(root, task, task is AudioConverterTask ? new AudioOptions() : new CleanerOptions(), media.Tools);
            Assert.All(again.Plans.Where(p => p.ChangesSomething && !skipped.Contains(p.Path)), p => Assert.Fail($"{task.Name} still wants {Path.GetFileName(p.Path)}: {p.Why}"));
        }
        // One original kept per replaced file, nothing left in the work folder.
        int replaced = results.Count(x => x.Value.Outcome == FileOutcome.Replaced);
        Assert.Equal(replaced, Originals.List(root).Count);
        Assert.Empty(Directory.Exists(WorkFiles.Dir(root)) ? Directory.EnumerateFiles(WorkFiles.Dir(root), "*", SearchOption.AllDirectories) : []);
    }

    [Fact]
    public async Task Analyze_shows_every_step_planned_on_the_result_of_the_one_before()
    {
        if (NoTools()) return;
        var root = media.Copy();
        var r = await Analyzer.AnalyzeAsync(root, Chain(_cleaner, _audio), media.Tools);

        // The cleaner removes two of three audio tracks; the audio converter only sees the one left.
        var multi = Plan(r, "Multi Language (2020).mkv");
        Assert.Equal(FileAction.Rewrite, multi.Action);
        Assert.Equal(3, multi.Stages[0].Tracks.Count(t => t.Track.Type == TrackType.Audio));
        Assert.Single(multi.Stages[1].Tracks, t => t.Track.Type == TrackType.Audio);
        Assert.Contains("Light cleaner", multi.Why);

        // An MP4 stays an MP4 through both steps.
        var mp4 = Plan(r, "Phone Clip (2022).mp4");
        Assert.EndsWith(".mp4", mp4.Stages[1].Path);
        Assert.EndsWith("Phone Clip (2022).mp4", mp4.OutputPath);

        // AVI: the audio converter doesn't take it, but it does take the MKV the cleaner makes of it.
        var avi = Plan(r, "Old Rip (2005).avi");
        Assert.NotEqual(FileAction.NotHandled, avi.Stages[1].Action);
        Assert.Equal(FileAction.NotHandled, Plan(r, "Windows Media (2004).wmv").Action);
    }

    [Fact]
    public async Task A_choice_made_on_a_later_step_is_carried_out()
    {
        if (NoTools()) return;
        var root = media.Copy();
        var chain = Chain(_audio, _cleaner);
        var r = await Analyzer.AnalyzeAsync(root, chain, media.Tools);
        var plan = Plan(r, "Multi Language (2020).mkv");

        // Keep the second audio track, which the cleaner would remove.
        var second = plan.Stages[1].Tracks.Where(t => t.Track.Type == TrackType.Audio).ElementAt(1);
        Assert.Equal(TrackAction.Drop, second.Action);
        var overrides = new IReadOnlyDictionary<int, TrackAction>?[] { null, new Dictionary<int, TrackAction> { [second.Track.Id] = TrackAction.Keep } };
        plan = chain.Replan(plan, overrides);
        Assert.Equal(2, plan.Stages[1].Tracks.Count(t => t.Track.Type == TrackType.Audio && t.Kept));

        var res = await new Runner(chain, media.Tools, root, new RunSettings(), null).RunFileAsync(plan, CancellationToken.None);
        Assert.True(res.Ok, res.Message);
        var after = await _cleaner.ProbeAsync(media.Tools, res.Output, CancellationToken.None);
        Assert.Equal(2, after.Audio.Count());
    }

    [Fact]
    public async Task A_failing_later_step_leaves_the_original_untouched()
    {
        if (NoTools()) return;
        var root = media.Copy();
        var chain = new TaskChain([new ChainStep(_audio, new AudioOptions()), new ChainStep(new FailingCleaner(), new CleanerOptions())]);
        var r = await Analyzer.AnalyzeAsync(root, chain, media.Tools);
        var plan = Plan(r, "Multi Language (2020).mkv");
        var before = File.ReadAllBytes(plan.Path);
        var modified = File.GetLastWriteTimeUtc(plan.Path);

        var res = await new Runner(chain, media.Tools, root, new RunSettings(), null).RunFileAsync(plan, CancellationToken.None);

        Assert.Equal(FileOutcome.Failed, res.Outcome);
        Assert.Contains("original stays as it was", res.Message);
        Assert.Equal(before, File.ReadAllBytes(plan.Path));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(plan.Path));
        Assert.Empty(Originals.List(root));
        Assert.False(Directory.Exists(WorkFiles.Dir(root)));
    }

    [Fact]
    public async Task Leftovers_of_a_stopped_chain_are_removed_at_analyze()
    {
        if (NoTools()) return;
        var root = media.Copy();
        var left = Path.Join(WorkFiles.Dir(root), Environment.MachineName + "-0a1b2c3d-1", "Half (2020).mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(left)!);
        File.WriteAllText(left, "unfinished");
        var r = await Analyzer.AnalyzeAsync(root, Chain(_audio, _cleaner), media.Tools);
        Assert.False(File.Exists(left));
        Assert.Contains(r.Recovered, l => l.Contains(".reelprep\\work"));
        Assert.DoesNotContain(r.Plans, p => p.Path.Contains("Half"));
    }

    [Fact]
    public void Predicted_tracks_follow_drops_conversions_and_labels()
    {
        Track T(int id, TrackType type, int idx, string codec, string? name = null) =>
            new() { Id = id, Type = type, TypeIndex = idx, Codec = codec, Name = name, Channels = type == TrackType.Audio ? 6 : 0 };
        var info = new MediaInfo
        {
            Path = @"C:\v\Film.mp4", Container = "MP4/QuickTime", DurationSeconds = 100, Title = "junk", GlobalTagEntries = 3,
            Tracks = [T(0, TrackType.Video, 0, "HEVC"), T(1, TrackType.Audio, 0, "DTS", "Spanish"), T(2, TrackType.Audio, 1, "DTS", "English DTS"), T(3, TrackType.Subtitle, 0, "SRT")],
        };
        var plan = new FilePlan
        {
            Path = info.Path, TaskId = "x", Info = info, Action = FileAction.Rewrite, Why = "", OutputPath = @"C:\v\Film.mkv",
            NewTitle = "Film", RemoveTags = true, EstimatedSize = 1000,
            Tracks =
            [
                new TrackChange { Track = info.Tracks[1], Action = TrackAction.Drop, Recommended = TrackAction.Drop, Why = "" },
                new TrackChange { Track = info.Tracks[2], Action = TrackAction.Convert, Recommended = TrackAction.Convert, Why = "", TargetCodec = "ac3", TargetKbps = 640, TargetChannels = 6, NewName = "English" },
            ],
        };
        var after = PlanEffects.Apply(info, plan);
        Assert.Equal(@"C:\v\Film.mkv", after.Path);
        Assert.True(after.IsMatroska);
        Assert.Equal("Film", after.Title);
        Assert.False(after.HasTags);
        var audio = Assert.Single(after.Audio);
        Assert.Equal((0, "ac3", 640_000L, "English"), (audio.TypeIndex, audio.Codec, audio.BitRate, audio.Name));
        Assert.Single(after.Subtitles);
    }

    /// <summary>The light cleaner, whose check always fails.</summary>
    private sealed class FailingCleaner : IMediaTask
    {
        private readonly LightCleanerTask _inner = new();
        public string Id => "failing-cleaner";
        public string Name => "Failing cleaner";
        public string Description => "";
        public IReadOnlyList<ToolId> AnalyzeTools => _inner.AnalyzeTools;
        public IReadOnlyList<ToolId> RunTools => _inner.RunTools;
        public bool Handles(string extension) => _inner.Handles(extension);
        public Task<MediaInfo> ProbeAsync(ToolSet tools, string path, CancellationToken ct) => _inner.ProbeAsync(tools, path, ct);
        public FilePlan Plan(MediaInfo info, object options, IReadOnlyDictionary<int, TrackAction>? overrides = null) => _inner.Plan(info, options, overrides);
        public IReadOnlyList<ToolStep> Steps(FilePlan plan, object options, string target) => _inner.Steps(plan, options, target);
        public VerifyResult Verify(FilePlan plan, MediaInfo output) => VerifyResult.Fail("made to fail");
    }

    /// <summary>
    /// A subtitle line after the end of the video (seen in a real episode: Italian subtitles to 23:59 on a 23:40 video)
    /// makes the file longer than its video. Removing that track rightly shortens the file; the check must accept it,
    /// alone and after the audio converter.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removing_a_subtitle_that_runs_past_the_end_shortens_the_file_and_passes(bool afterAudio)
    {
        if (NoTools()) return;
        var root = Directory.CreateTempSubdirectory("reelprep-late-sub-").FullName;
        try
        {
            File.WriteAllText(Path.Join(root, "en.srt"), "1\n00:00:01,000 --> 00:00:03,000\nHello\n\n2\n00:00:08,000 --> 00:00:09,500\nBye\n");
            File.WriteAllText(Path.Join(root, "it.srt"), "1\n00:00:01,000 --> 00:00:03,000\nCiao\n\n2\n00:00:19,000 --> 00:00:20,000\nFine\n");
            var file = Path.Join(root, "Late Subs (2026).mkv");
            var ff = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg),
            [
                "-v", "error", "-f", "lavfi", "-i", "testsrc=duration=10:size=320x240:rate=25", "-f", "lavfi", "-i", "sine=frequency=440:duration=10",
                "-f", "lavfi", "-i", "sine=frequency=550:duration=10", "-i", Path.Join(root, "en.srt"), "-i", Path.Join(root, "it.srt"),
                "-map", "0", "-map", "1", "-map", "2", "-map", "3", "-map", "4", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "flac", "-c:s", "srt",
                "-metadata:s:a:0", "language=jpn", "-metadata:s:a:1", "language=eng", "-metadata:s:s:0", "language=eng", "-metadata:s:s:1", "language=ita", file,
            ]);
            Assert.True(ff.Ok, ff.All);
            File.Delete(Path.Join(root, "en.srt"));
            File.Delete(Path.Join(root, "it.srt"));

            var chain = afterAudio ? Chain(_audio, _cleaner) : Chain(_cleaner);
            var r = await Analyzer.AnalyzeAsync(root, chain, media.Tools);
            var plan = Plan(r, "Late Subs (2026).mkv");
            Assert.Equal(FileAction.Rewrite, plan.Action);
            var result = (await RunAll(root, chain, r))["Late Subs (2026).mkv"];
            Assert.True(result.Ok, result.Message);
            Assert.Contains("removed track ran past the end", result.Message);

            var after = await _cleaner.ProbeAsync(media.Tools, result.Output, CancellationToken.None);
            Assert.InRange(after.DurationSeconds, 9, 11);
            Assert.Equal(["eng"], after.Audio.Select(a => a.Language));
            Assert.Equal(["eng"], after.Subtitles.Select(s => s.Language));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    /// <summary>
    /// A cover picture (cover.jpg) inside an MKV, next to fonts (seen in a real library: ffmpeg stopped with "Received a
    /// packet for an attachment stream"). The audio converter must convert the audio and keep the picture and fonts.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cover_picture_survives_the_audio_converter(bool thenCleaner)
    {
        if (NoTools()) return;
        var root = Directory.CreateTempSubdirectory("reelprep-cover-").FullName;
        try
        {
            var raw = Path.Join(root, "raw.mkv.tmp");
            var cover = Path.Join(root, "cover.jpg.tmp");
            var font = Path.Join(root, "font.ttf.tmp");
            File.Copy(Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf"), font);
            Assert.True((await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg),
                ["-v", "error", "-f", "lavfi", "-i", "testsrc=size=64x64", "-frames:v", "1", "-f", "image2", cover])).Ok);
            var ff = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg),
            [
                "-v", "error", "-f", "lavfi", "-i", "testsrc=duration=6:size=320x240:rate=25", "-f", "lavfi", "-i", "sine=frequency=440:duration=6",
                "-map", "0", "-map", "1", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "libopus", "-metadata:s:a:0", "language=eng", "-f", "matroska", raw,
            ]);
            Assert.True(ff.Ok, ff.All);
            var file = Path.Join(root, "Cover (2026).mkv");
            var mm = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Mkvmerge),
            [
                "-q", "-o", file,
                "--attachment-mime-type", "application/x-truetype-font", "--attachment-name", "font.ttf", "--attach-file", font,
                "--attachment-mime-type", "image/jpeg", "--attachment-name", "cover.jpg", "--attach-file", cover, raw,
            ]);
            Assert.True(mm.Ok, mm.All);
            foreach (var f in new[] { raw, cover, font }) File.Delete(f);
            var before = await _cleaner.ProbeAsync(media.Tools, file, CancellationToken.None);

            var chain = thenCleaner ? Chain(_audio, _cleaner) : Chain(_audio);
            var r = await Analyzer.AnalyzeAsync(root, chain, media.Tools);
            Assert.Equal(FileAction.Rewrite, Plan(r, "Cover (2026).mkv").Action);
            var result = (await RunAll(root, chain, r))["Cover (2026).mkv"];
            Assert.True(result.Ok, result.Message);

            var after = await _cleaner.ProbeAsync(media.Tools, result.Output, CancellationToken.None);
            Assert.Equal(2, before.Attachments);
            Assert.Equal(2, after.Attachments);
            Assert.Equal(["aac"], after.Audio.Select(a => Codecs.Key(a.Codec)));
            Assert.Empty(Directory.EnumerateFiles(root, "*.cover*", SearchOption.AllDirectories));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    /// <summary>
    /// Audio stored after the subtitles (seen in real OVAs: video, 8 subtitles, then the only audio). A rewrite puts
    /// audio before subtitles; the check must expect that order, alone and after the audio converter.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Audio_stored_after_the_subtitles_is_rewritten_and_passes(bool afterAudio)
    {
        if (NoTools()) return;
        var root = Directory.CreateTempSubdirectory("reelprep-order-").FullName;
        try
        {
            File.WriteAllText(Path.Join(root, "s.srt"), "1\n00:00:01,000 --> 00:00:03,000\nHello\n");
            var file = Path.Join(root, "Order (2026).mkv");
            var ff = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg),
            [
                "-v", "error", "-f", "lavfi", "-i", "testsrc=duration=6:size=320x240:rate=25", "-f", "lavfi", "-i", "sine=frequency=440:duration=6",
                "-i", Path.Join(root, "s.srt"), "-i", Path.Join(root, "s.srt"),
                "-map", "0", "-map", "2", "-map", "3", "-map", "1", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "libopus", "-c:s", "ass",
                "-metadata:s:s:0", "language=eng", "-metadata:s:s:1", "language=ger", "-metadata:s:a:0", "language=jpn", file,
            ]);
            Assert.True(ff.Ok, ff.All);
            File.Delete(Path.Join(root, "s.srt"));

            var chain = afterAudio ? Chain(_audio, _cleaner) : Chain(_cleaner);
            var r = await Analyzer.AnalyzeAsync(root, chain, media.Tools);
            Assert.Equal(FileAction.Rewrite, Plan(r, "Order (2026).mkv").Action);
            var result = (await RunAll(root, chain, r))["Order (2026).mkv"];
            Assert.True(result.Ok, result.Message);

            var after = await _cleaner.ProbeAsync(media.Tools, result.Output, CancellationToken.None);
            Assert.Equal([TrackType.Video, TrackType.Audio, TrackType.Subtitle], after.Tracks.Select(t => t.Type));
            Assert.Equal("jpn", after.Audio.Single().Language);
            Assert.Equal("eng", after.Subtitles.Single().Language);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
