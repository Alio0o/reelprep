using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Tests;

/// <summary>
/// The light cleaner's "What to clean" ticks. Each one turned off leaves that part of the file alone; with "Remove other
/// subtitles" off, a file that only needs new labels is a quick header edit instead of a rewrite.
/// </summary>
[Collection("media")]
public sealed class CleanerChoicesTests(MediaFixture media)
{
    private static MediaInfo File() => new()
    {
        Path = @"C:\v\Show - S01E01.mkv", Container = "Matroska", DurationSeconds = 1400, Size = 1_000_000,
        Title = "Show.S01E01.1080p.WEB", GlobalTagEntries = 3,
        Tracks =
        [
            new() { Id = 0, Number = 1, TypeIndex = 0, Type = TrackType.Video, Codec = "HEVC", Language = "jpn", Name = "[Group] x265" },
            new() { Id = 1, Number = 2, TypeIndex = 0, Type = TrackType.Audio, Codec = "AAC", Channels = 2, Language = "jpn", Name = "Japanese" },
            new() { Id = 2, Number = 3, TypeIndex = 1, Type = TrackType.Audio, Codec = "AAC", Channels = 2, Language = "eng", Name = "English Dub" },
            new() { Id = 3, Number = 4, TypeIndex = 0, Type = TrackType.Subtitle, Codec = "SubStationAlpha", Language = "eng", Name = "English" },
            new() { Id = 4, Number = 5, TypeIndex = 1, Type = TrackType.Subtitle, Codec = "SubStationAlpha", Language = "ger", Name = "German" },
        ],
    };

    private static FilePlan Plan(Action<CleanerOptions> set)
    {
        var o = new CleanerOptions();
        set(o);
        return new LightCleanerTask().Plan(File(), o);
    }

    private static TrackAction Action(FilePlan p, int id) => p.Tracks.Single(c => c.Track.Id == id).Action;

    [Fact]
    public void An_MP4_that_only_needs_labels_is_left_alone()
    {
        var f = File();
        var mp4 = new MediaInfo { Path = @"C:\v\Show - S01E01.mp4", Container = "MP4/QuickTime", DurationSeconds = f.DurationSeconds, Size = f.Size, Title = f.Title, GlobalTagEntries = f.GlobalTagEntries, Tracks = f.Tracks };
        var p = new LightCleanerTask().Plan(mp4, new CleanerOptions { RemoveOtherAudio = false, RemoveOtherSubtitles = false });
        Assert.Equal(FileAction.NoChange, p.Action);
        var dropping = new LightCleanerTask().Plan(mp4, new CleanerOptions());
        Assert.Equal((FileAction.Rewrite, mp4.Path), (dropping.Action, dropping.OutputPath));
    }

    [Fact]
    public void Everything_on_removes_tracks_and_tidies()
    {
        var p = Plan(_ => { });
        Assert.Equal(FileAction.Rewrite, p.Action);
        Assert.Equal(TrackAction.Drop, Action(p, 1));
        Assert.Equal(TrackAction.Drop, Action(p, 4));
        Assert.NotNull(p.NewTitle);
        Assert.True(p.RemoveTags);
        Assert.Contains(p.Tracks, c => c.Relabels);
    }

    [Fact]
    public void Remove_other_subtitles_off_keeps_every_subtitle()
    {
        var p = Plan(o => o.RemoveOtherSubtitles = false);
        Assert.Equal(TrackAction.Keep, Action(p, 4));
        Assert.Contains("turned off", p.Tracks.Single(c => c.Track.Id == 4).Why);
        Assert.Equal(TrackAction.Drop, Action(p, 1)); // audio still cleaned
        Assert.Equal(FileAction.Rewrite, p.Action);
    }

    [Fact]
    public void With_no_removals_a_file_that_only_needs_labels_is_a_header_edit()
    {
        var p = Plan(o => { o.RemoveOtherSubtitles = false; o.RemoveOtherAudio = false; });
        Assert.All(p.Tracks, c => Assert.Equal(TrackAction.Keep, c.Action));
        Assert.Equal(FileAction.InPlace, p.Action);
    }

    [Fact]
    public void Remove_other_audio_off_keeps_every_audio_track()
    {
        var p = Plan(o => o.RemoveOtherAudio = false);
        Assert.Equal(TrackAction.Keep, Action(p, 1));
        Assert.Equal(TrackAction.Keep, Action(p, 2));
        Assert.Equal("Japanese", p.Tracks.Single(c => c.Track.Id == 1).Language?.Label);
    }

