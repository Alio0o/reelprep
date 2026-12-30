using ReelPrep.Core;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Tools;

namespace ReelPrep.Tests;

[Collection("media")]
public sealed class FaithfulTests(MediaFixture media)
{
    private static List<double> Every(double step, double from, double to) => [.. Enumerable.Range(0, (int)((to - from) / step)).Select(i => from + i * step)];

    [Fact]
    public void Holes_shifts_and_short_tracks_are_found()
    {
        var film = Every(1 / 24.0, 0, 100);
        Assert.Null(Faithful.Picture(film, film));
        Assert.Null(Faithful.Picture(film, [.. film.Where((_, i) => i != 500)])); // one frame: some originals hold broken ones
        Assert.Contains("missing at 0:00:20", Faithful.Picture(film, [.. film.Where(t => t is < 20 or > 21)]));
        Assert.Contains("missing", Faithful.Picture(film, [.. film.Where(t => t < 99)]));
        Assert.Contains("starts at", Faithful.Picture(film, [.. film.Select(t => t + 0.2)]));
        Assert.Contains("where the original has none", Faithful.Picture([.. film.Where(t => t is < 20 or > 21)], film));
        Assert.Null(Faithful.Lost(film, [.. film.Skip(3)]));
        Assert.Contains("pictures are missing", Faithful.Lost(film, [.. film.Where((_, i) => i % 144 != 0)])); // one every 6 seconds: no hole, but it stutters
        Assert.Null(Faithful.Lost(film, [.. film.Where((_, i) => i % 2 == 0)])); // pictures stored in two halves
        var sound = Every(0.032, 0, 100);
        Assert.Null(Faithful.Sound(sound, Every(0.0213, 0, 100), 1));
        Assert.Contains("ends at", Faithful.Sound(sound, Every(0.0213, 0, 98), 1));
        Assert.Contains("missing at", Faithful.Sound(sound, [.. Every(0.0213, 0, 100).Where(t => t is < 50 or > 52)], 1));
        Assert.Contains("empty", Faithful.Sound(sound, [], 2));
    }

    [Fact]
    public async Task Real_files_are_compared_whole()
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        var dir = Directory.CreateDirectory(Path.Join(Path.GetDirectoryName(media.Source)!, "faithful")).FullName;
        string P(string n) => Path.Join(dir, n);
        async Task Ffmpeg(params string[] a) { var r = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg), ["-v", "error", "-y", .. a]); Assert.True(r.Ok, r.Errors); }
        await Ffmpeg("-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=30", "-f", "lavfi", "-i", "sine=d=30", "-c:v", "libx264", "-preset", "ultrafast", "-g", "24", "-c:a", "ac3", P("a.mkv"));
        // The same film starting on a later clock, as in .ts files.
        await Ffmpeg("-i", P("a.mkv"), "-map", "0", "-c", "copy", P("a.ts"));
        await Ffmpeg("-i", P("a.mkv"), "-map", "0", "-c:v", "copy", "-c:a", "aac", P("good.mkv"));
        await Ffmpeg("-i", P("a.mkv"), "-map", "0", "-c:a", "copy", "-c:v", "libx264", "-preset", "ultrafast", "-vf", "select='not(between(t,10,12))'", "-fps_mode", "passthrough", P("hole.mkv"));
        await Ffmpeg("-i", P("a.mkv"), "-itsoffset", "0.4", "-i", P("a.mkv"), "-map", "0:v", "-map", "1:a", "-c", "copy", P("late.mkv"));
        Task<string?> Compare(string from, string to) => Faithful.CompareAsync(media.Tools, P(from), 0, [1], P(to), default);
        Assert.Null(await Compare("a.mkv", "good.mkv"));
        Assert.Null(await Compare("a.ts", "good.mkv"));
        Assert.Contains("picture is missing at 0:00:10", await Compare("a.mkv", "hole.mkv"));
        Assert.Contains("sound track 1 starts", await Compare("a.mkv", "late.mkv"));
    }

    [Fact]
    public void Jump_points_too_far_apart_are_found()
    {
        Assert.Null(Faithful.Jumps(Every(10, 0, 100), Every(2, 0, 100), newPicture: true));
        Assert.Contains("between 0:00:00 and 0:00:10", Faithful.Jumps(Every(10, 0, 100), Every(10, 0, 100), newPicture: true)); // no better than a coarse original isn't good enough
        Assert.Null(Faithful.Jumps(Every(10, 0, 100), Every(10, 0, 100), newPicture: false)); // copied: as it was
        Assert.NotNull(Faithful.Jumps(Every(2, 0, 100), Every(10, 0, 100), newPicture: false));
        Assert.NotNull(Faithful.Jumps(Every(2, 0, 100), [], newPicture: true));
    }

    /// <summary>What makes jumping around go wrong, made on purpose: too few places to jump to. (Sound written far from its picture: see CoverArtTests.)</summary>
    [Fact]
    public async Task A_new_file_with_few_places_to_jump_to_is_refused()
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        var dir = Directory.CreateDirectory(Path.Join(Path.GetDirectoryName(media.Source)!, "jumps")).FullName;
        string P(string n) => Path.Join(dir, n);
        async Task Ffmpeg(params string[] a) { var r = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg), ["-v", "error", "-y", .. a]); Assert.True(r.Ok, r.Errors); }
        await Ffmpeg("-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=40", "-f", "lavfi", "-i", "sine=d=40", "-c:v", "libx264", "-preset", "ultrafast", "-g", "48", "-c:a", "ac3", P("a.mkv"));
        await Ffmpeg("-i", P("a.mkv"), "-c:v", "libx264", "-preset", "ultrafast", "-g", "48", "-c:a", "aac", P("good.mkv"));
        await Ffmpeg("-i", P("a.mkv"), "-c:v", "libx264", "-preset", "ultrafast", "-g", "250", "-sc_threshold", "0", "-c:a", "aac", P("coarse.mkv"));
        Assert.Null(await Faithful.CompareAsync(media.Tools, P("a.mkv"), 0, [1], P("good.mkv"), default, newPicture: true));
        Assert.Contains("no place to jump to", await Faithful.CompareAsync(media.Tools, P("a.mkv"), 0, [1], P("coarse.mkv"), default, newPicture: true));
    }
}
