using Avalonia.Media;
using playroom.Services;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Offline checks for hex parsing, normalization, color mixing, contrast and swatches.</summary>
internal static class ThemeAccentChecks
{
    // exercises ThemeAccentResolver parsing, normalization, mixing, contrast and swatch invariants
    public static void Run()
    {
        CheckTryParseHexColor();
        CheckNormalizeHex();
        CheckMix();
        CheckContrastingForeground();
        CheckQuickSwatches();
    }

    private static void CheckTryParseHexColor()
    {
        Check(ThemeAccentResolver.TryParseHexColor("#1a2b3c", out var lower) && lower == Color.FromRgb(0x1A, 0x2B, 0x3C),
            "TryParseHexColor parses lowercase #RRGGBB");
        Check(ThemeAccentResolver.TryParseHexColor("#A1B2C3", out var upper) && upper == Color.FromRgb(0xA1, 0xB2, 0xC3),
            "TryParseHexColor parses uppercase #RRGGBB");
        Check(ThemeAccentResolver.TryParseHexColor("e11d48", out var noHash) && noHash == Color.FromRgb(0xE1, 0x1D, 0x48),
            "TryParseHexColor parses RRGGBB without leading hash");
        Check(ThemeAccentResolver.TryParseHexColor("  #0064fa \t", out var trimmed) && trimmed == Color.FromRgb(0x00, 0x64, 0xFA),
            "TryParseHexColor trims surrounding whitespace");

        string?[] invalid = [null, "", "   ", "#fff", "#12345678", "#GGGGGG", "blue"];
        foreach (var candidate in invalid)
        {
            Check(!ThemeAccentResolver.TryParseHexColor(candidate, out _),
                $"TryParseHexColor rejects invalid input '{candidate ?? "<null>"}'");
        }
    }

    private static void CheckNormalizeHex()
    {
        Check(ThemeAccentResolver.NormalizeHex("#e11d48") == "#E11D48",
            "NormalizeHex uppercases #rrggbb");
        Check(ThemeAccentResolver.NormalizeHex("  00897b ") == "#00897B",
            "NormalizeHex adds hash and uppercases trimmed RRGGBB");
        Check(ThemeAccentResolver.NormalizeHex("#16A34A") == "#16A34A",
            "NormalizeHex preserves canonical #RRGGBB");
        Check(ThemeAccentResolver.NormalizeHex("") == "#0064FA",
            "NormalizeHex falls back to default on empty input");
        Check(ThemeAccentResolver.NormalizeHex("blue") == "#0064FA",
            "NormalizeHex falls back to default on invalid input");
        Check(ThemeAccentResolver.NormalizeHex("#fff", "#6646D7") == "#6646D7",
            "NormalizeHex honors explicit fallback on invalid input");
    }

    private static void CheckMix()
    {
        var black = Color.FromArgb(255, 0, 0, 0);
        var white = Color.FromArgb(255, 255, 255, 255);
        var a = Color.FromArgb(100, 20, 40, 60);
        var b = Color.FromArgb(200, 120, 140, 160);

        Check(ThemeAccentResolver.Mix(a, b, -0.5) == a,
            "Mix clamps negative ratios to 0");
        Check(ThemeAccentResolver.Mix(a, b, 0) == a,
            "Mix at ratio 0 returns first color");
        Check(ThemeAccentResolver.Mix(a, b, 0.5) == Color.FromArgb(150, 70, 90, 110),
            "Mix at ratio 0.5 returns midpoint");
        Check(ThemeAccentResolver.Mix(a, b, 1) == b,
            "Mix at ratio 1 returns second color");
        Check(ThemeAccentResolver.Mix(a, b, 2.5) == b,
            "Mix clamps ratios above 1 to 1");
        Check(ThemeAccentResolver.Mix(black, white, 0.5) == Color.FromArgb(255, 128, 128, 128),
            "Mix rounds midpoint channel values consistently");
    }

    private static void CheckContrastingForeground()
    {
        var darkInk = Color.Parse("#121522");

        Check(ThemeAccentResolver.ContrastingForeground(Color.Parse("#FFFFFF")) == darkInk,
            "ContrastingForeground chooses dark ink on white");
        Check(ThemeAccentResolver.ContrastingForeground(Color.Parse("#FDE047")) == darkInk,
            "ContrastingForeground chooses dark ink on bright yellow");
        Check(ThemeAccentResolver.ContrastingForeground(Color.Parse("#000000")) == Colors.White,
            "ContrastingForeground chooses white on black");
        Check(ThemeAccentResolver.ContrastingForeground(Color.Parse("#1E3A8A")) == Colors.White,
            "ContrastingForeground chooses white on dark blue");
    }

    private static void CheckQuickSwatches()
    {
        var swatches = ThemeAccentResolver.QuickSwatches;
        Check(swatches.Length > 0, "QuickSwatches is non-empty");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var swatch in swatches)
        {
            Check(ThemeAccentResolver.TryParseHexColor(swatch, out _) &&
                  ThemeAccentResolver.NormalizeHex(swatch) == swatch,
                $"QuickSwatch '{swatch}' is a normalized #RRGGBB hex color");
            Check(seen.Add(swatch), $"QuickSwatch '{swatch}' is unique");
        }

        // WCAG contrast adjustment must keep every Doki theme's accent and muted text legible
        var themes = DokiThemeService.LoadCatalog();
        Check(themes.Count >= 50, "Doki catalog loaded for contrast checks");
        foreach (var theme in themes)
        {
            var bg = Color.Parse(theme.BaseBackground);
            var hdr = Color.Parse(theme.HeaderColor);
            var sec = Color.Parse(theme.SecondaryBackground);
            var accent = ThemeAccentResolver.EnsureContrast(Color.Parse(theme.Accent), 4.5, bg, hdr, sec);
            Check(ThemeAccentResolver.ContrastRatio(accent, bg) >= 4.49 &&
                  ThemeAccentResolver.ContrastRatio(accent, hdr) >= 4.49,
                $"Doki theme '{theme.Name}' accent meets WCAG 4.5:1 contrast");

            var amoledAccent = ThemeAccentResolver.EnsureContrast(
                Color.Parse(theme.Accent), 4.5, Colors.Black, Color.Parse("#0A0A0A"), Color.Parse("#0C0C0C"));
            Check(ThemeAccentResolver.ContrastRatio(amoledAccent, Colors.Black) >= 4.49,
                $"Doki theme '{theme.Name}' accent meets WCAG 4.5:1 contrast on AMOLED Black");

            var muted = ThemeAccentResolver.EnsureContrast(Color.Parse(theme.InfoForeground), 4.5, bg, hdr);
            Check(ThemeAccentResolver.ContrastRatio(muted, bg) >= 4.49,
                $"Doki theme '{theme.Name}' muted text meets WCAG 4.5:1 contrast");
        }
    }
}
