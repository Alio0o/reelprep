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

/// <summary>The same moment from two versions, one on each side of a line that follows the pointer.</summary>
public sealed class CompareWindow : Window
{
    private readonly IReadOnlyList<IReadOnlyList<string>> _pictures;
    private readonly Func<int, string> _caption;
    private readonly TextBlock _text = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private int _a, _b = 1;
    private readonly Image _left = new() { Stretch = Stretch.Uniform }, _right = new() { Stretch = Stretch.Uniform };
    private readonly Rectangle _line = new() { Width = 2, Fill = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center, MinWidth = 90, TextAlignment = TextAlignment.Center };
    private readonly Panel _stage;
    private double _split = 0.5;
    private int _index;

    /// <param name="names">The versions; with more than two, each side gets a list to pick from.</param>
    /// <param name="pictures">[moment][version]</param>
    private CompareWindow(string title, IReadOnlyList<string> names, IReadOnlyList<IReadOnlyList<string>> pictures, Func<int, string> caption, params (string Text, Action Click)[] extra)
    {
        _pictures = pictures;
        _caption = caption;
        Title = title;
        Width = 1280;
        Height = 820;
        MinWidth = 720;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _stage = new Panel { Background = Brushes.Black, ClipToBounds = true, Cursor = new Cursor(StandardCursorType.SizeWestEast) };
        _stage.Children.AddRange([_left, _right, _line, Side(names, 0, HorizontalAlignment.Left), Side(names, 1, HorizontalAlignment.Right)]);
        _stage.PointerMoved += (_, e) => { _split = Math.Clamp(e.GetPosition(_stage).X / Math.Max(1, _stage.Bounds.Width), 0, 1); Place(); };
        _stage.SizeChanged += (_, _) => Place();

        var bar = new Grid { ColumnDefinitions = new("*,Auto"), Margin = new Thickness(16, 10) };
        bar.Children.Add(_text);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(12, 0, 0, 0) };
        buttons.Children.AddRange([Tool("Previous", () => Show(_index - 1)), _count, Tool("Next", () => Show(_index + 1)), .. extra.Select(e => Tool(e.Text, e.Click))]);
        Grid.SetColumn(buttons, 1);
        bar.Children.Add(buttons);
        DockPanel.SetDock(bar, Dock.Bottom);
        Content = new DockPanel { Children = { bar, _stage } };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); else if (e.Key == Key.Left) Show(_index - 1); else if (e.Key == Key.Right) Show(_index + 1); };
        Closed += (_, _) => { (_left.Source as Bitmap)?.Dispose(); (_right.Source as Bitmap)?.Dispose(); };
        Show(0);
    }

    private Control Side(IReadOnlyList<string> names, int side, HorizontalAlignment where)
    {
        if (names.Count == 2) return Label(names[side], where);
        var pick = new ComboBox { ItemsSource = names, SelectedIndex = side, HorizontalAlignment = where, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12), MaxWidth = 440, Cursor = Cursor.Default };
        pick.SelectionChanged += (_, _) =>
        {
            if (pick.SelectedIndex < 0) return;
            if (side == 0) _a = pick.SelectedIndex; else _b = pick.SelectedIndex;
            Show(_index);
        };
        return pick;
    }

    private static Border Label(string text, HorizontalAlignment side) => new()
    {
        Background = new SolidColorBrush(Color.Parse("#A0000000")), CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 3), Margin = new Thickness(12),
        HorizontalAlignment = side, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, MaxWidth = 440, Child = new TextBlock { Text = text, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis },
    };

    private static Button Tool(string text, Action click)
    {
        var b = new Button { Content = text, Classes = { "tool" } };
        b.Click += (_, _) => click();
        return b;
    }

    private void Show(int index)
    {
        int n = _pictures.Count;
        _index = (index % n + n) % n;
        var (a, b) = (_pictures[_index][_a], _pictures[_index][_b]);
        _text.Text = _caption(_index) + " Move the pointer over the picture to compare.";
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
        var t = preview.Trial;
        var w = new CompareWindow("Compare: " + name, ["Original", "Compressed"], [.. preview.Frames.Select(f => (IReadOnlyList<string>)[f.Original, f.Compressed])],
            _ => $"This clip scores {t.Score:0.0}/100 (about {t.Lost:0.#}% lost) at {t.VideoKbps:N0} kb/s.",
            ("Play original", () => Play(preview.OriginalClip)), ("Play compressed", () => Play(preview.CompressedClip)));
        w.Show(owner);
        return w;
    }

    public static CompareWindow Open(Window owner, ViewModels.SideBySide s)
    {
        var w = new CompareWindow("Compare versions", s.Names, s.Pictures, i => s.Captions[i] + ".");
        w.Show(owner);
        return w;
    }
}
