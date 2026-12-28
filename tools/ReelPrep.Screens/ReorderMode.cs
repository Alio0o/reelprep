using System.Globalization;
using ReelPrep.Core;
using ReelPrep.Core.Compress;
using ReelPrep.Core.Run;
using ReelPrep.Core.Tools;

namespace ReelPrep.Screens;

/// <summary>
/// "--reorder folder [--apply]": finds MKVs whose sound was written far ahead of the picture (films 1.3.0 and older
/// converted in parts). With --apply they are written again in the right order, converting nothing: checked first, then swapped in.
/// </summary>
internal static class ReorderMode
{
    private const double TooFar = 4;

    public static async Task<int> Run(string folder, bool apply)
    {
        var tools = new ToolSet();
        await tools.RefreshAsync();
        Workspace.AtShare = true; // nothing unfinished inside a library folder
        int bad = 0, done = 0, failed = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "*.mkv", SearchOption.AllDirectories).Where(f => !f.Contains(Paths.MetaDirName)).Order().ToList())
        {
            var ahead = await AheadAsync(tools, file);
            var name = Path.GetFileName(file);
            if (ahead < TooFar) { Console.WriteLine($"fine ({ahead:0.0} s): {name}"); continue; }
            bad++;
            if (!apply) { Console.WriteLine($"NEEDS REPAIR ({ahead:0.0} s): {name}"); continue; }
            var workspace = Workspace.For(Path.GetDirectoryName(file)!);
            var work = WorkFiles.NewRun(workspace.Base);
            try
            {
                var before = new FileInfo(file);
                var (size, written) = (before.Length, before.LastWriteTimeUtc);
                var temp = WorkFiles.Partial(work, file);
                var problem = await Layout.RewriteAsync(tools, file, temp, default);
                if (problem == null)
                {
                    var hashes = await Task.WhenAll(HashAsync(tools, file), HashAsync(tools, temp));
                    if (hashes[0].Length == 0 || hashes[0] != hashes[1]) problem = "the content isn't identical";
                    else if (await AheadAsync(tools, temp) >= TooFar) problem = "the order didn't get better";
                    else if ((before = new FileInfo(file)).Length != size || before.LastWriteTimeUtc != written) problem = "the file changed meanwhile";
                }
                if (problem == null) SafeReplace.Swap(workspace.Base, workspace.Resolve(file), temp, workspace.Resolve(file), keepOriginal: false, DateTime.Now);
                if (problem == null) done++; else failed++;
                Console.WriteLine(problem == null ? $"repaired ({ahead:0.0} s): {name}" : $"PROBLEM, left as it was ({problem}): {name}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed++; Console.WriteLine($"PROBLEM ({ex.Message}): {name}"); }
            finally { WorkFiles.DeleteRun(work); }
        }
        Console.WriteLine(apply ? $"{done} repaired, {failed} failed" : $"{bad} need repair");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>Every packet's content and time, whatever order they lie in. The picture is compared as a plain stream, as mkvmerge may store its headers differently.</summary>
    private static async Task<string> HashAsync(ToolSet tools, string file)
    {
        var r = await ProcessRunner.RunAsync(tools.PathOf(ToolId.Ffmpeg), ["-v", "error", "-nostdin", "-i", file,
            "-map", "0:v:0", "-map", "0:a?", "-map", "0:s?", "-map", "0:t?", "-c", "copy", "-bsf:v", "hevc_mp4toannexb", "-f", "streamhash", "-hash", "md5", "-"]);
        return r.Ok ? r.Output.Trim() : "";
    }

    private static async Task<double> AheadAsync(ToolSet tools, string file)
    {
        double picture = 0, most = 0;
        string? video = null, audio = null;
        var s = await ProcessRunner.RunAsync(tools.PathOf(ToolId.Ffprobe), ["-v", "error", "-show_entries", "stream=index,codec_type:stream_disposition=attached_pic", "-of", "csv=p=0", file]);
        foreach (var f in s.Output.Split('\n').Select(l => l.Trim().Split(',')).Where(f => f.Length >= 3))
        {
            if (f[1] == "video" && f[2] != "1") video ??= f[0];
            if (f[1] == "audio") audio ??= f[0];
        }
        await ProcessRunner.RunAsync(tools.PathOf(ToolId.Ffprobe), ["-v", "error", "-show_entries", "packet=stream_index,pts_time", "-of", "csv=p=0", file], line =>
        {
            var f = line.Split(',');
            if (f.Length < 2 || !double.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var t)) return;
            if (f[0] == video) picture = Math.Max(picture, t);
            else if (f[0] == audio && picture > 0) most = Math.Max(most, t - picture);
        });
        return most;
    }
}
