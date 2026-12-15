using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Tests;

/// <summary>
/// Any language's track can be kept. A Malay subtitle (tagged "ms") used to be written as "ms", read back as "may",
/// and the file failed its check.
/// </summary>
[Collection("media")]
public sealed class LanguageTests(MediaFixture media)
{
    private static LanguageMatch Identify(string? ietf, string language, string? name = null) =>
        Language.Identify(new Track { Id = 0, Number = 1, TypeIndex = 0, Type = TrackType.Subtitle, Codec = "SRT", Language = language, LanguageIetf = ietf, Name = name });

    [Theory]
    [InlineData("ms", "may", "may", "Malay")]
    [InlineData("fil", "fil", "fil", "Filipino")]
    [InlineData("ro", "rum", "rum", "Romanian")]
    [InlineData("eu", "baq", "baq", "Basque")] // only in the full list
    [InlineData("cmn-Hans", "chi", "chi", "Chinese")]
    [InlineData("es-419", "spa", "spa", "Spanish")]
    public void Tags_give_the_code_a_track_is_written_with(string ietf, string language, string code, string label)
    {
        var m = Identify(ietf, language);
        Assert.Equal((code, label, true), (m.Code, m.Label, m.Writable));
        Assert.Equal(label, Language.Label(code));
    }

    [Fact]
    public void A_tag_nobody_knows_is_left_as_it_is() => Assert.False(Identify("xqz", "und").Writable);

    [Fact]
    public void Ordinary_words_in_a_name_are_not_a_language() => Assert.False(Identify(null, "und", "May est mal").Known);

    /// <summary>Tracks in languages outside the usual ones pass the check, in a header edit and in a rewrite.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Files_with_less_common_languages_pass_the_check(bool rewrite)
    {
        if (media.Missing != null) return;
        var root = Directory.CreateTempSubdirectory("reelprep-lang-").FullName;
        try
        {
            var srt = Path.Join(root, "s.srt");
            File.WriteAllText(srt, "1\n00:00:01,000 --> 00:00:03,000\nHello\n");
            var video = Path.Join(root, "v.mp4");
            var ff = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg),
                ["-v", "error", "-f", "lavfi", "-i", "testsrc=duration=4:size=320x240:rate=25", "-f", "lavfi", "-i", "sine=duration=4", "-f", "lavfi", "-i", "sine=duration=4",
                 "-map", "0", "-map", "1", "-map", "2", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", video]);
            Assert.True(ff.Ok, ff.All);
            string[] tags = ["en", "ms", "fil", "eu", "cmn-Hans", "zsm", "nb", "ro"];
            var file = Path.Join(root, "Show (2026).mkv");
            var args = new List<string> { "-o", file, "--language", "1:en", "--language", "2:ja", video };
            foreach (var t in tags) args.AddRange(["--language", "0:" + t, srt]);
            var mk = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Mkvmerge), args);
            Assert.True(mk.Ok, mk.All);
            File.Delete(srt); File.Delete(video);

            var task = new LightCleanerTask();
            var o = new CleanerOptions { RemoveOtherSubtitles = false, RemoveOtherAudio = rewrite };
            var plan = task.Plan(await task.ProbeAsync(media.Tools, file, CancellationToken.None), o);
            Assert.Equal(rewrite ? FileAction.Rewrite : FileAction.InPlace, plan.Action);
            var result = await new Runner(new TaskChain([new ChainStep(task, o)]), media.Tools, root, new RunSettings(), null).RunFileAsync(plan, CancellationToken.None);
            Assert.True(result.Ok, result.Message);

            var after = await task.ProbeAsync(media.Tools, result.Output, CancellationToken.None);
            Assert.Equal(tags.Length, after.Subtitles.Count());
            Assert.Contains(after.Subtitles, s => s is { Language: "may", Name: "Malay Subtitles" });
            Assert.Contains(after.Subtitles, s => s.Name == "Basque Subtitles");
            Assert.Equal(FileAction.NoChange, task.Plan(after, o).Action); // nothing left to do the second time
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
