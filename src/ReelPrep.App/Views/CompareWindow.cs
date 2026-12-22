using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ReelPrep.Core.Compress;

namespace ReelPrep.App.Views;

/// <summary>The same moment, original on the left of the line and compressed on the right. The line follows the pointer.</summary>
public sealed class CompareWindow : Window
{
    private readonly Preview _preview;
    private readonly Image _left = new() { Stretch = Stretch.Uniform }, _right = new() { Stretch = Stretch.Uniform };
    private readonly Rectangle _line = new() { Width = 2, Fill = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center, MinWidth = 90, TextAlignment = TextAlignment.Center };
    private readonly Panel _stage;
    private double _split = 0.5;
    private int _index;

    private CompareWindow(string name, Preview preview)
    {
        _preview = preview;
        Title = "Compare: " + name;
        Width = 1280;
        Height = 820;
        MinWidth = 720;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _stage = new Panel { Background = Brushes.Black, ClipToBounds = true, Cursor = new Cursor(StandardCursorType.SizeWestEast) };
        _stage.Children.AddRange([_left, _right, _line, Label("Original", HorizontalAlignment.Left), Label("Compressed", HorizontalAlignment.Right)]);
        _stage.PointerMoved += (_, e) => { _split = Math.Clamp(e.GetPosition(_stage).X / Math.Max(1, _stage.Bounds.Width), 0, 1); Place(); };
        _stage.SizeChanged += (_, _) => Place();

        var t = preview.Trial;
        var bar = new Grid { ColumnDefinitions = new("*,Auto"), Margin = new Thickness(16, 10) };
        bar.Children.Add(new TextBlock
        {
            Text = $"This clip scores {t.Score:0.0}/100 (about {t.Lost:0.#}% lost) at {t.VideoKbps:N0} kb/s. Move the pointer over the picture to compare.",
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(12, 0, 0, 0) };
        buttons.Children.AddRange([Tool("Previous", () => Show(_index - 1)), _count, Tool("Next", () => Show(_index + 1)),
            Tool("Play original", () => Play(preview.OriginalClip)), Tool("Play compressed", () => Play(preview.CompressedClip))]);
        Grid.SetColumn(buttons, 1);
        bar.Children.Add(buttons);
        DockPanel.SetDock(bar, Dock.Bottom);
        Content = new DockPanel { Children = { bar, _stage } };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); else if (e.Key == Key.Left) Show(_index - 1); else if (e.Key == Key.Right) Show(_index + 1); };
        Closed += (_, _) => { (_left.Source as Bitmap)?.Dispose(); (_right.Source as Bitmap)?.Dispose(); };
        Show(0);
    }

    private static Border Label(string text, HorizontalAlignment side) => new()
    {
        Background = new SolidColorBrush(Color.Parse("#A0000000")), CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 3), Margin = new Thickness(12),
        HorizontalAlignment = side, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, Child = new TextBlock { Text = text, Foreground = Brushes.White },
    };

    private static Button Tool(string text, Action click)
    {
        var b = new Button { Content = text, Classes = { "tool" } };
        b.Click += (_, _) => click();
        return b;
    }

    private void Show(int index)
    {
        int n = _preview.Frames.Count;
        _index = (index % n + n) % n;
        var (a, b) = _preview.Frames[_index];
        var (oldLeft, oldRight) = (_left.Source as Bitmap, _right.Source as Bitmap);
        _left.Source = new Bitmap(a);
        _right.Source = new Bitmap(b);
        oldLeft?.Dispose();
        oldRight?.Dispose();
        _count.Text = $"Picture {_index + 1} of {n}";
    }

    private void Place()
    {
        double x = _split * _stage.Bounds.Width;
        _line.Margin = new Thickness(Math.Max(0, x - 1), 0, 0, 0);
        // The picture is centred in the stage, so the cut is measured from its own left edge.
        double inImage = x - _right.Bounds.X;
        _right.Clip = new RectangleGeometry(new Rect(inImage, 0, Math.Max(0, _right.Bounds.Width - inImage), _right.Bounds.Height));
    }

    private static void Play(string file)
    {
        try { Process.Start(new ProcessStartInfo(file) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    public static CompareWindow Open(Window owner, string name, Preview preview)
    {
        var w = new CompareWindow(name, preview);
        w.Show(owner);
        return w;
    }
}
