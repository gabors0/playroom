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
        var whiteContrast = ContrastRatio(Colors.White, background);
        var darkContrast = ContrastRatio(DarkForeground, background);
        return darkContrast > whiteContrast ? DarkForeground : Colors.White;
    }

    // computes WCAG 2.1 contrast ratio between two opaque colors (1.0 to 21.0)
    public static double ContrastRatio(Color a, Color b)
    {
        var l1 = RelativeLuminance(a);
        var l2 = RelativeLuminance(b);
        var hi = Math.Max(l1, l2);
        var lo = Math.Min(l1, l2);
        return (hi + 0.05) / (lo + 0.05);
    }

    // adjusts lightness along the same hue until color meets minRatio against all given backgrounds
    public static Color EnsureContrast(Color color, double minRatio, params Color[] backgrounds)
    {
        if (backgrounds.Length == 0)
        {
            return color;
        }

        double WorstContrast(Color candidate)
        {
            var worst = double.MaxValue;
            foreach (var bg in backgrounds)
            {
                var ratio = ContrastRatio(candidate, bg);
                if (ratio < worst) worst = ratio;
            }
            return worst;
        }

        if (WorstContrast(color) >= minRatio)
        {
            return color;
        }

        RgbToHsl(color, out var h, out var s, out var l);
        // keep a subtle floor on saturation for chromatic colors so brightened/darkened accents stay vivid
        var adjustedS = s > 0.08 ? Math.Clamp(s, 0.25, 0.92) : s;

        var avgBgLum = 0d;
        foreach (var bg in backgrounds) avgBgLum += RelativeLuminance(bg);
        avgBgLum /= backgrounds.Length;
        var lighten = avgBgLum < 0.35;

        // binary search lightness in the primary direction (lighter on dark bg, darker on light bg)
        var best = SearchLightness(h, adjustedS, l, lighten, minRatio, WorstContrast);
        if (WorstContrast(best) >= minRatio)
        {
            return best;
        }

        // fallback: try the opposite direction in case a mid-tone background allows higher contrast the other way
        var alt = SearchLightness(h, adjustedS, l, !lighten, minRatio, WorstContrast);
        return WorstContrast(alt) > WorstContrast(best) ? alt : best;
    }

    private static Color SearchLightness(double h, double s, double startL, bool lighten, double minRatio,
        Func<Color, double> worstContrast)
    {
        var target = lighten ? 0.97 : 0.05;
        var extreme = HslToRgb(h, s, target);
        if (worstContrast(extreme) < minRatio)
        {
            // if even saturated extreme cannot reach minRatio, reduce saturation toward white/black
            var neutral = lighten ? Colors.White : DarkForeground;
            var loT = 0d;
            var hiT = 1d;
            for (var i = 0; i < 16; i++)
            {
                var mid = (loT + hiT) * 0.5;
                if (worstContrast(Mix(extreme, neutral, mid)) >= minRatio) hiT = mid;
                else loT = mid;
            }
            return Mix(extreme, neutral, hiT);
        }

        var lo = startL;
        var hi = target;
        for (var i = 0; i < 18; i++)
        {
            var mid = (lo + hi) * 0.5;
            if (worstContrast(HslToRgb(h, s, mid)) >= minRatio) hi = mid;
            else lo = mid;
        }

        return HslToRgb(h, s, hi);
    }

    private static void RgbToHsl(Color c, out double h, out double s, out double l)
    {
        var r = c.R / 255d;
        var g = c.G / 255d;
        var b = c.B / 255d;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        l = (max + min) * 0.5;
        var delta = max - min;
        if (delta < 1e-6)
        {
            h = 0;
            s = 0;
            return;
        }

        s = l > 0.5 ? delta / (2d - max - min) : delta / (max + min);
        if (max == r) h = ((g - b) / delta + (g < b ? 6 : 0)) / 6d;
        else if (max == g) h = ((b - r) / delta + 2) / 6d;
        else h = ((r - g) / delta + 4) / 6d;
    }

    private static Color HslToRgb(double h, double s, double l)
    {
        if (s < 1e-6)
        {
            var v = (byte)Math.Clamp(Math.Round(l * 255d), 0, 255);
            return Color.FromRgb(v, v, v);
        }

        var q = l < 0.5 ? l * (1d + s) : l + s - l * s;
        var p = 2d * l - q;
        static double Channel(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1d / 6d) return p + (q - p) * 6d * t;
            if (t < 0.5) return q;
            if (t < 2d / 3d) return p + (q - p) * (2d / 3d - t) * 6d;
            return p;
        }

        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round(Channel(p, q, h + 1d / 3d) * 255d), 0, 255),
            (byte)Math.Clamp(Math.Round(Channel(p, q, h) * 255d), 0, 255),
            (byte)Math.Clamp(Math.Round(Channel(p, q, h - 1d / 3d) * 255d), 0, 255));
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
