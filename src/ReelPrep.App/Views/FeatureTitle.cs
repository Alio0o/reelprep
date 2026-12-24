using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Path = Avalonia.Controls.Shapes.Path;

namespace ReelPrep.App.Views;

/// <summary>The left end of every feature's toolbar: the ReelPrep logo (back to the start screen), then the feature's icon and name.</summary>
public sealed class FeatureTitle : StackPanel
{
    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<FeatureTitle, string?>(nameof(Title));
    public static readonly StyledProperty<Geometry?> IconProperty = AvaloniaProperty.Register<FeatureTitle, Geometry?>(nameof(Icon));
    public static readonly StyledProperty<ICommand?> HomeProperty = AvaloniaProperty.Register<FeatureTitle, ICommand?>(nameof(Home));

    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public Geometry? Icon { get => GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public ICommand? Home { get => GetValue(HomeProperty); set => SetValue(HomeProperty, value); }

    public FeatureTitle()
    {
        Orientation = Orientation.Horizontal;
        Spacing = 8;
        Margin = new Thickness(0, 0, 12, 0);
        VerticalAlignment = VerticalAlignment.Center;

        var logo = new Image { Source = new Bitmap(AssetLoader.Open(new Uri("avares://ReelPrep/Assets/logo-64.png"))), Width = 24, Height = 24 };
        RenderOptions.SetBitmapInterpolationMode(logo, BitmapInterpolationMode.HighQuality);
        var home = new Button
        {
            Classes = { "tool" }, Padding = new Thickness(8, 3), CommandParameter = "home",
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { logo, new TextBlock { Text = "ReelPrep", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center } },
            },
        };
        ToolTip.SetTip(home, "Home: back to the start screen");
        Avalonia.Automation.AutomationProperties.SetName(home, "Home");
        home.Bind(Button.CommandProperty, this.GetObservable(HomeProperty));

        var arrow = new Path { Classes = { "icon", "dim" }, Width = 7, Height = 11, VerticalAlignment = VerticalAlignment.Center };
        arrow.Bind(Path.DataProperty, new DynamicResourceExtension("IconChevronRight"));

        var icon = new Path { Classes = { "icon", "accent" }, Width = 18, Height = 18 };
        icon.Bind(Path.DataProperty, this.GetObservable(IconProperty));
        var tile = new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(8), Child = icon, VerticalAlignment = VerticalAlignment.Center };
        tile.Bind(Border.BackgroundProperty, new DynamicResourceExtension("RpAccentSoft"));

        var title = new TextBlock { FontWeight = FontWeight.Bold, FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
        title.Bind(TextBlock.TextProperty, this.GetObservable(TitleProperty));
        title.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("RpAccent"));

        Children.AddRange([home, arrow, tile, title]);
    }
}
