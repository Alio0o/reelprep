using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ReelPrep.App.Services;

/// <summary>Lists the shared folders of an SMB server (\\nas → "Data", "home"…), like Explorer's network view.</summary>
public static class NetShares
{
    /// <summary>Disk shares of <paramref name="server"/> with their descriptions, without hidden admin shares
    /// (C$, IPC$). Throws on failure.</summary>
    public static List<(string Name, string Remark)> List(string server)
    {
        server = server.Trim().TrimStart('\\').Split('\\')[0];
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Listing network shares is only supported on Windows for now.");

        int resume = 0;
        int status = NetShareEnum(server, 1, out var buffer, -1, out int read, out _, ref resume);
        try
        {
            if (status != 0) throw new IOException($"Couldn't list the shares on {server}: {new Win32Exception(status).Message}");
            var shares = new List<(string Name, string Remark)>();
            int size = Marshal.SizeOf<ShareInfo1>();
            for (int i = 0; i < read; i++)
            {
                var info = Marshal.PtrToStructure<ShareInfo1>(buffer + i * size);
                bool disk = (info.Type & 0xFF) == 0; // STYPE_DISKTREE
                bool special = (info.Type & 0x80000000) != 0 || info.Name.EndsWith('$');
                if (disk && !special) shares.Add((info.Name, (info.Remark ?? "").Trim()));
            }
            shares.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            return shares;
        }
        finally
        {
            if (buffer != IntPtr.Zero) NetApiBufferFree(buffer);
        }
    }

    /// <summary>"\\server\share" of mapped network drives (Z: → \\nas\home).</summary>
    public static IEnumerable<string> MappedServers()
    {
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Network))
        {
            string? unc = null;
            try { unc = UncOf(d.Name.TrimEnd('\\')); } catch (Exception) { }
            if (unc != null && unc.StartsWith(@"\\", StringComparison.Ordinal))
                yield return unc.TrimStart('\\').Split('\\')[0];
        }
    }

    private static string? UncOf(string drive)
    {
        int length = 512;
        var sb = new System.Text.StringBuilder(length);
        return WNetGetConnection(drive, sb, ref length) == 0 ? sb.ToString() : null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShareInfo1
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string Remark;
    }

    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetShareEnum(string serverName, int level, out IntPtr buffer, int preferredMaxLength,
        out int entriesRead, out int totalEntries, ref int resumeHandle);

    [DllImport("Netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnection(string localName, System.Text.StringBuilder remoteName, ref int length);
}
