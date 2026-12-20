using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Tests;

/// <summary>Plex Direct Play and picture subtitles (PGS, VobSub): kept but not on by default, or removed.</summary>
[Collection("media")]
public sealed class PictureSubtitleTests(MediaFixture media)
{
    private static Track V() => new() { Id = 0, TypeIndex = 0, Type = TrackType.Video, Codec = "hevc", PixelFormat = "yuv420p", Width = 1920, Height = 1080 };
    private static Track A() => new() { Id = 1, TypeIndex = 0, Type = TrackType.Audio, Codec = "aac", Channels = 2, Language = "eng", Default = true };
    private static Track S(int id, int idx, string codec, string lang = "eng", bool def = false, bool forced = false) =>
        new() { Id = id, TypeIndex = idx, Type = TrackType.Subtitle, Codec = codec, Language = lang, Default = def, Forced = forced };

    private static MediaInfo Mkv(params Track[] subs) =>
        new() { Path = @"C:\m\Show.mkv", Size = 1000, DurationSeconds = 100, Container = "matroska,webm", Tracks = [V(), A(), .. subs] };

    [Fact]
    public void Only_picture_subtitles_that_turn_on_by_themselves_are_flagged()
    {
        var o = new PlexCheckOptions();
        Assert.Empty(PlexRules.Issues(Mkv(S(2, 0, "hdmv_pgs_subtitle")), o));
        Assert.Contains(PlexRules.Issues(Mkv(S(2, 0, "hdmv_pgs_subtitle", def: true)), o), i => i.StartsWith("PGS subtitles (eng) on by default"));
        Assert.Contains(PlexRules.Issues(Mkv(S(2, 0, "dvd_subtitle", forced: true)), o), i => i.Contains("forced"));
        o.FlagImageSubtitles = false;
        Assert.Empty(PlexRules.Issues(Mkv(S(2, 0, "hdmv_pgs_subtitle", def: true)), o));
    }

    [Fact]
    public void Default_picture_subtitles_stop_being_default_in_the_header()
    {
        var task = new PlexCheckTask();
        var o = new PlexCheckOptions(); // NotDefault is the default
        var plan = task.Plan(Mkv(S(2, 0, "hdmv_pgs_subtitle", def: true), S(3, 1, "subrip")), o);
        Assert.Equal(FileAction.InPlace, plan.Action);
        Assert.False(plan.WontDirectPlay, string.Join("; ", plan.PlexIssues));
        var c = Assert.Single(plan.Tracks, t => t.ClearDefault);
        Assert.Equal(2, c.Track.Id);
        var step = Assert.Single(task.Steps(plan, o, plan.Path));
        Assert.Equal(ToolId.Mkvpropedit, step.Tool);
        Assert.Equal(["--edit", "track:3", "--set", "flag-default=0"], step.Args.Skip(1));

        // Not on by default already: nothing to do. Left alone: nothing either, and it's flagged.
        Assert.Equal(FileAction.NoChange, task.Plan(Mkv(S(2, 0, "hdmv_pgs_subtitle")), o).Action);
        var leave = task.Plan(Mkv(S(2, 0, "hdmv_pgs_subtitle", def: true)), new PlexCheckOptions { PictureSubtitles = PictureSubtitles.Leave });
        Assert.Equal(FileAction.NoChange, leave.Action);
        Assert.True(leave.WontDirectPlay);
    }

