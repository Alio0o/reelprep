using ReelPrep.Core;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Media;
using ReelPrep.Core.Tools;

namespace ReelPrep.Screens;

/// <summary>"--faithful original made [original made …]": the comparison Compress does before it replaces a file. Reads only.</summary>
internal static class FaithfulMode
{
    public static async Task<int> Run(string[] files)
    {
        var tools = new ToolSet();
        await tools.RefreshAsync();
        int bad = 0;
        for (int i = 0; i + 1 < files.Length; i += 2)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var info = await FfprobeProbe.ProbeAsync(tools.PathOf(ToolId.Ffprobe), files[i]);
            var plan = CompressPlan.Make(info, new CompressOptions());
            var wrong = await Faithful.CompareAsync(tools, files[i], plan.Video.Id, [.. plan.Audio.Select(a => a.Track.Id)], files[i + 1], default, newPicture: true);
            Console.WriteLine($"  whole file: {wrong ?? "fine"} ({watch.Elapsed.TotalSeconds:0.0} s)");
            var jump = await JumpTest.RunAsync(tools, files[i], plan.Video, plan.Audio.Count > 0 ? plan.Audio[0].Track.Id : null, files[i + 1], plan.Duration, Faithful.Gap, default);
            Console.WriteLine($"  jumps: {jump ?? "fine"}");
            wrong ??= jump;
            if (wrong != null) bad++;
            Console.WriteLine($"{(wrong == null ? "same" : "DIFFERENT: " + wrong)} ({watch.Elapsed.TotalSeconds:0.0} s): {Path.GetFileName(files[i + 1])}");
        }
        return bad;
    }
}
