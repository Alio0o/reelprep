using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ReelPrep.App.ViewModels;
using ReelPrep.Core.Run;

namespace ReelPrep.App.Views;

/// <summary>Program options: how long kept originals stay, dates, the probe cache, the recent folders list.</summary>
public sealed class OptionsWindow : Window
{
    private OptionsWindow(MainWindowViewModel vm)
    {
        Title = "Options";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var days = new NumericUpDown { Minimum = 1, Maximum = 14, Increment = 1, Value = vm.Settings.KeepDays, FormatString = "0", Width = 120 };
        var keepDates = new CheckBox { Content = "Keep each file's modified date (so Plex doesn't see it as new)", IsChecked = vm.Run.KeepDates };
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
            vm.Run.KeepDates = keepDates.IsChecked == true;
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
                new TextBlock { Text = "Options", FontSize = 15, FontWeight = FontWeight.SemiBold },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8,
                    Children = { new TextBlock { Text = "Delete kept originals after", VerticalAlignment = VerticalAlignment.Center }, days,
                                 new TextBlock { Text = "days (14 at most)", VerticalAlignment = VerticalAlignment.Center } },
                },
                keepDates,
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

    public static Task<bool> Edit(Window owner, MainWindowViewModel vm) => new OptionsWindow(vm).ShowDialog<bool>(owner);
}
