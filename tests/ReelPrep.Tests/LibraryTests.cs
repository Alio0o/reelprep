using ReelPrep.Core.Compress;
using ReelPrep.Core.Library;
using ReelPrep.Core.Media;
using ReelPrep.Core.Tasks;

namespace ReelPrep.Tests;

public class LibraryTests
{
    private const long GB = 1024L * 1024 * 1024;

    private static MediaInfo Video(string path, double minutes, int kbps, string codec = "hevc", int w = 1920, int h = 1080) => new()
    {
        Path = path, DurationSeconds = minutes * 60, Size = (long)((kbps + 320) * 125 * minutes * 60), Container = "matroska,webm",
        Tracks =
        [
            new Track { Id = 0, TypeIndex = 0, Type = TrackType.Video, Codec = codec, Width = w, Height = h, BitRate = kbps * 1000L },
            new Track { Id = 1, TypeIndex = 0, Type = TrackType.Audio, Codec = "aac", Channels = 6, BitRate = 320_000, Language = "eng" },
        ],
    };

    private static Assessment Judge(MediaInfo i, bool episode, Trial? t = null) =>
        Assessor.Assess(i, episode, new CompressOptions(), episode ? CompressPreset.Medium : CompressPreset.High, new PlexCheckOptions(), t);

    private static Priority Alone(MediaInfo i, Trial? t = null) { var a = Judge(i, false, t); Assessor.Rank([a]); return a.Priority; }

    [Fact]
    public void What_Compress_made_is_left_alone_however_big()
    {
        var big = Video(@"X:\Films\Grainy (2020).mkv", 120, 9000);
        Assert.NotEqual(Priority.Leave, Alone(big));
        var a = Assessor.Assess(big, false, new CompressOptions(), CompressPreset.High, new PlexCheckOptions(), made: "Ultra, Fast p4");
        Assessor.Rank([a]);
        Assert.Equal((Priority.Leave, 0L), (a.Priority, a.Saves));
        Assert.Contains("compressed by ReelPrep (Ultra, Fast p4)", a.Why);
    }

    [Fact]
    public void Length_and_bitrate_count_not_size_alone()
    {
        // The same 3 GB: a long film is already tight, a short one is generous.
        var tight = Video(@"X:\Films\Long (2020).mkv", 170, 2200);
        var generous = Video(@"X:\Films\Short (2020).mkv", 40, 10500);
        Assert.InRange(tight.Size / (double)generous.Size, 0.9, 1.1);
        Assert.Equal(Priority.Leave, Alone(tight));
        Assert.Equal(Priority.High, Alone(generous));
    }

    [Fact]
    public void A_blu_ray_is_high_and_a_small_h265_is_left_alone()
    {
        Assert.Equal(Priority.High, Alone(Video(@"X:\Films\Disc (2020).mkv", 120, 28000, "h264")));
        Assert.Equal(Priority.High, Alone(Video(@"X:\Films\Four K (2020).mkv", 120, 45000, "hevc", 3840, 2160)));
        Assert.Equal(Priority.Leave, Alone(Video(@"X:\Films\Small (2020).mkv", 120, 2400)));
        // The older format needs more bits for the same picture.
        Assert.Equal(Priority.Leave, Alone(Video(@"X:\Films\Older (2020).mkv", 120, 3600, "h264")));
    }

    [Fact]
    public void A_lean_file_stays_alone_whatever_a_test_says()
    {
        var a = Judge(Video(@"X:\Films\Small (2020).mkv", 120, 2400), false, new Trial(new(27), 1200, 97, 94));
        Assessor.Rank([a]);
        Assert.True(a.Lean);
        Assert.Equal(0, a.Saves);
        Assert.Equal(Priority.Leave, a.Priority);
    }

    [Fact]
    public void Episodes_add_up_over_a_season()
    {
        var one = Judge(Video(@"X:\TV\Show\Season 1\Show S01E01.mkv", 22, 6000), true);
        Assessor.Rank([one]);
        Assert.NotEqual(Priority.High, one.Priority);
        var season = Enumerable.Range(1, 22).Select(n => Judge(Video($@"X:\TV\Show\Season 1\Show S01E{n:00}.mkv", 22, 6000), true)).ToList();
        Assessor.Rank(season);
        Assert.All(season, a => Assert.Equal(Priority.High, a.Priority));
        Assert.True(season.Sum(a => a.Saves) > 4 * GB);
    }

    [Fact]
    public void A_bitrate_that_cant_be_true_is_not_believed()
    {
        static MediaInfo Says(MediaInfo i, long bitRate) => i with { Tracks = [.. i.Tracks.Select(t => t.Type == TrackType.Video ? t with { BitRate = bitRate } : t)] };
        var real = Video(@"X:\TV\Show\Season 1\Show S01E01.mkv", 45, 5000);
        foreach (var lie in new[] { 900_000L, 40_000_000L })
            Assert.InRange(Judge(Says(real, lie), true).VideoKbps, 4700, 5300);
        Assert.Equal(5000, Judge(real, true).VideoKbps);
        // Sound that takes most of the file, without saying so: the video's own word stands.
        var lossless = Says(Video(@"X:\Films\Disc (2020).mkv", 100, 9000), 5_000_000);
        lossless = lossless with { Tracks = [.. lossless.Tracks.Select(t => t.Type == TrackType.Audio ? t with { BitRate = 0 } : t)] };
        Assert.Equal(5000, Judge(lossless, false).VideoKbps);
    }

