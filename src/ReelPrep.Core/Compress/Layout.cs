using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Compress;

/// <summary>
/// The order of sound and picture inside an MKV. They must lie side by side: when the sound was written far ahead, playing
/// from the start works, but a player that jumps there shows the picture racing to catch up with the sound.
/// </summary>
public static class Layout
{
    /// <summary>Writes <paramref name="source"/> to <paramref name="target"/> in the right order, converting nothing. Null when done, otherwise why not.</summary>
    public static async Task<string?> RewriteAsync(ToolSet tools, string source, string target, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync(tools.PathOf(ToolId.Mkvmerge), ["-q", "--disable-track-statistics-tags", "-o", target, source], ct: ct);
        // Exit code 1 is "done, with warnings".
        return r.ExitCode is 0 or 1 && File.Exists(target) ? null : "MKVToolNix couldn't put the parts in order: " + (r.Output + " " + r.Errors).Trim();
    }
}
