using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ReelPrep.App.ViewModels;
using ReelPrep.Core;
using ReelPrep.Core.Run;

namespace ReelPrep.App.Views;

/// <summary>Settings: where the working folder goes on a network share, how long kept originals stay, dates, the probe cache, the recent folders list.</summary>
public sealed class OptionsWindow : Window
{
    public OptionsWindow(MainWindowViewModel vm)
    {
        Title = "Settings";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var days = new NumericUpDown { Minimum = 1, Maximum = 14, Increment = 1, Value = vm.Settings.KeepDays, FormatString = "0", Width = 120 };
        var atShare = new CheckBox { Content = Explained("On network drives, keep working files at the top of the share",
            "New files are made, and originals kept, in one .reelprep folder at the top of the share, outside your library folders. Best when Plex watches those folders: it only sees each finished file. Off: the .reelprep folder is made in the folder you're working on."),
            IsChecked = vm.Settings.WorkAtShare, IsEnabled = !vm.AnyBusy };
        var newDates = new CheckBox { Content = Explained("Give changed files a new date",
            "Off: files keep their created and modified dates. On: they get the current date, so Plex and other apps can notice them as changed."),
            IsChecked = !vm.Run.KeepDates };
        var cache = new CheckBox { Content = new TextBlock { Text = "Remember what's inside files between analyses (on this PC: re-analyzing reads only new or changed files, and a folder's analysis comes back when you open it)", TextWrapping = TextWrapping.Wrap }, IsChecked = ProbeCache.Enabled };
        var forget = new Button { Content = $"Forget saved analyses ({vm.SavedAnalysesSize})…", Classes = { "tool" }, IsEnabled = !vm.IsBusy };
        forget.Click += async (_, _) =>
        {
            Close(false);
            await vm.ForgetAnalysesCommand.ExecuteAsync(null);
        };
        var clearRecent = new Button { Content = vm.HasRecentFolders ? $"Clear recent folders ({vm.RecentFolders.Count})" : "No recent folders", IsEnabled = vm.HasRecentFolders, Classes = { "tool" } };
        clearRecent.Click += (_, _) =>
        {
            vm.ClearRecentFoldersCommand.Execute(null);
            clearRecent.Content = "Recent folders cleared";
            clearRecent.IsEnabled = false;
        };

        var ok = new Button { Content = "Save", IsDefault = true, Classes = { "primary" } };
        ok.Click += (_, _) =>
        {
            vm.Settings.KeepDays = (int)Math.Clamp(days.Value ?? 14, 1, 14);
            vm.Settings.WorkAtShare = Workspace.AtShare = atShare.IsChecked == true;
            vm.Run.KeepDates = newDates.IsChecked != true;
            vm.Settings.Run = vm.Run.Clone();
            ProbeCache.Enabled = cache.IsChecked == true;
            Close(true);
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Classes = { "tool" } };
        cancel.Click += (_, _) => Close(false);

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "Settings", FontSize = 15, FontWeight = FontWeight.SemiBold },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8,
                    Children = { new TextBlock { Text = "Delete kept originals after", VerticalAlignment = VerticalAlignment.Center }, days,
                                 new TextBlock { Text = "days (14 at most)", VerticalAlignment = VerticalAlignment.Center } },
                },
                atShare,
                newDates,
                cache,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 10,
                    Children = { forget, new TextBlock { Text = $"Not used for {ProbeCache.ForgetAfterDays / 30} months, a file is forgotten by itself.", VerticalAlignment = VerticalAlignment.Center, Classes = { "muted" }, FontSize = 12 } },
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 10,
                    Children = { clearRecent, new TextBlock { Text = "The open folder stays open.", VerticalAlignment = VerticalAlignment.Center, Classes = { "muted" }, FontSize = 12 } },
                },
                new TextBlock { Text = "Whether to keep or delete originals, and the full read-through, are chosen per run on the main window.",
                                TextWrapping = TextWrapping.Wrap, Classes = { "muted" }, FontSize = 12 },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } },
            },
        };
    }

    private static StackPanel Explained(string label, string detail) => new()
    {
        Spacing = 2,
        Children = { new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, Classes = { "muted" }, FontSize = 12 } },
    };

    public static Task<bool> Edit(Window owner, MainWindowViewModel vm) => new OptionsWindow(vm).ShowDialog<bool>(owner);
}
