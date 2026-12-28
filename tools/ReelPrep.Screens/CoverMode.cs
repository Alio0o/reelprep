using ReelPrep.Core.Compress;
using ReelPrep.Core.Media;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Screens;

/// <summary>"--covers originals converted": gives each converted MKV the cover picture of the original with the same name, where it has none. Changes the converted files.</summary>
internal static class CoverMode
{
    public static async Task<int> Run(string originals, string converted)
    {
        var tools = new ToolSet();
        await tools.RefreshAsync();
        var probe = new PlexCheckTask();
        var work = Directory.CreateTempSubdirectory("reelprep-covers-").FullName;
        int done = 0, failed = 0;
        foreach (var from in Directory.EnumerateFiles(originals, "*.mkv").Order())
        {
            var to = Path.Join(converted, Path.GetFileName(from));
            if (!File.Exists(to)) { Console.WriteLine($"no converted file: {Path.GetFileName(from)}"); continue; }
            var a = await probe.ProbeAsync(tools, from, default);
            var b = await probe.ProbeAsync(tools, to, default);
            if (!CoverArt.In(a) || CoverArt.In(b)) { Console.WriteLine($"nothing to do: {Path.GetFileName(to)}"); continue; }
            var (created, written, size) = (File.GetCreationTimeUtc(to), File.GetLastWriteTimeUtc(to), new FileInfo(to).Length);
            var problem = await CoverArt.CopyAsync(tools, a, to, work, default);
            File.SetLastWriteTimeUtc(to, written);
            File.SetCreationTimeUtc(to, created);
            var c = await probe.ProbeAsync(tools, to, default);
            bool same = CoverArt.In(c) && c.Tracks.Count(t => !t.AttachedPicture) == b.Tracks.Count && Math.Abs(c.DurationSeconds - b.DurationSeconds) < 0.01;
            if (problem == null && same) done++; else failed++;
            Console.WriteLine($"{(problem == null && same ? "ok" : "PROBLEM " + problem)}: {Path.GetFileName(to)} +{(new FileInfo(to).Length - size) / 1024} KB");
        }
        Directory.Delete(work, true);
        Console.WriteLine($"{done} done, {failed} failed");
        return failed == 0 ? 0 : 1;
    }
}