    [Fact]
    public void Names_title_and_tags_off_change_none_of_them()
    {
        var p = Plan(o => { o.TidyTrackNames = false; o.SetTitle = false; o.RemoveTags = false; });
        Assert.DoesNotContain(p.Tracks, c => c.Relabels);
        Assert.Null(p.NewTitle);
        Assert.False(p.RemoveTags);
        Assert.Equal(FileAction.Rewrite, p.Action); // still removing tracks
    }

    [Fact]
    public void Everything_off_leaves_the_file_alone()
    {
        var p = Plan(o => { o.RemoveOtherAudio = false; o.RemoveOtherSubtitles = false; o.TidyTrackNames = false; o.SetTitle = false; o.RemoveTags = false; });
        Assert.Equal(FileAction.NoChange, p.Action);
    }

    [Fact]
    public void Settings_saved_before_the_ticks_existed_have_them_all_on()
    {
        var o = System.Text.Json.JsonSerializer.Deserialize<CleanerOptions>("""{"AudioLanguages":["eng"],"SubtitleLanguages":["eng"]}""")!;
        Assert.True(o.RemoveOtherAudio && o.RemoveOtherSubtitles && o.TidyTrackNames && o.SetTitle && o.RemoveTags);
        var c = new CleanerOptions { RemoveOtherSubtitles = false, RemoveTags = false }.Clone();
        Assert.False(c.RemoveOtherSubtitles);
        Assert.False(c.RemoveTags);
    }

    /// <summary>On real files: subtitles off makes a header edit that passes its check; names, title and tags off
    /// make a rewrite that keeps them as they were and passes its check.</summary>
    [Fact]
    public async Task Runs_pass_their_checks_with_ticks_off()
    {
        if (media.Missing != null) return;
        var root = Directory.CreateTempSubdirectory("reelprep-ticks-").FullName;
        try
        {
            System.IO.File.WriteAllText(Path.Join(root, "s.srt"), "1\n00:00:01,000 --> 00:00:03,000\nHello\n");
            foreach (var name in new[] { "Subs Off (2026).mkv", "Labels Off (2026).mkv" })
            {
                var ff = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg),
                [
                    "-v", "error", "-f", "lavfi", "-i", "testsrc=duration=4:size=320x240:rate=25", "-f", "lavfi", "-i", "sine=duration=4",
                    "-i", Path.Join(root, "s.srt"), "-i", Path.Join(root, "s.srt"),
                    "-map", "0", "-map", "1", "-map", "2", "-map", "3", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-c:s", "ass",
                    "-metadata", "title=Some.Release.Name", "-metadata", "COMMENT=keep me",
                    "-metadata:s:a:0", "language=eng", "-metadata:s:a:0", "title=Stereo",
                    "-metadata:s:s:0", "language=eng", "-metadata:s:s:0", "title=Full",
                    "-metadata:s:s:1", "language=ger", "-metadata:s:s:1", "title=Deutsch", Path.Join(root, name),
                ]);
                Assert.True(ff.Ok, ff.All);
            }
            System.IO.File.Delete(Path.Join(root, "s.srt"));
            var task = new LightCleanerTask();

            async Task<(FilePlan Plan, FileResult Result, MediaInfo After)> Run(string name, CleanerOptions o)
            {
                var file = Path.Join(root, name);
                var plan = task.Plan(await task.ProbeAsync(media.Tools, file, CancellationToken.None), o);
                var chain = new TaskChain([new ChainStep(task, o)]);
                var result = await new Runner(chain, media.Tools, root, new RunSettings(), null).RunFileAsync(plan, CancellationToken.None);
                return (plan, result, await task.ProbeAsync(media.Tools, result.Output, CancellationToken.None));
            }

            var subsOff = await Run("Subs Off (2026).mkv", new CleanerOptions { RemoveOtherSubtitles = false });
            Assert.Equal(FileAction.InPlace, subsOff.Plan.Action);
            Assert.True(subsOff.Result.Ok, subsOff.Result.Message);
            Assert.Equal(["eng", "ger"], subsOff.After.Subtitles.Select(s => s.Language));
            Assert.Equal("Subs Off (2026)", subsOff.After.Title);

            var labelsOff = await Run("Labels Off (2026).mkv", new CleanerOptions { TidyTrackNames = false, SetTitle = false, RemoveTags = false });
            Assert.Equal(FileAction.Rewrite, labelsOff.Plan.Action);
            Assert.True(labelsOff.Result.Ok, labelsOff.Result.Message);
            Assert.Equal("Some.Release.Name", labelsOff.After.Title);
            Assert.Equal(["Stereo"], labelsOff.After.Audio.Select(a => a.Name));
            Assert.Equal(["Full"], labelsOff.After.Subtitles.Select(s => s.Name));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
