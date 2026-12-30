using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ReelPrep.Core.Compress;

namespace ReelPrep.Core.Library;

/// <summary>A video in a saved check. What is inside it comes from the saved analyses (ProbeCache).</summary>
public sealed class LibraryFile
{
    public required string Path { get; set; }
    public long Size { get; set; }
    public DateTime ModifiedUtc { get; set; }
    /// <summary>Quality tests done, by preset.</summary>
    public Dictionary<CompressPreset, Trial>? Trials { get; set; }
    /// <summary>The picture as counted from the whole file, when it was tested. Goes before anything the file says about itself.</summary>
    public Measured? Real { get; set; }
    /// <summary>Sent to Compress or Plex Direct Play from here.</summary>
    public bool ToCompress { get; set; }
    /// <summary>Loose subtitles that Plex Direct Play would put in, move or remove, and those to check by hand.</summary>
    public int Loose { get; set; }
    public int LooseToCheck { get; set; }
    public bool ToDirect { get; set; }
    /// <summary>The file isn't the one that was checked any more (it was compressed, or moved).</summary>
    public bool Changed { get; set; }
    /// <summary>How Compress made this file ("Medium, Fast p4"); empty: it didn't; null: not looked at yet.</summary>
    public string? Made { get; set; }
}

/// <summary>The last check of a folder. Kept on this PC (%LOCALAPPDATA%\ReelPrep\library), never next to the videos.</summary>
public sealed class LibraryReport
{
    public required string Root { get; set; }
    public DateTime CheckedUtc { get; set; }
    public List<LibraryFile> Files { get; set; } = [];

    public static string Dir => Path.Join(Paths.DataDir, "library");

    private static string FileFor(string root) =>
        Path.Join(Dir, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.TrimEnd('\\').ToUpperInvariant())))[..16] + ".json");

    public static LibraryReport? Load(string root)
    {
        try { return File.Exists(FileFor(root)) ? JsonSerializer.Deserialize<LibraryReport>(File.ReadAllText(FileFor(root))) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return null; }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var file = FileFor(Root);
            File.WriteAllText(file + ".new", JsonSerializer.Serialize(this));
            File.Move(file + ".new", file, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* only a nicety: it can be checked again */ }
    }

    /// <summary>Takes over the tests and marks of an earlier check, for files that haven't changed since.</summary>
    public void TakeOver(LibraryReport earlier)
    {
        var old = earlier.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var f in Files)
            if (old.TryGetValue(f.Path, out var o) && o.Size == f.Size && o.ModifiedUtc == f.ModifiedUtc)
                (f.Trials, f.Real, f.ToCompress, f.ToDirect, f.Made) = (o.Trials, o.Real, o.ToCompress, o.ToDirect, o.Made);
    }
}
