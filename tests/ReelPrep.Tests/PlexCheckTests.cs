using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Tests;

/// <summary>Plex Direct Play: flags what Plex would still transcode once the audio converter and the cleaner are done.</summary>
[Collection("media")]
public sealed class PlexCheckTests(MediaFixture media)
{
    private static Track V(string codec, string? pix = "yuv420p", string? profile = "High") =>
        new() { Id = 0, TypeIndex = 0, Type = TrackType.Video, Codec = codec, PixelFormat = pix, Profile = profile, Width = 1920, Height = 1080 };
    private static Track A(string codec, int idx = 0) => new() { Id = 1 + idx, TypeIndex = idx, Type = TrackType.Audio, Codec = codec, Channels = 2, Language = "eng" };
    private static Track S(string codec, int id = 5) => new() { Id = id, TypeIndex = 0, Type = TrackType.Subtitle, Codec = codec, Language = "eng" };

    private static List<string> Issues(string path, PlexCheckOptions? o = null, params Track[] tracks) =>
        PlexRules.Issues(new MediaInfo { Path = path, Container = "matroska,webm", Tracks = [.. tracks] }, o ?? new PlexCheckOptions());

    [Fact]
    public void Plays_directly() => Assert.Empty(Issues(@"C:\m\F.mkv", null, V("hevc", "yuv420p10le", "Main 10"), A("aac"), S("subrip")));

    [Theory]
    [InlineData("mpeg2video", "MPEG-2")]
    [InlineData("vc1", "VC-1")]
    [InlineData("mpeg4", "XviD")]
    public void Old_video_is_flagged(string codec, string word) => Assert.Contains(Issues(@"C:\m\F.mkv", null, V(codec), A("aac")), i => i.Contains(word));

    [Fact]
    public void Ten_bit_H264_is_flagged() => Assert.Contains(Issues(@"C:\m\F.mkv", null, V("h264", "yuv420p10le", "High 10"), A("aac")), i => i.StartsWith("10-bit H.264"));

    [Fact]
    public void Audio_and_container_and_subtitles()
    {
        var o = new PlexCheckOptions();
        Assert.Contains(Issues(@"C:\m\F.mkv", o, V("h264"), A("opus")), i => i.StartsWith("Opus audio"));
        Assert.Contains(Issues(@"C:\m\F.avi", o, V("h264"), A("mp3")), i => i.StartsWith("AVI file"));
        Assert.Contains(Issues(@"C:\m\F.mkv", o, V("h264"), A("aac"), S("hdmv_pgs_subtitle") with { Default = true }), i => i.StartsWith("PGS subtitles"));
        Assert.Empty(Issues(@"C:\m\F.mkv", o, V("h264"), A("aac"), S("hdmv_pgs_subtitle")));
        Assert.Empty(Issues(@"C:\m\F.mkv", o, V("h264"), A("aac"), S("ass")));
        o.FlagStyledSubtitles = true;
        Assert.Contains(Issues(@"C:\m\F.mkv", o, V("h264"), A("aac"), S("ass")), i => i.StartsWith("Styled ASS"));
    }

    [Fact]
    public void Is_the_top_task_and_takes_both_others_along()
    {
        Assert.IsType<PlexCheckTask>(TaskCatalog.All[0]);
        Assert.Equal(["audio-converter", "light-cleaner"], TaskCatalog.AddOnsFor(TaskCatalog.All[0]).Select(t => t.Id));
    }

