using Avalonia.Data.Converters;
using Avalonia.Media;

namespace ReelPrep.App.ViewModels;

internal static class Format
{
    public static string Size(long bytes) => bytes switch
    {
        < 0 => "−" + Size(-bytes),
        < 1024 => $"{bytes:N0} B",
        < 1024 * 1024 => $"{bytes / 1024.0:N0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):N1} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):N2} GB",
    };

    public static string Duration(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    public static string Plural(int n, string one, string? many = null) => n == 1 ? $"1 {one}" : $"{n:N0} {many ?? one + "s"}";
}

public static class Converters
{
    /// <summary>True when the bound string equals the converter parameter (for Classes.x bindings).</summary>
    public static readonly IValueConverter Is =
        new FuncValueConverter<string?, string?, bool>((value, parameter) => value == parameter);

    public static readonly IValueConverter Bold =
        new FuncValueConverter<bool, FontWeight>(b => b ? FontWeight.SemiBold : FontWeight.Normal);
}
