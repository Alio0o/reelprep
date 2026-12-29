using ReelPrep.Core.Subtitles;

namespace ReelPrep.Core.Scan;

public sealed record ScannedFile(string Path, string Rel, long Size, DateTime ModifiedUtc);

public sealed record ScanProgress(int Folders, int Files, long Bytes, string CurrentFolder, bool Finished);

public sealed class ScanResult
{
    public List<ScannedFile> Files { get; } = [];
    /// <summary>Partial files left by a run that was stopped or crashed.</summary>
    public List<string> Partials { get; } = [];
    /// <summary>Folders the old PowerShell scripts made (skipped, but worth mentioning).</summary>
    public List<string> OldScriptFolders { get; } = [];
    public List<string> Errors { get; } = [];
    /// <summary>Subtitle files beside the videos (or in their Subs folders), by the video they belong to.</summary>
    public Dictionary<string, List<LooseFile>> Subtitles { get; set; } = [];
    /// <summary>Subtitle files that belong to no video here.</summary>
    public int UnmatchedSubtitles { get; set; }
}

/// <summary>Lists the video files under a folder (all levels), skipping ReelPrep's and the old scripts' working folders,
/// NAS system folders and Mac "._" files.</summary>
public static class Scanner
{
    public static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".mov", ".avi", ".ts", ".m2ts", ".mts", ".webm", ".mpg", ".mpeg", ".vob", ".flv", ".ogm",
        ".wmv", ".asf", ".divx", ".3gp", ".rm", ".rmvb", ".mk3d",
    };

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        Paths.MetaDirName, "@eaDir", "#recycle", "#snapshot", "$RECYCLE.BIN", "System Volume Information", ".Trash-1000", ".AppleDouble",
        "Plex Versions", ".grab",
    };

    private static readonly string[] OldScriptFolderNames = ["Processed_LightCleaned", "Processed_AudioConverted", "_Light_Clean_Report", "Plex_Audio_Reports"];

    public static bool IsOldScriptFolder(string name) =>
        OldScriptFolderNames.Any(n => name.Equals(n, StringComparison.OrdinalIgnoreCase) || name.StartsWith(n + "_", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The folder to work from for videos (and folders) picked one by one: the one they're in, or the nearest one that holds
    /// them all. Null when there is none, e.g. they're on different drives.
    /// </summary>
    public static string? CommonFolder(IReadOnlyList<string> paths)
    {
        var dir = paths.Count == 0 ? null : Path.GetDirectoryName(paths[0]);
        while (dir != null && !paths.All(p => p.StartsWith(dir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))) dir = Path.GetDirectoryName(dir);
        return dir;
    }

    /// <param name="only">Just these videos, and everything in these folders, instead of all of <paramref name="root"/>.</param>
    public static ScanResult Scan(string root, Action<ScanProgress>? progress = null, CancellationToken ct = default, IReadOnlyList<string>? only = null)
    {
        var result = new ScanResult();
        int folders = 0;
        long bytes = 0;
        var last = DateTime.MinValue;
        var stack = new Stack<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var subtitles = new Dictionary<string, ScannedFile>(StringComparer.OrdinalIgnoreCase);
        var neighbours = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // videos that aren't asked for, but may own a subtitle
        if (only is not { Count: > 0 }) stack.Push(root);
        else
        {
            foreach (var path in only)
            {
                ct.ThrowIfCancellationRequested();
                if (Directory.Exists(path)) { stack.Push(path); continue; }
                try
                {
                    var f = new FileInfo(path);
                    if (!f.Exists) { result.Errors.Add($"{path}: it isn't there any more."); continue; }
                    if (!VideoExtensions.Contains(f.Extension) || !seen.Add(f.FullName)) continue;
                    result.Files.Add(new ScannedFile(f.FullName, Path.GetRelativePath(root, f.FullName), f.Length, f.LastWriteTimeUtc));
                    bytes += f.Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { result.Errors.Add($"{path}: {ex.Message}"); }
            }
            var dirs = result.Files.Select(f => Path.GetDirectoryName(f.Path)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            folders = dirs.Count;
            foreach (var dir in dirs)
            {
                var near = LooseFinder.Near(dir);
                foreach (var s in near) subtitles[s.Path] = s;
                if (near.Count == 0) continue;
                try { neighbours.UnionWith(Directory.EnumerateFiles(dir).Where(f => VideoExtensions.Contains(Path.GetExtension(f)))); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System, RecurseSubdirectories = false };
        // Hidden folders are skipped (thumbnails, sync tools, our own .reelprep); hidden files are still looked at,
        // because the unfinished files a crash can leave behind are hidden.
        var folderOptions = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.Hidden, RecurseSubdirectories = false };
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            folders++;
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir, "*", folderOptions).OrderByDescending(d => d, NaturalOrder.Cmp))
                {
                    var name = Path.GetFileName(sub);
                    if (SkippedFolders.Contains(name)) continue;
                    if (IsOldScriptFolder(name)) { result.OldScriptFolders.Add(sub); continue; }
                    stack.Push(sub);
                }
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", options).OrderBy(f => f.Name, NaturalOrder.Cmp))
                {
                    if (f.Name.EndsWith(Paths.PartialSuffix, StringComparison.OrdinalIgnoreCase)) { result.Partials.Add(f.FullName); continue; }
                    if (f.Name.StartsWith("._", StringComparison.Ordinal)) continue;
                    if (f.Name.EndsWith(Paths.OldSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                    if (LooseFinder.Extensions.Contains(f.Extension)) subtitles[f.FullName] = new ScannedFile(f.FullName, Path.GetRelativePath(root, f.FullName), f.Length, f.LastWriteTimeUtc);
                    if (!VideoExtensions.Contains(f.Extension)) continue;
                    // The old scripts' temporary files.
                    if (f.Name.StartsWith('.') && (f.Name.EndsWith(".tmp.mkv", StringComparison.OrdinalIgnoreCase) || f.Name.EndsWith(".audio-converting.mkv", StringComparison.OrdinalIgnoreCase))) continue;
                    if (!seen.Add(f.FullName)) continue;
                    result.Files.Add(new ScannedFile(f.FullName, Path.GetRelativePath(root, f.FullName), f.Length, f.LastWriteTimeUtc));
                    bytes += f.Length;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result.Errors.Add($"{dir}: {ex.Message}");
            }
            if (progress != null && (DateTime.UtcNow - last).TotalMilliseconds > 100)
            {
                last = DateTime.UtcNow;
                progress(new ScanProgress(folders, result.Files.Count, bytes, Path.GetRelativePath(root, dir) is "." ? "" : Path.GetRelativePath(root, dir), false));
            }
        }
        result.Files.Sort((a, b) => NaturalOrder.Cmp.Compare(a.Rel, b.Rel));
        if (subtitles.Count > 0)
        {
            neighbours.UnionWith(result.Files.Select(f => f.Path));
            (result.Subtitles, result.UnmatchedSubtitles) = LooseFinder.Match(neighbours, subtitles.Values);
        }
        progress?.Invoke(new ScanProgress(folders, result.Files.Count, bytes, "", true));
        return result;
    }
}
