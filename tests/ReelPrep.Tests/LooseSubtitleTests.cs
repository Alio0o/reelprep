using System.Text;
using ReelPrep.Core;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Scan;
using ReelPrep.Core.Subtitles;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Tests;

/// <summary>Names, contents and decisions: no video needed.</summary>
public sealed class LooseSubtitleRules
{
    internal const string English = "I don't know what you are talking about.|We have to go to the house and find it.|Is that the man you were with?|This is not what I want for you.";
    internal const string French = "Je ne sais pas de quoi tu parles.|Il faut que vous alliez à la maison.|Est-ce que c'est un homme que tu connais ?|Ce n'est pas ce que je veux pour vous.";

    internal static byte[] Srt(string lines, int count, double end, Encoding? encoding = null)
    {
        var said = lines.Split('|');
        var sb = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            string T(double s) => TimeSpan.FromSeconds(s).ToString(@"hh\:mm\:ss\,fff");
            double at = end * i / count;
            sb.Append($"{i + 1}\r\n{T(at)} --> {T(Math.Min(end, at + end / count * 0.9))}\r\n{said[i % said.Length]}\r\n\r\n");
        }
        return (encoding ?? new UTF8Encoding(false)).GetBytes(sb.ToString());
    }

    private static ScannedFile File(string path) => new(path, Path.GetFileName(path), 1000, default);
    private static readonly string Dir = Path.Join("C:\\", "tv", "Show", "Season 1");

    private static LooseSubtitle Sub(string name, byte[]? text = null, string video = "Show.S01E01.mkv")
    {
        var found = LooseFinder.Match([Path.Join(Dir, video)], [File(Path.Join(Dir, name))]).Found;
        return new LooseSubtitle(found.Single().Value.Single(), text == null ? null : SubtitleReader.Parse(text));
    }

    private static List<LooseChange> Plan(IReadOnlyList<LooseSubtitle> subs, bool merging = false, LooseSubtitles mode = LooseSubtitles.Tidy, params Track[] inside) =>
        LoosePlanner.Make(Path.Join(Dir, "Show.S01E01.mkv"), 2400, subs, inside, mode, ["eng"], merging);

    private static byte[] Full(string text = English) => Srt(text, 400, 2350);

    [Fact]
    public void Each_file_goes_to_its_own_video()
    {
        string V(string n) => Path.Join(Dir, n);
        string[] videos = [V("Show.S01E01.1080p.x265.mp4"), V("Show.S01E02.1080p.x265.mp4"), V("Show.S01E10.1080p.x265.mp4")];
        var (found, unmatched) = LooseFinder.Match(videos,
        [
            File(V(@"Subs\Show.S01E01.1080p.x265\2_English.srt")),
            File(V(@"Subs\Show.S01E02.1080p-GROUP\2_English.srt")), // folder named a little differently
            File(V(@"Subs\Show.S01E10.srt")),
            File(V("Show.S01E10.1080p.x265.en.srt")),
            File(V(@"Subs\Show.S01E07.1080p\2_English.srt")),       // no such video
            File(V("notes.srt")),
        ]);
        Assert.Equal(2, unmatched);
        Assert.Single(found[videos[0]]);
        Assert.Single(found[videos[1]]);
        Assert.Equal(2, found[videos[2]].Count);
        Assert.True(found[videos[2]].Single(f => f.File.Path.EndsWith(".en.srt")).Placed);
        Assert.Equal("eng", found[videos[0]][0].Code);
        Assert.False(found[videos[0]][0].Placed);
    }

    [Theory]
    [InlineData("Show.S01E01.en.srt", "eng", false, false, null)]
    [InlineData("Show.S01E01.eng.forced.srt", "eng", true, false, null)]
    [InlineData("Show.S01E01.en.hi.srt", "eng", false, true, null)]
    [InlineData("Show.S01E01.hi.srt", "hin", false, false, null)]
    [InlineData("Show.S01E01.srt", null, false, false, null)]
    [InlineData("Show.S01E01.Extended.Cut.en.srt", "eng", false, false, "match")]
    public void Names_are_read(string name, string? code, bool forced, bool sdh, string? mismatch)
    {
        var f = Sub(name).Name;
        Assert.Equal((code, forced, sdh), (f.Code, f.Forced, f.Sdh));
        Assert.Equal(mismatch != null, f.Mismatch != null);
    }

    [Fact]
    public void Text_is_read()
    {
        var f = SubtitleReader.Parse(Full());
        Assert.Equal(400, f.Lines);
        Assert.InRange(f.Last, 2340, 2350);
        Assert.Equal(["eng"], f.Languages);
        Assert.Equal(["fre"], SubtitleReader.Parse(Full(French)).Languages);
        var old = SubtitleReader.Parse(Srt(French, 400, 2350, Encoding.Latin1));
        Assert.Equal(["fre"], old.Languages);
        Assert.False(old.Unicode);
        Assert.Equal(["rus", "ukr", "bul", "srp"], SubtitleReader.Parse(Full("Я не знаю, о чём ты говоришь.|Нам нужно идти домой.")).Languages);
        Assert.True(SubtitleReader.Parse(Full("[door slams]|JOHN: What is it?|I don't know what you want.")).SdhShare > 0.5);
        Assert.Equal(2, SubtitleReader.Parse(Encoding.UTF8.GetBytes("Dialogue: 0,0:00:01.00,0:00:02.50,Default,,0,0,0,,Hello, you\nDialogue: 0,0:00:03.00,0:00:04.50,Default,,0,0,0,,Bye")).Lines);
        Assert.Equal(0, SubtitleReader.Parse([0, 1, 2, 3]).Lines);
    }

    [Fact]
    public void One_is_kept_and_the_rest_go()
    {
        var subs = new[]
        {
            Sub(@"Subs\Show.S01E01\2_English.srt", Full("[door slams]|JOHN: What is it?|I don't know what you want.")),
            Sub(@"Subs\Show.S01E01\3_English.srt", Full()),
            Sub(@"Subs\Show.S01E01\4_English.srt", Srt(English, 12, 2000)),
            Sub(@"Subs\Show.S01E01\5_French.srt", Full(French)),
            Sub(@"Subs\Show.S01E01\6_English.idx"),
        };
        var plan = Plan(subs);
        LooseChange Of(string n) => plan.Single(c => c.Subtitle.Label.StartsWith(n));
        Assert.Equal(LooseAction.Remove, Of("2_").Action);
        Assert.Equal((LooseAction.Rename, "Show.S01E01.eng.srt"), (Of("3_").Action, Path.GetFileName(Of("3_").Target)));
        Assert.Equal((LooseAction.Rename, "Show.S01E01.eng.forced.srt"), (Of("4_").Action, Path.GetFileName(Of("4_").Target)));
        Assert.Equal(LooseAction.Remove, Of("5_").Action);
        Assert.Equal(LooseAction.Remove, Of("6_").Action);

        Assert.Equal(2, Plan(subs, merging: true).Count(c => c.Action == LooseAction.Merge));
        Assert.All(Plan(subs, mode: LooseSubtitles.Leave), c => Assert.Equal(LooseAction.Leave, c.Action));
    }

    [Fact]
    public void Inside_text_makes_it_an_extra_but_a_picture_one_does_not()
    {
        var sub = Sub("Show.S01E01.en.srt", Full());
        Track T(string codec) => new() { Id = 2, Type = TrackType.Subtitle, TypeIndex = 0, Codec = codec, Language = "eng" };
        Assert.Equal(LooseAction.Remove, Assert.Single(Plan([sub], inside: T("subrip"))).Action);
        Assert.Equal(LooseAction.Leave, Assert.Single(Plan([sub], inside: T("hdmv_pgs_subtitle"))).Action);
        Assert.Equal(LooseAction.Merge, Assert.Single(Plan([sub], merging: true, inside: T("hdmv_pgs_subtitle"))).Action);
    }

    /// <summary>Anything that may not belong to the video is only pointed out.</summary>
    [Fact]
    public void Doubtful_ones_are_left_for_the_user()
    {
        void Check(LooseSubtitle s) => Assert.Equal(LooseAction.Check, Assert.Single(Plan([s], merging: true)).Action);
        Check(Sub("Show.S01E01.en.srt", Full(French)));             // says English, reads French
        Check(Sub("Show.S01E01.en.srt", Srt(English, 400, 2700)));  // runs on after the end
        Check(Sub("Show.S01E01.en.srt", Srt(English, 200, 1000)));  // stops half-way
        Check(Sub("Show.S01E01.en.srt", Srt(English, 10, 2300)));   // hardly any lines
        Check(Sub("Show.S01E01.en.srt", []));
        Check(Sub("Show.S01E02.en.srt", Full()));                   // another episode
        Check(Sub("Show.S01E01.fr.srt", Full()));                   // says French, reads English
    }
}

