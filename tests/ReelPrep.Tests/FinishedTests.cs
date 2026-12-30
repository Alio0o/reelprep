using ReelPrep.Core;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Tests;

/// <summary>A finished file is never lost, whatever keeps it from taking the original's place.</summary>
public sealed class FinishedTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Join(Path.GetTempPath(), "reelprep-fin-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    static FinishedTests() => Finished.Patience = TimeSpan.FromSeconds(1);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
    }

    private string Make(string rel, string text)
    {
        var p = Path.Join(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        return p;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void While_the_original_plays_the_new_file_waits_and_later_takes_its_place(bool keep)
    {
        var original = Make(@"Season 1\A.mkv", "the old one");
        var temp = Make(@".reelprep\working\x-1\A.mkv.reelprep-partial", "new");
        FinishedFile waiting;
        using (new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.Read)) // as a player holds it
        {
            var ex = Assert.Throws<NotReplacedYetException>(() => Finished.Replace(_root, original, temp, original, keep, DateTime.Now));
            Assert.Contains("in use", ex.Message);
            // Everything ReelPrep does to tidy up, also when it starts again, leaves it alone.
            SafeReplace.Recover(_root);
            WorkFiles.DeleteLeftovers(_root);
            waiting = Assert.Single(Finished.List(_root));
            Assert.Equal("A.mkv", Path.GetFileName(waiting.File));
            Assert.Equal("new", File.ReadAllText(waiting.File));
            Assert.Throws<NotReplacedYetException>(() => Finished.Try(_root, waiting, DateTime.Now));
            SafeReplace.Recover(_root);
            Assert.True(File.Exists(waiting.File));
        }
        Assert.Equal("the old one", File.ReadAllText(original));
        var kept = Finished.Try(_root, waiting, DateTime.Now);
        Assert.Equal("new", File.ReadAllText(original));
        Assert.Equal(keep, kept != null && File.ReadAllText(kept) == "the old one");
        Assert.Empty(Finished.List(_root));
        Assert.False(Directory.Exists(Finished.Dir(_root)));
    }

    [Fact]
    public void A_moment_in_use_is_waited_out()
    {
        var original = Make(@"A.mkv", "old");
        var temp = Make(@".reelprep\working\x-1\A.mkv", "new");
        var open = new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Throws<NotReplacedYetException>(() => Finished.Replace(_root, original, temp, original, keepOriginal: false, DateTime.Now));
        // Its own thread: a busy PC may be slow to start a task.
        new Thread(() => { Thread.Sleep(300); open.Dispose(); }).Start();
        Finished.Try(_root, Assert.Single(Finished.List(_root)), DateTime.Now, TimeSpan.FromSeconds(60));
        Assert.Equal("new", File.ReadAllText(original));
    }

    [Fact]
    public void An_original_that_changed_or_went_away_is_not_replaced()
    {
        var original = Make("A.mkv", "old");
        var temp = Make(@".reelprep\working\x-1\A.mkv", "new");
        using (new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<NotReplacedYetException>(() => Finished.Replace(_root, original, temp, original, true, DateTime.Now));
        var waiting = Assert.Single(Finished.List(_root));
        File.WriteAllText(original, "a better one");
        Assert.Contains("changed", Assert.Throws<NotReplacedYetException>(() => Finished.Try(_root, waiting, DateTime.Now)).Message);
        Assert.Equal("a better one", File.ReadAllText(original));
        File.Delete(original);
        Assert.Contains("isn't there", Assert.Throws<NotReplacedYetException>(() => Finished.Try(_root, waiting, DateTime.Now)).Message);
        Assert.True(File.Exists(waiting.File));
        Finished.Discard(waiting);
        Assert.Empty(Finished.List(_root));
    }

    [Fact]
    public void Seasons_and_episodes_come_in_reading_order()
    {
        string[] wanted = [@"Show\Season 1\E1.mkv", @"Show\Season 1\E2.mkv", @"Show\Season 1\E10.mkv", @"Show\Season 1 Extras\A.mkv", @"Show\Season 2\E1.mkv", @"Show\Season 10\E1.mkv", @"Show\Season 11\E1.mkv", @"Show 2\A.mkv"];
        Assert.Equal(wanted, wanted.Reverse().Order(NaturalOrder.Cmp));
        Assert.True(NaturalOrder.Cmp.Compare("S01E02", "s1e10") < 0);
        Assert.NotEqual(0, NaturalOrder.Cmp.Compare("E1", "E01"));
        foreach (var f in wanted) Make(f, "x");
        Assert.Equal(wanted, Core.Scan.Scanner.Scan(_root).Files.Select(f => f.Rel));
    }

    [Theory]
    [InlineData("ReelPrep (Lavf63.16.100: Medium, Fast p4)", "Medium, Fast p4")]
    [InlineData("ReelPrep (Lavf63.16.100: Medium, Fast p4, max 3000 kbps)", "Medium, Fast p4, max 3000 kbps")]
    [InlineData("ReelPrep (ffmpeg: High, processor)", "High, processor")]
    [InlineData("ReelPrep 1.6.0 (compressed: Medium, Fast p4)", "Medium, Fast p4")]
    [InlineData("Lavf63.16.100", null)]
    [InlineData("HandBrake 1.9.0 2024120100", null)]
    public void Every_form_of_the_mark_is_read(string text, string? settings)
    {
        var mark = CompressMark.Read(Make("m.mkv", "...." + text + "...."));
        Assert.Equal(settings, mark == null ? null : CompressMark.SettingsOf(mark));
    }

    [Fact]
    public void Older_conversions_are_known_from_the_reports()
    {
        Make(@"runs\2026-12-20 101500 Compress\summary.csv", "Status,File,Action,Output,Before,After,SizeBefore,SizeAfter,Notes\r\n"
            + "\"OK\",\"A, \"\"B\"\".mkv\",\"Rewrite\",\"C:\\V\\A.mkv\",\"\",\"\",\"900\",\"400\",\"1.2 GB → 671.1 MB\"\r\n"
            + "\"FAILED\",\"C.mkv\",\"Rewrite\",\"C:\\V\\C.mkv\",\"\",\"\",\"800\",\"800\",\"in use\"\r\n");
        var h = CompressHistory.Load(_root);
        Assert.Equal("2026-12-20", h.Find(400));
        Assert.Null(h.Find(800));
        Assert.Null(h.Find(900));
    }
}

[Collection("media")]
public sealed class CompressMarkTests(MediaFixture media)
{
    /// <summary>The whole way: compressed while it plays, put in place later, recognised, and still recognised after Plex Direct Play.</summary>
    [Fact]
    public async Task A_compressed_video_is_recognised_whatever_is_done_to_it()
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        Finished.Patience = TimeSpan.FromSeconds(1);
        var dir = Directory.CreateDirectory(Path.Join(media.Copy(), "mark")).FullName;
        var film = Path.Join(dir, "Marked Film (2020).mkv");
        var made = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg), ["-v", "error", "-nostdin", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=24:d=12,noise=alls=20:allf=t", "-f", "lavfi", "-i", "sine=d=12", "-f", "lavfi", "-i", "sine=f=900:d=12",
            "-map", "0", "-map", "1", "-map", "2", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "8", "-c:a", "ac3", "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=fre", "-metadata", "comment=x", film]);
        Assert.True(made.Ok, made.Errors);
        Assert.Null(CompressMark.Read(film));

        var c = new Compressor(media.Tools, await EncoderCheck.DetectAsync(media.Tools, default));
        var o = new CompressOptions { AudioLanguages = ["eng", "fre"] };
        var plan = CompressPlan.Make(await c.ProbeAsync(film, default), o);
        FileResult r;
        using (new FileStream(film, FileMode.Open, FileAccess.Read, FileShare.Read)) r = await c.EncodeAsync(plan, new(34), o, null, default);
        Assert.True(r.Outcome == FileOutcome.Waiting, r.Message);
        Assert.Null(CompressMark.Read(film)); // still the original
        Finished.Try(r.WaitingRoot!, Assert.Single(Finished.List(r.WaitingRoot!)), DateTime.Now);
        var mark = CompressMark.Read(film);
        Assert.Matches(@"^ReelPrep \(Lavf\d+\.\d+\.\d+: Medium, (Fast p\d|processor)\)$", mark);

        Assert.Equal(CompressMark.SettingsOf(mark!), CompressHistory.MadeHere(await c.ProbeAsync(film, default))); // no report needed
        // Taking out a track rewrites the file with MKVToolNix; converting sound does it with ffmpeg; tags are cleaned in place.
        async Task Run(TaskChain chain, FileAction expected)
        {
            var p = (await Analyzer.AnalyzeAsync(dir, chain, media.Tools)).Plans.Single();
            Assert.Equal(expected, p.Action);
            var done = await new Runner(chain, media.Tools, dir, new RunSettings { KeepOriginals = false }, null).RunFileAsync(p, default);
            Assert.True(done.Ok, done.Message);
            Assert.Equal(mark, CompressMark.Read(film));
        }
        await Run(new TaskChain(new LightCleanerTask(), new CleanerOptions()), FileAction.Rewrite);
        await Run(new TaskChain(new AudioConverterTask(), new AudioOptions { Mode = AudioMode.AacStereo }), FileAction.Rewrite);
        await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Mkvpropedit), [film, "--edit", "info", "--set", "title=a very long title that does not fit where the old one was, so this part of the file moves to its end"]);
        await Run(new TaskChain(new LightCleanerTask(), new CleanerOptions()), FileAction.InPlace);
    }
}
