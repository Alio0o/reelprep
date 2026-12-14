using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ReelPrep.App.Services;

/// <summary>
/// Installs this copy of ReelPrep for the current user, without admin rights or a separate setup program: the exe goes
/// to %LOCALAPPDATA%\Programs\ReelPrep, with Start menu and desktop shortcuts and an entry in Settings → Apps
/// (Installed apps), whose Uninstall runs <c>ReelPrep.exe --uninstall</c>. Settings and reports live in
/// %LOCALAPPDATA%\ReelPrep and are never touched by either.
/// </summary>
public static class Installer
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ReelPrep";
    private const string ExeName = "ReelPrep.exe";
    private static readonly string[] Extras = ["README.md", "LICENSE"];

    public static string InstallDir =>
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ReelPrep");

    public static string InstalledExe => Path.Join(InstallDir, ExeName);

    private static string StartMenuShortcut =>
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "ReelPrep.lnk");

    private static string DesktopShortcut =>
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "ReelPrep.lnk");

    public static bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>This process is the installed copy.</summary>
    public static bool RunningInstalled =>
        Environment.ProcessPath is { } exe && string.Equals(Path.GetFullPath(exe), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase);

    public static string Version =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>Copies the running exe (and the README and licence next to it) into the install folder, makes the
    /// shortcuts and the Installed apps entry. Installing over an older install replaces it.</summary>
    public static void Install(bool desktopShortcut)
    {
        if (!IsSupported) throw new PlatformNotSupportedException("Installing is only for Windows.");
        var source = Environment.ProcessPath ?? throw new InvalidOperationException("Can't find the running ReelPrep.exe.");
        var sourceDir = Path.GetDirectoryName(source)!;
        Directory.CreateDirectory(InstallDir);
        if (!RunningInstalled)
        {
            // A running exe that is renamed away (to .old) keeps running but can no longer read the rest of itself: its next
            // Analyze or Run fails with an empty error. So the installed copy must be closed first.
            if (InstalledCopyRunning())
                throw new InvalidOperationException("ReelPrep is open from its installed folder. Close it, then install again.");
            CopyReplacing(source, InstalledExe);
            foreach (var extra in Extras)
                if (File.Exists(Path.Join(sourceDir, extra))) CopyReplacing(Path.Join(sourceDir, extra), Path.Join(InstallDir, extra));
        }

        CreateShortcut(StartMenuShortcut, InstalledExe, "Tidy and convert the video files of a Plex library");
        if (desktopShortcut) CreateShortcut(DesktopShortcut, InstalledExe, "ReelPrep");

        long sizeKb = Directory.EnumerateFiles(InstallDir).Sum(f => new FileInfo(f).Length) / 1024;
        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", "ReelPrep");
        key.SetValue("DisplayVersion", Version);
        key.SetValue("Publisher", "ReelPrep");
        key.SetValue("DisplayIcon", InstalledExe + ",0");
        key.SetValue("InstallLocation", InstallDir);
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
        key.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
        key.SetValue("QuietUninstallString", $"\"{InstalledExe}\" --uninstall --quiet");
        key.SetValue("EstimatedSize", (int)Math.Min(sizeKb, int.MaxValue), RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    /// <summary>Another process (not this one) running the installed ReelPrep.exe.</summary>
    public static bool InstalledCopyRunning()
    {
        int me = Environment.ProcessId;
        foreach (var p in Process.GetProcessesByName("ReelPrep"))
        {
            using (p)
            {
                if (p.Id == me) continue;
                try { if (string.Equals(p.MainModule?.FileName, InstalledExe, StringComparison.OrdinalIgnoreCase)) return true; }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
        }
        return false;
    }

    /// <summary>A copy of a running exe can't be overwritten, but it can be renamed out of the way.</summary>
    private static void CopyReplacing(string from, string to)
    {
        if (File.Exists(to))
        {
            var old = to + ".old";
            try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { File.Move(to, old, overwrite: true); } catch (IOException) { }
        }
        File.Copy(from, to, overwrite: true);
    }

    /// <summary>"ReelPrep.exe --uninstall [--quiet]", started from Settings → Apps. Returns the exit code.</summary>
    public static int RunUninstall(bool quiet)
    {
        if (!IsSupported) return 1;
        if (SingleInstance.IsRunning())
        {
            if (!quiet) MessageBox("ReelPrep is still running. Close it first, then uninstall again.", MbOk | MbIconWarning);
            return 2;
        }
        if (!quiet && MessageBox("Remove ReelPrep from this PC?\n\n" +
                                 "Your settings and run reports are kept (in case you install it again). Your videos, and any originals ReelPrep kept " +
                                 "in .reelprep folders, are not touched.", MbOkCancel | MbIconQuestion) != IdOk)
            return 3;

        foreach (var shortcut in new[] { StartMenuShortcut, DesktopShortcut })
            try { File.Delete(shortcut); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);

        // This exe is in the folder being removed: a hidden cmd deletes it once this process has exited.
        Process.Start(new ProcessStartInfo("cmd.exe",
            $"/d /c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{InstallDir}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetTempPath(),
        });
        if (!quiet) MessageBox("ReelPrep has been removed.", MbOk | MbIconInfo);
        return 0;
    }

    /// <summary>Set after installing from a portable copy: once this copy has quit (and let go of the one-window lock),
    /// the installed copy is opened.</summary>
    public static bool StartInstalledOnExit { get; set; }

    public static void StartInstalled() =>
        Process.Start(new ProcessStartInfo(InstalledExe) { UseShellExecute = true, WorkingDirectory = InstallDir });

    /// <summary>Left behind when an update replaced a running copy.</summary>
    public static void CleanUpOldCopies()
    {
        if (!RunningInstalled) return;
        foreach (var old in Directory.EnumerateFiles(InstallDir, "*.old"))
            try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ---------- Windows plumbing ----------

    private static void CreateShortcut(string path, string target, string description)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("Windows Script Host is not available.");
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            dynamic link = shell.CreateShortcut(path);
            link.TargetPath = target;
            link.WorkingDirectory = Path.GetDirectoryName(target);
            link.Description = description;
            link.IconLocation = target + ",0";
            link.Save();
            Marshal.FinalReleaseComObject(link);
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
        }
    }

    private const uint MbOk = 0x0, MbOkCancel = 0x1, MbIconWarning = 0x30, MbIconQuestion = 0x20, MbIconInfo = 0x40;
    private const int IdOk = 1;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int MessageBoxNative(IntPtr owner, string text, string caption, uint type);

    private static int MessageBox(string text, uint type) => MessageBoxNative(IntPtr.Zero, text, "ReelPrep", type | 0x10000 /* foreground */);
}
