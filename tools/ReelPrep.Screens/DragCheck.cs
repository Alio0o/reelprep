using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using ReelPrep.App.ViewModels;
using ReelPrep.Core.Tasks;

namespace ReelPrep.Screens;

/// <summary>
/// REELPREP_DRAG_CHECK=1: drags each results column edge with the mouse, as a person would, and prints where every
/// edge is before and after. The dragged edge should move with the pointer, the edges left of it should stay.
/// </summary>
internal static class DragCheck
{
    public static int Run(Window window, MainWindowViewModel vm, string media, string outDir)
    {
        vm.ChooseTasks(typeof(LightCleanerTask));
        int bad = MenuCheck(window, vm, media);
        vm.UseFolder(media);
        Wait(vm.AnalyzeCommand.ExecuteAsync(null));
        Render();
        foreach (var (column, dx) in new[] { ("Size", 80.0), ("Size", -40.0), ("Name", 120.0), ("Tracks", -60.0), ("After", 30.0) })
        {
            var before = Edges(window);
            var thumb = Thumbs(window).First(t => (string)t.Tag! == column);
            var start = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;
            window.MouseDown(start, MouseButton.Left);
            for (int i = 1; i <= 8; i++) // a real drag arrives in small steps
            {
                window.MouseMove(start + new Vector(dx * i / 8, 0), RawInputModifiers.LeftMouseButton);
                Render();
            }
            window.MouseUp(start + new Vector(dx, 0), MouseButton.Left);
            Render();
            var after = Edges(window);
            var moved = before.Keys.Select(k => $"{k} {after[k] - before[k],6:+0;-0;0}").ToList();
            bool ok = before.Keys.All(k => Math.Abs(after[k] - before[k] - (Order(k) < Order(column) ? 0 : dx)) < 1.5);
            if (!ok) bad++;
            Console.WriteLine($"{(ok ? "OK " : "BAD")} drag {column,-6} {dx,4:+0;-0} px → edges moved: {string.Join(", ", moved)}");
        }
        window.CaptureRenderedFrame()?.Save(Path.Join(outDir, "drag-check.png"));
        bad += BringBackCheck(media);
        return bad;
    }

    /// <summary>
    /// Closing and reopening ReelPrep (a new view model on the same settings) brings back the folder's analysis without
    /// pressing Analyze; so do switching task and picking the folder again. A new video added meanwhile shows up.
    /// </summary>
    private static int BringBackCheck(string media)
    {
        int bad = 0;
        void Report(bool ok, string what) { if (!ok) bad++; Console.WriteLine($"{(ok ? "OK " : "BAD")} {what}"); }
        bool Until(Func<bool> done)
        {
            var end = DateTime.Now.AddSeconds(60);
            while (DateTime.Now < end) { Dispatcher.UIThread.RunJobs(); if (done()) return true; Thread.Sleep(20); }
            return false;
        }
        int before = 0;
        var added = Path.Join(media, "zz-added-later.mkv");
        try
        {
            var first = Directory.EnumerateFiles(media, "*.mkv").First();
            var vm = new MainWindowViewModel { ConfirmDialog = (_, _, _) => Task.FromResult(true) };
            Wait(vm.StartAsync());
            Report(Until(() => vm.Results != null && !vm.IsBusy), "Reopened: the analysis came back without pressing Analyze");
            before = vm.Results?.Files.Count() ?? 0;
            Report(vm.Activity.Any(l => l.Contains("Bringing back the analysis")), "  …and the activity log says it was brought back");

            File.Copy(first, added, overwrite: true);
            vm.ChooseTasks(typeof(AudioConverterTask));
            Report(Until(() => vm.Results is { } r && r.Chain.Id == vm.Chain.Id && !vm.IsBusy), "Switched to the audio converter: its analysis came back by itself");
            Report(vm.Results?.Files.Count() == before + 1, $"  …and the video added meanwhile shows up ({before} → {vm.Results?.Files.Count()})");

            var other = Path.Join(Path.GetDirectoryName(media)!, "other-folder");
            vm.UseFolder(other);
            Until(() => !vm.IsBusy);
            vm.UseFolder(media);
            Report(Until(() => vm.Results != null && !vm.IsBusy), "Picked the folder again: its analysis came back");

            Wait(vm.ForgetAnalysesCommand.ExecuteAsync(null));
            Until(() => !vm.IsBusy && vm.Results != null);
            Report(vm.Activity.Any(l => l.Contains("Forgot all saved analyses")) && vm.Results != null, "Forget saved analyses: forgotten, then analyzed afresh");
        }
        catch (Exception ex) { Report(false, "Bring back: " + ex); }
        finally { try { File.Delete(added); } catch (IOException) { } }
        return bad;
    }

