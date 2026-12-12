using System.Globalization;

namespace ReelPrep.Core.Run;

/// <summary>An original kept after it was replaced.</summary>
public sealed record KeptOriginal(string Root, DateTime Day, string RelPath, long Size, string FullPath)
{
    public string Name => Path.GetFileName(RelPath);
    public string OriginalPath => Path.Join(Root, RelPath);
}

/// <summary>
/// Originals kept after replacement: &lt;scanned folder&gt;\.reelprep\originals\&lt;yyyy-MM-dd&gt;\&lt;path&gt;. Same drive or share as
/// the file, so keeping one is a rename, not a copy. Plex is told to skip the folder (.plexignore). Emptied in one go,
/// and anything older than the retention is deleted when the app starts.
/// </summary>
public static class Originals
{
    public const string DirName = "originals";

    public static string Dir(string root) => Path.Join(root, Paths.MetaDirName, DirName);

    /// <summary>Where an original goes today; a number is added when the name is already taken.</summary>
    public static string Destination(string root, string original, DateTime now)
    {
        var rel = Paths.Relative(root, original);
        if (Path.IsPathRooted(rel)) rel = Path.GetFileName(original);
        var dest = Path.Join(Dir(root), now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), rel);
        if (!File.Exists(dest)) return dest;
        var stem = Path.Join(Path.GetDirectoryName(dest)!, Path.GetFileNameWithoutExtension(dest));
        var ext = Path.GetExtension(dest);
        for (int i = 2; ; i++)
        {
            var d = $"{stem} ({i}){ext}";
            if (!File.Exists(d)) return d;
        }
    }

    public static List<KeptOriginal> List(string root)
    {
        var list = new List<KeptOriginal>();
        var dir = Dir(root);
        if (!Directory.Exists(dir)) return list;
        foreach (var dayDir in Directory.EnumerateDirectories(dir))
        {
            if (!DateTime.TryParseExact(Path.GetFileName(dayDir), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) continue;
            foreach (var f in Directory.EnumerateFiles(dayDir, "*", SearchOption.AllDirectories))
            {
                try { list.Add(new KeptOriginal(root, day, Path.GetRelativePath(dayDir, f), new FileInfo(f).Length, f)); }
                catch (IOException) { }
            }
        }
        return list.OrderByDescending(k => k.Day).ThenBy(k => k.RelPath, Paths.Cmp).ToList();
    }

    public static long TotalSize(string root) => List(root).Sum(k => k.Size);

    /// <summary>Deletes kept originals (all, or those older than <paramref name="olderThanDays"/>). Returns how many.</summary>
    public static int Delete(string root, int? olderThanDays = null, DateTime? now = null)
    {
        var dir = Dir(root);
        if (!Directory.Exists(dir)) return 0;
        var cutoff = (now ?? DateTime.Now).Date.AddDays(-(olderThanDays ?? 0));
        int n = 0;
        foreach (var dayDir in Directory.EnumerateDirectories(dir).ToList())
        {
            if (!DateTime.TryParseExact(Path.GetFileName(dayDir), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) continue;
            if (olderThanDays != null && day > cutoff) continue;
            foreach (var f in Directory.EnumerateFiles(dayDir, "*", SearchOption.AllDirectories).ToList())
            {
                try
                {
                    Paths.ClearReadOnly(f);
                    File.Delete(f);
                    n++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            try { Directory.Delete(dayDir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return n;
    }

    public static void Delete(KeptOriginal k)
    {
        Paths.ClearReadOnly(k.FullPath);
        File.Delete(k.FullPath);
    }

    /// <summary>Puts an original back. If a file is at its old place (the replacement), that one is moved into the kept
    /// originals instead, so nothing is lost either way.</summary>
    public static string Restore(KeptOriginal k, DateTime now)
    {
        var target = k.OriginalPath;
        if (File.Exists(target))
        {
            var aside = Destination(k.Root, target, now);
            Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
            Paths.ClearReadOnly(target);
            File.Move(target, aside);
        }
        // An MP4 replaced by an MKV: the MKV takes the kept place too.
        var mkv = Path.ChangeExtension(target, ".mkv");
        if (!mkv.Equals(target, StringComparison.OrdinalIgnoreCase) && File.Exists(mkv))
        {
            var aside = Destination(k.Root, mkv, now);
            Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
            File.Move(mkv, aside);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(k.FullPath, target);
        return target;
    }
}
