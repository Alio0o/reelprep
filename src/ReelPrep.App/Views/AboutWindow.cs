using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using ReelPrep.App.Services;
using ReelPrep.Core;
using ReelPrep.Core.Tasks;

namespace ReelPrep.App.Views;

/// <summary>Help → About ReelPrep: what it is, which version is running, and where it lives.</summary>
public sealed class AboutWindow : Window
{
    public const string RepoUrl = "https://github.com/Alio0o/reelprep";

    /// <summary>"0.5.1" and the commit it was built from ("a1b2c3d"), when the build recorded one.</summary>
    public static (string Version, string? Commit) Build()
    {
        var full = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? Installer.Version;
        var parts = full.Split('+');
        return (parts[0], parts.Length > 1 && parts[1].Length >= 7 ? parts[1][..7] : null);
    }

    public AboutWindow()
    {
        var (version, commit) = Build();
        Title = "About ReelPrep";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var where = Installer.RunningInstalled ? "Installed for this user" : "Running from " + Path.GetDirectoryName(Environment.ProcessPath ?? "");
        var versionLine = $"Version {version}" + (commit != null ? $" (build {commit})" : "");

        Image? logo = null;
        try
        {
            using var s = AssetLoader.Open(new Uri("avares://ReelPrep/Assets/reelprep.ico"));
            logo = new Image { Source = new Bitmap(s), Width = 48, Height = 48, VerticalAlignment = VerticalAlignment.Top };
        }
        catch (Exception ex) when (ex is IOException or FileNotFoundException or ArgumentException or InvalidOperationException) { }

        var copy = new Button { Content = "Copy version", Classes = { "tool" } };
        copy.Click += async (_, _) =>
        {
            if (Clipboard is { } cb) await cb.SetTextAsync($"ReelPrep {version}" + (commit != null ? $"+{commit}" : ""));
            copy.Content = "Copied";
        };
        var close = new Button { Content = "Close", IsDefault = true, IsCancel = true, Classes = { "primary" } };
        close.Click += (_, _) => Close();

        var tasks = new StackPanel { Spacing = 4 };
        foreach (var (name, what) in new[]
        {
            ("Video", "converts video Plex can't play, such as XviD and MPEG-2, at about the same bitrate."),
            ("Audio", "converts audio Plex has to transcode, such as Opus and DTS, to AAC or AC3."),
            ("Subtitles", "keeps picture subtitles from turning on by themselves, or removes them."),
            ("Cleaner", "keeps the languages you want and tidies track names, titles and tags."),
            ("Compress", "shrinks Blu-rays, 4K and other big files, and measures how much quality is lost."),
            ("Compare", "ranks different versions of the same film by picture quality, and finds the best value."),
        })
            tasks.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, FontSize = 12,
                Inlines = { new Avalonia.Controls.Documents.Run(name + ": ") { FontWeight = FontWeight.SemiBold }, new Avalonia.Controls.Documents.Run(what) },
            });

        var header = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = "ReelPrep", FontSize = 20, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = versionLine, FontSize = 13 },
                new TextBlock { Text = "Video library tidy-up for Plex", Classes = { "muted" }, FontSize = 12 },
            },
        };

        Content = new StackPanel
        {
            Margin = new Thickness(22),
            Spacing = 12,
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Children = { logo ?? (Control)new Border(), header } },
                new TextBlock
                {
                    Text = "Gets a video library ready for Plex: every file plays directly, without the server transcoding it, with only the audio and subtitles you want and tidy titles, tags and track names. Nothing is changed until you press Run, and every new file is checked before it replaces the original.",
                    TextWrapping = TextWrapping.Wrap,
                },
                tasks,
                new TextBlock { Text = "Uses FFmpeg and MKVToolNix, installed separately (Tools → External tools).", TextWrapping = TextWrapping.Wrap, Classes = { "muted" }, FontSize = 12 },
                new StackPanel
                {
                    Spacing = 3,
                    Children =
                    {
                        Link("Project page and source code", RepoUrl),
                        Link("Releases: check for a newer version", RepoUrl + "/releases/latest"),
                        Link("Open the settings and reports folder", Paths.DataDir),
                    },
                },
                new TextBlock { Text = $"{where}. MIT licence.", TextWrapping = TextWrapping.Wrap, Classes = { "muted" }, FontSize = 12 },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { copy, close } },
            },
        };
    }

    private static Button Link(string text, string target)
    {
        var b = new Button
        {
            Content = new TextBlock { Text = text, Foreground = Brushes.SteelBlue, TextDecorations = TextDecorations.Underline },
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0), Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        ToolTip.SetTip(b, target);
        b.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        };
        return b;
    }

    public static Task Open(Window owner) => new AboutWindow().ShowDialog(owner);
}