    /// <summary>On real files, with video conversion off: Opus audio is not flagged (the converter fixes it), MPEG-2
    /// and 10-bit H.264 are, and the run goes through the converter and the cleaner as usual.</summary>
    [Fact]
    public async Task Flags_what_still_transcodes_after_the_run()
    {
        if (media.Missing != null) return;
        var root = Directory.CreateTempSubdirectory("reelprep-plex-").FullName;
        try
        {
            await MakeAll(root);
            var chain = Chain(new PlexCheckOptions { ConvertVideo = false });
            var result = await Analyzer.AnalyzeAsync(root, chain, media.Tools);
            FilePlan P(string name) => result.Plans.Single(p => Path.GetFileName(p.Path) == name);

            Assert.False(P("Good (2020).mkv").WontDirectPlay, string.Join("; ", P("Good (2020).mkv").PlexIssues));
            Assert.Equal(FileAction.Rewrite, P("Good (2020).mkv").Action); // Opus → AAC
            Assert.Contains(P("Old (1999).mkv").PlexIssues, i => i.StartsWith("MPEG-2"));
            Assert.Contains(P("Deep (2021).mkv").PlexIssues, i => i.StartsWith("10-bit H.264"));
            Assert.Contains(P("Xvid (2005).avi").PlexIssues, i => i.Contains("XviD"));
            Assert.DoesNotContain(P("Old (1999).mkv").PlexIssues, i => i.Contains("audio"));

            var runner = new Runner(chain, media.Tools, root, new RunSettings(), null);
            var done = await runner.RunFileAsync(P("Good (2020).mkv"), CancellationToken.None);
            Assert.True(done.Ok, done.Message);
            var after = await FfprobeProbe.ProbeAsync(media.Tools.PathOf(ToolId.Ffprobe), done.Output);
            Assert.Equal(["aac"], after.Audio.Select(a => a.Codec));
            Assert.Empty(PlexRules.Issues(after, new PlexCheckOptions()));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    /// <summary>With video conversion on (the default): MPEG-2, 10-bit H.264 and an XviD AVI are re-encoded to 8-bit
    /// H.264 (NVENC, or the CPU encoder where there's no NVIDIA card), the audio converted and the tracks cleaned in
    /// the same run, and every result plays directly.</summary>
    [Fact]
    public async Task Converts_video_plex_cannot_play()
    {
        if (media.Missing != null) return;
        var root = Directory.CreateTempSubdirectory("reelprep-plexv-").FullName;
        try
        {
            await MakeAll(root);
            var chain = Chain(new PlexCheckOptions());
            var result = await Analyzer.AnalyzeAsync(root, chain, media.Tools);
            FilePlan P(string name) => result.Plans.Single(p => Path.GetFileName(p.Path) == name);

            Assert.Equal(FileAction.NoChange, P("Good (2020).mkv").Stages[0].Action);
            foreach (var name in new[] { "Old (1999).mkv", "Deep (2021).mkv", "Xvid (2005).avi" })
            {
                var plan = P(name);
                Assert.Equal(FileAction.Rewrite, plan.Stages[0].Action);
                Assert.False(plan.WontDirectPlay, name + ": " + string.Join("; ", plan.PlexIssues));
                Assert.Contains(plan.Changes(), c => c.Contains("Convert to H.264"));
            }
            Assert.EndsWith(".mkv", P("Xvid (2005).avi").OutputPath);

            var runner = new Runner(chain, media.Tools, root, new RunSettings(), null);
            foreach (var name in new[] { "Old (1999).mkv", "Deep (2021).mkv", "Xvid (2005).avi" })
            {
                var done = await runner.RunFileAsync(P(name), CancellationToken.None);
                Assert.True(done.Ok, name + ": " + done.Message);
                var after = await FfprobeProbe.ProbeAsync(media.Tools.PathOf(ToolId.Ffprobe), done.Output);
                var v = Assert.Single(after.Video);
                Assert.Equal("h264", v.Codec);
                Assert.Equal("yuv420p", v.PixelFormat);
                Assert.Equal(320, v.Width);
                Assert.Equal(name.EndsWith(".avi") ? "mp3" : "aac", Assert.Single(after.Audio).Codec);
                Assert.Empty(PlexRules.Issues(after, new PlexCheckOptions()));
                Assert.InRange(after.DurationSeconds, 2.5, 3.5);
            }
            Assert.False(File.Exists(Path.Join(root, "Xvid (2005).avi")));
            Assert.True(File.Exists(Path.Join(root, "Xvid (2005).mkv")));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public void Encodes_at_the_original_bitrate()
    {
        MediaInfo Info(Track v, long size = 0) => new() { Path = "a.avi", Size = size, DurationSeconds = 1000, Tracks = [v] };
        Track V(string codec, long bps, int h = 480) => new() { Id = 0, TypeIndex = 0, Type = TrackType.Video, Codec = codec, BitRate = bps, Width = 640, Height = h };
        Assert.Equal(1800, VideoEncode.TargetKbps(V("mpeg4", 1_800_000), Info(V("mpeg4", 1_800_000)), VideoFormat.H264));
        Assert.Equal(4000, VideoEncode.TargetKbps(V("mpeg2video", 8_000_000), Info(V("mpeg2video", 8_000_000)), VideoFormat.H264)); // capped for SD
        Assert.Equal(300, VideoEncode.TargetKbps(V("mpeg4", 100_000), Info(V("mpeg4", 100_000)), VideoFormat.H264));
        // No bitrate stored: worked out from the size (1,000 s, 250 MB → 2,000 kb/s less overhead).
        var unknown = V("mpeg4", 0);
        Assert.InRange(VideoEncode.TargetKbps(unknown, Info(unknown, 250_000_000), VideoFormat.H264), 1850, 2000);
        Assert.Null(VideoEncode.Reason(V("h264", 0)));
        Assert.NotNull(VideoEncode.Reason(V("mpeg4", 0)));
    }

    [Fact]
    public void Uses_nvenc_and_falls_back_to_the_cpu()
    {
        var v = new Track { Id = 0, TypeIndex = 0, Type = TrackType.Video, Codec = "mpeg4", BitRate = 1_500_000, Width = 640, Height = 272 };
        var info = new MediaInfo { Path = @"C:\x\Film.avi", Size = 19_300_000, DurationSeconds = 100, Container = "avi", Tracks = [v] };
        var task = new PlexCheckTask();
        var plan = task.Plan(info, new PlexCheckOptions());
        Assert.Equal(FileAction.Rewrite, plan.Action);
        var step = task.Steps(plan, new PlexCheckOptions(), @"C:\x\out.mkv").Single(s => s.Progress == ProgressKind.Ffmpeg);
        Assert.Contains("h264_nvenc", step.Args);
        Assert.Contains("1500k", step.Args);
        Assert.Contains("libx264", step.Fallback!.Args);
        Assert.Contains(step.FallbackOn!, e => e == "nvenc");
        var off = task.Plan(info, new PlexCheckOptions { ConvertVideo = false });
        Assert.Equal(FileAction.NoChange, off.Action);
        Assert.True(off.WontDirectPlay);
    }

    private static TaskChain Chain(PlexCheckOptions o) => new([
        new ChainStep(new PlexCheckTask(), o),
        new ChainStep(new AudioConverterTask(), new AudioOptions()),
        new ChainStep(new LightCleanerTask(), new CleanerOptions()),
    ]);

    private async Task MakeAll(string root)
    {
        async Task Make(string name, string audio, params string[] video)
        {
            var r = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg),
            [
                "-v", "error", "-f", "lavfi", "-i", "testsrc=duration=3:size=320x240:rate=25", "-f", "lavfi", "-i", "sine=duration=3",
                .. video, "-c:a", audio, "-metadata:s:a:0", "language=eng", Path.Join(root, name),
            ]);
            Assert.True(r.Ok, r.All);
        }
        await Make("Good (2020).mkv", "libopus", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p");
        await Make("Old (1999).mkv", "libopus", "-c:v", "mpeg2video");
        await Make("Deep (2021).mkv", "libopus", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p10le");
        await Make("Xvid (2005).avi", "libmp3lame", "-c:v", "mpeg4", "-vtag", "XVID", "-b:v", "800k");
    }
}

