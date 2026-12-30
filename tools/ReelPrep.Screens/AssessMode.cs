using System.Text.Json;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Library;
using ReelPrep.Core.Media;
using ReelPrep.Core.Tasks;

namespace ReelPrep.Screens;

/// <summary>--assess &lt;saved analysis.json&gt;: judges everything in a saved analysis, to check the thresholds. Reads that one file only.</summary>
internal static class AssessMode
{
    public static int Run(string[] args)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(args[0]));
        var infos = doc.RootElement.GetProperty("Items").EnumerateObject().Select(p => p.Value.GetProperty("Info").Deserialize<MediaInfo>()!)
            .DistinctBy(i => i.Path, StringComparer.OrdinalIgnoreCase).ToList();
        var o = new CompressOptions();
        var all = new List<Assessment>();
        foreach (var g in infos.GroupBy(i => Path.GetDirectoryName(i.Path), StringComparer.OrdinalIgnoreCase))
        {
            int n = g.Count();
            var rows = g.Select(i => { bool e = Assessor.IsEpisode(i.Path, i.DurationSeconds, n); return Assessor.Assess(i, e, o, e ? CompressPreset.Medium : CompressPreset.High, new PlexCheckOptions()); }).ToList();
            Assessor.Rank(rows);
            all.AddRange(rows);
        }
        const double gb = 1024.0 * 1024 * 1024;
        Console.WriteLine($"{all.Count} videos, {all.Sum(a => a.Size) / gb:N0} GB, {all.Count(a => a.IsEpisode)} episodes");
        foreach (var p in all.GroupBy(a => a.Priority).OrderBy(g => g.Key))
            Console.WriteLine($"{p.Key,-8} {p.Count(),6} files ({p.Count(a => !a.IsEpisode),5} films) {p.Sum(a => a.Size) / gb,7:N0} GB, saves {p.Sum(a => a.Saves) / gb,6:N0} GB");
        foreach (var p in all.Where(a => a.Plan != null).GroupBy(a => a.Priority).OrderBy(g => g.Key))
            foreach (var a in p.OrderBy(a => a.Path.GetHashCode()).Take(4))
                Console.WriteLine($"  {p.Key,-7} {(a.IsEpisode ? "ep  " : "film")} {a.Plan!.Video.Width}x{a.Plan.Video.Height} {a.Plan.Video.Codec,-5} {a.VideoKbps,6:N0} kb/s {a.Size / gb,5:N2} -> {a.SizeAfter / gb,5:N2} GB  {Path.GetFileName(a.Path)}");
        if (args.Contains("--marks"))
        {
            // What Library Check has to open to know which ones Compress made (reads only).
            var may = all.Where(a => CompressHistory.MayBe(a.Info)).ToList();
            var known = may.Where(a => CompressHistory.MadeHere(a.Info, open: false) != null).ToList();
            var ask = may.Except(known).Where(a => a.WorthIt && a.Info.Mark == null).ToList();
            Console.WriteLine($"H.265 in MKV: {may.Count}, known without opening: {known.Count}, to open: {ask.Count}");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var some = ask.Take(400).ToList();
            int made = 0;
            Parallel.ForEach(some, new ParallelOptions { MaxDegreeOfParallelism = 4 }, a => { if (CompressHistory.MadeHere(a.Info) != null) Interlocked.Increment(ref made); });
            Console.WriteLine($"opened {some.Count} in {clock.Elapsed.TotalSeconds:0.0} s, {made} made by Compress");
        }
        return 0;
    }
}