    [Fact]
    public void Removes_picture_subtitles_where_a_text_one_is_there()
    {
        var task = new PlexCheckTask();
        var o = new PlexCheckOptions { PictureSubtitles = PictureSubtitles.RemoveIfText };
        var info = Mkv(S(2, 0, "hdmv_pgs_subtitle", def: true), S(3, 1, "subrip"), S(4, 2, "hdmv_pgs_subtitle", "fre", def: true));
        var plan = task.Plan(info, o);
        Assert.Equal(FileAction.Rewrite, plan.Action);
        Assert.Equal(TrackAction.Drop, plan.Tracks.Single(t => t.Track.Id == 2).Action);
        // French has no text subtitle: kept, not on by default.
        Assert.True(plan.Tracks.Single(t => t.Track.Id == 4).ClearDefault);
        Assert.Equal(".mkv", Path.GetExtension(plan.OutputPath));
        var step = Assert.Single(task.Steps(plan, o, @"C:\m\out.mkv"));
        Assert.Equal(ToolId.Mkvmerge, step.Tool); // only subtitles go: copied as they are
        Assert.Contains("3,4", step.Args);
        Assert.Contains("4:0", step.Args);

        var all = task.Plan(info, new PlexCheckOptions { PictureSubtitles = PictureSubtitles.Remove });
        Assert.Equal(2, all.Tracks.Count(t => t.Action == TrackAction.Drop));
    }

