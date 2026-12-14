using System.Text.Json;
using ReelPrep.Core;
using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Scan;

namespace ReelPrep.Tests;

/// <summary>What ReelPrep saves on this PC about analyzed files: kept between sessions, dropped after ~6 months unused, forgettable.</summary>
[Collection("media")]
public class SavedAnalysisTests(MediaFixture media)
{
    private static (ScannedFile File, MediaInfo Info) Sample(string name)
    {
        var when = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        var path = $@"\\nas\share\{name}.mkv";
        return (new ScannedFile(path, name + ".mkv", 1234, when), new MediaInfo { Path = path, Size = 1234, ModifiedUtc = when, Container = "Matroska" });
    }

    [Fact]
    public void Saved_analyses_survive_a_restart_and_older_files_still_load()
    {
        _ = media;
        var id = "t-" + Guid.NewGuid().ToString("N")[..8];
        var (f, info) = Sample("A");
        ProbeCache.For(id).Put(f, info);
        ProbeCache.For(id).Save();
        Assert.Contains("\"Version\":2", File.ReadAllText(Path.Join(ProbeCache.Dir, id + ".json")));

        // A cache file from before "last seen" dates (a plain path → info map) still loads.
        var oldId = "t-" + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllText(Path.Join(ProbeCache.Dir, oldId + ".json"), JsonSerializer.Serialize(new Dictionary<string, MediaInfo> { [f.Path] = info }));
        Assert.NotNull(ProbeCache.For(oldId).Get(f));

        // A changed file (other size) is read again.
        Assert.Null(ProbeCache.For(oldId).Get(f with { Size = 999 }));
    }

    [Fact]
    public void Files_not_seen_for_six_months_are_forgotten()
    {
        _ = media;
        var id = "t-" + Guid.NewGuid().ToString("N")[..8];
        var cache = ProbeCache.For(id);
        var (a, ia) = Sample("A");
        var (b, ib) = Sample("B");
        cache.Put(a, ia);
        cache.Put(b, ib);
        cache.Save(now: DateTime.UtcNow.AddDays(100));
        Assert.Equal(2, cache.Count);
        cache.Save(now: DateTime.UtcNow.AddDays(ProbeCache.ForgetAfterDays + 1));
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void Forgetting_removes_every_saved_analysis()
    {
        _ = media;
        var id = "t-" + Guid.NewGuid().ToString("N")[..8];
        var (f, info) = Sample("A");
        ProbeCache.For(id).Put(f, info);
        ProbeCache.For(id).Save();
        Assert.True(ProbeCache.SizeOnDisk() > 0);
        ProbeCache.ForgetAll();
        Assert.Equal(0, ProbeCache.SizeOnDisk());
        Assert.Null(ProbeCache.For(id).Get(f));
    }
}
