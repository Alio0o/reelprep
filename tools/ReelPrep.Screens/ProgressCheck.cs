using Avalonia.Threading;
using ReelPrep.App.ViewModels;
using ReelPrep.Core.Tasks;

namespace ReelPrep.Screens;

/// <summary>--progress-check &lt;work dir&gt; &lt;test media&gt;: runs the audio converter through the view model and
/// prints the per-file percentages the window would show.</summary>
internal static class ProgressCheck
{
    public static int Run(MainWindowViewModel vm, string media)
    {
        vm.ConfirmDialog = (_, _, _) => Task.FromResult(true);
        vm.ChooseSteps(audio: true, cleaner: false);
        vm.UseFolder(media);
        Wait(vm.AnalyzeCommand.ExecuteAsync(null));
        var run = vm.RunTaskCommand.ExecuteAsync(null);
        var seen = new SortedSet<string>();
        while (!run.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            vm.Tick();
            if (vm.CurrentStageText.Length > 0) seen.Add($"{vm.CurrentStageText} | bar {vm.CurrentPercent:0}");
            Thread.Sleep(5);
        }
        Wait(run);
        foreach (var s in seen) Console.WriteLine(s);
        return 0;
    }

    /// <summary>REELPREP_BATCH=&lt;folder&gt;: compresses a folder as the Compress screen does; REELPREP_FIRSTONLY=1 tests only the first video. Replaces the files in it.</summary>
    public static int Batch(MainWindowViewModel vm, string folder)
    {
        vm.ConfirmDialog = (_, _, _) => Task.FromResult(true);
        var c = vm.Compress;
        c.TestFirstOnly = Environment.GetEnvironmentVariable("REELPREP_FIRSTONLY") == "1";
        Wait(c.AddAsync([folder]));
        var run = c.StartCommand.ExecuteAsync(null);
        var seen = new HashSet<string>();
        while (!run.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            foreach (var r in c.Rows) if (seen.Add($"{r.Name}: {r.Status} | {r.After} | {r.QualityDetail}")) Console.WriteLine($"{DateTime.Now:HH:mm:ss} {r.Name}: {r.Status} | {r.After} | {r.QualityDetail}");
            Thread.Sleep(50);
        }
        Wait(run);
        foreach (var r in c.Rows) Console.WriteLine($"END {r.Name}: {r.Status} | {r.Now} -> {r.After} | {r.Quality} {r.QualityDetail}");
        Console.WriteLine(c.Error + c.Message);
        return 0;
    }

    private static void Wait(Task t)
    {
        while (!t.IsCompleted) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
        t.GetAwaiter().GetResult();
    }
}