    /// <summary>
    /// Opens File with the mouse (it used to crash), clears and removes recent folders, and drops a folder on the
    /// window as Explorer would: the folder opens, and the drop zone shows while dragging.
    /// </summary>
    private static int MenuCheck(Window window, MainWindowViewModel vm, string media)
    {
        int bad = 0;
        void Report(bool ok, string what) { if (!ok) bad++; Console.WriteLine($"{(ok ? "OK " : "BAD")} {what}"); }
        var other = Path.Join(Path.GetDirectoryName(media)!, "other-folder");
        Directory.CreateDirectory(other);
        try
        {
            vm.UseFolder(other);
            vm.UseFolder(media);
            var file = window.GetVisualDescendants().OfType<MenuItem>().First(m => m.Header as string == "_File");
            Click(window, file);
            var clear = file.GetLogicalDescendants().OfType<MenuItem>().FirstOrDefault(m => m.Header as string == "Clear recent folders");
            bool noRecentMenu = !file.GetLogicalDescendants().OfType<MenuItem>().Any(m => m.Header as string == "Recent folders");
            Report(clear is { IsEnabled: true } && noRecentMenu, $"File menu opens; it has Clear recent folders and no Recent folders list ({vm.RecentFolders.Count} recent)");
            file.IsSubMenuOpen = false;
            Render();

            vm.RemoveRecentFolderCommand.Execute(other);
            Report(!vm.RecentFolders.Contains(other) && vm.RecentFolders.Contains(media), "Remove from this list takes off just that folder");
            vm.ClearRecentFoldersCommand.Execute(null);
            Render();
            Report(vm.RecentFolders.Count == 0 && !vm.HasRecentFolders && vm.Folder == media, "Clear empties the list and keeps the open folder");

            // Drag a folder from "Explorer" over the window, then drop it.
            var data = new DataTransfer();
            var folderItem = Wait(window.StorageProvider.TryGetFolderFromPathAsync(new Uri(Path.GetFullPath(other)))) ?? throw new InvalidOperationException("no storage folder for " + other);
            data.Add(DataTransferItem.CreateFile(folderItem));
            var at = new Point(window.Bounds.Width / 2, window.Bounds.Height / 2);
            window.DragDrop(at, Avalonia.Input.Raw.RawDragEventType.DragEnter, data, DragDropEffects.Link | DragDropEffects.Copy, RawInputModifiers.None);
            Render();
            bool shown = vm.IsDropTarget;
            window.CaptureRenderedFrame()?.Save(Path.Join(Path.GetDirectoryName(media)!, "drop-zone.png"));
            window.DragDrop(at, Avalonia.Input.Raw.RawDragEventType.Drop, data, DragDropEffects.Link | DragDropEffects.Copy, RawInputModifiers.None);
            Render();
            Report(shown && !vm.IsDropTarget && vm.Folder == other && vm.RecentFolders.FirstOrDefault() == other,
                $"Dropping a folder opens it (drop zone shown: {shown}, folder now {Path.GetFileName(vm.Folder)})");
        }
        catch (Exception ex)
        {
            Report(false, "File menu / recent / drop: " + ex.GetType().Name + ": " + ex.Message);
        }
        return bad;
    }

    private static void Click(Window window, Control c)
    {
        var p = c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window)!.Value;
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);
        Render();
    }

    private static readonly string[] Columns = ["Name", "Size", "After", "Tracks"];
    private static int Order(string c) => Array.IndexOf(Columns, c);

    private static IEnumerable<Thumb> Thumbs(Window w) => w.GetVisualDescendants().OfType<Thumb>().Where(t => t.Tag is string s && Columns.Contains(s));

    /// <summary>The x of each column's right edge (its handle's centre) in the window.</summary>
    private static Dictionary<string, double> Edges(Window w) => Thumbs(w).ToDictionary(t => (string)t.Tag!,
        t => t.TranslatePoint(new Point(t.Bounds.Width / 2, 0), w)!.Value.X);

    private static void Render()
    {
        for (int i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private static void Wait(Task t)
    {
        while (!t.IsCompleted) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        t.GetAwaiter().GetResult();
    }

    private static T Wait<T>(Task<T> t)
    {
        while (!t.IsCompleted) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        return t.GetAwaiter().GetResult();
    }
}
