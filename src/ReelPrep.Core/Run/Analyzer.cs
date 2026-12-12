using System.Collections.Concurrent;
using System.Text.Json;
using ReelPrep.Core.Media;
using ReelPrep.Core.Scan;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Run;

public sealed record AnalyzeProgress(string Stage, int Done, int Total, string Current, ScanProgress? Scan);

public sealed class AnalyzeResult
{
    public required string Root { get; init; }
    public required ScanResult Scan { get; init; }
    public List<FilePlan> Plans { get; } = [];
    public List<string> Recovered { get; } = [];
}

/// <summary>Scan → probe → plan for one task. Reads only; the one exception is finishing an interrupted replacement
/// (and removing its leftovers) from an earlier run, which comes first.</summary>
public static class Analyzer
{
    public static async Task<AnalyzeResult> AnalyzeAsync(string root, IMediaTask task, object options, ToolSet tools,
        Action<AnalyzeProgress>? progress = null, Action<FilePlan>? planned = null, CancellationToken ct = default)
    {
        root = Paths.Normalize(root);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Can't open {root}.");
        foreach (var t in task.AnalyzeTools)
            if (!tools.Has(t)) throw new ToolMissingException(t);

        var recovered = await Task.Run(() => SafeReplace.Recover(root), ct);

        var scan = await Task.Run(() => Scanner.Scan(root, p => progress?.Invoke(new AnalyzeProgress("Looking for videos", p.Files, 0, p.CurrentFolder, p)), ct), ct);
        if (scan.Partials.Count > 0)
        {
            int n = SafeReplace.DeletePartials(scan.Partials);
            recovered.Add($"Removed {n} unfinished file(s) left by a run that stopped.");
        }
        var result = new AnalyzeResult { Root = root, Scan = scan };
        result.Recovered.AddRange(recovered);

        var cache = ProbeCache.For(task.Id);
        var plans = new FilePlan?[scan.Files.Count];
        int done = 0;
        int parallel = Paths.IsNetwork(root) ? 3 : 4;
        await Parallel.ForEachAsync(Enumerable.Range(0, scan.Files.Count), new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct }, async (i, token) =>
        {
            var f = scan.Files[i];
            FilePlan plan;
            if (!task.Handles(Path.GetExtension(f.Path)))
                plan = TaskHelpers.NotHandled(f.Path, task.Id, $"{Path.GetExtension(f.Path).TrimStart('.').ToUpperInvariant()} files aren't handled by the {task.Name.ToLowerInvariant()}", f.Size);
            else
            {
                try
                {
                    var info = cache.Get(f) ?? cache.Put(f, await task.ProbeAsync(tools, f.Path, token));
                    plan = task.Plan(info, options);
                }
                catch (ProbeException ex) { plan = TaskHelpers.Failed(f.Path, task.Id, "Couldn't read: " + ex.Message, f.Size); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception)
                {
                    plan = TaskHelpers.Failed(f.Path, task.Id, "Couldn't read: " + ex.Message, f.Size);
                }
            }
            plans[i] = plan;
            planned?.Invoke(plan);
            int d = Interlocked.Increment(ref done);
            progress?.Invoke(new AnalyzeProgress("Reading tracks", d, scan.Files.Count, f.Rel, null));
        });
        cache.Save();
        result.Plans.AddRange(plans.Select(p => p!));
        return result;
    }
}

/// <summary>Remembers what a probe found per file (keyed by path, size and modified time), so analyzing a big NAS
/// library again only reads the files that changed.</summary>
public sealed class ProbeCache
{
    private static readonly ConcurrentDictionary<string, ProbeCache> Caches = new();
    private readonly ConcurrentDictionary<string, MediaInfo> _items;
    private readonly string _file;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    /// <summary>Off in tests that edit files within the same second.</summary>
    public static bool Enabled { get; set; } = true;

    private ProbeCache(string file)
    {
        _file = file;
        _items = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<Dictionary<string, MediaInfo>>(File.ReadAllText(file), Json) is { } d)
                foreach (var kv in d) _items[kv.Key] = kv.Value;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException) { }
    }

    public static ProbeCache For(string taskId) =>
        Caches.GetOrAdd(taskId, id => new ProbeCache(Path.Join(Paths.DataDir, "cache", id + ".json")));

    public MediaInfo? Get(ScannedFile f) =>
        Enabled && _items.TryGetValue(f.Path, out var m) && m.Size == f.Size && m.ModifiedUtc == f.ModifiedUtc ? m : null;

    public MediaInfo Put(ScannedFile f, MediaInfo m)
    {
        _items[f.Path] = m;
        return m;
    }

    public void Forget(string path) => _items.TryRemove(path, out _);

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file, JsonSerializer.Serialize(_items, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
