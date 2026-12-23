using System.Windows.Media;
using DeskCal.Core;

namespace DeskCal.App;

/// <summary>Turns the "#RRGGBB" strings kept in the database and settings into WPF colors and brushes.</summary>
internal static class UiColors
{
    /// <summary>The color, or null when the text is empty or not a color.</summary>
    public static Color? TryParse(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        try { return (Color)ColorConverter.ConvertFromString(hex); } catch { return null; }
    }

    public static Color Parse(string? hex, Color fallback) => TryParse(hex) ?? fallback;

    public static SolidColorBrush? TryBrush(string? hex) => TryParse(hex) is { } c ? new SolidColorBrush(c) : null;

    public static BoardPalette Palette(BoardSettings s) => BoardPalette.For(s, hex => TryParse(hex) is { } c ? ToRgb(c) : null);

    public static Rgb ToRgb(Color c) => new(c.R, c.G, c.B);

    public static SolidColorBrush Frozen(Rgb c, byte alpha = 0xFF) => Frozen(Color.FromArgb(alpha, c.R, c.G, c.B));

    /// <summary>A frozen (shareable, cheaper to draw) brush.</summary>
    public static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
