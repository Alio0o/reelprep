using ReelPrep.Core.Run;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Screens;

/// <summary>
/// --run cleaner|audio|chain &lt;folder&gt; [--delete] [--readthrough] [--only text] [--stop-after seconds] [--no-wait] [--keep-subs] [--analyze-only]; "plex": Plex Direct Play with both others
/// Analyze, then run the task on every file that needs it with the app's runner and report. Afterwards it waits for
/// the network share's cached dates to expire and checks every done file still has its old modified date.
/// </summary>
internal static class RunMode
{
    public static int Run(string which, string folder, string[] flags)
    {
        var tools = new ToolSet();
        tools.RefreshAsync().GetAwaiter().GetResult();
        // "chain": the audio converter, then the light cleaner on each file (as the app runs them together).
        var chain = new TaskChain(which switch
        {
            "audio" => [new ChainStep(new AudioConverterTask(), new AudioOptions())],
            "plex" => [new ChainStep(new PlexCheckTask(), new PlexCheckOptions()), new ChainStep(new AudioConverterTask(), new AudioOptions()), new ChainStep(new LightCleanerTask(), new CleanerOptions { RemoveOtherSubtitles = !flags.Contains("--keep-subs") })],
            "chain" => [new ChainStep(new AudioConverterTask(), new AudioOptions()), new ChainStep(new LightCleanerTask(), new CleanerOptions { RemoveOtherSubtitles = !flags.Contains("--keep-subs") })],
            _ => [new ChainStep(new LightCleanerTask(), new CleanerOptions { RemoveOtherSubtitles = !flags.Contains("--keep-subs") })],
        });
        var settings = new RunSettings
        {
            KeepOriginals = !flags.Contains("--delete"),
            ReadThrough = flags.Contains("--readthrough") ? ReadThroughMode.Always : ReadThroughMode.LocalOnly,
        };
        string? only = Flag(flags, "--only");
        double? stopAfter = Flag(flags, "--stop-after") is { } s ? double.Parse(s, System.Globalization.CultureInfo.InvariantCulture) : null;

        var result = Analyzer.AnalyzeAsync(folder, chain, tools, _ => { }, _ => { }, CancellationToken.None).GetAwaiter().GetResult();
        foreach (var line in result.Recovered) Console.WriteLine("recovered: " + line);
        if (flags.Contains("--analyze-only"))
        {
            // Reads only: what Analyze plans, and every file Plex would still transcode, with why.
            foreach (var g in result.Plans.GroupBy(p => p.Action)) Console.WriteLine($"{g.Key}: {g.Count()}");
            var flagged = result.Plans.Where(p => p.WontDirectPlay).ToList();
            Console.WriteLine($"Won't direct play: {flagged.Count}");
            foreach (var g in flagged.SelectMany(p => p.PlexIssues).GroupBy(i => i).OrderByDescending(g => g.Count())) Console.WriteLine($"  {g.Count(),5}  {g.Key}");
            foreach (var p in flagged.Take(40)) Console.WriteLine($"  - {Path.GetRelativePath(folder, p.Path)}: {string.Join("; ", p.PlexIssues)}");
            return 0;
        }
        var todo = result.Plans.Where(p => p.ChangesSomething && (only == null || Path.GetFileName(p.Path).Contains(only, StringComparison.OrdinalIgnoreCase))).ToList();
        var start = DateTime.Now;
        using var report = new RunReport(chain.FileName, folder, Runner.Describe(chain, settings), start);
        Console.WriteLine($"{chain.Name}: {todo.Count} files. Originals {(settings.KeepOriginals ? "kept" : "deleted")}, read-through {settings.ReadThrough}. Report: {report.Dir}");
        var runner = new Runner(chain, tools, folder, settings, report);
        string lastStage = "";
        runner.Progress += (_, stage, pct) =>
        {
            if (stage == lastStage) return;
            lastStage = stage;
            Console.WriteLine($"    {DateTime.Now:HH:mm:ss} {stage}");
        };
        int failed = 0;
        var done = new List<(string Path, DateTime Modified)>();
        foreach (var plan in todo)
        {
            var t = DateTime.Now;
            using var cts = new CancellationTokenSource();
            if (stopAfter is { } secs) cts.CancelAfter(TimeSpan.FromSeconds(secs));
            var r = runner.RunFileAsync(plan, cts.Token).GetAwaiter().GetResult();
            if (r.Outcome == FileOutcome.Failed) failed++;
            if (r.Ok && plan.Info != null) done.Add((r.Output, plan.Info.ModifiedUtc));
            Console.WriteLine($"{r.Outcome,-9} {(DateTime.Now - t).TotalSeconds,6:0.0}s  {Path.GetFileName(plan.Path)}  {Format(plan.Size)} → {Format(r.SizeAfter)}  {r.Message}{(r.KeptAt != null ? "  kept: " + r.KeptAt : "")}");
            if (stopAfter != null) break;
        }
        Console.WriteLine($"{done.Count} of {todo.Count} done, {failed} failed, in {(DateTime.Now - start).TotalSeconds:0}s");

        if (done.Count > 0 && !flags.Contains("--no-wait"))
        {
            Thread.Sleep(TimeSpan.FromSeconds(25)); // past the SMB client's cache of file details
            int wrong = 0;
            foreach (var (path, modified) in done)
            {
                var now = new FileInfo(path).LastWriteTimeUtc;
                if (Math.Abs((now - modified).TotalSeconds) > 2) { wrong++; Console.WriteLine($"DATE CHANGED {Path.GetFileName(path)}: {modified:u} → {now:u}"); }
            }
            Console.WriteLine(wrong == 0 ? $"Dates: all {done.Count} kept." : $"Dates: {wrong} changed.");
            if (wrong > 0) failed++;
        }
        return failed == 0 ? 0 : 1;
    }

    private static string? Flag(string[] flags, string name) => Array.IndexOf(flags, name) is var i and >= 0 && i + 1 < flags.Length ? flags[i + 1] : null;

    private static string Format(long bytes) => $"{bytes / 1048576.0:0.0} MB";
}

/// <summary>--originals &lt;folder&gt; [--restore text] [--empty]: list kept originals, put one back, or delete them all.</summary>
internal static class OriginalsMode
{
    public static int Run(string folder, string[] flags)
    {
        var kept = Originals.List(folder);
        foreach (var k in kept) Console.WriteLine($"kept {k.Day:yyyy-MM-dd}  {k.Size / 1048576.0,7:0.0} MB  {k.RelPath}");
        Console.WriteLine($"{kept.Count} kept, {Originals.TotalSize(folder) / 1048576.0:0} MB");
        if (Array.IndexOf(flags, "--restore") is var i and >= 0 && i + 1 < flags.Length)
        {
            var k = kept.Single(x => x.Name.Contains(flags[i + 1], StringComparison.OrdinalIgnoreCase));
            Console.WriteLine("restored: " + Originals.Restore(k, DateTime.Now));
        }
        if (flags.Contains("--empty")) Console.WriteLine($"deleted {Originals.Delete(folder)}; left {Originals.List(folder).Count}");
        return 0;
    }
}
