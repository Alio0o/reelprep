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
        vm.SelectedTask = vm.Tasks.First(t => t.Task is AudioConverterTask);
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

    private static void Wait(Task t)
    {
        while (!t.IsCompleted) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
        t.GetAwaiter().GetResult();
    }
}
