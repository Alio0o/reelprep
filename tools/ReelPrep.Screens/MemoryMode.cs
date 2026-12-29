using System.Diagnostics;
using ReelPrep.Core;
using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Scan;

namespace ReelPrep.Screens;

/// <summary>--memory: loads the saved analyses (set REELPREP_DATA to a copy) and saves them five times, showing what that costs. Rewrites the copy.</summary>
internal static class MemoryMode
{
    public static int Run()
    {
        if (Environment.GetEnvironmentVariable("REELPREP_DATA") is not { Length: > 0 }) { Console.Error.WriteLine("Set REELPREP_DATA to a copy first."); return 1; }
        Show("start");
        var clock = Stopwatch.StartNew();
        string[] ids = ["plex-direct-play", "audio-converter", "light-cleaner"];
        foreach (var id in ids) Console.WriteLine($"{id}: {ProbeCache.For(id).Count}");
        Show($"loaded in {clock.Elapsed.TotalSeconds:0.0} s");
        for (int i = 0; i < 5; i++)
        {
            clock.Restart();
            var f = new ScannedFile($@"X:\\new{i}.mkv", "new.mkv", 1, DateTime.UtcNow);
            foreach (var id in ids) { ProbeCache.For(id).Put(f, new MediaInfo { Path = f.Path, Size = 1 }); ProbeCache.For(id).Save(); }
            Show($"save {i + 1} in {clock.Elapsed.TotalSeconds:0.0} s, {ProbeCache.SizeOnDisk() >> 20} MB on disk");
        }
        GC.Collect();
        Show("after a clean-up");
        return 0;
    }

    private static void Show(string what)
    {
        var p = Process.GetCurrentProcess();
        Console.WriteLine($"{what}: {p.PrivateMemorySize64 >> 20} MB in use, {GC.GetTotalMemory(false) >> 20} MB of data");
    }
}
