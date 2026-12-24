using System.Runtime.InteropServices;
using System.Text;
using ReelPrep.Core.Run;

namespace ReelPrep.Core;

/// <summary>
/// Where ReelPrep keeps its own ".reelprep" folder (new files being made, kept originals, the swap journal) while it works
/// on <paramref name="Root"/>. Normally inside that folder. With <see cref="AtShare"/> on and the folder on a network share,
/// it is at the top of the share, outside the library folders a media server watches: nothing changes in there until the
/// finished file is renamed into place. Always on the same drive or share as the videos, so moving a file is a rename.
/// </summary>
public sealed record Workspace(string Root, string Base)
{
    /// <summary>The setting "On network drives, keep working files at the top of the share".</summary>
    public static bool AtShare { get; set; }

    /// <summary>Local folders to treat as network shares (tests).</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> PretendShares = new(StringComparer.OrdinalIgnoreCase);

    public static Workspace For(string root) => new(root, AtShare && ShareRoot(root) is { } share ? share : root);

    public bool IsAtShare => !Paths.Cmp.Equals(Root, Base);

    public string MetaDir => Path.Join(Base, Paths.MetaDirName);

    /// <summary>The same file, named the way <see cref="Base"/> is: Z:\Movies\A.mkv becomes \\NAS\Media\Movies\A.mkv, so
    /// Windows sees one share and renames instead of copying.</summary>
    public string Resolve(string path) => IsAtShare ? Universal(path) : path;

    /// <summary>\\server\share of a network path (or a mapped drive); null for a local one.</summary>
    public static string? ShareRoot(string path)
    {
        foreach (var share in PretendShares.Keys)
            if (Paths.Cmp.Equals(path, share) || path.StartsWith(share + "\\", StringComparison.OrdinalIgnoreCase)) return share;
        var unc = Universal(path);
        if (!unc.StartsWith(@"\\", StringComparison.Ordinal) || unc.StartsWith(@"\\?\", StringComparison.Ordinal) || unc.StartsWith(@"\\.\", StringComparison.Ordinal)) return null;
        var parts = unc.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 2 ? null : $@"\\{parts[0]}\{parts[1]}";
    }

    private static string Universal(string path)
    {
        if (path.Length < 2 || path[1] != ':' || !Paths.IsNetwork(path)) return path;
        var name = new StringBuilder(1024);
        int length = name.Capacity;
        return WNetGetConnection(path[..2], name, ref length) == 0 ? name.ToString().TrimEnd('\\') + path[2..] : path;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);

    /// <summary>Both places ReelPrep's folder can be for <paramref name="root"/>: the setting may have been changed since.</summary>
    private static IEnumerable<string> Bases(string root)
    {
        yield return root;
        if (ShareRoot(root) is { } share && !Paths.Cmp.Equals(share, root)) yield return share;
    }

    /// <summary>Finishes or undoes swaps that were cut short, then removes unfinished new files. Says what it did.</summary>
    public static List<string> CleanUp(string root)
    {
        var said = new List<string>();
        foreach (var b in Bases(root))
        {
            said.AddRange(SafeReplace.Recover(b));
            if (WorkFiles.DeleteLeftovers(b) is > 0 and var n)
                said.Add($"Removed {n} unfinished file(s) left in {Paths.MetaDirName}\\{WorkFiles.DirName} by a run that stopped.");
        }
        return said;
    }

    /// <summary>Makes sure the folder can be written to. Returns what's wrong, or null.</summary>
    public static string? Problem(string root)
    {
        var w = For(root);
        var run = WorkFiles.NewRun(w.Base);
        try
        {
            WorkFiles.For(run, 0, "");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return w.IsAtShare
                ? $"ReelPrep can't make its working folder at the top of the share ({w.MetaDir}). Allow writing there on the NAS, or untick \"On network drives, keep working files at the top of the share\" in Tools → Settings. ({ex.Message})"
                : $"ReelPrep can't make its working folder in {w.MetaDir}. ({ex.Message})";
        }
        finally { WorkFiles.DeleteRun(run); }
    }
}
