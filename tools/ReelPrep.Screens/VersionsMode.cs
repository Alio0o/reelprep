using ReelPrep.Core.Compare;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Media;
using ReelPrep.Core.Tools;

namespace ReelPrep.Screens;

/// <summary>Compare from the command line: --versions &lt;file&gt; &lt;file&gt; [&lt;file&gt;…]. Only reads the files.</summary>
internal static class VersionsMode
{
    public static int Run(string[] files)
    {
        try { return RunAsync(files).GetAwaiter().GetResult(); }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }

    private static async Task<int> RunAsync(string[] files)
    {
        var tools = new ToolSet();
        await tools.RefreshAsync();
        var enc = await EncoderCheck.DetectAsync(tools);
        var c = new Comparer(tools, enc);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var infos = await Task.WhenAll(files.Select(f => FfprobeProbe.ProbeAsync(tools.PathOf(ToolId.Ffprobe), f)));
        string last = "";
        void Progress(string s, double p) { if (s != last) Console.WriteLine($"  {clock.Elapsed.TotalSeconds,5:0.0}s {last = s}"); }
        var l = await c.LineUpAsync(infos, Progress, default, int.TryParse(Environment.GetEnvironmentVariable("REELPREP_SCENES"), out var n) ? n : 32);
        try
        {
            Console.WriteLine($"{l.Scenes.Count} of {l.Tried} scenes, {l.Width}x{l.Height}");
            for (int i = 0; i < files.Length; i++) Console.WriteLine($"  [{i}] {Path.GetFileName(files[i])}: shifts {string.Join(" ", l.Scenes.Select(s => (s.At[i].Time - s.At[0].Time).ToString("0.00")).Distinct().Take(12))}");
            foreach (var note in l.Notes) Console.WriteLine("  note: " + note);
            var (best, close) = await c.PickBestAsync(l, Progress, default);
            Console.WriteLine("  fine detail (dB): " + string.Join("  ", (await c.DetailAsync(l, default)).Select((d, i) => $"[{i}] {d:0.0}")));
            foreach (int i in Enumerable.Range(0, files.Length).Where(i => i != best))
                Console.WriteLine($"  [{i}] measured against: " + string.Join("  ", await Task.WhenAll(Enumerable.Range(0, files.Length).Where(j => j == best).Select(async j => { var p = await c.MeasureAsync(l, i, j, default); return $"[{j}] {p.Mean:0.00} real {p.Real:0.00}"; }))));
            var against = Enumerable.Range(0, files.Length).Select(i => i == best ? 100 : c.MeasureAsync(l, i, best, default).Result.Score).ToList();
            foreach (var p in Ranking.Place(best, against, [.. infos.Select(i => i.Size)]))
                Console.WriteLine($"{p.Place}. [{p.Index}] {p.Score:0.0}  {infos[p.Index].Size / 1e9:0.00} GB {(p.BestQuality ? "best quality " : "")}{(p.BestValue ? "best value" : "")}");
            Console.WriteLine($"lead {(close ? "too close" : "clear")}, {clock.Elapsed.TotalSeconds:0} s, clips {new DirectoryInfo(l.Dir).EnumerateFiles().Sum(f => f.Length) / 1e9:0.0} GB");
        }
        finally { Comparer.Discard(l); }
        return 0;
    }
}
