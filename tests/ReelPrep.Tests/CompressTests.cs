using ReelPrep.Core.Compress;
using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Tasks;

namespace ReelPrep.Tests;

public class CompressPlanTests
{
    private static readonly EncoderInfo Card = new(true, true, true, "Card"), NoCard = new(false, false, false, null);

    private static Track Video(int w, int h, string? transfer = null) =>
        new() { Id = 0, TypeIndex = 0, Type = TrackType.Video, Codec = "hevc", Width = w, Height = h, ColorTransfer = transfer, BitRate = 40_000_000 };

    private static Track Sound(int id, string lang, string codec = "truehd", int ch = 8, long rate = 4_000_000, string? name = null) =>
        new() { Id = id, TypeIndex = id - 1, Type = TrackType.Audio, Codec = codec, Channels = ch, Language = lang, BitRate = rate, Name = name };

    private static Track Sub(int id, string lang, string codec) => new() { Id = id, TypeIndex = 0, Type = TrackType.Subtitle, Codec = codec, Language = lang };

    private static CompressPlan Plan(params Track[] tracks) =>
        CompressPlan.Make(new MediaInfo { Path = @"C:\x\Film (2020).mp4", Size = 40_000_000_000, DurationSeconds = 7200, Tracks = [.. tracks] }, new CompressOptions());

    [Theory]
    [InlineData(3840, 2160, 1920, 1080)]
    [InlineData(3840, 1600, 1920, 800)]
    [InlineData(1920, 1088, 1920, 1088)]
    [InlineData(1280, 720, 1280, 720)]
    [InlineData(2880, 2160, 1440, 1080)]
    public void Fits_1080p_and_never_enlarges(int w, int h, int toW, int toH)
    {
        var p = Plan(Video(w, h));
        Assert.Equal((toW, toH), (p.Width, p.Height));
        Assert.EndsWith("Film (2020).mkv", p.OutputPath);
    }

    [Fact]
    public void Keeps_one_main_track_per_chosen_language_and_commentary()
    {
        var p = Plan(Video(1920, 1080), Sound(1, "eng"), Sound(2, "eng", "ac3", 6, 640_000), Sound(3, "jpn"), Sound(4, "eng", "ac3", 2, 192_000, "Director's Commentary"));
        Assert.Equal([1, 4], p.Audio.Select(a => a.Track.Id));
        Assert.Equal((6, 320, false), (p.Audio[0].Channels, p.Audio[0].Kbps, p.Audio[0].Copy));
        Assert.True(p.Audio[1].Commentary);
    }

    [Fact]
    public void Never_leaves_a_film_without_sound() =>
        Assert.Equal(1, Assert.Single(Plan(Video(1920, 1080), Sound(1, "jpn")).Audio).Track.Id);

    [Fact]
    public void Small_sound_Plex_plays_is_copied()
    {
        Assert.True(Assert.Single(Plan(Video(1920, 1080), Sound(1, "eng", "ac3", 6, 384_000)).Audio).Copy);
        Assert.False(Assert.Single(Plan(Video(1920, 1080), Sound(1, "eng", "opus", 6, 200_000)).Audio).Copy);
    }

    [Fact]
    public void Picture_subtitles_only_where_there_is_no_text()
    {
        Assert.Equal([2], Plan(Video(1920, 1080), Sub(1, "eng", "hdmv_pgs_subtitle"), Sub(2, "eng", "subrip"), Sub(3, "fre", "subrip")).Subtitles.Select(s => s.Track.Id));
        Assert.Equal([1], Plan(Video(1920, 1080), Sub(1, "eng", "hdmv_pgs_subtitle")).Subtitles.Select(s => s.Track.Id));
    }

    [Fact]
    public void Hdr_becomes_normal_colour_with_or_without_a_card()
    {
        var p = Plan(Video(3840, 2160, "smpte2084"));
        Assert.Contains("libplacebo", CompressArgs.Filters(p, Card));
        Assert.Contains("tonemap", CompressArgs.Filters(p, NoCard));
        Assert.DoesNotContain("tonemap", CompressArgs.Filters(Plan(Video(3840, 2160)), NoCard));
    }

