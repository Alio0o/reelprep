using ReelPrep.Core.Run;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Screens;

/// <summary>
/// --run cleaner|audio &lt;folder&gt; [--delete] [--readthrough] [--only text] [--stop-after seconds] [--no-wait]
/// Analyze, then run the task on every file that needs it with the app's runner and report. Afterwards it waits for
/// the network share's cached dates to expire and checks every done file still has its old modified date.
/// </summary>
internal static class RunMode
{
    public static int Run(string which, string folder, string[] flags)
    {
        var tools = new ToolSet();
        tools.RefreshAsync().GetAwaiter().GetResult();
        IMediaTask task = which == "audio" ? new AudioConverterTask() : new LightCleanerTask();
        object options = which == "audio" ? new AudioOptions() : new CleanerOptions();
        var settings = new RunSettings
        {
            KeepOriginals = !flags.Contains("--delete"),
            ReadThrough = flags.Contains("--readthrough") ? ReadThroughMode.Always : ReadThroughMode.LocalOnly,
        };
        string? only = Flag(flags, "--only");
        double? stopAfter = Flag(flags, "--stop-after") is { } s ? double.Parse(s, System.Globalization.CultureInfo.InvariantCulture) : null;

        var result = Analyzer.AnalyzeAsync(folder, task, options, tools, _ => { }, _ => { }, CancellationToken.None).GetAwaiter().GetResult();
        foreach (var line in result.Recovered) Console.WriteLine("recovered: " + line);
        var todo = result.Plans.Where(p => p.ChangesSomething && (only == null || Path.GetFileName(p.Path).Contains(only, StringComparison.OrdinalIgnoreCase))).ToList();
        var start = DateTime.Now;
        using var report = new RunReport(task.Name, folder, Runner.Describe(task, options, settings), start);
        Console.WriteLine($"{task.Name}: {todo.Count} files. Originals {(settings.KeepOriginals ? "kept" : "deleted")}, read-through {settings.ReadThrough}. Report: {report.Dir}");
        var runner = new Runner(task, options, tools, folder, settings, report);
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
