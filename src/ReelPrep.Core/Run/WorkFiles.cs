using System.Collections.Concurrent;

namespace ReelPrep.Core.Run;

/// <summary>
/// New files while they're being made: &lt;base&gt;\.reelprep\working\&lt;PC&gt;-&lt;id&gt;-&lt;step&gt;\&lt;name&gt; (see <see cref="Workspace"/>
/// for the base). Never beside the video, so a media server watching that folder doesn't notice the work. On the same
/// drive or share, so the finished file moves into place with a rename.
/// </summary>
public static class WorkFiles
{
    public const string DirName = "working";
    /// <summary>The folder's name up to 1.0.</summary>
    private const string OldDirName = "work";
    /// <summary>Another PC can work on the same share: its files are only leftovers when nothing touched them for this long.</summary>
    private static readonly TimeSpan OthersAreLeftoversAfter = TimeSpan.FromHours(24);
    private static readonly Lock Folders = new();
    private static readonly EnumerationOptions All = new() { AttributesToSkip = 0, RecurseSubdirectories = true };
    private static readonly ConcurrentDictionary<string, bool> Active = new(StringComparer.OrdinalIgnoreCase);

    public static string Dir(string root) => Path.Join(root, Paths.MetaDirName, DirName);

    /// <summary>A name for one file's work. Its folders count as in use until <see cref="DeleteRun"/>.</summary>
    public static string NewRun(string root)
    {
        var id = $"{Environment.MachineName}-{Guid.NewGuid().ToString("N")[..8]}";
        Active[id] = true;
        return Path.Join(Dir(root), id);
    }

    public static string For(string run, int step, string name)
    {
        var dir = $"{run}-{step + 1}";
        lock (Folders)
        {
            Paths.EnsureMetaDir(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(run)!)!)!);
            Directory.CreateDirectory(dir);
        }
        return Path.Join(dir, name);
    }

    /// <summary>Where a new file is made: no video extension until it's checked and in place.</summary>
    public static string Partial(string run, string final) => For(run, 0, Path.GetFileName(final) + Paths.PartialSuffix);

    public static void DeleteRun(string run)
    {
        var parent = Path.GetDirectoryName(run)!;
        try
        {
            if (!Directory.Exists(parent)) return;
            foreach (var d in Directory.EnumerateDirectories(parent, Path.GetFileName(run) + "-*")) DeleteTree(d);
            RemoveIfEmpty(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* removed at the next clean-up */ }
        finally { Active.TryRemove(Path.GetFileName(run), out _); }
    }

    /// <summary>Anything left by a run that was cut short (the original was never touched). Returns how many files.</summary>
    public static int DeleteLeftovers(string root)
    {
        int n = 0;
        foreach (var parent in new[] { Dir(root), Path.Join(root, Paths.MetaDirName, OldDirName) })
        {
            if (!Directory.Exists(parent)) continue;
            foreach (var d in Directory.EnumerateDirectories(parent))
            {
                try
                {
                    var name = Path.GetFileName(d);
                    if (Active.Keys.Any(id => name.StartsWith(id + "-", StringComparison.OrdinalIgnoreCase))) continue;
                    var files = new DirectoryInfo(d).EnumerateFiles("*", All).ToList();
                    bool ours = parent.EndsWith("\\" + OldDirName, StringComparison.Ordinal) || name.StartsWith(Environment.MachineName + "-", StringComparison.OrdinalIgnoreCase);
                    if (!ours && DateTime.UtcNow - files.Select(f => f.LastWriteTimeUtc).Append(Directory.GetLastWriteTimeUtc(d)).Max() < OthersAreLeftoversAfter) continue;
                    DeleteTree(d);
                    n += files.Count;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return n;
    }

    /// <summary>Takes away the working folder, and .reelprep itself, when there's nothing in them any more.</summary>
    private static void RemoveIfEmpty(string working)
    {
        lock (Folders)
        {
            if (Directory.EnumerateFileSystemEntries(working).Any()) return;
            Directory.Delete(working);
            var meta = Path.GetDirectoryName(working)!;
            var ignore = Path.Join(meta, ".plexignore");
            if (Directory.EnumerateFileSystemEntries(meta).Any(e => !Paths.Cmp.Equals(e, ignore))) return;
            File.Delete(ignore);
            Directory.Delete(meta);
        }
    }

    private static void DeleteTree(string d)
    {
        foreach (var f in Directory.EnumerateFiles(d, "*", All))
        {
            Paths.ClearReadOnly(f);
            File.Delete(f);
        }
        Directory.Delete(d, recursive: true);
    }
}
