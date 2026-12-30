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
    /// <summary>The Compress screen with real work done on copies of the videos in <paramref name="films"/>.</summary>
    private static int CompressShots(MainWindow window, MainWindowViewModel vm, string films, string outDir)
    {
        var dir = Path.Join(outDir, "films");
        if (Directory.Exists(dir)) DeleteTree(dir);
        CopyTree(films, dir);
        vm.Page = "compress";
        Save(window, outDir, "21-compress-empty");
        Wait(vm.Compress.OpenedAsync());
        for (int i = vm.Compress.SpeedNames.Count - 1; i >= 0; i--)
        {
            vm.Compress.SpeedIndex = i;
            Save(window, outDir, "21-compress-speed-" + (i + 1));
        }
        vm.Compress.LimitIndex = vm.Compress.LimitNames.Count - 1;
        Save(window, outDir, "21-compress-own-limit");
        vm.Compress.LimitIndex = 3;
        Save(window, outDir, "21-compress-limit");
        vm.Compress.LimitIndex = 0;
        vm.Compress.UseCard = false;
        Save(window, outDir, "21-compress-processor");
        vm.Compress.UseCard = true;
        Wait(vm.Compress.AddAsync([dir]));
        Save(window, outDir, "22-compress-added");
        vm.Compress.TestFirstOnly = true;
        vm.Compress.KeepOriginals = false;
        Save(window, outDir, "22-compress-other-choices");
        vm.Compress.TestFirstOnly = false;
        vm.Compress.KeepOriginals = true;
        vm.Compress.IsCustom = true;
        window.Width = window.MinWidth;
        Save(window, outDir, "22-compress-narrow");
        window.Width = 1440;
        vm.Compress.IsMedium = true;
        if (vm.Compress.Rows.Count > 2)
        {
            // A season: only the first is tested, a different kind of file still gets its own test.
            vm.Compress.TestFirstOnly = true;
            vm.Compress.SpeedIndex = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Wait(vm.Compress.TestAllCommand.ExecuteAsync(null));
            Console.WriteLine($"Tested {vm.Compress.Rows.Count} in {clock.Elapsed.TotalSeconds:0} s");
            Save(window, outDir, "28-compress-season");
            var batch = vm.Compress.StartCommand.ExecuteAsync(null);
            string said = "";
            while (!batch.IsCompleted)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(10);
                if (vm.Compress.BatchText == said) continue;
                Console.WriteLine($"{clock.Elapsed.TotalSeconds,6:0} s  {said = vm.Compress.BatchText}");
                if (said.StartsWith("Video 2") && said.Contains("left ·")) Save(window, outDir, "28-compress-season-running");
            }
            Wait(batch);
            Save(window, outDir, "29-compress-season-done");
            foreach (var r in vm.Compress.Rows) Console.WriteLine($"{r.Name}: {r.Quality} | {r.QualityDetail} | {r.After} | {r.Status} | shared {r.TrialShared}");
            Console.WriteLine($"{vm.Compress.Message} {vm.Compress.Error}");
            return 0;
        }
        Core.Compress.Preview? preview = null;
        vm.Compress.CompareDialog = (_, p) => { preview = p; return Task.CompletedTask; };
        Wait(vm.Compress.TestAllCommand.ExecuteAsync(null));
        Save(window, outDir, "23-compress-tested");
        Wait(vm.Compress.CompareCommand.ExecuteAsync(vm.Compress.Rows[0]));
        if (preview != null)
        {
            var w = CompareWindow.Open(window, vm.Compress.Rows[0].Name, preview);
            Save(w, outDir, "24-compare");
            w.Close();
        }
        vm.Compress.TestFirstOnly = true;
        vm.Compress.KeepOriginals = false;
        Save(window, outDir, "22-compress-other-choices");
        vm.Compress.TestFirstOnly = false;
        vm.Compress.KeepOriginals = true;
        vm.Compress.IsCustom = true;
        Wait(vm.Compress.SuggestCommand.ExecuteAsync(null));
        Save(window, outDir, "25-compress-custom");
        vm.Compress.IsMedium = true;
        var run = vm.Compress.StartCommand.ExecuteAsync(null);
        var started = DateTime.Now;
        while (!run.IsCompleted && !vm.Compress.Rows.Any(r => r.IsWorking && r.Percent > 25 && r.Status.StartsWith("Compressing")) && DateTime.Now - started < TimeSpan.FromSeconds(90)) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
        Save(window, outDir, "26-compress-running");
        Wait(run);
        Save(window, outDir, "27-compress-done");
        Console.WriteLine($"{vm.Compress.Message} | {vm.Compress.Error} | {vm.Compress.KeptText}");
        Wait(vm.Compress.DeleteKeptCommand.ExecuteAsync(null));
        Console.WriteLine(vm.Compress.Message + " Left: " + string.Join(", ", Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Select(Path.GetFileName)));
        return 0;
    }

    /// <summary>The Compare screen on the videos in <paramref name="films"/> (copied first), with the last step a delete.</summary>
    private static int VersionsShots(MainWindow window, MainWindowViewModel vm, string films, string outDir)
    {
        var dir = Path.Join(outDir, "versions");
        if (Directory.Exists(dir)) DeleteTree(dir);
        CopyTree(films, dir);
        vm.Page = "compare";
        Save(window, outDir, "30-compare-empty");
        Wait(vm.Versions.AddAsync([dir]));
        Save(window, outDir, "31-compare-added");
        SideBySide? side = null;
        vm.Versions.SideBySideDialog = s => { side = s; return Task.CompletedTask; };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var run = vm.Versions.StartCommand.ExecuteAsync(null);
        while (!run.IsCompleted && vm.Versions.Percent < 30) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
        Save(window, outDir, "32-compare-working");
        Wait(run);
        Console.WriteLine($"Compared in {clock.Elapsed.TotalSeconds:0} s");
        void Print()
        {
            foreach (var r in vm.Versions.Rows) Console.WriteLine($"{r.Place}. {r.Score,5} {r.Name} {r.Size} {(r.BestQuality ? "[best quality] " : "")}{(r.BestValue ? "[best value] " : "")}{r.ScoreDetail} | {r.Picture} | {r.Sound} | {r.Plex}");
            Console.WriteLine($"{vm.Versions.Message} {vm.Versions.Error} {string.Join(" / ", vm.Versions.Notes)}");
        }
        Print();
        Save(window, outDir, "33-compare-done");
        window.Width = window.MinWidth;
        Save(window, outDir, "33-compare-narrow");
        window.Width = 1440;
        clock.Restart();
        Wait(vm.Versions.ShowSideBySideCommand.ExecuteAsync(null));
        Console.WriteLine($"Pictures in {clock.Elapsed.TotalSeconds:0} s: {side?.Captions[0]}");
        if (side != null)
        {
            var w = CompareWindow.Open(window, side);
            Save(w, outDir, "34-compare-side");
            w.Close();
        }
        // The last one marked as the original: measured again from the same scenes.
        vm.Versions.OriginalIndex = vm.Versions.Choices.Count - 1;
        while (vm.Versions.IsBusy) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
        Print();
        var last = vm.Versions.Rows[^1];
        Wait(vm.Versions.DeleteCommand.ExecuteAsync(last));
        Console.WriteLine($"{vm.Versions.Message} {vm.Versions.Error} Still there: {File.Exists(last.Path)}");
        vm.Versions.Close();
        return 0;
    }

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
        if (args.Length == 1 && args[0] == "--memory") return MemoryMode.Run();
        if (args.Length >= 2 && args[0] == "--originals")
            return OriginalsMode.Run(Path.GetFullPath(args[1]), args[2..]);
        if (args.Length >= 2 && args[0] == "--check-time") return CheckTimeMode.Run(args[1]);
        if (args.Length >= 2 && args[0] == "--assess") return AssessMode.Run(args[1..]);
        if (args.Length == 3 && args[0] == "--covers") return CoverMode.Run(args[1], args[2]).GetAwaiter().GetResult();
        if (args.Length >= 3 && args[0] == "--faithful") return FaithfulMode.Run(args[1..]).GetAwaiter().GetResult();
        if (args is ["--reorder", var toReorder, ..]) return ReorderMode.Run(toReorder, args.Contains("--apply")).GetAwaiter().GetResult();
        if (args.Length >= 2 && args[0] == "--loose") return LooseMode.Print(args[1..]).GetAwaiter().GetResult();
        if (args.Length >= 3 && args[0] == "--versions") return VersionsMode.Run([.. args[1..].Select(Path.GetFullPath)]);
        if (args.Length >= 2 && args[0] == "--compress")
            return CompressMode.Run(Path.GetFullPath(args[1]), args[2..]);
        if (args.Length >= 3 && args[0] == "--run")
            return RunMode.Run(args[1], Path.GetFullPath(args[2]), args[3..]);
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

        // The headless renderer has no Windows theme to follow: pictures are light unless asked.
        if (Environment.GetEnvironmentVariable("REELPREP_DARK") == "1") Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        var vm = new MainWindowViewModel();
        var window = new MainWindow { DataContext = vm, Width = 1440, Height = 900 };
        window.Show();
        vm.ConfirmDialog = (_, _, _) => Task.FromResult(true);
        Wait(vm.StartAsync());
        if (Environment.GetEnvironmentVariable("REELPREP_PROGRESS_CHECK") == "1") return ProgressCheck.Run(vm, media);
        if (Environment.GetEnvironmentVariable("REELPREP_BATCH") is { Length: > 0 } batch) return ProgressCheck.Batch(vm, batch);
        if (Environment.GetEnvironmentVariable("REELPREP_DRAG_CHECK") == "1") return DragCheck.Run(window, vm, media, outDir);
        vm.Activity.Clear(); // the tool lines show where they are installed on this PC

        Save(window, outDir, "20-home");
        if (Environment.GetEnvironmentVariable("REELPREP_WAITING_SHOTS") == "1") return WaitingShots.Run(window, vm, outDir, Wait, (w, o, n) => Save(w, o, n));
        if (Environment.GetEnvironmentVariable("REELPREP_COMPRESS_SHOTS") is { Length: > 0 } films) return CompressShots(window, vm, films, outDir);
        if (Environment.GetEnvironmentVariable("REELPREP_LOOSE") is { Length: > 0 } loose) return LooseMode.Pictures(window, vm, loose, outDir, Save, Wait);
        if (Environment.GetEnvironmentVariable("REELPREP_LIBRARY") is { Length: > 0 } library) return LibraryShots.Run(window, vm, library, outDir, Save, Wait);
        if (Environment.GetEnvironmentVariable("REELPREP_BOTH") is { Length: > 0 } both) return BothMode.Run(window, vm, both, outDir, Save, Wait);
        if (Environment.GetEnvironmentVariable("REELPREP_COMPARE_SHOTS") is { Length: > 0 } versions) return VersionsShots(window, vm, versions, outDir);
        foreach (var page in new[] { "compress", "compare", "direct" })
        {
            vm.Page = page;
            Save(window, outDir, "21-header-" + page);
        }
        vm.Page = "compress";
        window.Width = 1900;
        Save(window, outDir, "21-compress-wide");
        vm.Compress.TestFirstOnly = true;
        Save(window, outDir, "21-compress-wide-first");
        vm.Compress.TestFirstOnly = false;
        window.Width = 1440;
        vm.Page = "direct";
        vm.OpenSection = "video";
        Save(window, outDir, "21-direct-video");
        (vm.ToH264, vm.KeepOriginals, vm.OpenSection) = (false, false, "video");
        Save(window, outDir, "21-direct-other-choices");
        (vm.ToH264, vm.KeepOriginals, vm.OpenSection) = (true, true, null);
        var settings = new OptionsWindow(vm);
        settings.Show();
        Save(settings, outDir, "15-settings");
        settings.Close();
        if (Environment.GetEnvironmentVariable("REELPREP_HEADERS") == "1") return 0;

        // 0. Empty state.
        Choose(vm, audio: false, cleaner: true);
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
        results.Selected = multi.Tracks.OfType<TrackRow>().First(t => t.Change.Track.Type == Core.Media.TrackType.Audio && t.Change.Action == TrackAction.Drop);
        Save(window, outDir, "2-track-choice");

        // 3. Audio converter analyzed.
        Choose(vm, audio: true, cleaner: false);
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
        Choose(vm, audio: false, cleaner: true);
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

        // 9–11. Two tasks in one go, on a fresh copy: audio converter, then light cleaner.
        var media2 = Path.Join(outDir, "demo-media-chain");
        if (Directory.Exists(media2)) DeleteTree(media2);
        CopyTree(Path.GetFullPath(args[1]), media2);
        Choose(vm, audio: true, cleaner: true);
        vm.UseFolder(media2);
        Wait(vm.AnalyzeCommand.ExecuteAsync(null));
        var chain = vm.Results!;
        chain.Filter = ResultFilter.Changes;
        var multi2 = chain.Files.First(f => f.Name.StartsWith("Multi Language"));
        multi2.IsExpanded = true;
        chain.Selected = multi2.Tracks.OfType<StageRow>().Last();
        Save(window, outDir, "9-chain-analyzed");

        var run2 = vm.RunTaskCommand.ExecuteAsync(null);
        started = DateTime.Now;
        while (!run2.IsCompleted && DateTime.Now - started < TimeSpan.FromSeconds(60))
        {
            Dispatcher.UIThread.RunJobs();
            if (chain.Files.Count(f => f.Status == RowStatus.Done) >= 2 && chain.Files.Any(f => f.Status == RowStatus.Working && (f.StepText.StartsWith("Step 2") || f.StepText.StartsWith("Step 3")))) break;
            Thread.Sleep(2);
        }
        vm.Tick();
        Save(window, outDir, "10-chain-running");
        Wait(run2);
        chain.Filter = ResultFilter.All;
        chain.Selected = chain.Files.First(f => f.Name.StartsWith("Multi Language"));
        Save(window, outDir, "11-chain-done");

        // 12. Plex Direct Play: the check with both others along, on the untouched copy of the test media.
        var media3 = Path.Join(outDir, "demo-media-plex");
        if (Directory.Exists(media3)) DeleteTree(media3);
        CopyTree(Path.GetFullPath(args[1]), media3);
        Choose(vm, audio: true, cleaner: true);
        vm.UseFolder(media3);
        Wait(vm.AnalyzeCommand.ExecuteAsync(null));
        var plex = vm.Results!;
        plex.Filter = plex.HasWontDirectPlay ? ResultFilter.WontDirectPlay : ResultFilter.All;
        plex.Selected = plex.Files.FirstOrDefault(f => f.Plan.WontDirectPlay) ?? plex.Files.First();
        Save(window, outDir, "12-plex-analyzed");
        plex.Filter = ResultFilter.All;
        Save(window, outDir, "13-plex-all");
        vm.OpenSection = "video";
        Save(window, outDir, "14-plex-video");
        vm.OpenSection = "subtitles";
        Save(window, outDir, "15-plex-subtitles");
        vm.OpenSection = "cleaner";
        Save(window, outDir, "16-plex-cleaner");
        vm.OpenSection = null;

        // 6. Dialogs.
        var tools = new ToolsWindow(new ToolsViewModel(vm.Tools, vm.Settings)) { Width = 720, Height = 600 };
        tools.Show();
        Save(tools, outDir, "6-tools");
        tools.Close();

        var about = new AboutWindow();
        about.Show();
        Save(about, outDir, "14-about");
        about.Close();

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
        Console.WriteLine("===== Audio converter + Light cleaner");
        try
        {
            var chained = new Core.Tasks.TaskChain([new Core.Tasks.ChainStep(new AudioConverterTask(), new AudioOptions()), new Core.Tasks.ChainStep(new LightCleanerTask(), new CleanerOptions())]);
            var r = Core.Run.Analyzer.AnalyzeAsync(folder, chained, tools, _ => { }, _ => { }, CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine($"  {r.Plans.Count} files: " + string.Join(", ", r.Plans.GroupBy(p => p.Action).Select(g => $"{g.Count()} {g.Key}")));
        }
        catch (Exception ex) { Console.WriteLine("  FAILED: " + ex); }
        return 0;
    }

    /// <summary>Turns steps on or off, then lets the earlier results be planned again for them (or the folder analyzed again).</summary>
    private static void Choose(MainWindowViewModel vm, bool audio, bool cleaner)
    {
        vm.ChooseSteps(audio, cleaner);
        do { Dispatcher.UIThread.RunJobs(); Thread.Sleep(15); } while (vm.IsBusy);
        Dispatcher.UIThread.RunJobs();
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
