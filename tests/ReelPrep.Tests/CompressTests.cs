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

    /// <summary>An unknown name would reset every saved setting.</summary>
    [Fact]
    public void Settings_from_before_the_preset_was_called_Medium_still_load()
    {
        var json = new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        Assert.Equal(CompressPreset.Medium, System.Text.Json.JsonSerializer.Deserialize<CompressOptions>("{\"Preset\":\"Library\"}", json)!.Preset);
        foreach (var p in Enum.GetValues<CompressPreset>())
            Assert.Equal(p, System.Text.Json.JsonSerializer.Deserialize<CompressPreset>(System.Text.Json.JsonSerializer.Serialize(p, json), json));
    }

    [Fact]
    public void Keeps_one_main_track_per_chosen_language_and_commentary()
    {
        var p = Plan(Video(1920, 1080), Sound(1, "eng"), Sound(2, "eng", "ac3", 6, 640_000), Sound(3, "jpn"), Sound(4, "eng", "ac3", 2, 192_000, "Director's Commentary"));
        Assert.Equal([1, 4], p.Audio.Select(a => a.Track.Id));
        Assert.Equal((8, 448, false), (p.Audio[0].Channels, p.Audio[0].Kbps, p.Audio[0].Copy));
        Assert.True(p.Audio[1].Commentary);
    }

    [Theory]
    [InlineData(8, 8, 448)]
    [InlineData(6, 6, 320)]
    [InlineData(2, 2, 256)]
    [InlineData(1, 1, 128)]
    public void Keeps_as_many_speakers_as_the_original(int channels, int kept, int kbps)
    {
        var a = Assert.Single(Plan(Video(1920, 1080), Sound(1, "eng", "truehd", channels, 0)).Audio);
        Assert.Equal((kept, kbps, false), (a.Channels, a.Kbps, a.Copy));
    }

    [Fact]
    public void Height_speakers_go_to_the_back_ones()
    {
        AudioPlan With(string layout) => new(new Track { Id = 1, TypeIndex = 0, Type = TrackType.Audio, Codec = "eac3", Channels = 8, ChannelLayout = layout }, false, 8, 448, false);
        Assert.StartsWith("channelmap=map=0|1|2|3|6|7|4|5", CompressArgs.Speakers(With("5.1.2")));
        Assert.Equal("aformat=channel_layouts=7.1", CompressArgs.Speakers(With("7.1")));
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
        var (best, all) = Search(PresetGoal.Of(CompressPreset.Medium), score, kbps);
        Assert.InRange(best.Score, 94.6, 95.8);
        Assert.InRange(all.Count, 1, QualitySearch.MostTrials);
    }

    [Theory]
    [InlineData(CompressPreset.High, 97, 95.8, 1650)]
    [InlineData(CompressPreset.High, 97, 97.6, 1650)]
    [InlineData(CompressPreset.Ultra, 97.5, 95.8, 1650)]
    public void High_and_Ultra_come_close_to_their_score(CompressPreset preset, double wanted, double score, double kbps)
    {
        var (best, all) = Search(PresetGoal.Of(preset), score, kbps);
        Assert.InRange(best.Score, wanted - 0.15, wanted + 0.4);
        Assert.InRange(all.Count, 1, QualitySearch.MostTrials);
    }

    [Fact]
    public void Each_preset_aims_higher_than_the_one_before()
    {
        var goals = new[] { CompressPreset.Small, CompressPreset.Medium, CompressPreset.High, CompressPreset.Ultra }.Select(PresetGoal.Of).ToList();
        Assert.All(goals.Zip(goals.Skip(1)), p => Assert.True(p.Second.Score > p.First.Score && p.Second.CapKbps > p.First.CapKbps && p.Second.StartQuality < p.First.StartQuality));
    }

    [Fact]
    public void Grainy_film_stays_under_the_limit()
    {
        var goal = PresetGoal.Of(CompressPreset.Medium);
        Assert.InRange(Search(goal, 93, 9000).Best.VideoKbps, goal.CapKbps * 0.85, goal.CapKbps * 1.05);
    }

    [Theory]
    [InlineData(CompressSpeed.Fastest, 7200, 3)]
    [InlineData(CompressSpeed.Fast, 7200, 2)]
    [InlineData(CompressSpeed.Normal, 7200, 1)]
    [InlineData(CompressSpeed.Fastest, 45, 2)]
    [InlineData(CompressSpeed.Fastest, 10, 1)]
    public void Speed_decides_the_number_of_parts(CompressSpeed speed, double seconds, int parts) => Assert.Equal(parts, Parts.CountFor(speed, seconds));

    [Fact]
    public void A_lost_doubled_or_shifted_frame_at_a_join_is_noticed()
    {
        const double f = 1001 / 24000.0;
        var good = Enumerable.Range(0, 100).Select(i => i * f).ToList();
        double cut = 50 * f;
        Assert.Null(Parts.CompareTimes(good, good.Select(t => Math.Round(t, 3)), cut, f));
        Assert.NotNull(Parts.CompareTimes(good, good.Where((_, i) => i != 50), cut, f));
        Assert.NotNull(Parts.CompareTimes(good, good.Append(50.5 * f), cut, f));
        Assert.NotNull(Parts.CompareTimes(good, good.Select((t, i) => i >= 50 ? t + f / 2 : t), cut, f));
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

    /// <summary>The same film in one piece and in three: every frame at the same time, the same sound, the same quality.</summary>
    [Fact]
    public async Task Three_parts_give_the_same_film_as_one()
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        var ct = CancellationToken.None;
        var encoder = await EncoderCheck.DetectAsync(media.Tools, ct);
        if (!encoder.GraphicsCard) return; // only the graphics card works in parts
        string ffmpeg = media.Tools.PathOf(Core.Tools.ToolId.Ffmpeg), ffprobe = media.Tools.PathOf(Core.Tools.ToolId.Ffprobe);
        var dir = Directory.CreateDirectory(Path.Join(media.Copy(), "parts")).FullName;
        var film = Path.Join(dir, "Long Film (2020).mkv");
        // B-frames across keyframes, and a picture that starts a moment after the sound: the hard cases for cutting.
        var made = await Core.Tools.ProcessRunner.RunAsync(ffmpeg, ["-v", "error", "-f", "lavfi", "-i", "sine=440:d=66", "-itsoffset", "0.125", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=24000/1001:d=65",
            "-map", "1:v", "-map", "0:a", "-pix_fmt", "yuv420p10le", "-c:v", "libx265", "-preset", "ultrafast", "-x265-params", "log-level=error:open-gop=1:bframes=4:keyint=60", "-crf", "8", "-c:a", "flac", "-metadata:s:a", "language=eng", film], ct: ct);
        Assert.True(made.Ok, made.Errors);

        var c = new Compressor(media.Tools, encoder);
        var plan = CompressPlan.Make(await c.ProbeAsync(film, ct), new CompressOptions());
        var setting = new EncodeSetting(28);
        string whole = Path.Join(dir, "whole.mkv"), parts = Path.Join(dir, "parts.mkv");
        Assert.True(await c.InPartsAsync(plan, setting, new CompressOptions { Speed = CompressSpeed.Fastest }, 50_000_000, parts, null, ct), c.WhyOnePiece);
        var one = await Core.Tools.ProcessRunner.RunAsync(ffmpeg, CompressArgs.Full(plan, setting, encoder, true, whole), ct: ct);
        Assert.True(one.Ok, one.Errors);
        var joined = await c.ProbeAsync(parts, ct);
        Assert.Null(Compressor.Check(plan, joined));
        static string Tracks(MediaInfo m) => string.Join("\n", m.Tracks.Select(t => $"{t.Type} {t.Codec} {t.Language} {t.Name} {t.Default} {t.Forced} {t.HearingImpaired} {t.Channels}"));
        Assert.Equal(Tracks(await c.ProbeAsync(whole, ct)), Tracks(joined));
        Assert.Contains("eng Audio", Tracks(joined));

        async Task<List<double>> Times(string file, string stream)
        {
            var r = await Core.Tools.ProcessRunner.RunAsync(ffprobe, ["-v", "error", "-select_streams", stream, "-show_entries", "packet=pts_time", "-of", "csv=p=0", file], ct: ct);
            return [.. r.Output.Split('\n').Select(l => l.Trim().TrimEnd(',')).Where(l => l.Length > 0).Select(l => double.Parse(l, System.Globalization.CultureInfo.InvariantCulture)).Order()];
        }
        foreach (var stream in new[] { "v:0", "a:0" })
        {
            var a = await Times(whole, stream);
            var b = await Times(parts, stream);
            Assert.Equal(a.Count, b.Count);
            Assert.All(a.Zip(b), p => Assert.InRange(p.Second - p.First, -0.0025, 0.0025));
        }
    }

    [Fact]
    public async Task Stopping_a_film_in_parts_leaves_nothing_behind()
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        var encoder = await EncoderCheck.DetectAsync(media.Tools, default);
        if (!encoder.GraphicsCard) return;
        var dir = Directory.CreateDirectory(Path.Join(media.Copy(), "stop")).FullName;
        var film = Path.Join(dir, "Stop Film (2020).mkv");
        var made = await Core.Tools.ProcessRunner.RunAsync(media.Tools.PathOf(Core.Tools.ToolId.Ffmpeg),
            ["-v", "error", "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=24:d=120", "-c:v", "libx264", "-preset", "ultrafast", "-g", "48", film]);
        Assert.True(made.Ok, made.Errors);
        long size = new FileInfo(film).Length;
        var c = new Compressor(media.Tools, encoder);
        var o = new CompressOptions { Speed = CompressSpeed.Fastest };
        using var stop = new CancellationTokenSource();
        var r = await c.EncodeAsync(CompressPlan.Make(await c.ProbeAsync(film, default), o), new(28), o, (stage, pct) => { if (stage == "Compressing" && pct > 5) stop.Cancel(); }, stop.Token);
        Assert.Equal(FileOutcome.Stopped, r.Outcome);
        Assert.Equal(size, new FileInfo(film).Length);
        Assert.Single(Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Compressor.WorkDir) && Directory.EnumerateFiles(Compressor.WorkDir, "part*", SearchOption.AllDirectories).Any());
    }
}
