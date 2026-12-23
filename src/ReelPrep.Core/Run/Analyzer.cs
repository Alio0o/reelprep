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

/// <summary>Scan → probe → plan for a task, or a chain of tasks. Reads only; the one exception is finishing an interrupted replacement
/// (and removing its leftovers) from an earlier run, which comes first.</summary>
public static class Analyzer
{
    public static Task<AnalyzeResult> AnalyzeAsync(string root, IMediaTask task, object options, ToolSet tools,
        Action<AnalyzeProgress>? progress = null, Action<FilePlan>? planned = null, CancellationToken ct = default) =>
        AnalyzeAsync(root, new TaskChain(task, options), tools, progress, planned, ct);

    public static async Task<AnalyzeResult> AnalyzeAsync(string root, TaskChain chain, ToolSet tools,
        Action<AnalyzeProgress>? progress = null, Action<FilePlan>? planned = null, CancellationToken ct = default, IReadOnlyList<string>? only = null)
    {
        root = Paths.Normalize(root);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Can't open {root}.");
        foreach (var t in chain.AnalyzeTools)
            if (!tools.Has(t)) throw new ToolMissingException(t);

        var recovered = await Task.Run(() => SafeReplace.Recover(root), ct);
        if (await Task.Run(() => WorkFiles.DeleteLeftovers(root), ct) is > 0 and var w)
            recovered.Add($"Removed {w} unfinished file(s) left in .reelprep\\work by a run that stopped.");

        var scan = await Task.Run(() => Scanner.Scan(root, p => progress?.Invoke(new AnalyzeProgress("Looking for videos", p.Files, 0, p.CurrentFolder, p)), ct, only), ct);
        if (scan.Partials.Count > 0)
        {
            int n = SafeReplace.DeletePartials(scan.Partials);
            if (n > 0) recovered.Add($"Removed {n} unfinished file(s) left by a run that stopped.");
        }
        var result = new AnalyzeResult { Root = root, Scan = scan };
        result.Recovered.AddRange(recovered);

        var plans = new FilePlan?[scan.Files.Count];
        int done = 0;
        int parallel = Paths.IsNetwork(root) ? 3 : 4;
        await Parallel.ForEachAsync(Enumerable.Range(0, scan.Files.Count), new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct }, async (i, token) =>
        {
            var f = scan.Files[i];
            var plan = await chain.PlanFileAsync(f, tools, token);
            plans[i] = plan;
            planned?.Invoke(plan);
            int d = Interlocked.Increment(ref done);
            progress?.Invoke(new AnalyzeProgress("Reading tracks", d, scan.Files.Count, f.Rel, null));
        });
        foreach (var s in chain.Steps) ProbeCache.For(s.Task.Id).Save();
        result.Plans.AddRange(plans.Select(p => p!));
        return result;
    }

    /// <summary>
    /// Plans the files of an earlier analysis for another chain (a task ticked or unticked) without reading any file:
    /// each step's probe comes from the earlier plans or what ReelPrep saved on this PC. Null when some file was never
    /// read the way a new step needs, so it has to be analyzed after all.
    /// </summary>
    public static AnalyzeResult? Rechain(AnalyzeResult earlier, IEnumerable<FilePlan> plans, TaskChain from, TaskChain to)
    {
        var result = new AnalyzeResult { Root = earlier.Root, Scan = earlier.Scan };
        foreach (var p in plans)
        {
            var known = new Dictionary<string, MediaInfo>();
            if (p.IsChain)
            {
                for (int i = 0; i < p.StageSources.Count && i < from.Steps.Count; i++)
                    if (p.StageSources[i] is { } s) known[from.Steps[i].Task.Id] = s;
            }
            else if (p.Info != null) known[from.First.Id] = p.Info;
            var modified = known.Values.Select(i => i.ModifiedUtc).FirstOrDefault();

            if (known.Count == 0)
            {
                // Never read (skipped or unreadable): still so when no new step reads that kind of file.
                if (p.Action == FileAction.Failed) { result.Plans.Add(TaskHelpers.Failed(p.Path, to.Id, p.Why, p.Size)); continue; }
                if (to.Steps.Any(s => s.Task.Handles(Path.GetExtension(p.Path)))) return null;
                result.Plans.Add(TaskHelpers.NotHandled(p.Path, to.Id, $"{Path.GetExtension(p.Path).TrimStart('.').ToUpperInvariant()} files aren't handled by the {TaskChain.InProse(to.First.Name)}", p.Size));
                continue;
            }
            var sources = new MediaInfo?[to.Steps.Count];
            for (int i = 0; i < to.Steps.Count; i++)
            {
                var id = to.Steps[i].Task.Id;
                sources[i] = known.GetValueOrDefault(id) ?? ProbeCache.For(id).Peek(p.Path, p.Size, modified);
                if (sources[i] == null) return null;
            }
            if (to.IsSingle)
            {
                var task = to.First;
                result.Plans.Add(task.Handles(Path.GetExtension(p.Path))
                    ? task.Plan(sources[0]!, to.Steps[0].Options)
                    : TaskHelpers.NotHandled(p.Path, task.Id, $"{Path.GetExtension(p.Path).TrimStart('.').ToUpperInvariant()} files aren't handled by the {TaskChain.InProse(task.Name)}", p.Size));
            }
            else result.Plans.Add(to.Plan(p.Path, p.Size, sources, null));
        }
        return result;
    }
}

/// <summary>
/// A chain's in-between files: &lt;root&gt;\.reelprep\work\&lt;id&gt;-&lt;step&gt;\&lt;name&gt;. They keep the video's own name (a task may
/// read it, e.g. the title) and live on the same drive, so the finished file moves into place with a rename.
/// </summary>
public static class WorkFiles
{
    public const string DirName = "work";