    [Fact]
    public void Card_first_processor_when_there_is_none()
    {
        Assert.True(Card.UsesCard(EncoderChoice.Auto));
        Assert.False(Card.UsesCard(EncoderChoice.Processor));
        Assert.False(NoCard.UsesCard(EncoderChoice.Auto));
        Assert.Contains("recommended", NoCard.Describe(EncoderChoice.Auto));
        Assert.Contains("hevc_nvenc", CompressArgs.Encoder(new(30), Card, true));
        Assert.Contains("libx265", CompressArgs.Encoder(new(30), NoCard, false));
        Assert.Contains("1800k", CompressArgs.Encoder(new(0, 1800), Card, true));
    }

    /// <summary>A made-up film: the score falls and the bitrate shrinks as the quality number goes up.</summary>
    private static (Trial Best, List<Trial> All) Search(PresetGoal goal, double scoreAt30, double kbpsAt30)
    {
        var trials = new List<Trial>();
        while (QualitySearch.Next(goal, trials) is { } q)
            trials.Add(new Trial(new(q), kbpsAt30 * Math.Exp(-0.13 * (q - 30)), scoreAt30 - 0.55 * (q - 30), 0));
        return (QualitySearch.Best(goal, trials), trials);
    }

    [Theory]
    [InlineData(96.4, 1600)]
    [InlineData(98.5, 1500)]
    [InlineData(94, 1500)]
    public void Search_reaches_the_wanted_score(double score, double kbps)
    {
        var (best, all) = Search(PresetGoal.Of(CompressPreset.Library), score, kbps);
        Assert.InRange(best.Score, 95.6, 96.8);
        Assert.InRange(all.Count, 1, QualitySearch.MostTrials);
    }

    [Fact]
    public void Grainy_film_stays_under_the_limit()
    {
        var goal = PresetGoal.Of(CompressPreset.Library);
        Assert.InRange(Search(goal, 93, 9000).Best.VideoKbps, goal.CapKbps * 0.85, goal.CapKbps * 1.05);
    }
}

[Collection("media")]
public class CompressRunTests(MediaFixture media)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Measures_compresses_and_replaces(bool keep)
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        var ct = CancellationToken.None;
        var dir = media.Copy();
        var file = Directory.EnumerateFiles(dir, "Multi Language*.mkv", SearchOption.AllDirectories).First();
        // Something worth compressing: the test videos are tiny already.
        var big = Path.Join(Path.GetDirectoryName(file), "Big Film (2021).mkv");
        var made = await Core.Tools.ProcessRunner.RunAsync(media.Tools.PathOf(Core.Tools.ToolId.Ffmpeg),
            ["-v", "error", "-i", file, "-map", "0:v:0", "-map", "0:a", "-vf", "scale=640:360", "-c:v", "libx264", "-crf", "1", "-c:a", "flac", big], ct: ct);
        Assert.True(made.Ok, made.Errors);
        long before = new FileInfo(big).Length;

        var c = new Compressor(media.Tools, await EncoderCheck.DetectAsync(media.Tools, ct));
        var o = new CompressOptions { KeepOriginals = keep };
        var plan = CompressPlan.Make(await c.ProbeAsync(big, ct), o);
        var (best, _) = await c.TestAsync(plan, o, null, ct);
        Assert.InRange(best.Score, 60, 100);
        var r = await c.EncodeAsync(plan, best.Setting, o, null, ct);
        Assert.True(r.Outcome == FileOutcome.Replaced, r.Message);
        Assert.True(new FileInfo(big).Length < before);
        Assert.Equal("hevc", (await c.ProbeAsync(big, ct)).Video.Single().Codec);
        Assert.Equal(keep, r.KeptAt != null && File.Exists(r.KeptAt));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(big)!, "*" + Core.Paths.PartialSuffix));
    }
}
