using ReelPrep.App.ViewModels;
using ReelPrep.App.Views;
using ReelPrep.Core.Tools;

namespace ReelPrep.Screens;

/// <summary>Seasons 1, 2 and 10 dropped together: one episode plays while its new file is finished, and one was compressed before.
/// Run with REELPREP_WAITING_SHOTS=1.</summary>
internal static class WaitingShots
{
    public static int Run(MainWindow window, MainWindowViewModel vm, string outDir, Action<System.Threading.Tasks.Task> wait, Action<MainWindow, string, string> save)
    {
        var show = Path.Join(outDir, "Show");
        if (Directory.Exists(show)) Directory.Delete(show, true);
        string Film(int season, int episode)
        {
            var dir = Directory.CreateDirectory(Path.Join(show, $"Show Season {season}")).FullName;
            var file = Path.Join(dir, $"Show - S{season:00}E{episode:00}.mkv");
            var r = System.Threading.Tasks.Task.Run(() => ProcessRunner.RunAsync(vm.Tools.PathOf(ToolId.Ffmpeg), ["-v", "error", "-f", "lavfi", "-i", $"testsrc2=s=1280x720:r=24:d=20,hue=h={season * 20 + episode * 9}", "-f", "lavfi", "-i", "sine=d=20",
                "-c:v", "libx264", "-preset", "ultrafast", "-b:v", "12M", "-c:a", "ac3", file])).GetAwaiter().GetResult();
            if (!r.Ok) throw new InvalidOperationException(r.Errors);
            return file;
        }
        void Print(string when)
        {
            Console.WriteLine($"-- {when}: {vm.Compress.Message} {vm.Compress.Error}");
            foreach (var r in vm.Compress.Rows) Console.WriteLine($"   {r.Name} [{r.State}] {r.Status} | again {r.IsLeftOut} retry {r.CanRetry}");
        }
        bool answer = true;
        vm.ConfirmDialog = (title, text, _) => { Console.WriteLine($"ASKED: {title}\n{text}\n=> {answer}"); return System.Threading.Tasks.Task.FromResult(answer); };
        vm.Page = "compress";
        wait(vm.Compress.OpenedAsync());

        var done = Film(1, 1);
        wait(vm.Compress.AddAsync([done]));
        wait(vm.Compress.StartCommand.ExecuteAsync(null));
        vm.Compress.ClearCommand.Execute(null);

        Film(10, 1);
        var playing = Film(2, 1);
        Film(1, 2);
        wait(vm.Compress.AddAsync([Path.Join(show, "Show Season 10"), Path.Join(show, "Show Season 1"), Path.Join(show, "Show Season 2")]));
        Print("dropped");
        save(window, outDir, "40-already-compressed");
        using (new FileStream(playing, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var run = vm.Compress.StartCommand.ExecuteAsync(null);
            answer = false; // at the end: leave the one compressed before
            wait(run);
            Print("while one plays");
            save(window, outDir, "41-waiting");
            vm.Page = "direct";
            save(window, outDir, "42-waiting-direct");
            vm.Page = "compress";
        }
        wait(vm.Waiting.TryNowCommand.ExecuteAsync(null));
        Print("free again");
        save(window, outDir, "43-replaced");
        // Dropped once more: everything is known.
        vm.Compress.ClearCommand.Execute(null);
        wait(vm.Compress.AddAsync([show]));
        Print("dropped again");
        wait(vm.Compress.StartCommand.ExecuteAsync(null));
        save(window, outDir, "44-all-known");
        return 0;
    }
}
