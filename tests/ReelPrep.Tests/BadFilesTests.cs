using System.Globalization;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Run;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Tests;

/// <summary>
/// Files as careless tools leave them: labels that lie about frame rate, bitrate and length, uneven or late timing. Each one is measured,
/// tested and compressed for real; the result must hold every picture, at its own time, and look like the original.
/// </summary>
[Collection("media")]
public sealed class BadFilesTests(MediaFixture media)
{
    private const string Film = "testsrc2=s=480x270:r={0}:d=40,noise=alls=3:allf=t";

    private async Task<string> Run(ToolId tool, params string[] a)
    {
        var r = await ProcessRunner.RunAsync(media.Tools.PathOf(tool), a);
        Assert.True(r.Ok, r.All);
        return r.Output;
    }

    private Task Make(string file, string rate, params string[] more) => Run(ToolId.Ffmpeg, ["-v", "error", "-y", "-f", "lavfi", "-i", string.Format(CultureInfo.InvariantCulture, Film, rate), "-f", "lavfi", "-i", "sine=d=40",
        "-c:v", "libx264", "-preset", "ultrafast", "-crf", "8", "-pix_fmt", "yuv420p", "-c:a", "ac3", .. more, file]);

    private async Task<List<double>> Times(string file) =>
        [.. (await Run(ToolId.Ffprobe, "-v", "error", "-select_streams", "v:0", "-show_entries", "frame=pts_time", "-of", "csv=p=0", file)).Split('\n')
            .Select(l => l.Trim().Trim(',')).Where(l => l.Length > 0).Select(l => double.Parse(l, CultureInfo.InvariantCulture)).Order()];

    /// <summary>Writes another length in the file's header (no tool offers to).</summary>
    private static void WriteLength(string file, double seconds)
    {
        var bytes = File.ReadAllBytes(file);
        int at = bytes.AsSpan(0, 65536).IndexOf((ReadOnlySpan<byte>)[0x44, 0x89, 0x88]);
        Assert.True(at > 0, "no length found");
        System.Buffers.Binary.BinaryPrimitives.WriteDoubleBigEndian(bytes.AsSpan(at + 3), seconds * 1000);
        File.WriteAllBytes(file, bytes);
    }

    private async Task Edit(string file, params string[] set) => await Run(ToolId.Mkvpropedit, [file, .. set]);

    /// <summary>Plex Direct Play converts pictures too, so it has to keep them all as well.</summary>
    [Theory]
    [InlineData(42_000_000)]
    [InlineData(16_683_333)]
    public async Task Plex_Direct_Play_keeps_every_picture_too(int claimed)
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        var dir = Directory.CreateDirectory(Path.Join(media.Copy(), "direct" + claimed)).FullName;
        var film = Path.Join(dir, "Old Film (1999).mkv");
        await Run(ToolId.Ffmpeg, "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=480x270:r=24000/1001:d=30", "-f", "lavfi", "-i", "sine=d=30",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p10le", "-c:a", "ac3", film);
        await Edit(film, "--edit", "track:v1", "--set", $"default-duration={claimed}");
        var before = await Times(film);
        var chain = new TaskChain([new ChainStep(new Core.Tasks.PlexCheckTask(), new Core.Tasks.PlexCheckOptions())]);
        var plan = (await Analyzer.AnalyzeAsync(dir, chain, media.Tools)).Plans.Single();
        var done = await new Runner(chain, media.Tools, dir, new RunSettings(), null).RunFileAsync(plan, CancellationToken.None);
        Assert.True(done.Ok, done.Message);
        var after = await Times(done.Output);
        Assert.Equal(before.Count, after.Count);
        double shift = after[0] - before[0];
        Assert.InRange(before.Zip(after, (a, b) => Math.Abs(b - a - shift)).Max(), 0, 0.0021);
    }

