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
        return bad;
    }

    /// <summary>Opens File and Recent folders with the mouse and picks a folder: opening File used to crash the app.</summary>
    private static int MenuCheck(Window window, MainWindowViewModel vm, string media)
    {
        var other = Path.Join(Path.GetDirectoryName(media)!, "other-folder");
        Directory.CreateDirectory(other);
        vm.UseFolder(other);
        vm.UseFolder(media);
        try
        {
            var file = window.GetVisualDescendants().OfType<MenuItem>().First(m => m.Header as string == "_File");
            Click(window, file);
            var recent = file.GetLogicalDescendants().OfType<MenuItem>().First(m => m.Header as string == "Recent folders");
            recent.IsSubMenuOpen = true;
            Render();
            var item = recent.GetLogicalDescendants().OfType<MenuItem>().First(m => m.Header as string == other);
            item.Command!.Execute(item.CommandParameter);
            Render();
            bool ok = vm.Folder == other && vm.Error == null;
            Console.WriteLine($"{(ok ? "OK " : "BAD")} File menu opened, Recent folders opened, picked {Path.GetFileName(other)} (folder now {Path.GetFileName(vm.Folder)}, error: {vm.Error ?? "none"})");
            file.IsSubMenuOpen = false;
            vm.UseFolder(media);
            Render();
            return ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("BAD File menu: " + ex.GetType().Name + ": " + ex.Message);
            return 1;
        }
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
}