    [Fact]
    public async Task Runs_on_real_files()
    {
        if (media.Missing != null) return;
        var root = Directory.CreateTempSubdirectory("reelprep-pics-").FullName;
        try
        {
            await Make(root, "Both (2020).mkv", withText: true);
            await Make(root, "Pictures Only (2020).mkv", withText: false);
            var chain = new TaskChain([
                new ChainStep(new PlexCheckTask(), new PlexCheckOptions { PictureSubtitles = PictureSubtitles.RemoveIfText }),
                new ChainStep(new AudioConverterTask(), new AudioOptions()),
                new ChainStep(new LightCleanerTask(), new CleanerOptions { RemoveOtherSubtitles = false }),
            ]);
            var result = await Analyzer.AnalyzeAsync(root, chain, media.Tools);
            FilePlan P(string name) => result.Plans.Single(p => Path.GetFileName(p.Path) == name);
            Assert.Equal(FileAction.Rewrite, P("Both (2020).mkv").Stages[0].Action);
            Assert.Equal(FileAction.InPlace, P("Pictures Only (2020).mkv").Stages[0].Action);
            Assert.All(result.Plans, p => Assert.False(p.WontDirectPlay, string.Join("; ", p.PlexIssues)));

            var runner = new Runner(chain, media.Tools, root, new RunSettings(), null);
            foreach (var p in result.Plans)
            {
                var done = await runner.RunFileAsync(p, CancellationToken.None);
                Assert.True(done.Ok, Path.GetFileName(p.Path) + ": " + done.Message);
            }
            var both = await FfprobeProbe.ProbeAsync(media.Tools.PathOf(ToolId.Ffprobe), Path.Join(root, "Both (2020).mkv"));
            Assert.Equal("subrip", Assert.Single(both.Subtitles).Codec);
            var pics = await FfprobeProbe.ProbeAsync(media.Tools.PathOf(ToolId.Ffprobe), Path.Join(root, "Pictures Only (2020).mkv"));
            var pgs = Assert.Single(pics.Subtitles);
            Assert.Equal("hdmv_pgs_subtitle", pgs.Codec);
            Assert.False(pgs.Default);
            Assert.Empty(PlexRules.Issues(pics, new PlexCheckOptions()));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    /// <summary>Ticking a task on or off plans the analyzed files again from what was read: the same plans as analyzing again.</summary>
    [Fact]
    public async Task Rechain_plans_like_a_new_analysis()
    {
        if (media.Missing != null) return;
        var root = Directory.CreateTempSubdirectory("reelprep-rechain-").FullName;
        try
        {
            await Make(root, "Both (2020).mkv", withText: true);
            await Make(root, "Pictures Only (2020).mkv", withText: false);
            var plexOnly = new TaskChain([new ChainStep(new PlexCheckTask(), new PlexCheckOptions())]);
            var full = new TaskChain([
                new ChainStep(new PlexCheckTask(), new PlexCheckOptions()),
                new ChainStep(new AudioConverterTask(), new AudioOptions()),
                new ChainStep(new LightCleanerTask(), new CleanerOptions()),
            ]);
            ProbeCache.Enabled = true;
            try
            {
                var first = await Analyzer.AnalyzeAsync(root, full, media.Tools);
                var narrow = Analyzer.Rechain(first, first.Plans, full, plexOnly);
                Assert.NotNull(narrow);
                Assert.All(narrow!.Plans, p => Assert.Equal("plex-direct-play", p.TaskId));
                var wide = Analyzer.Rechain(narrow, narrow.Plans, plexOnly, full);
                Assert.NotNull(wide);
                foreach (var p in first.Plans)
                {
                    var q = wide!.Plans.Single(x => x.Path == p.Path);
                    Assert.Equal(p.Action, q.Action);
                    Assert.Equal(p.Why, q.Why);
                    Assert.Equal(p.Changes(), q.Changes());
                }
            }
            finally { ProbeCache.Enabled = false; }
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    /// <summary>An MKV with an English PGS subtitle, on by default, and (when asked) an English text one after it.</summary>
    private async Task Make(string root, string name, bool withText)
    {
        var sup = Path.Join(root, "sub.sup");
        await File.WriteAllBytesAsync(sup, Sup());
        var srt = Path.Join(root, "sub.srt");
        await File.WriteAllTextAsync(srt, "1\n00:00:00,500 --> 00:00:02,000\nHello\n");
        var args = new List<string>
        {
            "-v", "error", "-f", "lavfi", "-i", "testsrc=duration=3:size=320x240:rate=25", "-f", "lavfi", "-i", "sine=duration=3", "-i", sup,
        };
        if (withText) args.AddRange(["-i", srt]);
        args.AddRange(["-map", "0:v", "-map", "1:a", "-map", "2:s"]);
        if (withText) args.AddRange(["-map", "3:s"]);
        args.AddRange(["-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-c:s:0", "copy"]);
        if (withText) args.AddRange(["-c:s:1", "srt", "-metadata:s:s:1", "language=eng", "-disposition:s:1", "0"]);
        args.AddRange(["-metadata:s:a:0", "language=eng", "-metadata:s:s:0", "language=eng", "-disposition:s:0", "default", Path.Join(root, name)]);
        var r = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg), args);
        Assert.True(r.Ok, r.All);
        File.Delete(sup);
        File.Delete(srt);
    }

    /// <summary>A minimal PGS (.sup) stream: a 4×2 picture shown at 0.5 s and cleared at 2 s.</summary>
    private static byte[] Sup()
    {
        var o = new List<byte>();
        void Seg(uint pts, byte type, byte[] data)
        {
            o.AddRange("PG"u8.ToArray());
            o.AddRange([(byte)(pts >> 24), (byte)(pts >> 16), (byte)(pts >> 8), (byte)pts, 0, 0, 0, 0, type, (byte)(data.Length >> 8), (byte)data.Length]);
            o.AddRange(data);
        }
        byte[] U16(int v) => [(byte)(v >> 8), (byte)v];
        byte[] Pcs(int objects, byte state) => [.. U16(320), .. U16(240), 0x10, .. U16(1), state, 0, 0, (byte)objects,
            .. objects > 0 ? (byte[])[.. U16(0), 0, 0, .. U16(10), .. U16(200)] : []];
        byte[] Wds = [1, 0, .. U16(10), .. U16(200), .. U16(4), .. U16(2)];
        byte[] rle = [1, 1, 1, 1, 0, 0, 1, 1, 1, 1, 0, 0];
        int len = rle.Length + 4;
        byte[] ods = [.. U16(0), 0, 0xC0, (byte)(len >> 16), (byte)(len >> 8), (byte)len, .. U16(4), .. U16(2), .. rle];
        uint show = 45000, hide = 180000; // 90 kHz
        Seg(show, 0x16, Pcs(1, 0x80));
        Seg(show, 0x17, Wds);
        Seg(show, 0x14, [0, 0, 1, 235, 128, 128, 255]);
        Seg(show, 0x15, ods);
        Seg(show, 0x80, []);
        Seg(hide, 0x16, Pcs(0, 0x00));
        Seg(hide, 0x17, Wds);
        Seg(hide, 0x80, []);
        return [.. o];
    }
}
