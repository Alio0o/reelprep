using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Media;

/// <summary>
/// The pictures stored inside a video (a poster, often "cover.jpg"), which Explorer and some players show as its
/// thumbnail. ffmpeg can't copy them into an MKV, so they are saved and attached to the new file afterwards.
/// </summary>
public static class CoverArt
{
    public static bool In(MediaInfo info) => info.Tracks.Any(t => t.AttachedPicture);

    /// <summary>
    /// Puts <paramref name="source"/>'s pictures into the MKV <paramref name="target"/>: a small edit, the file isn't
    /// written again. Null when done (or there are none), otherwise why not; the video itself is fine either way.
    /// </summary>
    public static async Task<string?> CopyAsync(ToolSet tools, MediaInfo source, string target, string workDir, CancellationToken ct)
    {
        if (!In(source)) return null;
        if (!tools.Has(ToolId.Mkvpropedit)) return "MKVToolNix isn't installed";
        Directory.CreateDirectory(workDir);
        var pictures = AudioConverterTask.CoverPictures(source, Path.Join(workDir, Path.GetFileName(target)));
        try
        {
            var add = new List<string> { target };
            foreach (var (track, file, name, mime) in pictures)
            {
                var save = await ProcessRunner.RunAsync(tools.PathOf(ToolId.Ffmpeg),
                    ["-v", "error", "-nostdin", "-y", "-i", source.Path, "-map", $"0:{track.Id}", "-c", "copy", "-frames:v", "1", "-f", "image2", "-update", "1", file], ct: ct);
                if (!save.Ok || new FileInfo(file) is not { Exists: true, Length: > 0 }) return "the picture couldn't be read";
                add.AddRange(["--attachment-name", name, "--attachment-mime-type", mime, "--add-attachment", file]);
            }
            // A moment's edit that can't be undone half-way: not cancelled once started. Exit code 1 is "done, with warnings".
            var r = await ProcessRunner.RunAsync(tools.PathOf(ToolId.Mkvpropedit), add, ct: CancellationToken.None);
            return r.ExitCode is 0 or 1 ? null : "MKVToolNix couldn't add it";
        }
        finally
        {
            foreach (var p in pictures)
                try { File.Delete(p.File); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
