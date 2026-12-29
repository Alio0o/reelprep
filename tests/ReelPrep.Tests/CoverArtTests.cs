using ReelPrep.Core.Compress;
using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Tools;

namespace ReelPrep.Tests;

/// <summary>The poster stored inside a video is still there after compressing it.</summary>
[Collection("media")]
public sealed class CoverArtTests(MediaFixture media)
{
    [Theory]
    [InlineData(".mkv", CompressSpeed.Slow)]
    [InlineData(".mkv", CompressSpeed.Fast)]
    [InlineData(".mp4", CompressSpeed.Slow)]
    public async Task Compress_keeps_the_cover(string ext, CompressSpeed speed)
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        if (speed != CompressSpeed.Slow && !(await EncoderCheck.DetectAsync(media.Tools, default)).GraphicsCard) return; // the processor has one speed
        var ffmpeg = media.Tools.PathOf(ToolId.Ffmpeg);
        var dir = Directory.CreateDirectory(Path.Join(Path.GetDirectoryName(media.Source)!, $"cover{ext[1..]}{speed}")).FullName;
        string jpg = Path.Join(dir, "poster.jpg"), film = Path.Join(dir, "Film" + ext);
        async Task Ff(params string[] args) { var r = await ProcessRunner.RunAsync(ffmpeg, ["-v", "error", "-y", .. args]); Assert.True(r.Ok, r.Errors); }
        await Ff("-f", "lavfi", "-i", "testsrc=s=300x400", "-frames:v", "1", jpg);
        string[] source = ["-f", "lavfi", "-i", "testsrc2=s=640x360:r=24:d=60", "-f", "lavfi", "-i", "sine=d=60"];
        string[] codec = ["-c:v:0", "libx264", "-preset", "ultrafast", "-pix_fmt:v:0", "yuv420p", "-c:a", "aac"];
        if (ext == ".mkv") await Ff([.. source, "-attach", jpg, "-metadata:s:t", "mimetype=image/jpeg", "-metadata:s:t", "filename=cover.jpg", .. codec, film]);
        else await Ff([.. source, "-i", jpg, "-map", "0", "-map", "1", "-map", "2", .. codec, "-c:v:1", "copy", "-disposition:v:1", "attached_pic", film]);

        var c = new Compressor(media.Tools, await EncoderCheck.DetectAsync(media.Tools, default));
        var before = await c.ProbeAsync(film, default);
        Assert.True(CoverArt.In(before));
        var o = new CompressOptions { Speed = speed };
        var r = await c.EncodeAsync(CompressPlan.Make(before, o), new EncodeSetting(35), o, null, default);
        Assert.True(r.Outcome == FileOutcome.Replaced, r.Message);
        Assert.DoesNotContain("cover", r.Message);

