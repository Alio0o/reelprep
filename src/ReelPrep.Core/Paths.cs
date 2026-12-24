using System.Runtime.InteropServices;

namespace ReelPrep.Core;

public static class Paths
{
    public static readonly StringComparer Cmp = StringComparer.OrdinalIgnoreCase;

    /// <summary>The hidden folder ReelPrep keeps inside a scanned folder (kept originals, the swap journal).</summary>
    public const string MetaDirName = ".reelprep";

    /// <summary>Suffix of a file being written (up to 1.0 beside the video). No video extension, so Plex never picks it up.</summary>
    public const string PartialSuffix = ".reelprep-partial";

    /// <summary>Suffix of an original moved aside for a moment, up to 1.0 beside the video.</summary>
    public const string OldSuffix = ".reelprep-old";

    /// <summary>Per-user app data (settings, reports, layout): %LOCALAPPDATA%\ReelPrep, or REELPREP_DATA when set.</summary>
    public static string DataDir =>
        Environment.GetEnvironmentVariable("REELPREP_DATA") is { Length: > 0 } dir
            ? dir
            : Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ReelPrep");

    public static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'))));

    public static bool IsNetwork(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        try
        {
            var root = Path.GetPathRoot(path);
            return root != null && new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch (Exception) { return false; }
    }

    public static string Relative(string root, string full)
    {
        var rel = Path.GetRelativePath(root, full);
        return rel.StartsWith("..", StringComparison.Ordinal) ? full : rel;
    }

    /// <summary>The hidden meta folder, created on demand. Inside a library folder it gets a .plexignore so Plex skips it;
    /// at the top of a share (see <see cref="Workspace"/>) it's outside the libraries and needs none.</summary>
    public static string EnsureMetaDir(string root)
    {
        var dir = Path.Join(root, MetaDirName);
        var info = Directory.CreateDirectory(dir);
        try
        {
            if (!info.Attributes.HasFlag(FileAttributes.Hidden)) info.Attributes |= FileAttributes.Hidden;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* some NAS shares refuse attributes */ }
        if (Workspace.AtShare && Cmp.Equals(Workspace.ShareRoot(root), root)) return dir;
        var ignore = Path.Join(dir, ".plexignore");
        const string IgnoreText = "# Files ReelPrep keeps for a while: not part of the library.\n*\n*/*\n*/*/*\n";
        try
        {
            if (!File.Exists(ignore) || !File.ReadAllText(ignore).Contains("*/*/*", StringComparison.Ordinal)) File.WriteAllText(ignore, IgnoreText);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return dir;
    }

    /// <summary>Free bytes on the volume holding <paramref name="path"/> (works for UNC shares). Null when unknown.</summary>
    public static long? FreeBytes(string path)
    {
        var probe = path;
        while (!string.IsNullOrEmpty(probe) && !Directory.Exists(probe))
            probe = Path.GetDirectoryName(probe);
        if (string.IsNullOrEmpty(probe)) return null;
        return GetDiskFreeSpaceEx(probe.EndsWith('\\') ? probe : probe + "\\", out var free, out _, out _) ? (long)free : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong freeToCaller, out ulong total, out ulong totalFree);

    /// <summary>
    /// Puts a file's dates back after a tool wrote to it. On a network share the plain way doesn't stick: Windows
    /// keeps the tool's file handle open on the server for a while after the tool exits, and when that handle finally
    /// closes the server stamps the time of the write over the date we set (seen on a Samba NAS). Opening the file
    /// exclusively makes Windows close that handle first; the dates are then set through our own handle, which has
    /// written nothing, so they stay. Returns false when the dates couldn't be set.
    /// </summary>
    public static bool SetTimes(string path, DateTime modifiedUtc, DateTime? createdUtc = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                if (createdUtc is { } c) File.SetCreationTimeUtc(handle, c);
                File.SetLastWriteTimeUtc(handle, modifiedUtc);
                return true;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(250); // still in use (a scanner, Plex reading it): try again for a few seconds
            }
            catch (UnauthorizedAccessException)
            {
                // No write access to the content (read-only file): set the dates the ordinary way.
                try
                {
                    if (createdUtc is { } c) File.SetCreationTimeUtc(path, c);
                    File.SetLastWriteTimeUtc(path, modifiedUtc);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
            }
            catch (IOException) { return false; }
        }
    }

    /// <summary>
    /// Shows or hides a file. Our working files are named ".name…", which a Samba share (most NAS boxes) marks
    /// hidden, and the mark stays after the rename into the library: without this the new file is hidden in Explorer.
    /// </summary>
    public static void SetHidden(string path, bool hidden)
    {
        var attrs = File.GetAttributes(path);
        if (attrs.HasFlag(FileAttributes.Hidden) == hidden) return;
        File.SetAttributes(path, hidden ? attrs | FileAttributes.Hidden : attrs & ~FileAttributes.Hidden);
    }

    /// <summary>Clears read-only so the file can be renamed or deleted. Returns whether it was set.</summary>
    public static bool ClearReadOnly(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if (!attrs.HasFlag(FileAttributes.ReadOnly)) return false;
            File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static void SetReadOnly(string path)
    {
        try { File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