/// <summary>The real thing on small generated videos.</summary>
[Collection("media")]
public sealed class LooseSubtitleRunTests(MediaFixture media)
{
    private async Task<string> Season(string name, string audio = "aac", string ext = ".mp4")
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        var dir = Path.Join(Path.GetDirectoryName(media.Source)!, "loose-" + name, "Season 1");
        Directory.CreateDirectory(dir);
        foreach (var e in new[] { "Show.S01E01", "Show.S01E02" })
        {
            var made = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg), ["-v", "error", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=24:d=20", "-f", "lavfi", "-i", "sine=d=20",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", audio, "-ac", "2", "-metadata:s:a", "language=eng", Path.Join(dir, e + ext)]);
            Assert.True(made.Ok, made.Errors);
            var subs = Directory.CreateDirectory(Path.Join(dir, "Subs", e)).FullName;
            File.WriteAllBytes(Path.Join(subs, "2_English.srt"), LooseSubtitleRules.Srt(LooseSubtitleRules.English, 30, 19));
            File.WriteAllBytes(Path.Join(subs, "3_French.srt"), LooseSubtitleRules.Srt(LooseSubtitleRules.French, 30, 19));
        }
        return dir;
    }

    private static TaskChain Chain(LooseSubtitles mode) => new(
    [
        new(new PlexCheckTask(), new PlexCheckOptions { LooseSubtitles = mode }), new(new AudioConverterTask(), new AudioOptions()), new(new LightCleanerTask(), new CleanerOptions()),
    ]);

    private async Task<List<FileResult>> Run(string dir, TaskChain chain, bool keep = true)
    {
        var r = await Analyzer.AnalyzeAsync(dir, chain, media.Tools);
        var runner = new Runner(chain, media.Tools, dir, new RunSettings { KeepOriginals = keep, ReadThrough = ReadThroughMode.Always }, null);
        var results = new List<FileResult>();
        foreach (var p in r.Plans.Where(p => p.ChangesSomething)) results.Add(await runner.RunFileAsync(p, default));
        Assert.All(results, x => Assert.True(x.Ok, x.Message));
        return results;
    }

    private async Task NothingLeft(string dir, TaskChain chain)
    {
        var again = await Analyzer.AnalyzeAsync(dir, chain, media.Tools);
        Assert.All(again.Plans, p => Assert.False(p.ChangesSomething, $"{p.Path}: {p.Why}"));
        Assert.False(Directory.Exists(Path.Join(dir, "Subs")));
    }

    private Task<MediaInfo> Probe(string file) => new PlexCheckTask().ProbeAsync(media.Tools, file, default);

    [Fact]
    public async Task Tidying_moves_and_removes_without_writing_the_video()
    {
        var dir = await Season("tidy");
        var chain = Chain(LooseSubtitles.Tidy);
        // The first run also tidies the video's own header; what matters is what happens to the subtitles after it.
        var results = await Run(dir, chain);
        Assert.True(File.Exists(Path.Join(dir, "Show.S01E01.eng.srt")));
        Assert.Equal(2, results.SelectMany(r => r.KeptSubtitles).Count(File.Exists));
        await NothingLeft(dir, chain);

        // Restoring a removed subtitle brings it back and leaves the video alone.
        var kept = Originals.List(dir).First(o => o.RelPath.EndsWith("3_French.srt"));
        Originals.Restore(kept, DateTime.Now);
        Assert.True(File.Exists(Path.Join(dir, "Subs", "Show.S01E01", "3_French.srt")) || File.Exists(Path.Join(dir, "Subs", "Show.S01E02", "3_French.srt")));
        Assert.Equal(2, Directory.EnumerateFiles(dir, "*.mp4").Count());

        // Now only a subtitle is left to do: the video isn't opened for writing at all.
        var video = Directory.EnumerateFiles(dir, "*.mp4").Select(f => (f, File.GetLastWriteTimeUtc(f), new FileInfo(f).Length)).ToList();
        var plan = (await Analyzer.AnalyzeAsync(dir, chain, media.Tools)).Plans.Single(p => p.ChangesSomething);
        Assert.True(plan.OnlyLoose);
        await Run(dir, chain, keep: false);
        Assert.Equal(video, Directory.EnumerateFiles(dir, "*.mp4").Select(f => (f, File.GetLastWriteTimeUtc(f), new FileInfo(f).Length)).ToList());
        await NothingLeft(dir, chain);
    }

    [Theory]
    [InlineData(".mp4", "aac", LooseSubtitles.Merge)]  // written again only for the subtitles
    [InlineData(".mkv", "aac", LooseSubtitles.Merge)]
    [InlineData(".mkv", "flac", LooseSubtitles.Tidy)]  // the sound is converted anyway
    public async Task Subtitles_go_inside(string ext, string audio, LooseSubtitles mode)
    {
        var dir = await Season($"merge{ext[1..]}{audio}", audio, ext);
        var chain = Chain(mode);
        var results = await Run(dir, chain);
        Assert.All(results, r => Assert.Equal(FileOutcome.Replaced, r.Outcome));
        foreach (var f in Directory.EnumerateFiles(dir, "Show*"))
        {
            Assert.Equal(ext, Path.GetExtension(f));
            var sub = Assert.Single((await Probe(f)).Subtitles);
            Assert.Equal("eng", Language.Identify(sub).Code);
            if (ext == ".mkv") Assert.False(sub.Default); // an MP4 always has its first one on
        }
        // Its text is all there.
        var text = Path.Join(dir, "out.srt");
        Assert.True((await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg), ["-v", "error", "-i", Path.Join(dir, "Show.S01E01" + ext), "-map", "0:s:0", text])).Ok);
        Assert.Equal(30, SubtitleReader.Parse(File.ReadAllBytes(text)).Lines);
        File.Delete(text);
        await NothingLeft(dir, chain);
    }

    [Fact]
    public async Task A_subtitle_that_changed_since_is_left_alone()
    {
        var dir = await Season("changed");
        var chain = Chain(LooseSubtitles.Merge);
        var r = await Analyzer.AnalyzeAsync(dir, chain, media.Tools);
        var sub = Path.Join(dir, "Subs", "Show.S01E01", "2_English.srt");
        File.AppendAllText(sub, "\r\n99\r\n00:00:19,000 --> 00:00:19,500\r\nNew\r\n");
        var res = await new Runner(chain, media.Tools, dir, new RunSettings(), null).RunFileAsync(r.Plans.First(p => p.Path.Contains("E01")), default);
        Assert.Equal(FileOutcome.Failed, res.Outcome);
        Assert.True(File.Exists(sub));
    }

    [Theory]
    [InlineData(CompressSpeed.Smallest)]
    [InlineData(CompressSpeed.Fastest)]
    public async Task Compress_puts_them_inside_in_the_same_go(CompressSpeed speed)
    {
        var dir = await Season("compress" + speed);
        var film = Path.Join(dir, "Show.S01E01.mp4");
        var c = new Compressor(media.Tools, await EncoderCheck.DetectAsync(media.Tools, default));
        var o = new CompressOptions { LooseSubtitles = true, KeepOriginals = true, Speed = speed };
        var r = await c.EncodeAsync(CompressPlan.Make(await c.ProbeAsync(film, default), o), new EncodeSetting(35), o, null, default);
        Assert.True(r.Outcome == FileOutcome.Replaced, r.Message);
        Assert.Equal("eng", Language.Identify(Assert.Single((await Probe(r.Output)).Subtitles)).Code);
        Assert.Equal(2, r.KeptSubtitles.Count);
        Assert.False(Directory.Exists(Path.Join(dir, "Subs", "Show.S01E01")));
        Assert.True(Directory.Exists(Path.Join(dir, "Subs", "Show.S01E02"))); // the other episode's stay
    }
}