        var after = await c.ProbeAsync(r.Output, default);
        var picture = Assert.Single(after.Tracks, t => t.AttachedPicture);
        Assert.Equal((300, 400, "cover.jpg", "image/jpeg"), (picture.Width, picture.Height, picture.AttachmentName, picture.AttachmentMime));
        Assert.Single(after.Video);
        // The same picture, byte for byte.
        var saved = Path.Join(dir, "saved.jpg");
        await Ff("-i", r.Output, "-map", $"0:{picture.Id}", "-c", "copy", "-frames:v", "1", "-f", "image2", saved);
        Assert.Equal(File.ReadAllBytes(jpg), File.ReadAllBytes(saved));
    }

    /// <summary>
    /// Sound and picture must lie side by side in the file, also where no subtitle comes for a long time. When the sound is
    /// written far ahead, a player that jumps there shows the picture racing to catch up.
    /// </summary>
    [Theory]
    [InlineData(CompressSpeed.Slow)]
    [InlineData(CompressSpeed.Fast)]
    public async Task Sound_stays_beside_the_picture(CompressSpeed speed)
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        if (speed != CompressSpeed.Slow && !(await EncoderCheck.DetectAsync(media.Tools, default)).GraphicsCard) return; // the processor has one speed
        var dir = Directory.CreateDirectory(Path.Join(Path.GetDirectoryName(media.Source)!, "side" + speed)).FullName;
        string srt = Path.Join(dir, "s.srt"), film = Path.Join(dir, "Film.mkv");
        File.WriteAllText(srt, "1\n00:00:02,000 --> 00:00:03,000\nFirst\n\n2\n00:02:55,000 --> 00:02:56,000\nLast\n");
        var made = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg), ["-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=180", "-f", "lavfi", "-i", "anoisesrc=d=180:a=0.2", "-i", srt,
            "-map", "0", "-map", "1", "-map", "2", "-c:v", "libx264", "-preset", "ultrafast", "-g", "48", "-c:a", "aac", "-c:s", "srt", "-metadata:s:s", "language=eng", "-metadata:s:a", "language=eng", film]);
        Assert.True(made.Ok, made.Errors);
        var c = new Compressor(media.Tools, await EncoderCheck.DetectAsync(media.Tools, default));
        var o = new CompressOptions { Speed = speed };
        var r = await c.EncodeAsync(CompressPlan.Make(await c.ProbeAsync(film, default), o), new EncodeSetting(30), o, null, default);
        Assert.True(r.Outcome == FileOutcome.Replaced, r.Message);
        Assert.Single((await c.ProbeAsync(r.Output, default)).Subtitles);
        var ahead = await Layout.ApartAsync(media.Tools, r.Output, default);
        Assert.True(ahead < 2, $"Sound and picture lie {ahead:0.0} seconds apart.");
    }

    /// <summary>The last check before a file may replace anything: one that's out of order is put right, content untouched, and an orderly one is left alone.</summary>
    [Fact]
    public async Task A_file_out_of_order_is_put_right()
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        var dir = Directory.CreateDirectory(Path.Join(Path.GetDirectoryName(media.Source)!, "order")).FullName;
        string P(string n) => Path.Join(dir, n);
        async Task<string> Ffmpeg(params string[] a) { var r = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg), ["-v", "error", "-y", .. a]); Assert.True(r.Ok, r.Errors); return r.Output; }
        Task<string> Content(string f) => Ffmpeg("-i", f, "-map", "0", "-c", "copy", "-bsf:v", "h264_mp4toannexb", "-f", "streamhash", "-");
        File.WriteAllText(P("s.srt"), "1\n00:00:02,000 --> 00:00:03,000\nFirst\n\n2\n00:02:55,000 --> 00:02:56,000\nLast\n");
        await Ffmpeg("-f", "lavfi", "-i", "testsrc2=s=640x360:r=24:d=180", "-c:v", "libx264", "-preset", "ultrafast", "-g", "48", P("v.mkv"));
        await Ffmpeg("-f", "lavfi", "-i", "anoisesrc=d=180:a=0.2", "-i", P("s.srt"), "-map", "0", "-map", "1", "-c:a", "aac", "-c:s", "srt", P("rest.mkv"));
        await Ffmpeg("-i", P("v.mkv"), "-i", P("rest.mkv"), "-map", "0", "-map", "1", "-c", "copy", P("bad.mkv"));
        Assert.True(await Layout.ApartAsync(media.Tools, P("bad.mkv"), default) > Layout.TooFar);
        var before = await Content(P("bad.mkv"));
        Assert.Null(await Layout.EnsureAsync(media.Tools, P("bad.mkv"), default));
        Assert.True(await Layout.ApartAsync(media.Tools, P("bad.mkv"), default) < 2);
        Assert.Equal(before, await Content(P("bad.mkv")));
        var written = File.GetLastWriteTimeUtc(P("bad.mkv"));
        Assert.Null(await Layout.EnsureAsync(media.Tools, P("bad.mkv"), default));
        Assert.Equal(written, File.GetLastWriteTimeUtc(P("bad.mkv")));
        // An unfinished file has another ending; the check must see it all the same.
        await Ffmpeg("-i", P("v.mkv"), "-i", P("rest.mkv"), "-map", "0", "-map", "1", "-c", "copy", P("bad.mkv"));
        File.Move(P("bad.mkv"), P("bad.mkv.reelprep-partial"));
        Assert.Null(await Layout.EnsureAsync(media.Tools, P("bad.mkv.reelprep-partial"), default));
        Assert.True(await Layout.ApartAsync(media.Tools, P("bad.mkv.reelprep-partial"), default) < 2);
        File.Move(P("bad.mkv.reelprep-partial"), P("bad.mkv"));
        // Sound that goes on after the last picture is no fault.
        await Ffmpeg("-i", P("bad.mkv"), "-t", "60", "-map", "0:v", "-c", "copy", P("short.mkv"));
        await Ffmpeg("-i", P("short.mkv"), "-i", P("rest.mkv"), "-map", "0:v", "-map", "1:a", "-c", "copy", P("longer.mkv"));
        Assert.True(await Layout.ApartAsync(media.Tools, P("longer.mkv"), default) < Layout.TooFar);
    }
}
