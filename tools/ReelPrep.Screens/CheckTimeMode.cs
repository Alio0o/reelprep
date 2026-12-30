using System.Diagnostics;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Run;
using ReelPrep.Core.Scan;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Screens;

/// <summary>--check-time &lt;folder&gt;: how long each step of Library Check takes on a real library. Reads only; no clean-up. Use a copy of the data folder (REELPREP_DATA).</summary>
internal static class CheckTimeMode
{
    public static int Run(string root)
    {
        var tools = new ToolSet();
        tools.RefreshAsync().GetAwaiter().GetResult();
        var clock = Stopwatch.StartNew();
        void Said(string what) { Console.WriteLine($"{clock.Elapsed.TotalSeconds,6:0.0} s  {what}"); clock.Restart(); }
        var scan = Scanner.Scan(root);
        Said($"found {scan.Files.Count} videos");
        var task = new PlexCheckTask();
        var cache = ProbeCache.For(task.Id);
        int fresh = scan.Files.Count(f => cache.Get(f) == null);
        Said($"{cache.Count} saved analyses loaded; {fresh} videos are new or changed");
        var chain = new TaskChain(task, new PlexCheckOptions());
        int done = 0;
        var plans = new FilePlan[scan.Files.Count];
        Parallel.ForEachAsync(Enumerable.Range(0, scan.Files.Count), new ParallelOptions { MaxDegreeOfParallelism = 3 }, async (i, ct) =>
        {
            plans[i] = await chain.PlanFileAsync(scan.Files[i], tools, ct, scan.Subtitles.GetValueOrDefault(scan.Files[i].Path));
            if (Interlocked.Increment(ref done) % 500 == 0) Console.WriteLine($"          {done} read after {clock.Elapsed.TotalSeconds:0.0} s");
        }).GetAwaiter().GetResult();
        Said("tracks and loose subtitles read");
        int made = plans.Count(p => p.Info != null && CompressHistory.MadeHere(p.Info, open: false) != null);
        Said($"{made} made by Compress");
        cache.Save();
        return 0;
    }
}
