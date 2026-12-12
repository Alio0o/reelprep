using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using ReelPrep.App.ViewModels;
using ReelPrep.App.Views;
using ReelPrep.Core.Tasks;

namespace ReelPrep.Screens;

/// <summary>
/// Renders the real app windows to PNG files with Avalonia's headless renderer, working on a copy of the generated
/// test videos (tools\make-test-media.ps1), never anything else.
/// Usage: ReelPrep.Screens &lt;output dir&gt; &lt;test media dir&gt;   or   ReelPrep.Screens --icon &lt;assets dir&gt;
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--icon")
        {
            AppBuilder.Configure<App.App>().UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
            IconMaker.Write(Path.GetFullPath(args[1]));
            return 0;
        }
        if (args.Length == 2 && args[0] == "--analyze")
            return AnalyzeOnly(Path.GetFullPath(args[1]));
        if (args.Length == 2 && args[0] == "--run-cleaner")
            return RunCleaner(Path.GetFullPath(args[1]));
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: ReelPrep.Screens <output dir> <test media dir>");
            return 2;
        }

        var outDir = Path.GetFullPath(args[0]);
        var media = Path.Join(outDir, "demo-media");
        Directory.CreateDirectory(outDir);
        if (Directory.Exists(media)) DeleteTree(media);
        CopyTree(Path.GetFullPath(args[1]), media);
        Environment.SetEnvironmentVariable("REELPREP_DATA", Path.Join(outDir, "appdata"));

        AppBuilder.Configure<App.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .WithInterFont()
            .SetupWithoutStarting();

        var vm = new MainWindowViewModel();
        var window = new MainWindow { DataContext = vm, Width = 1440, Height = 900 };
        window.Show();
        vm.ConfirmDialog = (_, _, _) => Task.FromResult(true);
        Wait(vm.StartAsync());
        vm.Activity.Clear(); // the tool lines show where they are installed on this PC

        // 0. Empty state.
        vm.SelectedTask = vm.Tasks.First(t => t.Task is LightCleanerTask);
        Save(window, outDir, "0-start");

        // 1. Cleaner analyzed, a file selected and opened to its tracks.
        vm.UseFolder(media);
        Wait(vm.AnalyzeCommand.ExecuteAsync(null));
        var results = vm.Results!;
        results.Filter = ResultFilter.All;
        var multi = results.Files.First(f => f.Name.StartsWith("Multi Language"));
        multi.IsExpanded = true;
        results.Selected = multi;
        Save(window, outDir, "1-cleaner-analyzed");

        // 2. A track selected, with its choices.
        results.Selected = multi.Tracks.First(t => t.Change.Track.Type == Core.Media.TrackType.Audio && t.Change.Action == TrackAction.Drop);
        Save(window, outDir, "2-track-choice");

        // 3. Audio converter analyzed.
        vm.SelectedTask = vm.Tasks.First(t => t.Task is AudioConverterTask);
        Wait(vm.AnalyzeCommand.ExecuteAsync(null));
        var audio = vm.Results!;
        var surround = audio.Files.FirstOrDefault(f => f.Name.StartsWith("Surround Mix"));
        if (surround != null)
        {
            surround.IsExpanded = true;
            audio.Selected = surround;
        }
        Save(window, outDir, "3-audio-analyzed");

        // 4. Cleaner running: caught while a file is being written.
        vm.SelectedTask = vm.Tasks.First(t => t.Task is LightCleanerTask);
        Wait(vm.AnalyzeCommand.ExecuteAsync(null));
        vm.Results!.Filter = ResultFilter.Changes;
        vm.Results.ExpandAllCommand.Execute(null);
        var run = vm.RunTaskCommand.ExecuteAsync(null);
        var started = DateTime.Now;
        while (!run.IsCompleted && DateTime.Now - started < TimeSpan.FromSeconds(60))
        {
            Dispatcher.UIThread.RunJobs();
            if (vm.Results.Files.Count(f => f.Status == RowStatus.Done) >= 2 && vm.Results.Files.Any(f => f.Status == RowStatus.Working)) break;
            Thread.Sleep(5);
        }
        vm.Tick();
        Save(window, outDir, "4-running");
        Wait(run);

        // 5. Finished.
        vm.Results.Filter = ResultFilter.All;
        Save(window, outDir, "5-done");

        // 6. Dialogs.
        var tools = new ToolsWindow(new ToolsViewModel(vm.Tools, vm.Settings)) { Width = 720, Height = 600 };
        tools.Show();
        Save(tools, outDir, "6-tools");
        tools.Close();

        var kept = new KeptOriginalsWindow(new KeptOriginalsViewModel([media], null, vm.Settings.KeepDays)) { Width = 860, Height = 560 };
        kept.Show();
        Save(kept, outDir, "7-kept-originals");
        kept.Close();

        var picker = new FolderPickerWindow { DataContext = new FolderPickerViewModel(media, [media]), Width = 680, Height = 640 };
        picker.Show();
        Save(picker, outDir, "8-folder-picker");
        picker.Close();

        foreach (var line in vm.Activity) Console.WriteLine("  | " + line);
        return 0;
    }

    /// <summary>Analyze only (reads, changes nothing): prints each file's plan for both tasks.</summary>
    private static int AnalyzeOnly(string folder)
    {
        var tools = new Core.Tools.ToolSet();
        tools.RefreshAsync().GetAwaiter().GetResult();
        foreach (var (task, options) in new (IMediaTask, object)[] { (new LightCleanerTask(), new CleanerOptions()), (new AudioConverterTask(), new AudioOptions()) })
        {
            Console.WriteLine($"===== {task.Name}");
            var started = DateTime.Now;
            var result = Core.Run.Analyzer.AnalyzeAsync(folder, task, options, tools, _ => { }, _ => { }, CancellationToken.None).GetAwaiter().GetResult();
            foreach (var line in result.Recovered) Console.WriteLine("  recovered: " + line);
            foreach (var p in result.Plans)
            {
                Console.WriteLine($"\n{Path.GetFileName(p.Path)}\n  {p.Action}: {p.Why}");
                if (p.Info != null)
                    foreach (var t in p.Tracks) Console.WriteLine($"    [{t.Track.Describe()}] -> {t.ActionText}");
                foreach (var c in p.Changes()) Console.WriteLine("    * " + c);
                foreach (var n in p.Notes) Console.WriteLine("    note: " + n);
            }
            Console.WriteLine($"\n  {result.Plans.Count} files in {(DateTime.Now - started).TotalSeconds:0.0}s: " +
                string.Join(", ", result.Plans.GroupBy(p => p.Action).Select(g => $"{g.Count()} {g.Key}")));
        }
        return 0;
    }

    /// <summary>Analyze, then run the light cleaner on every file that needs it (defaults; originals kept), with the
    /// same runner and report the app uses.</summary>
    private static int RunCleaner(string folder)
    {
        var tools = new Core.Tools.ToolSet();
        tools.RefreshAsync().GetAwaiter().GetResult();
        var task = new LightCleanerTask();
        var options = new CleanerOptions();
        var settings = new Core.Run.RunSettings();
        var result = Core.Run.Analyzer.AnalyzeAsync(folder, task, options, tools, _ => { }, _ => { }, CancellationToken.None).GetAwaiter().GetResult();
        var todo = result.Plans.Where(p => p.ChangesSomething).ToList();
        var start = DateTime.Now;
        using var report = new Core.Run.RunReport(task.Name, folder, Core.Run.Runner.Describe(task, options, settings), start);
        Console.WriteLine($"Report: {report.Dir}");
        var runner = new Core.Run.Runner(task, options, tools, folder, settings, report);
        int failed = 0;
        foreach (var plan in todo)
        {
            var t = DateTime.Now;
            var r = runner.RunFileAsync(plan, CancellationToken.None).GetAwaiter().GetResult();
            if (!r.Ok) failed++;
            Console.WriteLine($"{r.Outcome,-9} {(DateTime.Now - t).TotalSeconds,5:0.0}s  {Path.GetFileName(plan.Path)}  {r.Message}");
        }
        Console.WriteLine($"{todo.Count - failed} of {todo.Count} done, {failed} failed, in {(DateTime.Now - start).TotalSeconds:0.0}s");
        return failed == 0 ? 0 : 1;
    }

    private static void Wait(Task task)
    {
        while (!task.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(15);
        }
        Dispatcher.UIThread.RunJobs();
        task.GetAwaiter().GetResult();
    }

    private static void Save(Window window, string dir, string name)
    {
        for (int i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        var frame = window.CaptureRenderedFrame();
        frame?.Save(Path.Join(dir, name + ".png"));
        Console.WriteLine($"  {name}.png");
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Join(to, Path.GetFileName(f)));
        foreach (var d in Directory.GetDirectories(from))
        {
            var dest = Path.Join(to, Path.GetFileName(d));
            CopyTree(d, dest);
            File.SetAttributes(dest, File.GetAttributes(d));
        }
        foreach (var f in Directory.GetFiles(to)) File.SetAttributes(f, File.GetAttributes(Path.Join(from, Path.GetFileName(f))));
    }

    private static void DeleteTree(string dir)
    {
        foreach (var f in Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(dir, true);
    }
}
