using System.Text.Json;

namespace ReelPrep.Core.Run;

/// <summary>A new file that is made and checked, and what it is to replace.</summary>
public sealed record FinishedFile(string Original, string Final, long OriginalSize, DateTime OriginalModifiedUtc, bool Keep, bool KeepDates, string Name, DateTime At)
{
    /// <summary>The folder it waits in.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string Dir { get; init; } = "";
    /// <summary>The new file itself: an ordinary video that can be played or copied by hand.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string File => Path.Join(Dir, Name);
}

/// <summary>The new file is safe, but couldn't take the original's place yet.</summary>
public sealed class NotReplacedYetException(FinishedFile file, string why, Exception inner) : IOException(why, inner)
{
    public FinishedFile Waiting => file;
}

/// <summary>
/// Keeps finished work safe. A checked new file first goes to .reelprep\finished\&lt;id&gt;\ with a note of what it replaces,
/// and only then takes the original's place. When that can't be done (the original is playing, the network dropped, the
/// PC was switched off), it stays there until it can. Nothing but a replacement or the user's own choice removes it.
/// </summary>
public static class Finished
{
    public const string DirName = "finished";
    private const string NoteName = "replaces.json";
    /// <summary>How long to wait for a file that is only briefly in use (a scanner, a thumbnail being made).</summary>
    internal static TimeSpan Patience { get; set; } = TimeSpan.FromSeconds(10);

    public static string Dir(string root) => Path.Join(root, Paths.MetaDirName, DirName);

    /// <summary>Puts <paramref name="temp"/> in the original's place. Returns where the original went (null: deleted).</summary>
    /// <exception cref="NotReplacedYetException">It couldn't be done now; the new file waits.</exception>
    public static string? Replace(string root, string original, string temp, string final, bool keepOriginal, DateTime now, bool keepDates = true)
    {
        var info = new FileInfo(original);
        var dir = Path.Join(Dir(root), Guid.NewGuid().ToString("N")[..8]);
        var file = new FinishedFile(original, final, info.Length, info.LastWriteTimeUtc, keepOriginal, keepDates, Path.GetFileName(final), now) { Dir = dir };
        Paths.EnsureMetaDir(root);
        Directory.CreateDirectory(dir);
        System.IO.File.WriteAllText(Path.Join(dir, NoteName), JsonSerializer.Serialize(file));
        System.IO.File.Move(temp, file.File);
        return Try(root, file, now, Patience);
    }

    /// <summary>Tries again to put a waiting file in place.</summary>
    /// <exception cref="NotReplacedYetException">Still not possible.</exception>
    public static string? Try(string root, FinishedFile file, DateTime now, TimeSpan patience = default)
    {
        var until = DateTime.UtcNow + patience;
        while (true)
        {
            try
            {
                var o = new FileInfo(file.Original);
                if (!o.Exists)
                    throw new IOException(Directory.Exists(o.DirectoryName) ? "The original isn't there any more, so there is nothing to replace." : "The original's folder can't be reached.");
                if (o.Length != file.OriginalSize || o.LastWriteTimeUtc != file.OriginalModifiedUtc)
                    throw new IOException("The original was changed since, so it wasn't replaced.");
                if (!Paths.Cmp.Equals(file.Final, file.Original) && System.IO.File.Exists(file.Final))
                    throw new IOException($"{Path.GetFileName(file.Final)} is already there.");
                var kept = SafeReplace.Swap(root, file.Original, file.File, file.Final, file.Keep, now, file.KeepDates);
                Forget(file);
                return kept;
            }
            catch (IOException ex) when (InUse(ex) && DateTime.UtcNow < until) { Thread.Sleep(500); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new NotReplacedYetException(file, InUse(ex) ? "The original is in use, for example because it's playing." : ex.Message, ex);
            }
        }
    }

    /// <summary>Another program has the file open (sharing or lock violation).</summary>
    public static bool InUse(Exception ex) => (ex.HResult & 0xFFFF) is 32 or 33;

    /// <summary>The files waiting under this folder, oldest first.</summary>
    public static List<FinishedFile> List(string root)
    {
        var found = new List<FinishedFile>();
        var parent = Dir(root);
        if (!Directory.Exists(parent)) return found;
        foreach (var dir in Directory.EnumerateDirectories(parent))
        {
            try
            {
                var note = Path.Join(dir, NoteName);
                if (!System.IO.File.Exists(note) || JsonSerializer.Deserialize<FinishedFile>(System.IO.File.ReadAllText(note)) is not { } f) continue;
                f = f with { Dir = dir };
                if (System.IO.File.Exists(f.File)) found.Add(f);
                // Only the note is left: the file reached its place just before a crash. Not while one is being put here.
                else if (DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(note) > TimeSpan.FromHours(1)) Forget(f);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return [.. found.OrderBy(f => f.At)];
    }

    /// <summary>Deletes a waiting file: the user doesn't want it. The original stays.</summary>
    public static void Discard(FinishedFile file)
    {
        Paths.ClearReadOnly(file.File);
        System.IO.File.Delete(file.File);
        Forget(file);
    }

    /// <summary>Is this one of the files kept safe here? Those are never cleaned up as leftovers.</summary>
    internal static bool Holds(string path) => path.Contains($@"\{Paths.MetaDirName}\{DirName}\", StringComparison.OrdinalIgnoreCase);

    private static void Forget(FinishedFile file)
    {
        try
        {
            System.IO.File.Delete(Path.Join(file.Dir, NoteName));
            Directory.Delete(file.Dir); // only when empty
            var parent = Path.GetDirectoryName(file.Dir)!;
            if (!Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
