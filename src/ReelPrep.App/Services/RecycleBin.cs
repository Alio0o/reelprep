using System.Runtime.InteropServices;

namespace ReelPrep.App.Services;

/// <summary>Deletes a file the way Explorer does: to the Recycle Bin where there is one.</summary>
internal static class RecycleBin
{
    /// <summary>Network shares and mapped drives have no Recycle Bin: deleting there is for good.</summary>
    public static bool Has(string path)
    {
        if (!OperatingSystem.IsWindows() || path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).DriveType == DriveType.Fixed; }
        catch (Exception ex) when (ex is ArgumentException or IOException) { return false; }
    }

    /// <summary>Null when it worked, else why not.</summary>
    public static string? Delete(string path)
    {
        if (!Has(path))
        {
            try { File.Delete(path); return null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ex.Message; }
        }
        // FOF_ALLOWUNDO | NOCONFIRMATION | SILENT | NOERRORUI | WANTNUKEWARNING: it was confirmed in ReelPrep already, but
        // Windows still asks when a file is too big for the bin and would be deleted for good.
        var op = new Operation { Func = 3, From = path + "\0\0", Flags = 0x0040 | 0x0010 | 0x0004 | 0x0400 | 0x4000 };
        int code = SHFileOperation(ref op);
        return code == 0 && !op.Aborted ? null : op.Aborted ? "Windows didn't delete it." : $"Windows couldn't delete it (code {code}). It may be open in another program.";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Operation
    {
        public nint Window;
        public uint Func;
        [MarshalAs(UnmanagedType.LPWStr)] public string From;
        [MarshalAs(UnmanagedType.LPWStr)] public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Aborted;
        public nint Names;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Title;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref Operation op);
}
