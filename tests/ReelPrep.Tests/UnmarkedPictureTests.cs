using ReelPrep.Core;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Tests;

/// <summary>Files where no picture, or not the first ones, are marked as places to jump to: ffmpeg leaves those out of a copy unless told not to.</summary>
[Collection("media")]
public sealed class UnmarkedPictureTests(MediaFixture media)
{
    private async Task Ffmpeg(params string[] a)
    {
        var r = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg), ["-v", "error", "-y", .. a]);
        Assert.True(r.Ok, r.Errors);
    }

    private async Task<int> Pictures(string file)
    {
        var r = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffprobe), ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0", file]);
        return r.Output.Split('\n').Count(l => l.Trim().Length > 0);
    }

    private async Task<string> Make(string dir, int marked)
    {
        var whole = Path.Join(dir, "whole.mkv");
        var file = Path.Join(dir, "film.mkv");
        await Ffmpeg("-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=12", "-f", "lavfi", "-i", "sine=d=12", "-c:v", "libx264", "-preset", "ultrafast",
            "-g", marked == 0 ? "9999" : "144", "-keyint_min", marked == 0 ? "9999" : "144", "-sc_threshold", "0", "-c:a", "libopus", whole);
        await Ffmpeg("-i", whole, "-map", "0", "-c", "copy", "-copyinkf:v", "-bsf:v", "noise=drop='lt(n,1)'", file);
        return file;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Converting_the_sound_keeps_every_picture(int marked)
    {
        Assert.True(media.Missing == null, "Needs " + media.Missing);
        var dir = Directory.CreateDirectory(Path.Join(Path.GetDirectoryName(media.Source)!, "unmarked" + marked)).FullName;
        var file = await Make(dir, marked);
        int there = await Pictures(file);
        Assert.True(there > 250);
        var task = new AudioConverterTask();
        var options = new AudioOptions();
        var plan = task.Plan(await task.ProbeAsync(media.Tools, file, default), options);
        Assert.Equal(FileAction.Rewrite, plan.Action);
        var made = Path.Join(dir, "made.mkv");
        foreach (var step in task.Steps(plan, options, made).Where(s => s.Tool == ToolId.Ffmpeg))
        {
            var r = await ProcessRunner.RunAsync(media.Tools.PathOf(ToolId.Ffmpeg), step.Args);
            Assert.True(r.Ok, r.Errors);
        }
        Assert.Equal(there, await Pictures(made));

        // The copy as it used to be made must never pass.
        var old = Path.Join(dir, "old.mkv");
        await Ffmpeg("-i", file, "-map", "0", "-c", "copy", "-c:a", "ac3", old);
        Assert.True(await Pictures(old) < there);
        Assert.NotNull(await Faithful.CompareAsync(media.Tools, file, 0, [1], old, default));
        if (marked == 0) Assert.Contains("the original has no picture", await Faithful.CompareAsync(media.Tools, old, 0, [1], old, default));
    }
}
