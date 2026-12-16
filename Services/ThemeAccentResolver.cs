using System;
using System.Globalization;
using Avalonia;
using Avalonia.Media;

namespace playroom.Services;

/// <summary>
/// Parses, normalizes, and resolves accent colors for the Default theme.
/// </summary>
public static class ThemeAccentResolver
{
    // dark ink used on bright accents so button labels stay readable
    private static readonly Color DarkForeground = Color.Parse("#121522");

    // curated accent swatches offered in Settings
    public static readonly string[] QuickSwatches =
    [
        "#0064FA",
        "#6646D7",
        "#00897B",
        "#E11D48",
        "#D97706",
        "#16A34A",
        "#DB2777",
        "#0284C7",
    ];

    // accepts #RRGGBB or RRGGBB with exactly 6 hex digits
    public static bool TryParseHexColor(string? input, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var span = input.AsSpan().Trim();
        if (span.StartsWith('#'))
        {
            span = span[1..];
        }

        if (span.Length != 6 ||
            !uint.TryParse(span, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb))
        {
            return false;
        }

        color = Color.FromRgb((byte)(rgb >> 16), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
        return true;
    }

    // returns uppercase #RRGGBB when valid, or fallback otherwise
    public static string NormalizeHex(string? input, string fallback = "#0064FA")
    {
        return TryParseHexColor(input, out var color)
            ? $"#{color.R:X2}{color.G:X2}{color.B:X2}"
            : fallback;
    }

    // reads the OS accent color when the current platform provides one
    public static Color? GetSystemAccentColor()
    {
        try
        {
            var color = Application.Current?.PlatformSettings?.GetColorValues().AccentColor1;
            return color is { A: > 0 } accent ? accent : null;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    // blends two colors linearly in sRGB space
    public static Color Mix(Color a, Color b, double ratio)
    {
        var t = Math.Clamp(ratio, 0d, 1d);
        return Color.FromArgb(
            (byte)Math.Round(a.A + (b.A - a.A) * t),
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    // picks dark ink or white based on WCAG relative luminance contrast
    public static Color ContrastingForeground(Color background)
    {
        var bgLuminance = RelativeLuminance(background);
        var darkLuminance = RelativeLuminance(DarkForeground);
        var whiteContrast = (1.0 + 0.05) / (bgLuminance + 0.05);
        var darkContrast = (bgLuminance + 0.05) / (darkLuminance + 0.05);
        return darkContrast > whiteContrast ? DarkForeground : Colors.White;
    }

    private static double RelativeLuminance(Color color)
    {
        static double Linearize(byte channel)
        {
            var s = channel / 255d;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(color.R)
             + 0.7152 * Linearize(color.G)
             + 0.0722 * Linearize(color.B);
    }
}