    public static string Dir(string root) => Path.Join(root, Paths.MetaDirName, DirName);

    public static string NewRun(string root)
    {
        Paths.EnsureMetaDir(root);
        return Path.Join(Dir(root), Guid.NewGuid().ToString("N")[..8]);
    }

    public static string For(string run, int step, string name)
    {
        var dir = $"{run}-{step + 1}";
        Directory.CreateDirectory(dir);
        return Path.Join(dir, name);
    }

    public static void DeleteRun(string run)
    {
        var parent = Path.GetDirectoryName(run)!;
        if (!Directory.Exists(parent)) return;
        foreach (var d in Directory.EnumerateDirectories(parent, Path.GetFileName(run) + "-*"))
            try { DeleteTree(d); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Anything left by a run that was cut short (the original was never touched). Returns how many files.</summary>
    public static int DeleteLeftovers(string root)
    {
        var dir = Dir(root);
        if (!Directory.Exists(dir)) return 0;
        int n = 0;
        foreach (var d in Directory.EnumerateDirectories(dir))
        {
            try
            {
                n += Directory.EnumerateFiles(d, "*", new EnumerationOptions { AttributesToSkip = 0, RecurseSubdirectories = true }).Count();
                DeleteTree(d);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return n;
    }

    private static void DeleteTree(string d)
    {
        foreach (var f in Directory.EnumerateFiles(d, "*", new EnumerationOptions { AttributesToSkip = 0, RecurseSubdirectories = true }))
        {
            Paths.ClearReadOnly(f);
            File.Delete(f);
        }
        Directory.Delete(d, recursive: true);
    }
}

/// <summary>
/// Remembers what a probe found per file (keyed by path, size and modified time), so analyzing a big NAS library again
/// only reads the files that are new or changed. Kept on this PC (%LOCALAPPDATA%\ReelPrep\cache), never next to the
/// videos. Files not seen in an analysis for <see cref="ForgetAfterDays"/> days are dropped.
/// </summary>
public sealed class ProbeCache
{
    public const int ForgetAfterDays = 183;

    private static readonly ConcurrentDictionary<string, ProbeCache> Caches = new();
    private readonly ConcurrentDictionary<string, Entry> _items;
    private readonly string _file;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private sealed class Entry
    {
        public required MediaInfo Info { get; set; }
        /// <summary>When an analysis last looked at the file (UTC).</summary>
        public DateTime Seen { get; set; }
    }

    private sealed class Stored
    {
        public int Version { get; set; } = 2;
        public Dictionary<string, Entry> Items { get; set; } = [];
    }

    /// <summary>Off in tests that edit files within the same second.</summary>
    public static bool Enabled { get; set; } = true;

    public static string Dir => Path.Join(Paths.DataDir, "cache");

    private ProbeCache(string file)
    {
        _file = file;
        _items = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(file)) return;
            var text = File.ReadAllText(file);
            if (text.Contains("\"Version\":2", StringComparison.Ordinal) && JsonSerializer.Deserialize<Stored>(text, Json) is { } stored)
                foreach (var kv in stored.Items) _items[kv.Key] = kv.Value;
            else if (JsonSerializer.Deserialize<Dictionary<string, MediaInfo>>(text, Json) is { } old) // before "last seen" dates
                foreach (var kv in old) _items[kv.Key] = new Entry { Info = kv.Value, Seen = DateTime.UtcNow };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException) { }
    }

    public static ProbeCache For(string taskId) =>
        Caches.GetOrAdd(taskId, id => new ProbeCache(Path.Join(Dir, id + ".json")));

    public int Count => _items.Count;

    public MediaInfo? Get(ScannedFile f)
    {
        if (!Enabled || !_items.TryGetValue(f.Path, out var e) || e.Info.Size != f.Size || e.Info.ModifiedUtc != f.ModifiedUtc) return null;
        e.Seen = DateTime.UtcNow;
        return e.Info;
    }

    public MediaInfo Put(ScannedFile f, MediaInfo m)
    {
        _items[f.Path] = new Entry { Info = m, Seen = DateTime.UtcNow };
        return m;
    }

    public void Forget(string path) => _items.TryRemove(path, out _);

    /// <summary>What was saved for the file, when it was the same size and age then (no file is looked at).</summary>
    public MediaInfo? Peek(string path, long size, DateTime modifiedUtc) =>
        Enabled && _items.TryGetValue(path, out var e) && e.Info.Size == size && (modifiedUtc == default || e.Info.ModifiedUtc == modifiedUtc) ? e.Info : null;

    /// <summary>Removes what wasn't seen for <see cref="ForgetAfterDays"/> days (or before <paramref name="now"/> minus that), then writes the file.</summary>
    public void Save(DateTime? now = null)
    {
        var cutoff = (now ?? DateTime.UtcNow).AddDays(-ForgetAfterDays);
        foreach (var kv in _items)
            if (kv.Value.Seen < cutoff) _items.TryRemove(kv.Key, out _);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file, JsonSerializer.Serialize(new Stored { Items = new(_items, StringComparer.OrdinalIgnoreCase) }, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Forgets everything for every task (the next analysis reads every file again).</summary>
    public static void ForgetAll()
    {
        foreach (var c in Caches.Values) c._items.Clear();
        try
        {
            if (Directory.Exists(Dir))
                foreach (var f in Directory.EnumerateFiles(Dir, "*.json")) File.Delete(f);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Bytes the saved analyses take on this PC.</summary>
    public static long SizeOnDisk()
    {
        try { return Directory.Exists(Dir) ? Directory.EnumerateFiles(Dir, "*.json").Sum(f => new FileInfo(f).Length) : 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }
}
