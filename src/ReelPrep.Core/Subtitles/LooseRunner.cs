using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Subtitles;

/// <summary>Carries out <see cref="LooseChange"/>s: into the video while it's written, then the files themselves.</summary>
public static class LooseRunner
{
    /// <summary>
    /// Adds the subtitles to the tool run that writes the video, after everything it already writes.
    /// <paramref name="kept"/>: how many subtitles that run writes by itself.
    /// </summary>
    public static IReadOnlyList<ToolStep> AddTo(IReadOnlyList<ToolStep> steps, string input, string target, IReadOnlyList<LooseChange> merge, int kept)
    {
        if (merge.Count == 0) return steps;
        int main = steps.ToList().FindIndex(s => s.Args.Contains(target) && s.Args.Contains(input));
        if (main < 0) throw new InvalidOperationException("The subtitles can't be put inside this file.");
        var list = steps.ToList();
        list[main] = With(list[main]);
        return list;

        ToolStep With(ToolStep s) => s with { Args = s.Tool == ToolId.Mkvmerge ? Mkvmerge(s.Args) : Ffmpeg(s.Args), Fallback = s.Fallback == null ? null : With(s.Fallback) };

        List<string> Mkvmerge(IReadOnlyList<string> args)
        {
            var a = args.ToList();
            foreach (var c in merge)
            {
                if (LoosePlanner.CharsetOf(c.Subtitle) is { } charset) a.AddRange(["--sub-charset", "0:" + charset]);
                a.AddRange(["--language", "0:" + c.Code, "--track-name", "0:" + c.TrackName, "--default-track-flag", "0:0", "--forced-display-flag", c.Forced ? "0:1" : "0:0"]);
                a.Add(c.Subtitle.Path);
            }
            return a;
        }

        List<string> Ffmpeg(IReadOnlyList<string> args)
        {
            var a = args.ToList();
            bool mp4 = Path.GetExtension(target).ToLowerInvariant() is ".mp4" or ".m4v" || a[a.LastIndexOf("-f") + 1] == "mp4";
            // The output's own options go just before "-f <format> <target>", the inputs straight after the video.
            a.InsertRange(a.LastIndexOf("-f"), Outputs(merge, kept, mp4));
            int i = Enumerable.Range(0, a.Count - 1).First(k => a[k] == "-i" && a[k + 1] == input);
            a.InsertRange(i + 2, Inputs(merge));
            return a;
        }
    }

    /// <summary>ffmpeg: one input per subtitle, to go after the video's.</summary>
    public static List<string> Inputs(IReadOnlyList<LooseChange> merge) =>
        [.. merge.SelectMany(c => (string[])[.. LoosePlanner.CharsetOf(c.Subtitle) is { } charset ? (string[])["-sub_charenc", charset] : [], "-i", c.Subtitle.Path])];

    /// <summary>ffmpeg: the subtitles as tracks number <paramref name="kept"/> and on.</summary>
    public static List<string> Outputs(IReadOnlyList<LooseChange> merge, int kept, bool mp4)
    {
        var a = new List<string>();
        for (int n = 0; n < merge.Count; n++)
        {
            var c = merge[n];
            int k = kept + n;
            a.AddRange(["-map", $"{n + 1}:0", $"-c:s:{k}", mp4 ? "mov_text" : "copy", $"-metadata:s:s:{k}", "language=" + c.Code,
                $"-metadata:s:s:{k}", "title=" + c.TrackName, $"-disposition:s:{k}", c.Forced ? "forced" : "0"]);
        }
        return a;
    }

