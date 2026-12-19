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
        Assert.Contains(Issues(@"C:\m\F.mkv", o, V("h264"), A("aac"), S("hdmv_pgs_subtitle")), i => i.StartsWith("PGS subtitles"));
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

    /// <summary>On real files: Opus audio is not flagged (the converter fixes it), MPEG-2 and 10-bit H.264 are, and the
    /// run goes through the converter and the cleaner as usual.</summary>
    [Fact]
    public async Task Flags_what_still_transcodes_after_the_run()
    {
        if (media.Missing != null) return;
        var root = Directory.CreateTempSubdirectory("reelprep-plex-").FullName;
        try
        {
            async Task Make(string name, params string[] video)
            {
                var r = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg),
                [
                    "-v", "error", "-f", "lavfi", "-i", "testsrc=duration=3:size=320x240:rate=25", "-f", "lavfi", "-i", "sine=duration=3",
                    .. video, "-c:a", "libopus", "-metadata:s:a:0", "language=eng", Path.Join(root, name),
                ]);
                Assert.True(r.Ok, r.All);
            }
            await Make("Good (2020).mkv", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p");
            await Make("Old (1999).mkv", "-c:v", "mpeg2video");
            await Make("Deep (2021).mkv", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p10le");

            var chain = new TaskChain([
                new ChainStep(new PlexCheckTask(), new PlexCheckOptions()),
                new ChainStep(new AudioConverterTask(), new AudioOptions()),
                new ChainStep(new LightCleanerTask(), new CleanerOptions()),
            ]);
            var result = await Analyzer.AnalyzeAsync(root, chain, media.Tools);
            FilePlan P(string name) => result.Plans.Single(p => Path.GetFileName(p.Path) == name);

            Assert.False(P("Good (2020).mkv").WontDirectPlay, string.Join("; ", P("Good (2020).mkv").PlexIssues));
            Assert.Equal(FileAction.Rewrite, P("Good (2020).mkv").Action); // Opus → AAC
            Assert.Contains(P("Old (1999).mkv").PlexIssues, i => i.StartsWith("MPEG-2"));
            Assert.Contains(P("Deep (2021).mkv").PlexIssues, i => i.StartsWith("10-bit H.264"));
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
}