    [Theory]
    [InlineData("claims fewer pictures a second")]
    [InlineData("claims far fewer")]
    [InlineData("claims more")]
    [InlineData("claims no rate")]
    [InlineData("claims a wrong bitrate")]
    [InlineData("claims a wrong length")]
    [InlineData("uneven timing")]
    [InlineData("two rates in one film")]
    [InlineData("starts late")]
    [InlineData("transport stream")]
    [InlineData("mp4 with 29.97")]
    [InlineData("50 a second")]
    public async Task Is_measured_and_compressed_as_it_really_is(string kind)
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        var dir = Directory.CreateDirectory(Path.Join(media.Copy(), "bad")).FullName;
        string P(string n) => Path.Join(dir, n);
        var film = P("Bad Film (2004).mkv");
        const string ntsc = "24000/1001";
        switch (kind)
        {
            case "claims fewer pictures a second": await Make(film, ntsc); await Edit(film, "--edit", "track:v1", "--set", "default-duration=42000000"); break;
            case "claims far fewer": await Make(film, ntsc); await Edit(film, "--edit", "track:v1", "--set", "default-duration=80000000"); break;
            case "claims more": await Make(film, ntsc); await Edit(film, "--edit", "track:v1", "--set", "default-duration=16683333"); break;
            case "claims no rate": await Make(film, ntsc); await Edit(film, "--edit", "track:v1", "--delete", "default-duration"); break;
            case "claims a wrong bitrate":
                await Make(film, ntsc, "-metadata:s:v:0", "BPS=300000", "-metadata:s:v:0", "NUMBER_OF_BYTES=1500000"); break;
            case "claims a wrong length": await Make(film, ntsc); WriteLength(film, 95); break;
            case "uneven timing": await Make(film, "25", "-vf", "select='not(eq(mod(n,7),3))+not(mod(n,3))',setpts='PTS+0.011*mod(N,2)/TB'", "-fps_mode", "passthrough", "-enc_time_base", "1/1000"); break;
            case "two rates in one film": await Make(film, "50", "-vf", "select='lt(t,20)+not(mod(n,2))'", "-fps_mode", "passthrough"); break;
            case "starts late":
                await Make(P("a.mkv"), ntsc);
                await Run(ToolId.Ffmpeg, "-v", "error", "-itsoffset", "3.5", "-i", P("a.mkv"), "-map", "0", "-c", "copy", "-copyts", film); break;
            case "transport stream": film = P("Bad Film (2004).ts"); await Make(film, "25"); break;
            case "mp4 with 29.97": film = P("Bad Film (2004).mp4"); await Make(film, "30000/1001"); break;
            case "50 a second": await Make(film, "50"); break;
        }
        var before = await Times(film);
        Assert.True(before.Count > 700, $"only {before.Count} pictures made");

        var c = new Compressor(media.Tools, await EncoderCheck.DetectAsync(media.Tools, default));
        var o = new CompressOptions { KeepOriginals = true };
        var plan = await c.MeasureAsync(CompressPlan.Make(await c.ProbeAsync(film, default), o), o, default);
        Assert.InRange(plan.Duration, 38.5, 45);
        double real = plan.Info.Size * 8 / 40.0 / 1000;
        Assert.InRange(plan.SourceVideoKbps, real * 0.7, real * 1.02);

        var (best, _) = await c.TestAsync(plan, o, null, default);
        Assert.InRange(best.Score, 80, 100);
        var r = await c.EncodeAsync(plan, best.Setting, o, null, default);
        Assert.True(r.Outcome == FileOutcome.Replaced, r.Message);

        var after = await Times(r.Output);
        Assert.Equal(before.Count, after.Count);
        // The whole film may move by its own start; no picture may move against another.
        double shift = after[0] - before[0];
        Assert.InRange(before.Zip(after, (a, b) => Math.Abs(b - a - shift)).Max(), 0, 0.0021);

        // The right picture in the right place, all the way: compared one by one with the kept original.
        var log = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg), ["-v", "info", "-hide_banner", "-nostdin", "-i", r.Output, "-i", r.KeptAt!, "-lavfi",
            "[0:v]format=yuv420p,setpts=N/24/TB[a];[1:v]format=yuv420p,setpts=N/24/TB[b];[a][b]ssim", "-f", "null", "-"]);
        var ssim = System.Text.RegularExpressions.Regex.Match(log.All, @"All:([\d.]+)");
        Assert.True(ssim.Success, log.All);
        Assert.InRange(double.Parse(ssim.Groups[1].Value, CultureInfo.InvariantCulture), 0.9, 1);
    }
}
