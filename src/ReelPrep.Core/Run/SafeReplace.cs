using System.Text.Json;

namespace ReelPrep.Core.Run;

/// <summary>
/// Puts a checked new file in place of the original with two renames on the same drive or share, never a copy:
/// the original goes aside (into the kept originals, or next to itself as ".name.reelprep-old"), then the new file
/// takes its name. Each step is written to a journal first, so a crash, a dropped Wi-Fi link or a power cut in
/// between is finished (or undone) the next time the folder is analyzed.
/// </summary>
public static class SafeReplace
{
    public sealed record Entry(string Step, string Original, string Temp, string Final, string Aside, bool Keep, DateTime At);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    /// <summary>One swap or recovery at a time: Compress may replace a file while Plex Direct Play analyzes the same folder.</summary>
    private static readonly Lock Gate = new();
    private static readonly List<string> Writing = [];

    /// <summary>Marks a new file as being made until disposed, so analyzing its folder doesn't take it for a leftover.</summary>
    public static IDisposable Claim(string temp)
    {
        lock (Writing) Writing.Add(temp);
        return new Claimed(temp);
    }

    // By name only: the same folder can be open as Z:\ in one place and as \\NAS\share in the other.
    private static bool IsClaimed(string partial)
    {
        lock (Writing) return Writing.Any(w => Paths.Cmp.Equals(Path.GetFileName(w), Path.GetFileName(partial)));
    }

    private sealed class Claimed(string temp) : IDisposable
    {
        public void Dispose() { lock (Writing) Writing.Remove(temp); }
    }

    public static string JournalPath(string root) => Path.Join(root, Paths.MetaDirName, "journal.jsonl");

    /// <summary>The name a new file is written under while it's made and checked: hidden, and with no video extension.</summary>
    public static string TempPath(string final) =>
        Path.Join(Path.GetDirectoryName(final)!, "." + Path.GetFileName(final) + Paths.PartialSuffix);

    /// <summary>Replaces <paramref name="original"/> with the verified <paramref name="temp"/>, ending at <paramref name="final"/>
    /// (the same path, or the .mkv beside an .mp4). Returns where the original went (null: deleted).</summary>
    public static string? Swap(string root, string original, string temp, string final, bool keepOriginal, DateTime now, bool preserveTimes = true)
    {
        lock (Gate) return SwapNow(root, original, temp, final, keepOriginal, now, preserveTimes);
    }

    private static string? SwapNow(string root, string original, string temp, string final, bool keepOriginal, DateTime now, bool preserveTimes)
    {
        var info = new FileInfo(original);
        var created = info.CreationTimeUtc;
        var modified = info.LastWriteTimeUtc;
        bool hidden = info.Attributes.HasFlag(FileAttributes.Hidden);
        bool readOnly = Paths.ClearReadOnly(original);

        var aside = keepOriginal
            ? Originals.Destination(root, original, now)
            : Path.Join(Path.GetDirectoryName(original)!, "." + Path.GetFileName(original) + Paths.OldSuffix);
        if (keepOriginal) Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
        else if (File.Exists(aside)) { Paths.ClearReadOnly(aside); File.Delete(aside); }

        Write(root, new Entry("start", original, temp, final, aside, keepOriginal, now));
        File.Move(original, aside);
        Write(root, new Entry("aside", original, temp, final, aside, keepOriginal, now));
        try
        {
            File.Move(temp, final);
        }
        catch (Exception)
        {
            // Put the original back where it was; the new file stays as the partial, and is cleaned up later.
            try { File.Move(aside, original); Write(root, new Entry("undone", original, temp, final, aside, keepOriginal, now)); }
            catch (Exception) { /* the journal still says "aside": the next analyze puts it right */ }
            if (readOnly) Paths.SetReadOnly(original);
            throw;
        }
        Paths.SetHidden(final, hidden); // before the times: they must be the last change
        if (preserveTimes) Paths.SetTimes(final, modified, created);
        if (readOnly)
        {
            Paths.SetReadOnly(final);
            if (keepOriginal) Paths.SetReadOnly(aside);
        }
        if (!keepOriginal)
        {
            File.Delete(aside);
        }
        Write(root, new Entry("done", original, temp, final, aside, keepOriginal, now));
        return keepOriginal ? aside : null;
    }

    private static void Write(string root, Entry e)
    {
        Paths.EnsureMetaDir(root);
        using var w = new StreamWriter(JournalPath(root), append: true);
        w.WriteLine(JsonSerializer.Serialize(e, Json));
        w.Flush();
    }

    /// <summary>
    /// Finishes or undoes swaps that were cut short, and removes partial files left by a run that stopped. Returns
    /// what it did, for the activity list. Never deletes an original: one found aside is put back or kept.
    /// </summary>
    public static List<string> Recover(string root)
    {
        lock (Gate) return RecoverNow(root);
    }

    private static List<string> RecoverNow(string root)
    {
        var done = new List<string>();
        var journal = JournalPath(root);
        if (File.Exists(journal))
        {
            var last = new Dictionary<string, Entry>(Paths.Cmp);
            foreach (var line in File.ReadAllLines(journal))
            {
                try
                {
                    if (JsonSerializer.Deserialize<Entry>(line, Json) is { } e) last[e.Original] = e;
                }
                catch (JsonException) { /* a line cut short by the crash itself */ }
            }
            foreach (var e in last.Values.Where(e => e.Step is "start" or "aside"))
            {
                try { done.Add(Finish(e)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    done.Add($"Couldn't finish the interrupted replacement of {e.Original}: {ex.Message}");
                    continue;
                }
            }
            try { File.Delete(journal); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return done;
    }

    private static string Finish(Entry e)
    {
        var name = Path.GetFileName(e.Original);
        bool tempThere = File.Exists(e.Temp);
        if (!File.Exists(e.Aside))
        {
            // Either the original never moved (nothing was replaced), or the swap had finished and only the last journal
            // line is missing. A leftover new file is thrown away; it can be made again.
            if (tempThere) { Paths.ClearReadOnly(e.Temp); File.Delete(e.Temp); }
            return File.Exists(e.Original) || File.Exists(e.Final)
                ? $"Checked an interrupted replacement of {name}: the file is complete."
                : $"Couldn't find {name} or its original after an interrupted replacement.";
        }
        if (File.Exists(e.Final))
        {
            // The new file is in place; only the tidy-up was missing.
            if (!e.Keep) { Paths.ClearReadOnly(e.Aside); File.Delete(e.Aside); }
            return $"Tidied up after replacing {name}.";
        }
        if (tempThere)
        {
            // Original moved aside, new file already checked but not yet renamed: finish the swap.
            File.Move(e.Temp, e.Final);
            Paths.SetHidden(e.Final, File.GetAttributes(e.Aside).HasFlag(FileAttributes.Hidden));
            if (!e.Keep) { Paths.ClearReadOnly(e.Aside); File.Delete(e.Aside); }
            return $"Finished the interrupted replacement of {name}.";
        }
        File.Move(e.Aside, e.Original);
        return $"Put the original {name} back after an interrupted replacement.";
    }

    /// <summary>Deletes leftover partial files (from a run that was stopped or crashed) under the folders given.</summary>
    public static int DeletePartials(IEnumerable<string> partials)
    {
        int n = 0;
        foreach (var p in partials)
        {
            if (IsClaimed(p)) continue;
            try
            {
                Paths.ClearReadOnly(p);
                File.Delete(p);
                n++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return n;
    }
}
