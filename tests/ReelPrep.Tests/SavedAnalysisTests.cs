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

    /// <summary>A library of many videos must not cost gigabytes: words are kept once, and an unchanged list isn't written again.</summary>
    [Fact]
    public void Saved_analyses_keep_everything_and_share_what_is_the_same()
    {
        _ = media;
        var id = "t-" + Guid.NewGuid().ToString("N")[..8];
        var file = Path.Join(ProbeCache.Dir, id + ".json");
        var when = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        MediaInfo Info(int n) => new()
        {
            Path = $@"\\nas\share\{n}.mkv", Size = 1000 + n, ModifiedUtc = when, Container = "matroska,webm", DurationSeconds = 1300.5, Title = "Títle “x”", Chapters = 3,
            Tracks = [new() { Id = 0, TypeIndex = 0, Type = TrackType.Video, Codec = "hevc", Width = 1920, Height = 1080, ColorTransfer = "smpte2084", TagKeys = [.. "BPS DURATION".Split(' ')] },
                      new() { Id = 1, TypeIndex = 0, Type = TrackType.Audio, Codec = "aac", Channels = 6, Language = "eng", Default = true, TagKeys = [.. "BPS DURATION".Split(' ')] }],
            Warnings = ["odd"],
        };
        var written = Enumerable.Range(0, 50).ToDictionary(n => $"f{n}", Info);
        Directory.CreateDirectory(ProbeCache.Dir);
        File.WriteAllText(file, JsonSerializer.Serialize(new { Version = 2, Items = written.ToDictionary(w => w.Value.Path, w => new { Info = w.Value, Seen = DateTime.UtcNow }) })); // as 1.4 wrote it
        var cache = ProbeCache.For(id);
        Assert.Equal(50, cache.Count);
        var (a, b) = (cache.Peek(Info(1).Path, 1001, when)!, cache.Peek(Info(2).Path, 1002, when)!);
        Assert.Equal(JsonSerializer.Serialize(Info(1)), JsonSerializer.Serialize(a));
        Assert.Same(a.Tracks[0].TagKeys, b.Tracks[1].TagKeys);
        Assert.Same(a.Tracks[0].Codec, b.Tracks[0].Codec);

        var old = new FileInfo(file).Length;
        File.SetLastWriteTimeUtc(file, when);
        cache.Save();
        Assert.Equal(when, File.GetLastWriteTimeUtc(file)); // nothing changed, nothing written
        cache.Put(new ScannedFile(Info(99).Path, "99.mkv", 1099, when), Info(99));
        cache.Save();
        Assert.True(new FileInfo(file).Length < old);
        var again = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(file))!["Items"];
        Assert.Equal(51, again.EnumerateObject().Count());
        Assert.Equal(JsonSerializer.Serialize(Info(99)), JsonSerializer.Serialize(again.GetProperty(Info(99).Path).GetProperty("Info").Deserialize<MediaInfo>()));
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
