using Avalonia.Controls;
using Avalonia.Threading;
using ReelPrep.App.ViewModels;
using ReelPrep.App.Views;

namespace ReelPrep.Screens;

/// <summary>Compress and Plex Direct Play working in the same folder at the same time, on copies.</summary>
internal static class BothMode
{
    public static int Run(MainWindow window, MainWindowViewModel vm, string films, string outDir, Action<Window, string, string> save, Action<Task> wait)
    {
        var dir = Path.Join(outDir, "both");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        foreach (var f in Directory.EnumerateFiles(films)) File.Copy(f, Path.Join(dir, Path.GetFileName(f)));
        var all = Directory.EnumerateFiles(dir, "*.mkv").Order().ToList();
        vm.Compress.TestQuality = false;
        vm.Compress.KeepOriginals = false;
        wait(vm.Compress.AddAsync([.. all.Take(2)]));
        var batch = vm.Compress.StartCommand.ExecuteAsync(null);
        vm.Page = "direct";
        vm.Folder = dir;
        int analyses = 0;
        // Analyzing over and over in the folder being compressed must not disturb it.
        while (!batch.IsCompleted)
        {
            wait(vm.AnalyzeCommand.ExecuteAsync(null));
            analyses++;
            if (vm.LastRunText == null && vm.CanRun)
            {
                wait(vm.RunTaskCommand.ExecuteAsync(null));
                Console.WriteLine($"Run while Compress is {(batch.IsCompleted ? "DONE (too late to tell)" : "working")}: {vm.LastRunText} {vm.Error}");
                if (analyses == 2) save(window, outDir, "40-both");
            }
            for (int i = 0; i < 100; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
        }
        wait(batch);
        Console.WriteLine($"{analyses} analyses meanwhile. Compress: {vm.Compress.Message} {vm.Compress.Error}");
        foreach (var r in vm.Compress.Rows) Console.WriteLine($"  {r.Name}: {r.Status}");
        Console.WriteLine("Left: " + string.Join(", ", new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { AttributesToSkip = 0, RecurseSubdirectories = true }).Select(f => f.Name)));
        return 0;
    }
}
