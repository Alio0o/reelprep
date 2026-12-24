using System.Collections.Concurrent;
using ReelPrep.Core;
using ReelPrep.Core.Run;
using ReelPrep.Core.Tasks;

namespace ReelPrep.Tests;

/// <summary>On a share, ReelPrep's folder is at its top, and whoever watches a library folder sees finished files only.</summary>
[Collection("media")]
public sealed class WorkspaceTests(MediaFixture media)
{
    // Only paths under a pretended share (or a real one) are affected, so the other tests don't notice.
    static WorkspaceTests() => Workspace.AtShare = true;

    [Theory]
    [InlineData(@"\\NAS\Media\TV\Show\Season 1", @"\\NAS\Media")]
    [InlineData(@"\\NAS\Media", @"\\NAS\Media")]
    [InlineData(@"\\NAS", null)]
    [InlineData(@"\\?\C:\Videos", null)]
    [InlineData(@"C:\Videos\Films", null)]
    public void The_top_of_the_share_is_found(string path, string? share)
    {
        Assert.Equal(share, Workspace.ShareRoot(path));
        Assert.Equal(share ?? path, Workspace.For(path).Base);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_watcher_on_the_library_only_sees_finished_files(bool keep, bool severalSteps)
    {
        if (media.Missing != null) return;
        var share = media.Copy();
        var library = Path.Join(share, "TV Series", "Show", "Season 1");
        Directory.CreateDirectory(library);
        var film = Path.Join(library, "Multi Language (2020).mkv");
        File.Move(Path.Join(share, "Multi Language (2020).mkv"), film);
        var original = await File.ReadAllBytesAsync(film);
        var when = File.GetLastWriteTimeUtc(film);
        var root = Path.Join(share, "TV Series");
        Workspace.PretendShares[share] = true;
        try
        {
            var chain = severalSteps
                ? new TaskChain([new ChainStep(new AudioConverterTask(), new AudioOptions { Mode = AudioMode.Ac3Surround }), new ChainStep(new LightCleanerTask(), new CleanerOptions())])
                : new TaskChain(new LightCleanerTask(), new CleanerOptions());
            var plan = Assert.Single((await Analyzer.AnalyzeAsync(root, chain, media.Tools)).Plans);
            var seen = new ConcurrentQueue<string>();
            using (var watcher = new FileSystemWatcher(root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName })
            {
                watcher.Created += (_, e) => seen.Enqueue("+" + Path.GetFileName(e.FullPath));
                watcher.Deleted += (_, e) => seen.Enqueue("-" + Path.GetFileName(e.FullPath));
                watcher.Renamed += (_, e) => seen.Enqueue(Path.GetFileName(e.OldFullPath) + ">" + Path.GetFileName(e.FullPath));
                watcher.EnableRaisingEvents = true;
                var result = await new Runner(chain, media.Tools, root, new RunSettings { KeepOriginals = keep }, null).RunFileAsync(plan, CancellationToken.None);
                Assert.True(result.Outcome == FileOutcome.Replaced, result.Message);
                Assert.Equal(keep ? share : null, result.KeptRoot);
                await Task.Delay(300);
            }
            Assert.Equal(["-" + Path.GetFileName(film), "+" + Path.GetFileName(film)], seen);
            Assert.Equal(when, File.GetLastWriteTimeUtc(film));

            Assert.False(Directory.Exists(Path.Join(root, ".reelprep")));
            Assert.False(File.Exists(Path.Join(share, ".reelprep", ".plexignore")));
            Assert.False(Directory.Exists(WorkFiles.Dir(share)));
            var kept = Originals.List(share);
            if (!keep) { Assert.Empty(kept); return; }
            // The library's own folders, below the day.
            var first = Assert.Single(kept);
            Assert.Equal(@"TV Series\Show\Season 1\Multi Language (2020).mkv", first.RelPath);
            Originals.Restore(first, DateTime.Now);
            Assert.Equal(original, await File.ReadAllBytesAsync(film));
        }
        finally { Workspace.PretendShares.TryRemove(share, out _); }
    }

    [Fact]
    public void A_share_that_cannot_be_written_to_is_said_before_the_run()
    {
        var share = Directory.CreateTempSubdirectory("rp-share").FullName;
        Workspace.PretendShares[share] = true;
        try
        {
            var library = Directory.CreateDirectory(Path.Join(share, "Movies")).FullName;
            Assert.Null(Workspace.Problem(library));
            Assert.False(Directory.Exists(Path.Join(share, ".reelprep"))); // the try leaves nothing behind
            File.WriteAllText(Path.Join(share, ".reelprep"), "in the way");
            Assert.Contains("top of the share", Workspace.Problem(library));
            Assert.Empty(Directory.EnumerateFileSystemEntries(library)); // never quietly in the library instead
        }
        finally { Workspace.PretendShares.TryRemove(share, out _); Directory.Delete(share, true); }
    }
}
