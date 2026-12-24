using ReelPrep.Core;
using ReelPrep.Core.Media;
using ReelPrep.Core.Run;

namespace ReelPrep.Tests;

/// <summary>The swap and its recovery after a crash at each step, on plain files.</summary>
public sealed class SafeReplaceTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "reelprep-swap-" + Guid.NewGuid().ToString("N")[..8]);

    public SafeReplaceTests() => Directory.CreateDirectory(Path.Join(_root, "Movies"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
    }

    private string Make(string rel, string text)
    {
        var p = Path.Join(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        return p;
    }

    private static string Beside(string final) => Path.Join(Path.GetDirectoryName(final), "." + Path.GetFileName(final) + Paths.PartialSuffix);

    [Fact]
    public void A_new_file_still_being_made_is_not_a_leftover()
    {
        var run = WorkFiles.NewRun(_root);
        var busy = WorkFiles.Partial(run, "A.mkv");
        File.WriteAllText(busy, "half");
        var left = Make($@".reelprep\working\{Environment.MachineName}-12345678-1\B.mkv", "half");
        var old = Make(@".reelprep\work\12345678-1\C.mkv", "half"); // made by 1.0
        var otherPc = Make(@".reelprep\working\OTHER-12345678-1\D.mkv", "half");
        Assert.Equal(2, WorkFiles.DeleteLeftovers(_root));
        Assert.True(File.Exists(busy));
        Assert.True(File.Exists(otherPc)); // it may still be working
        Assert.False(File.Exists(left) || File.Exists(old));
        File.SetLastWriteTimeUtc(otherPc, DateTime.UtcNow.AddDays(-3));
        Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(otherPc)!, DateTime.UtcNow.AddDays(-3));
        WorkFiles.DeleteRun(run);
        Assert.False(File.Exists(busy));
        Assert.Equal(1, WorkFiles.DeleteLeftovers(_root));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Dates_are_kept_or_new_as_chosen(bool keep)
    {
        var original = Make(@"Movies\A.mkv", "old");
        var when = new DateTime(2020, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        File.SetCreationTimeUtc(original, when);
        File.SetLastWriteTimeUtc(original, when);
        var temp = Make(@".reelprep\working\x-1\A.mkv", "new");
        var before = DateTime.UtcNow.AddSeconds(-3);
        SafeReplace.Swap(_root, original, temp, original, keepOriginal: false, DateTime.Now, preserveTimes: keep);
        foreach (var t in new[] { File.GetCreationTimeUtc(original), File.GetLastWriteTimeUtc(original) })
            if (keep) Assert.Equal(when, t); else Assert.True(t > before, t.ToString("o"));
    }

    /// <summary>The connection to the NAS drops between the two renames and is still gone at the first try to put it right.</summary>
    [Fact]
    public void An_original_moved_aside_is_not_forgotten_when_the_folder_cannot_be_reached()
    {
        var original = Path.Join(_root, @"Shows\S.mkv");
        var aside = Make(@".reelprep\replacing\1 S.mkv", "old");
        Journal("aside", original, Path.Join(_root, "gone.mkv"), original, aside, keep: false);
        Assert.Contains(SafeReplace.Recover(_root), n => n.Contains("Couldn't finish")); // no Shows folder to be seen
        Assert.True(File.Exists(aside));
        Directory.CreateDirectory(Path.Join(_root, "Shows"));
        SafeReplace.Recover(_root);
        Assert.Equal("old", File.ReadAllText(original));
        Assert.False(File.Exists(SafeReplace.JournalPath(_root)));
    }

    [Fact]
    public async Task Recovering_while_files_are_replaced_leaves_them_alone()
    {
        var done = false;
        var recover = Task.Run(() => { var said = new List<string>(); while (!Volatile.Read(ref done)) said.AddRange(SafeReplace.Recover(_root)); return said; });
        for (int i = 0; i < 60; i++)
        {
            var original = Make($@"Movies\{i}.mkv", "old");
            var temp = Beside(original);
            File.WriteAllText(temp, "new");
            SafeReplace.Swap(_root, original, temp, original, keepOriginal: i % 2 == 0, new DateTime(2026, 12, 23));
            Assert.Equal("new", File.ReadAllText(original));
        }
        Volatile.Write(ref done, true);
        Assert.Empty(await recover);
        Assert.Equal(30, Originals.List(_root).Count);
    }

    [Fact]
    public void Swap_keeps_the_original_and_its_date()
    {
        var original = Make(@"Movies\A.mkv", "old");
        var when = new DateTime(2020, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(original, when);
        File.SetAttributes(original, FileAttributes.ReadOnly);
        var temp = Beside(original);
        File.WriteAllText(temp, "new");

        var kept = SafeReplace.Swap(_root, original, temp, original, keepOriginal: true, new DateTime(2026, 12, 12));

        Assert.Equal("new", File.ReadAllText(original));
        Assert.Equal(when, File.GetLastWriteTimeUtc(original));
        Assert.True(File.GetAttributes(original).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(Path.Join(_root, @".reelprep\originals\2026-12-12\Movies\A.mkv"), kept);
        Assert.Equal("old", File.ReadAllText(kept!));
        Assert.False(File.Exists(temp));
        File.SetAttributes(original, FileAttributes.Normal);
        File.SetAttributes(kept!, FileAttributes.Normal);
    }

    /// <summary>On a Samba NAS the ".name" partial is created hidden and the mark survives the rename.</summary>
    [Fact]
    public void Swapped_and_restored_files_are_not_left_hidden()
    {
        var original = Make(@"Shows\E01.mkv", "old");
        var temp = Beside(original);
        File.WriteAllText(temp, "new");
        File.SetAttributes(temp, FileAttributes.Hidden); // what the NAS does
        var now = new DateTime(2026, 12, 12);
        SafeReplace.Swap(_root, original, temp, original, keepOriginal: true, now);
        Assert.False(File.GetAttributes(original).HasFlag(FileAttributes.Hidden));

        // Restoring goes through a ".name" hold file too.
        var kept = Originals.List(_root).Single();
        File.SetAttributes(kept.FullPath, FileAttributes.Normal);
        Originals.Restore(kept, now);
        Assert.Equal("old", File.ReadAllText(original));
        Assert.False(File.GetAttributes(original).HasFlag(FileAttributes.Hidden));

        // A file that was hidden to begin with stays hidden.
        File.SetAttributes(original, FileAttributes.Hidden);
        File.WriteAllText(temp, "newer");
        SafeReplace.Swap(_root, original, temp, original, keepOriginal: false, now);
        Assert.True(File.GetAttributes(original).HasFlag(FileAttributes.Hidden));
    }

    [Fact]
    public void Swap_without_keeping_deletes_the_original()
    {
        var original = Make(@"Movies\B.mp4", "old");
        var final = Path.ChangeExtension(original, ".mkv");
        var temp = Beside(final);
        File.WriteAllText(temp, "new");
        Assert.Null(SafeReplace.Swap(_root, original, temp, final, keepOriginal: false, DateTime.Now));
        Assert.False(File.Exists(original));
        Assert.Equal("new", File.ReadAllText(final));
        Assert.Empty(Directory.EnumerateFiles(Path.Join(_root, "Movies"), "*" + Paths.OldSuffix, new EnumerationOptions { AttributesToSkip = 0 }));
    }

    private void Journal(string step, string original, string temp, string final, string aside, bool keep)
    {
        Paths.EnsureMetaDir(_root);
        File.AppendAllLines(SafeReplace.JournalPath(_root),
            [System.Text.Json.JsonSerializer.Serialize(new SafeReplace.Entry(step, original, temp, final, aside, keep, DateTime.Now))]);
    }

    [Fact]
    public void Crash_after_the_original_moved_finishes_the_swap()
    {
        var original = Path.Join(_root, @"Movies\C.mkv");
        var temp = Beside(original);
        var aside = Make(@".reelprep\originals\2026-12-12\Movies\C.mkv", "old");
        File.WriteAllText(temp, "new");
        Journal("aside", original, temp, original, aside, keep: true);

        var notes = SafeReplace.Recover(_root);
        Assert.Contains(notes, n => n.Contains("Finished"));
        Assert.Equal("new", File.ReadAllText(original));
        Assert.Equal("old", File.ReadAllText(aside));
        Assert.False(File.Exists(SafeReplace.JournalPath(_root)));
    }

    [Fact]
    public void Crash_with_no_new_file_puts_the_original_back()
    {
        var original = Path.Join(_root, @"Movies\D.mkv");
        var aside = Make(@"Movies\.D.mkv" + Paths.OldSuffix, "old");
        Journal("aside", original, Beside(original), original, aside, keep: false);
        SafeReplace.Recover(_root);
        Assert.Equal("old", File.ReadAllText(original));
        Assert.False(File.Exists(aside));
    }

    [Fact]
    public void Crash_after_the_rename_only_tidies_up()
    {
        var original = Make(@"Movies\E.mkv", "new");
        var aside = Make(@"Movies\.E.mkv" + Paths.OldSuffix, "old");
        Journal("aside", original, Beside(original), original, aside, keep: false);
        SafeReplace.Recover(_root);
        Assert.Equal("new", File.ReadAllText(original));
        Assert.False(File.Exists(aside));
    }

    [Fact]
    public void Old_kept_originals_are_purged_by_age()
    {
        Make(@".reelprep\originals\2026-11-01\Movies\Old.mkv", "x");
        Make(@".reelprep\originals\2026-12-10\Movies\New.mkv", "x");
        Assert.Equal(1, Originals.Delete(_root, olderThanDays: 14, now: new DateTime(2026, 12, 12)));
        Assert.Equal("New.mkv", Assert.Single(Originals.List(_root)).Name);
    }

    [Theory]
    [InlineData("eng", null, null, "eng")]
    [InlineData("und", "en-US", null, "eng")]
    [InlineData("ben", null, "Bengali", "ben")]
    [InlineData("und", null, "English Stereo", "eng")]
    [InlineData("und", null, "Paramount Presents", "und")]
    [InlineData("und", null, "Bengali", "ben")]
    [InlineData("und", null, "Spanish (Latin America)", "spa")]
    public void Language_trusts_the_tag_then_whole_words(string lang, string? ietf, string? name, string expected)
    {
        var t = new Track { Id = 1, TypeIndex = 0, Type = TrackType.Audio, Codec = "AAC", Language = lang, LanguageIetf = ietf, Name = name };
        Assert.Equal(expected, Language.Identify(t).Code);
    }

    [Theory]
    [InlineData("DTS-HD MA 7.1", true)]
    [InlineData("English DD 5.1 - GROUP", true)]
    [InlineData("TrueHD Atmos", true)]
    [InlineData("Commentary", false)]
    [InlineData("Director's commentary", false)]
    public void Stale_audio_titles_are_spotted(string title, bool stale) =>
        Assert.Equal(stale, Core.Tasks.AudioConverterTask.StaleTitle(title));

    [Theory]
    [InlineData(@"D:\m\Movie.Name.2020.mkv", "Movie Name 2020")]
    [InlineData(@"D:\m\Movie_Name_2020.mkv", "Movie Name 2020")]
    [InlineData(@"D:\m\Shimoneta - S01E04 - The Saying Goes... Love Is Justice.mkv", "Shimoneta - S01E04 - The Saying Goes... Love Is Justice")]
    [InlineData(@"D:\m\Mr. Robot (2015).mkv", "Mr. Robot (2015)")]
    [InlineData(@"D:\m\Two  Spaces.mkv", "Two Spaces")]
    public void Titles_come_from_the_file_name(string path, string title) =>
        Assert.Equal(title, Core.Tasks.TaskHelpers.CleanTitle(path));

    [Fact]
    public void Ffmpeg_progress_falls_back_to_bytes_written_when_the_position_is_unknown()
    {
        // As seen on a real episode with ASS subtitles and fonts: out_time stays N/A for the whole run.
        var noTime = new Core.Run.Runner.FfmpegProgressReader(duration: 1400, expectedBytes: 400_000_000);
        Assert.Null(noTime.Read("out_time_us=N/A"));
        Assert.Equal(25, noTime.Read("total_size=100000000")!.Value, 3);
        Assert.Equal(99, noTime.Read("total_size=500000000")!.Value, 3); // estimate too low: never 100 before the end

        // When the position is known it wins, and sizes are ignored from then on.
        var timed = new Core.Run.Runner.FfmpegProgressReader(duration: 100, expectedBytes: 400_000_000);
        Assert.Equal(50, timed.Read("out_time_us=50000000")!.Value, 3);
        Assert.Null(timed.Read("total_size=1000"));

        // A read-through writes nothing, so it has no size to go by.
        Assert.Null(new Core.Run.Runner.FfmpegProgressReader(100, 0).Read("total_size=1000"));
    }

    [Fact]
    public void Kept_twice_on_one_day_both_go_back_under_their_own_name()
    {
        var root = Directory.CreateTempSubdirectory("rp-kept").FullName;
        try
        {
            var film = Path.Join(root, "Film (2).mkv");
            var now = new DateTime(2026, 12, 12, 10, 0, 0);
            void Keep(string content)
            {
                File.WriteAllText(film, content);
                var dest = Core.Run.Originals.Destination(root, film, now);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(film, dest);
            }
            Keep("v1");
            Keep("v2");
            File.WriteAllText(film, "v3");

            var kept = Core.Run.Originals.List(root);
            Assert.Equal(2, kept.Count);
            Assert.All(kept, k => Assert.Equal(film, k.OriginalPath));

            // Put v2 back: v3 is kept instead, and every kept file still belongs at "Film (2).mkv".
            Core.Run.Originals.Restore(kept.Single(k => File.ReadAllText(k.FullPath) == "v2"), now);
            Assert.Equal("v2", File.ReadAllText(film));
            var after = Core.Run.Originals.List(root);
            Assert.Equal(["v1", "v3"], after.Select(k => File.ReadAllText(k.FullPath)).Order());
            Assert.All(after, k => Assert.Equal(film, k.OriginalPath));
            Assert.Single(Directory.GetFiles(root)); // nothing left over beside the film
        }
        finally { Directory.Delete(root, true); }
    }
}
