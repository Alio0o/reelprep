using Avalonia.Controls;
using ReelPrep.App.ViewModels;
using ReelPrep.Core;
using ReelPrep.Core.Library;
using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Scan;

namespace ReelPrep.Screens;

/// <summary>REELPREP_LIBRARY=folder of real videos: pictures of Library Check with a made-up library, then a real check, test and hand-over of that folder.</summary>
internal static class LibraryShots
{
    public static int Run(Window window, MainWindowViewModel vm, string folder, string outDir, Action<Window, string, string> save, Action<Task> wait)
    {
        var lib = vm.Library;
        // A made-up library: only a saved check and saved analyses, no videos.
        var root = Directory.CreateDirectory(Path.Join(outDir, "Media")).FullName;
        var report = new LibraryReport { Root = Paths.Normalize(root), CheckedUtc = DateTime.UtcNow };
        var cache = ProbeCache.For("plex-direct-play");
        void Add(string rel, double minutes, int kbps, string codec = "hevc", int w = 1920, int h = 1080, string audio = "aac")
        {
            var path = Path.Join(report.Root, rel);
            var info = new MediaInfo
            {
                Path = path, Container = "matroska,webm", DurationSeconds = minutes * 60, Size = (long)((kbps + 400) * 125 * minutes * 60), ModifiedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Tracks = [new Track { Id = 0, TypeIndex = 0, Type = TrackType.Video, Codec = codec, Width = w, Height = h, BitRate = kbps * 1000L },
                          new Track { Id = 1, TypeIndex = 0, Type = TrackType.Audio, Codec = audio, Channels = 6, BitRate = 400_000, Language = "eng" }],
            };
            cache.Put(new ScannedFile(path, rel, info.Size, info.ModifiedUtc), info);
            report.Files.Add(new LibraryFile { Path = path, Size = info.Size, ModifiedUtc = info.ModifiedUtc });
        }
        for (int e = 1; e <= 12; e++) Add($@"Series\Harbour Lights (2011)\Season 1\Harbour Lights S01E{e:00}.mkv", 44, 6200 + e * 90, audio: e == 3 ? "opus" : "aac");
        for (int e = 1; e <= 12; e++) Add($@"Series\Harbour Lights (2011)\Season 2\Harbour Lights S02E{e:00}.mkv", 44, 1500 + e * 20);
        for (int e = 1; e <= 10; e++) Add($@"Series\North Road (2018)\Season 1\North Road S01E{e:00}.mkv", 52, 3300 + e * 60);
        Add(@"Films\The Long Summer (2004)\The Long Summer (2004).mkv", 128, 27000, "h264");
        Add(@"Films\Paper Moons (2019)\Paper Moons (2019).mkv", 101, 2300);
        Add(@"Films\Old Reel (1998)\Old Reel (1998).avi", 95, 1000, "mpeg4", 640, 360);
        for (int s = 1; s <= 6; s++)
            for (int e = 1; e <= 8; e++) Add($@"Series\Night Shift (2009)\Season {s}\Night Shift S{s:00}E{e:00}.mkv", 28, (s is 2 or 3 ? 5000 : 1300) + e * 10);
        report.Save();
        vm.Page = "library";
        save(window, outDir, "30-library-empty");
        wait(lib.UseFolderAsync(root));
        save(window, outDir, "31-library-shows");
        lib.ExpandAllCommand.Execute(null);
        lib.SortCommand.Execute("Saves");
        lib.Selected = lib.Rows.First(r => r.CanTest);
        save(window, outDir, "32-library-open");
        lib.AddToCompressCommand.Execute(lib.Rows.First(r => r.Name == "Season 1"));
        lib.View = "Plex";
        lib.SendToDirectCommand.Execute(lib.Rows.First(r => r.Name.StartsWith("Films")));
        save(window, outDir, "33-library-sent");
        vm.Page = "home";
        save(window, outDir, "34-home-waiting");
        Console.WriteLine($"  waiting: compress {vm.Settings.CompressWaiting.Count}, direct {vm.Settings.DirectWaiting.Count}");
        vm.Page = "direct";
        save(window, outDir, "35-direct-waiting");
        vm.DropDirectWaitingCommand.Execute(null);
        vm.Settings.CompressWaiting = [];

        // The real thing, on real files.
        vm.Page = "library";
        wait(lib.UseFolderAsync(folder));
        Console.WriteLine($"  checked: {lib.Summary} {lib.Message} {lib.Error}");
        lib.View = "All";
        lib.ExpandAllCommand.Execute(null);
        void Show(string when) { foreach (var r in lib.Rows) Console.WriteLine($"  {when} {(r.IsFolder ? "[+]" : "   ")} {r.Name} | {r.PriorityText} | {r.SizeText} | {r.SavesText} | {r.Why}"); }
        Show("before");
        lib.Selected = lib.Rows.FirstOrDefault(r => r is { IsFolder: true, CanTest: true });
        if (lib.Selected != null) wait(lib.TestCommand.ExecuteAsync(null));
        Console.WriteLine($"  tested: {lib.Message} {lib.Error}");
        Show("after ");
        save(window, outDir, "36-library-real");
        if (lib.Rows.FirstOrDefault(r => r.CanCompress) is { } add) lib.AddToCompressCommand.Execute(add);
        vm.Page = "compress";
        wait(vm.Compress.OpenedAsync());
        save(window, outDir, "37-compress-from-library");
        foreach (var r in vm.Compress.Rows) Console.WriteLine($"  compress: {r.Name} | {r.Now} | {r.After} | {r.AfterDetail} | {r.Quality} | {r.Status}");
        // Taken off the list: it can be sent again.
        int Sendable() => lib.Rows.Count(r => r is { IsFile: true, CanCompress: true });
        int before = Sendable();
        vm.Compress.RemoveCommand.Execute(vm.Compress.Rows[0]);
        vm.Page = "library";
        wait(Task.Delay(500));
        Console.WriteLine($"  can be sent: {before} before, {Sendable()} after taking one off; waiting {vm.Settings.CompressWaiting.Count}");
        return before == 0 && Sendable() == 1 ? 0 : 1;
    }
}
