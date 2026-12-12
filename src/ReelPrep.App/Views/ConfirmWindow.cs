using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace ReelPrep.App.Views;

/// <summary>A small yes/no dialog. Returns true when the confirm button is pressed.</summary>
public sealed class ConfirmWindow : Window
{
    private ConfirmWindow(string title, string message, string ok)
    {
        Title = title;
        Width = 520;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var okButton = new Button { Content = ok, IsDefault = true, Classes = { "primary" } };
        okButton.Click += (_, _) => Close(true);
        var cancel = new Button { Content = "Cancel", IsCancel = true, Classes = { "tool" } };
        cancel.Click += (_, _) => Close(false);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        if (ok != "OK") buttons.Children.Add(cancel);
        buttons.Children.Add(okButton);

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new ScrollViewer
                {
                    MaxHeight = 360,
                    Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                },
                buttons,
            },
        };
    }

    public static Task<bool> Ask(Window owner, string title, string message, string ok) =>
        new ConfirmWindow(title, message, ok).ShowDialog<bool>(owner);
}

/// <summary>Asks for a short text, such as a name. Returns null when cancelled.</summary>
public sealed class PromptWindow : Window
{
    private PromptWindow(string title, string message, string text)
    {
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var box = new TextBox { Text = text };
        var okButton = new Button { Content = "OK", IsDefault = true, Classes = { "primary" } };
        okButton.Click += (_, _) => Close(box.Text?.Trim());
        var cancel = new Button { Content = "Cancel", IsCancel = true, Classes = { "tool" } };
        cancel.Click += (_, _) => Close(null);
        box.TextChanged += (_, _) => okButton.IsEnabled = !string.IsNullOrWhiteSpace(box.Text);

        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold });
        if (message.Length > 0) panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Classes = { "secondary" } });
        panel.Children.Add(box);
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, okButton } });
        Content = panel;
        Opened += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
    }

    public static Task<string?> Ask(Window owner, string title, string message, string text) =>
        new PromptWindow(title, message, text).ShowDialog<string?>(owner);
}

