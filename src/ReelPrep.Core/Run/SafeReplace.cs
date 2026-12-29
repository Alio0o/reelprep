using System.Text.Json;

namespace ReelPrep.Core.Run;

/// <summary>
/// Puts a checked new file in place of the original with two renames on the same drive or share, never a copy:
/// the original goes aside (into the kept originals, or .reelprep\replacing), then the new file takes its name. Each step is written to a journal first, so a crash, a dropped Wi-Fi link or a power cut in
/// between is finished (or undone) the next time the folder is analyzed.
/// </summary>
public static class SafeReplace
{
    public sealed record Entry(string Step, string Original, string Temp, string Final, string Aside, bool Keep, DateTime At);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    /// <summary>One swap or recovery at a time: Compress may replace a file while Plex Direct Play analyzes the same folder.</summary>
    private static readonly Lock Gate = new();

    /// <summary>One journal per PC: two of them can work on the same share.</summary>
    public static string JournalPath(string root) => Path.Join(root, Paths.MetaDirName, $"journal-{Environment.MachineName}.jsonl");

    /// <summary>Where an original that isn't kept waits while the new file is renamed into place. Not in the working folder:
    /// that one is emptied after a crash, and this is the only copy until the swap is done.</summary>
    public const string AsideDirName = "replacing";

    /// <summary>Replaces <paramref name="original"/> with the verified <paramref name="temp"/>, ending at <paramref name="final"/>
    /// (the same path, or the .mkv beside an .mp4). <paramref name="root"/> is the <see cref="Workspace.Base"/>.
    /// Returns where the original went (null: deleted).</summary>
    public static string? Swap(string root, string original, string temp, string final, bool keepOriginal, DateTime now, bool preserveTimes = true)
    {
        lock (Gate) return SwapNow(root, original, temp, final, keepOriginal, now, preserveTimes);
    }

    private static string? SwapNow(string root, string original, string temp, string final, bool keepOriginal, DateTime now, bool preserveTimes)
    {
        var info = new FileInfo(original);
        var modified = preserveTimes ? info.LastWriteTimeUtc : DateTime.UtcNow;
        var created = preserveTimes ? info.CreationTimeUtc : modified;
        bool hidden = info.Attributes.HasFlag(FileAttributes.Hidden);

        var aside = keepOriginal
            ? Originals.Destination(root, original, now)
            : Path.Join(root, Paths.MetaDirName, AsideDirName, Guid.NewGuid().ToString("N")[..8] + " " + Path.GetFileName(original));
        // Everything that can be done beforehand is, so the library folder sees two renames and nothing else.
        Paths.EnsureMetaDir(root);
        Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
        Paths.SetHidden(temp, hidden);
        Paths.SetTimes(temp, modified, created);
        bool readOnly = Paths.ClearReadOnly(original);

        Write(root, new Entry("start", original, temp, final, aside, keepOriginal, now));
        try { File.Move(original, aside); }
        catch (Exception)
        {
            // Nothing moved (the original is in use, say): say so, or a later clean-up would take this for a cut-short swap.
            try { Write(root, new Entry("undone", original, temp, final, aside, keepOriginal, now)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (readOnly) Paths.SetReadOnly(original);
            throw;
        }
        try
        {
            Write(root, new Entry("aside", original, temp, final, aside, keepOriginal, now));
            File.Move(temp, final);
        }
        catch (Exception)
        {
            // Put the original back where it was.
            try { File.Move(aside, original); Write(root, new Entry("undone", original, temp, final, aside, keepOriginal, now)); }
            catch (Exception) { /* the journal still knows: the next file or analyze puts it right */ }
            if (readOnly) Paths.SetReadOnly(original);
            throw;
        }
        // Normally both came along with the rename; Windows can give a reused name the old file's created date.
        Paths.SetHidden(final, hidden);
        if (Differs(File.GetLastWriteTimeUtc(final), modified) || Differs(File.GetCreationTimeUtc(final), created)) Paths.SetTimes(final, modified, created);
        if (readOnly)
        {
            Paths.SetReadOnly(final);
            if (keepOriginal) Paths.SetReadOnly(aside);
        }
        if (!keepOriginal)
        {
            try { File.Delete(aside); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; } // the journal has it deleted later
        }
        Write(root, new Entry("done", original, temp, final, aside, keepOriginal, now));
        return keepOriginal ? aside : null;

        static bool Differs(DateTime a, DateTime b) => Math.Abs((a - b).TotalSeconds) > 2;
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
        var meta = Path.Join(root, Paths.MetaDirName);
        if (!Directory.Exists(meta)) return done;
        foreach (var journal in Directory.EnumerateFiles(meta, "journal*.jsonl").ToList())
        {
            // Another PC's journal is its own business, unless it was left behind.
            bool ours = Paths.Cmp.Equals(journal, JournalPath(root)) || Paths.Cmp.Equals(Path.GetFileName(journal), "journal.jsonl");
            if (!ours && DateTime.UtcNow - File.GetLastWriteTimeUtc(journal) < TimeSpan.FromHours(24)) continue;

            var last = new Dictionary<string, Entry>(Paths.Cmp);
            foreach (var line in File.ReadAllLines(journal))
            {
                try
                {
                    if (JsonSerializer.Deserialize<Entry>(line, Json) is { } e) last[e.Original] = e;
                }
                catch (JsonException) { /* a line cut short by the crash itself */ }
            }
            var unfinished = new List<Entry>();
            foreach (var e in last.Values.Where(e => e.Step is "start" or "aside"))
            {
                try { done.Add(Finish(e, meta)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    done.Add($"Couldn't finish the interrupted replacement of {e.Original}: {ex.Message}");
                    unfinished.Add(e);
                }
            }
            try
            {
                // What couldn't be put right stays in the journal: it may be the only trace of where an original is.
                if (unfinished.Count == 0) File.Delete(journal);
                else File.WriteAllLines(journal, unfinished.Select(e => JsonSerializer.Serialize(e, Json)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return done;
    }

    private static string Finish(Entry e, string meta)
    {
        var name = Path.GetFileName(e.Original);
        bool tempThere = File.Exists(e.Temp), asideThere = File.Exists(e.Aside);
        // "Isn't there" is also what a dropped network connection looks like.
        if (!Directory.Exists(meta) || !Directory.Exists(Path.GetDirectoryName(e.Original))) throw new IOException("the folder can't be reached.");
        if (!asideThere)
        {
            // Either the original never moved (nothing was replaced), or the swap had finished and only the last journal
            // line is missing. A leftover new file is thrown away, unless it's a finished one that waits for its turn.
            if (tempThere && !Finished.Holds(e.Temp)) { Paths.ClearReadOnly(e.Temp); File.Delete(e.Temp); }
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