    [Theory]
    [InlineData(21)]
    [InlineData(45)]
    [InlineData(60)]
    public void Short_and_long_episodes_at_the_same_bitrate_are_rated_alike(double minutes)
    {
        var season = Enumerable.Range(1, 10).Select(n => Judge(Video($@"X:\TV\Show\Season 1\Show S01E{n:00}.mkv", minutes, 5000), true)).ToList();
        Assessor.Rank(season);
        Assert.All(season, a => Assert.Equal(Priority.High, a.Priority));
    }

    [Fact]
    public void Seasons_are_named_briefly()
    {
        Assert.Equal("Seasons 1–3, 5", Assessor.Seasons(["NCIS Season 5", "NCIS Season 1", "NCIS Season 2", "NCIS Season 3"]));
        Assert.Equal("Seasons 4, 5, 10", Assessor.Seasons(["Friends S04", "Friends S05", "Friends S10"]));
        Assert.Equal("Season 21", Assessor.Seasons(["Show (2005) S21"]));
        Assert.Null(Assessor.Seasons(["Season 1", "Extras"]));
        Assert.Null(Assessor.Seasons([]));
    }

    [Fact]
    public void What_Compress_measured_is_known_from_its_reports()
    {
        var root = Directory.CreateTempSubdirectory("reelprep-tests").FullName;
        try
        {
            var run = Directory.CreateDirectory(Path.Join(root, "runs", "2026-12-29 131839 Compress")).FullName;
            File.WriteAllText(Path.Join(run, "tool-output.log"), """
                Preset: Medium

                ================ X:\TV\Show\Season 2\Show S02E06.mkv ================
                Sample at quality 27.7: 3783 kb/s, score 95.06, worst moments 89.56
                Picked quality 27.7: about 3783 kb/s, score 95.1

                ================ X:\TV\Show\Season 2\Show S02E07.mkv ================
                Picked quality 28.6: about 3956 kb/s, score 23.3
                """);
            File.WriteAllText(Path.Join(run, "summary.csv"), "");
            var h = CompressHistory.Load(root);
            var info = Video(@"X:\TV\Show\Season 2\Show S02E06.mkv", 42, 4200);
            var t = h.Test(info, CompressPreset.Medium);
            Assert.Equal((27.7, 3783.0, 95.1), (t!.Setting.Quality, t.VideoKbps, t.Score));
            Assert.Null(h.Test(info, CompressPreset.Small));
            var a = Judge(info, true, t);
            Assessor.Rank([a]);
            Assert.Equal(Priority.Leave, a.Priority); // Compress left it alone, so it isn't suggested again
            Assert.Null(h.Test(Video(@"X:\TV\Show\Season 2\Show S02E07.mkv", 42, 4200), CompressPreset.Medium)); // a test that went wrong counts for nothing
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void A_test_replaces_the_estimate()
    {
        var info = Video(@"X:\Films\Grain (1980).mkv", 120, 9000);
        var guess = Judge(info, false);
        var tested = Judge(info, false, new Trial(new(27), 6000, 97, 94));
        Assert.True(tested.Saves < guess.Saves);
        Assert.Contains("97/100", Ranked(tested).Why);
        static Assessment Ranked(Assessment a) { Assessor.Rank([a]); return a; }
    }

    [Fact]
    public void Unreadable_length_is_not_judged() =>
        Assert.Equal(Priority.Unknown, Alone(Video(@"X:\Films\Broken.mkv", 0, 5000)));

    [Theory]
    [InlineData(@"X:\TV\Show\Season 1\Show S01E05 - Name.mkv", 45, 1, true)]
    [InlineData(@"X:\TV\Show\Specials\The Making Of.mkv", 45, 1, true)]
    [InlineData(@"X:\TV\Show\3x07.mkv", 22, 1, true)]
    [InlineData(@"X:\Anime\Show\Show - 07.mkv", 24, 12, true)]
    [InlineData(@"X:\Films\A Film (2010)\A Film (2010).mkv", 120, 1, false)]
    [InlineData(@"X:\Films\A Film (2010).mkv", 120, 300, false)]
    public void Films_and_episodes_are_told_apart(string path, double minutes, int siblings, bool episode) =>
        Assert.Equal(episode, Assessor.IsEpisode(path, minutes * 60, siblings));

    [Fact]
    public void Three_episodes_speak_for_a_season_unless_they_disagree()
    {
        Assert.Equal([1, 6, 10], Assessor.Sample(Enumerable.Range(1, 10).ToList()));
        Assert.Equal([1, 2], Assessor.Sample([1, 2]));
        Assert.False(Assessor.Disagree([0.41, 0.45, 0.5]));
        Assert.True(Assessor.Disagree([0.23, 0.41, 0.55]));
    }

    [Fact]
    public void A_saved_check_keeps_tests_only_for_unchanged_files()
    {
        var when = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var trial = new Trial(new(30), 1800, 95, 92);
        LibraryFile File(string p, long size) => new() { Path = p, Size = size, ModifiedUtc = when };
        var root = @"X:\Check " + Guid.NewGuid().ToString("N");
        var first = new LibraryReport { Root = root, CheckedUtc = when, Files = [File("a", 1), File("b", 2)] };
        foreach (var f in first.Files) (f.Trials, f.ToCompress) = (new() { [CompressPreset.Medium] = trial }, true);
        first.Save();
        var loaded = LibraryReport.Load(root)!;
        var again = new LibraryReport { Root = root, Files = [File("a", 1), File("b", 3), File("c", 1)] };
        again.TakeOver(loaded);
        Assert.Equal(trial, again.Files[0].Trials![CompressPreset.Medium]);
        Assert.True(again.Files[0].ToCompress);
        Assert.Null(again.Files[1].Trials);
        Assert.False(again.Files[1].ToCompress);
    }
}
