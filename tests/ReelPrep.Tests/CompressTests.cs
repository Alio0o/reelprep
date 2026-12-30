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
    private static (Trial Best, List<Trial> All) Search(PresetGoal goal, double scoreAt30, double kbpsAt30, double perStep = 0.55)
    {
        var trials = new List<Trial>();
        while (QualitySearch.Next(goal, trials) is { } q)
            trials.Add(new Trial(new(q), kbpsAt30 * Math.Exp(-0.13 * (q - 30)), scoreAt30 - perStep * (q - 30), 0));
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

    /// <summary>The setting picked must really land on the score, in gentle and steep films, wherever the search starts, and starting near takes one trial.</summary>
    [Theory]
    [InlineData(CompressPreset.Medium, 0.35)]
    [InlineData(CompressPreset.Medium, 0.45)]
    [InlineData(CompressPreset.Medium, 0.55)]
    [InlineData(CompressPreset.High, 0.3)]
    [InlineData(CompressPreset.High, 0.5)]
    public void Search_lands_on_the_score(CompressPreset preset, double perStep)
    {
        var goal = PresetGoal.Of(preset);
        foreach (var fits in new[] { 26.0, 28, 30, 32, 34, 36 }) // the setting that gives exactly the wanted score
        {
            double at30 = goal.Score + perStep * (fits - 30);
            foreach (var start in new[] { goal.StartQuality, fits - 1, fits + 1 })
            {
                var (best, all) = Search(goal with { StartQuality = start }, at30, 1800, perStep);
                double real = at30 - perStep * (best.Setting.Quality - 30);
                Assert.InRange(real, goal.Score - 0.2, goal.Score + 0.2);
                Assert.InRange(best.VideoKbps / (1800 * Math.Exp(-0.13 * (best.Setting.Quality - 30))), 0.95, 1.05);
                if (preset == CompressPreset.Medium && start != goal.StartQuality) Assert.Single(all);
            }
        }
    }

    [Fact]
    public void Everyone_starts_with_every_video_tested()
    {
        Assert.False(new CompressOptions().TestFirstOnly);
        Assert.False(System.Text.Json.JsonSerializer.Deserialize<CompressOptions>("""{"TestFirstOnly":true}""")!.TestFirstOnly); // saved before 1.5
        var o = System.Text.Json.JsonSerializer.Serialize(new CompressOptions { TestFirstOnly = true });
        Assert.True(System.Text.Json.JsonSerializer.Deserialize<CompressOptions>(o)!.TestFirstOnly);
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

    [Fact]
    public void Speed_changes_the_effort_not_the_jump_points()
    {
        var fast = CompressArgs.Encoder(new(30), Card, true, CompressSpeed.Fast);
        foreach (var (speed, level, passes) in new[] { (CompressSpeed.Fast, "p4", "disabled"), (CompressSpeed.Medium, "p5", "disabled"), (CompressSpeed.Slow, "p7", "fullres") })
        {
            var a = CompressArgs.Encoder(new(30), Card, true, speed);
            Assert.Equal((level, passes, "uhq", "48"), (a[a.IndexOf("-preset") + 1], a[a.IndexOf("-multipass") + 1], a[a.IndexOf("-tune") + 1], a[a.IndexOf("-g") + 1]));
            // A card without the best mode always works at p7, and the processor has no such levels.
            Assert.Contains("p7", CompressArgs.Encoder(new(30), Card with { BestTune = false }, true, speed));
            Assert.Contains("medium", CompressArgs.Encoder(new(30), Card, false, speed));
        }
        Assert.Equal(CompressArgs.Encoder(new(30), Card, true, CompressSpeed.Fastest), fast);
    }

    [Theory]
    [InlineData("Normal", CompressSpeed.Slow, "p7")]
    [InlineData("Fast", CompressSpeed.Fast, "p4")]
    [InlineData("Fastest", CompressSpeed.Fastest, "p4")]
    [InlineData("Medium", CompressSpeed.Medium, "p5")]
    public void Saved_speeds_still_load(string saved, CompressSpeed speed, string level)
    {
        var json = new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        var o = System.Text.Json.JsonSerializer.Deserialize<CompressOptions>($$"""{"Speed":"{{saved}}"}""", json)!;
        Assert.Equal(speed, o.Speed);
        Assert.Equal(level, CompressArgs.CardEffort(o.Speed, true).Level);
        Assert.Contains($"\"{saved}\"", System.Text.Json.JsonSerializer.Serialize(o, json));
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

    /// <summary>Many files claim 23.81 pictures a second (42 ms each) and run at 23.976. Fitted to the claim, one is lost every 6 seconds.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_wrong_frame_rate_loses_no_picture(bool card)
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        var enc = await EncoderCheck.DetectAsync(media.Tools, default);
        if (card && !enc.GraphicsCard) return;
        var dir = Directory.CreateDirectory(Path.Join(media.Copy(), "rate" + card)).FullName;
        string plain = Path.Join(dir, "plain.mkv"), film = Path.Join(dir, "Wrong Rate (2004).mkv");
        async Task<string> Run(Core.Tools.ToolId tool, params string[] a) { var r = await Core.Tools.ProcessRunner.RunAsync(media.Tools.PathOf(tool), a); Assert.True(r.Ok, r.All); return r.Output; }
        await Run(Core.Tools.ToolId.Ffmpeg, "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=480x270:r=24000/1001:d=60,noise=alls=3:allf=t", "-f", "lavfi", "-i", "sine=d=60",
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "8", "-c:a", "ac3", plain);
        File.Copy(plain, film);
        await Run(Core.Tools.ToolId.Mkvpropedit, film, "--edit", "track:v1", "--set", "default-duration=42000000");
        async Task<List<string>> Times(string f) => [.. (await Run(Core.Tools.ToolId.Ffprobe, "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0", f))
            .Split('\n').Select(l => l.Trim().Trim(',')).Where(l => l.Length > 0).Order(StringComparer.Ordinal)];
        var before = await Times(film);
        Assert.Contains("500/21", await Run(Core.Tools.ToolId.Ffprobe, "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=r_frame_rate", "-of", "csv=p=0", film));

        var c = new Compressor(media.Tools, enc);
        var o = new CompressOptions { Encoder = card ? EncoderChoice.GraphicsCard : EncoderChoice.Processor };
        var plan = CompressPlan.Make(await c.ProbeAsync(film, default), o);
        var (best, _) = await c.TestAsync(plan, o, null, default);
        Assert.InRange(best.Score, 85, 100);
        var r = await c.EncodeAsync(plan, best.Setting, o, null, default);
        Assert.True(r.Outcome == FileOutcome.Replaced, r.Message);
        Assert.Equal(before, await Times(film));
    }

    /// <summary>Films as they come: black just before scenes, and sound that goes on long after the last picture. Neither is a fault.</summary>
    [Fact]
    public async Task Black_moments_and_sound_after_the_last_picture_are_no_fault()
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        var film = Path.Join(Directory.CreateDirectory(Path.Join(media.Copy(), "odd")).FullName, "Odd Film (2020).mkv");
        var made = await Core.Tools.ProcessRunner.RunAsync(media.Tools.PathOf(Core.Tools.ToolId.Ffmpeg),
            ["-v", "error", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=24:d=30,noise=alls=30:allf=t,drawbox=c=black:t=fill:enable='lt(mod(n,48),12)'", "-f", "lavfi", "-i", "sine=d=50",
             "-c:v", "libx264", "-preset", "ultrafast", "-crf", "4", "-c:a", "ac3", film]);
        Assert.True(made.Ok, made.Errors);
        var c = new Compressor(media.Tools, await EncoderCheck.DetectAsync(media.Tools, default));
        var o = new CompressOptions();
        var r = await c.EncodeAsync(CompressPlan.Make(await c.ProbeAsync(film, default), o), new EncodeSetting(32), o, null, default);
        Assert.True(r.Outcome == FileOutcome.Replaced, r.Message);
    }

    /// <summary>A season's first video can need far more bits than the others for the same quality; they mustn't be judged by its size.</summary>
    [Fact]
    public async Task A_quieter_episode_is_judged_by_its_own_size()
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        var dir = Directory.CreateDirectory(Path.Join(media.Copy(), "sizes")).FullName;
        async Task<string> Film(string name, string source)
        {
            var file = Path.Join(dir, name);
            var r = await Core.Tools.ProcessRunner.RunAsync(media.Tools.PathOf(Core.Tools.ToolId.Ffmpeg),
                ["-v", "error", "-f", "lavfi", "-i", source, "-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", file]);
            Assert.True(r.Ok, r.Errors);
            return file;
        }
        var c = new Compressor(media.Tools, await EncoderCheck.DetectAsync(media.Tools, default));
        var o = new CompressOptions();
        var busy = CompressPlan.Make(await c.ProbeAsync(await Film("busy.mkv", "testsrc2=s=640x360:r=24:d=20,noise=alls=40:allf=t"), default), o);
        var quiet = CompressPlan.Make(await c.ProbeAsync(await Film("quiet.mkv", "testsrc2=s=640x360:r=24:d=20"), default), o);
        var first = await c.SizeAsync(busy, new Trial(new EncodeSetting(30), 0, 95, 90), o, null, default);
        var other = await c.SizeAsync(quiet, first, o, null, default);
        Assert.True(other.VideoKbps < first.VideoKbps / 2, $"{first.VideoKbps:0} and {other.VideoKbps:0} kb/s");
        Assert.Equal((first.Setting, first.Score), (other.Setting, other.Score));
        Assert.Equal(first with { Setting = new(0, 2000) }, await c.SizeAsync(quiet, first with { Setting = new(0, 2000) }, o, null, default));
    }

    /// <summary>Grain costs a lot of bitrate: a limit keeps such a video small, and leaves a clean one as it was.</summary>
    [Theory]
    [InlineData(EncoderChoice.GraphicsCard, "testsrc2=s=640x360:r=24:d=20,noise=alls=12:allf=t", "testsrc2=s=640x360:r=24:d=20")]
    [InlineData(EncoderChoice.Processor, "testsrc2=s=640x360:r=24:d=8", "smptebars=s=640x360:r=24:d=8")] // smooths made-up grain away: movement instead
    public async Task A_bitrate_limit_holds_for_grain_and_leaves_clean_videos_alone(EncoderChoice with, string costly, string cheap)
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        var encoder = await EncoderCheck.DetectAsync(media.Tools, default);
        if (with == EncoderChoice.GraphicsCard && !encoder.UsesCard(with)) return; // no card here (GitHub)
        var dir = Directory.CreateDirectory(Path.Join(media.Copy(), "limit")).FullName;
        async Task<CompressPlan> Film(Compressor c, string name, string source)
        {
            var file = Path.Join(dir, name);
            var r = await Core.Tools.ProcessRunner.RunAsync(media.Tools.PathOf(Core.Tools.ToolId.Ffmpeg),
                ["-v", "error", "-f", "lavfi", "-i", source, "-c:v", "libx264", "-preset", "ultrafast", "-crf", "8", file]);
            Assert.True(r.Ok, r.Errors);
            return CompressPlan.Make(await c.ProbeAsync(file, default), new CompressOptions());
        }
        var c = new Compressor(media.Tools, encoder);
        var (grainy, clean) = (await Film(c, "grainy.mkv", costly), await Film(c, "clean.mkv", cheap));
        var free = new CompressOptions { Encoder = with };
        var (wild, _) = await c.TestAsync(grainy, free, null, default);
        var (calm, _) = await c.TestAsync(clean, free, null, default);
        int limit = (int)(wild.VideoKbps * 0.7);
        Assert.True(calm.VideoKbps < limit * 0.9, $"grainy {wild.VideoKbps:0}, clean {calm.VideoKbps:0} kb/s");

        var o = new CompressOptions { MaxKbps = limit, Encoder = with };
        var (held, _) = await c.TestAsync(grainy, o, null, default);
        Assert.True(held.VideoKbps >= limit * 0.8 && held.VideoKbps <= limit * 1.03, $"limit {limit}: free {wild}, held {held}");
        Assert.True(held.Score < wild.Score);
        var (same, _) = await c.TestAsync(clean, o, null, default);
        Assert.Equal((calm.Setting, calm.VideoKbps), (same.Setting, same.VideoKbps));

        // A setting taken over from another video, or used without a test, is brought under it too.
        var sized = await c.SizeAsync(grainy, wild, o, null, default);
        Assert.InRange(sized.VideoKbps, limit * 0.8, limit * 1.03);
        Assert.Equal(calm.Setting, (await c.SizeAsync(clean, calm, o, null, default)).Setting);
    }

    /// <summary>The numbers measured on a grainy episode: two trials around the limit are enough, and the result keeps to it.</summary>
    [Fact]
    public void Two_trials_around_the_limit_are_enough()
    {
        var goal = new PresetGoal(95, 2910, 30.5);
        List<Trial> trials = [new(new(30.5), 2591, 93.99, 85.45), new(new(29.6), 3021, 94.58, 86.88)];
        Assert.Null(QualitySearch.Next(goal, trials));
        var best = QualitySearch.Best(goal, trials);
        Assert.InRange(best.Setting.Quality, 29.8, 29.9); // measured: 2937 kb/s and 94.45 at 29.9
        Assert.InRange(best.VideoKbps, 2840, 2910);
        Assert.InRange(best.Score, 94.35, 94.5);
    }

    [Fact]
    public void The_limit_only_ever_lowers()
    {
        var info = new MediaInfo { Path = @"X:\a.mkv", Size = 4_000_000_000, DurationSeconds = 3600, Tracks = [new Track { Id = 0, TypeIndex = 0, Type = TrackType.Video, Codec = "h264", Width = 1920, Height = 1080, BitRate = 8_000_000 }] };
        var plan = CompressPlan.Make(info, new CompressOptions());
        int Cap(CompressPreset p, int max) => Compressor.Goal(plan, new CompressOptions { Preset = p, MaxKbps = max }).CapKbps;
        Assert.Equal(4000, Cap(CompressPreset.Medium, 0));
        Assert.Equal(2910, Cap(CompressPreset.Medium, 3000));
        Assert.Equal(4000, Cap(CompressPreset.Medium, 9000));
        Assert.Equal(2200, Cap(CompressPreset.Small, 3000));
        Assert.Equal(3000, new CompressOptions { MaxKbps = 3000 }.Clone().MaxKbps);
    }

    [Fact]
    public async Task Stopping_leaves_nothing_behind()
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
        var o = new CompressOptions();
        using var stop = new CancellationTokenSource();
        var r = await c.EncodeAsync(CompressPlan.Make(await c.ProbeAsync(film, default), o), new(28), o, (stage, pct) => { if (stage == "Compressing" && pct > 5) stop.Cancel(); }, stop.Token);
        Assert.Equal(FileOutcome.Stopped, r.Outcome);
        Assert.Equal(size, new FileInfo(film).Length);
        Assert.Single(Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Compressor.WorkDir) && Directory.EnumerateFiles(Compressor.WorkDir, "*", SearchOption.AllDirectories).Any());
    }
}