    /// <summary>
    /// Checks that the subtitles are the file's last ones, and returns the file without them, to be compared with its
    /// plan as usual. Null: they aren't there as they should be.
    /// </summary>
    public static MediaInfo? Without(MediaInfo made, IReadOnlyList<LooseChange> merge)
    {
        if (merge.Count == 0) return made;
        var last = made.Subtitles.TakeLast(merge.Count).ToList();
        if (last.Count != merge.Count) return null;
        for (int i = 0; i < last.Count; i++)
            if (PlexRules.IsPicture(last[i]) || Language.Identify(last[i]).Code != merge[i].Code) return null;
        return new MediaInfo
        {
            Path = made.Path, Size = made.Size, ModifiedUtc = made.ModifiedUtc, Container = made.Container, Unsupported = made.Unsupported, DurationSeconds = made.DurationSeconds,
            Title = made.Title, GlobalTagEntries = made.GlobalTagEntries, TrackTagEntries = made.TrackTagEntries, Attachments = made.Attachments, Chapters = made.Chapters,
            Tracks = [.. made.Tracks.Where(t => !last.Contains(t))], Warnings = made.Warnings,
        };
    }

    public sealed record Outcome(string Message, int Done, int Failed, IReadOnlyList<string> Kept);

    /// <summary>
    /// The files themselves, once the video is in place: merged and extra ones go to the kept originals (or are deleted),
    /// the others are renamed. Each is one rename. A file that changed since it was looked at is left alone.
    /// </summary>
    public static Outcome Apply(Workspace workspace, IReadOnlyList<LooseChange> changes, bool keep, DateTime now)
    {
        int merged = 0, removed = 0, moved = 0;
        var kept = new List<string>();
        var problems = new List<string>();
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Extras go first: one of them may have the name a better one gets.
        foreach (var c in changes.Where(c => c.Does).OrderBy(c => c.Action == LooseAction.Rename))
        {
            var path = workspace.Resolve(c.Subtitle.Path);
            try
            {
                var f = new FileInfo(path);
                if (!f.Exists) continue;
                if (f.Length != c.Subtitle.Name.File.Size || f.LastWriteTimeUtc != c.Subtitle.Name.File.ModifiedUtc) { problems.Add($"{f.Name} changed after it was analyzed"); continue; }
                if (c.Action == LooseAction.Rename)
                {
                    var target = workspace.Resolve(c.Target!);
                    if (File.Exists(target) && !Paths.Cmp.Equals(target, path)) { problems.Add($"{Path.GetFileName(target)} is already there"); continue; }
                    File.Move(path, target);
                    moved++;
                }
                else
                {
                    Paths.ClearReadOnly(path);
                    if (keep)
                    {
                        Paths.EnsureMetaDir(workspace.Base);
                        var aside = Originals.Destination(workspace.Base, path, now);
                        Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
                        File.Move(path, aside);
                        kept.Add(aside);
                    }
                    else File.Delete(path);
                    if (c.Action == LooseAction.Merge) merged++; else removed++;
                }
                folders.Add(Path.GetDirectoryName(path)!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { problems.Add($"{c.Subtitle.Label}: {ex.Message}"); }
        }
        foreach (var dir in folders) RemoveIfEmpty(dir);

        var parts = new List<string>();
        if (merged > 0) parts.Add($"{merged} put inside the video");
        if (moved > 0) parts.Add($"{moved} moved beside it");
        if (removed > 0) parts.Add($"{removed} removed");
        var message = parts.Count > 0 ? $"Loose subtitles: {string.Join(", ", parts)}{(kept.Count > 0 ? " (the files are kept with the originals)" : "")}." : "";
        if (problems.Count > 0) message = $"{message} Left alone: {string.Join("; ", problems.Take(3))}{(problems.Count > 3 ? $" and {problems.Count - 3} more" : "")}.".Trim();
        return new Outcome(message, merged + moved + removed, problems.Count, kept);
    }

    /// <summary>Removes a Subs folder (and the one per episode inside it) once nothing at all is left in it.</summary>
    private static void RemoveIfEmpty(string dir)
    {
        try
        {
            var up = Path.GetDirectoryName(dir);
            bool inner = up != null && LooseFinder.IsSubFolder(up);
            if (!inner && !LooseFinder.IsSubFolder(dir)) return;
            if (Directory.EnumerateFileSystemEntries(dir).Any()) return;
            Directory.Delete(dir); // not recursive: fails when something is in it after all
            if (inner) RemoveIfEmpty(up!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
