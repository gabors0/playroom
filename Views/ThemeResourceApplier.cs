using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace playroom.Views;

/// <summary>Inputs needed to compute and apply runtime theme, AMOLED black, accent and background-art resources.</summary>
internal readonly record struct ThemePaletteInput(
    bool IsDark,
    bool IsBlack,
    bool IsDefaultPreset,
    bool HasBackgroundArtwork,
    Color? AccentOverride,
    Color PresetAccent,
    Color PresetBright,
    Color PresetInk,
    Color PresetGlow);

/// <summary>Applies runtime Semi.Avalonia accent, AMOLED black and Playroom surface resources.</summary>
internal static class ThemeResourceApplier
{
    private static readonly Color StockSemiLightBlue = Color.Parse("#0064FA");
    private static readonly Color StockSemiDarkBlue = Color.Parse("#54A9FF");
    private static readonly Color DarkOnAccent = Color.Parse("#121522");

    // single shared dictionary so repeated Apply calls update in place without leaking dictionaries
    private static readonly ResourceDictionary ManagedResources = new();

    public static void Apply(Window window, ThemePaletteInput input)
    {
        var app = Application.Current;
        if (app is not null && !app.Resources.MergedDictionaries.Contains(ManagedResources))
        {
            app.Resources.MergedDictionaries.Add(ManagedResources);
        }

        // clear previous overrides so switching back to stock Semi light/dark restores defaults cleanly
        ManagedResources.Clear();
        window.Resources.Remove("SemiColorPrimary");

        var effectiveAccent = input.IsDefaultPreset
            ? input.AccentOverride
            : input.IsDark ? input.PresetBright : input.PresetAccent;

        Color playroomAccent;
        Color playroomOnAccent;
        Color playroomAccentTint;

        if (effectiveAccent is { } accent)
        {
            var hover = Mix(accent, input.IsDark ? Colors.White : Colors.Black, 0.12);
            var active = Mix(accent, input.IsDark ? Colors.White : Colors.Black, 0.22);
            var disabled = WithAlpha(accent, 0x66);
            var lightTint = WithAlpha(accent, input.IsDark ? (byte)0x33 : (byte)0x1F);
            var lightHover = WithAlpha(accent, input.IsDark ? (byte)0x44 : (byte)0x2E);
            var lightActive = WithAlpha(accent, input.IsDark ? (byte)0x55 : (byte)0x3D);
            var onAccent = GetContrastingForeground(accent);

            playroomAccent = accent;
            playroomOnAccent = onAccent;
            playroomAccentTint = lightTint;

            // Semi primary and link tokens
            SetBrush("SemiColorPrimary", accent);
            SetBrush("SemiColorPrimaryPointerover", hover);
            SetBrush("SemiColorPrimaryActive", active);
            SetBrush("SemiColorPrimaryDisabled", disabled);
            SetBrush("SemiColorPrimaryLight", lightTint);
            SetBrush("SemiColorPrimaryLightPointerover", lightHover);
            SetBrush("SemiColorPrimaryLightActive", lightActive);
            SetBrush("SemiColorFocusBorder", accent);
            SetBrush("SemiColorLink", accent);
            SetBrush("SemiColorLinkPointerover", hover);
            SetBrush("SemiColorLinkActive", active);

            // Semi.Avalonia 12 control-specific accent tokens
            SetBrush("SliderTrackForeground", accent);
            SetBrush("SliderThumbBorderBrush", accent);
            SetBrush("SliderThumbPointeroverBorderBrush", hover);
            SetBrush("SliderThumbPressedBorderBrush", active);

            SetBrush("TabItemLinePipeSelectedBackground", accent);
            SetBrush("TabItemLineHeaderSelectedForeground", accent);
            SetBrush("TabItemIconSelectedForeground", accent);

            SetBrush("CheckBoxCheckedDefaultBackground", accent);
            SetBrush("CheckBoxCheckedDefaultBorderBrush", accent);
            SetBrush("CheckBoxCheckedPointeroverBackground", hover);
            SetBrush("CheckBoxCheckedPointeroverBorderBrush", hover);
            SetBrush("CheckBoxCheckedPressedBackground", active);
            SetBrush("CheckBoxCheckedPressedBorderBrush", active);

            SetBrush("ToggleSwitchContainerCheckedDefaultBackground", accent);
            SetBrush("ToggleSwitchContainerCheckedPointeroverBackground", hover);
            SetBrush("ToggleSwitchContainerCheckedPressedBackground", active);

            SetBrush("ProgressBarPrimaryForeground", accent);
            SetBrush("ProgressBarIndicatorBrush", accent);

            SetBrush("ButtonDefaultPrimaryForeground", accent);
            SetBrush("ButtonOutlineColorfulPrimaryBorderBrush", accent);
            SetBrush("ButtonOutlineColorfulPrimaryForeground", accent);
        }
        else
        {
            // default preset with no override keeps stock Semi primary blue untouched
            playroomAccent = input.IsDark ? StockSemiDarkBlue : StockSemiLightBlue;
            playroomOnAccent = input.IsDark ? DarkOnAccent : Colors.White;
            playroomAccentTint = WithAlpha(playroomAccent, input.IsDark ? (byte)0x33 : (byte)0x1F);
        }

        SetBrush("PlayroomAccent", playroomAccent);
        SetBrush("PlayroomOnAccent", playroomOnAccent);
        SetBrush("PlayroomAccentTint", playroomAccentTint);

        if (input.IsBlack)
        {
            ApplyBlackSurfaces();
        }

        ApplyPlayroomSurfaces(input, playroomAccent);
        ApplyStudioAliases(window, input, playroomAccent, playroomOnAccent);
    }

    private static void ApplyBlackSurfaces()
    {
        SetBrush("SemiColorBackground0", Color.Parse("#000000"));
        SetBrush("SemiColorBackground1", Color.Parse("#070707"));
        SetBrush("SemiColorBackground2", Color.Parse("#0E0E0E"));
        SetBrush("SemiColorBackground3", Color.Parse("#141414"));
        SetBrush("SemiColorBackground4", Color.Parse("#1A1A1A"));
        SetBrush("SemiColorNavBackground", Color.Parse("#000000"));
        SetBrush("SemiColorFill0", Color.Parse("#0A0A0A"));
        SetBrush("SemiColorFill1", Color.Parse("#141414"));
        SetBrush("SemiColorFill2", Color.Parse("#1E1E1E"));
        SetBrush("SemiColorBorder", Color.Parse("#242424"));
        SetBrush("SemiColorOverlayBackground", Color.Parse("#CC000000"));
        SetBrush("SemiColorText0", Color.Parse("#F5F5F5"));
        SetBrush("SemiColorText1", Color.Parse("#D8D8D8"));
        SetBrush("SemiColorText2", Color.Parse("#9E9E9E"));
        SetBrush("SemiColorText3", Color.Parse("#6E6E6E"));
    }

    private static void ApplyPlayroomSurfaces(ThemePaletteInput input, Color accent)
    {
        var baseWindowColor = input.IsBlack
            ? Colors.Black
            : input.IsDark
                ? input.IsDefaultPreset ? Color.Parse("#16161A") : Mix(Color.Parse("#16161A"), accent, 0.03)
                : input.IsDefaultPreset ? Colors.White : Mix(Colors.White, accent, 0.03);

        var toolbarBaseColor = input.IsBlack
            ? Color.Parse("#0A0A0A")
            : input.IsDark
                ? input.IsDefaultPreset ? Color.Parse("#1E1E24") : Mix(Color.Parse("#1E1E24"), accent, 0.03)
                : input.IsDefaultPreset ? Color.Parse("#F7F8FA") : Mix(Color.Parse("#F7F8FA"), accent, 0.03);

        var cardBaseColor = input.IsBlack
            ? Color.Parse("#0C0C0C")
            : input.IsDark
                ? input.IsDefaultPreset ? Color.Parse("#202027") : Mix(Color.Parse("#202027"), accent, 0.025)
                : Colors.White;

        SetBrush("PlayroomWindowBackground", baseWindowColor);

        if (input.HasBackgroundArtwork)
        {
            var surfaceAlpha = input.IsBlack ? (byte)0xC4 : input.IsDark ? (byte)0xCA : (byte)0xCE;
            SetBrush("PlayroomSurfaceBackground", WithAlpha(baseWindowColor, surfaceAlpha));
            SetBrush("PlayroomToolbarBackground", WithAlpha(toolbarBaseColor, 0xE2));
            SetBrush("PlayroomCardBackground", WithAlpha(cardBaseColor, 0xE6));
            ManagedResources["PlayroomBgArtOpacity"] = input.IsBlack ? 0.30 : input.IsDark ? 0.32 : 0.28;
        }
        else
        {
            SetBrush("PlayroomSurfaceBackground", baseWindowColor);
            SetBrush("PlayroomToolbarBackground", toolbarBaseColor);
            SetBrush("PlayroomCardBackground", cardBaseColor);
            ManagedResources["PlayroomBgArtOpacity"] = 0.0;
        }
    }

    // keeps existing MainWindow.axaml Studio* bindings working alongside Playroom* tokens
    private static void ApplyStudioAliases(Window window, ThemePaletteInput input, Color accent, Color onAccent)
    {
        void SetWindowBrush(string key, Color value) => window.Resources[key] = new SolidColorBrush(value);

        SetWindowBrush("StudioBase", input.IsBlack
            ? Colors.Black
            : Mix(Color.Parse(input.IsDark ? "#101017" : "#F6F7FB"), accent, input.IsDark ? 0.035 : 0.044));
        SetWindowBrush("StudioPanel", input.IsBlack
            ? Color.Parse("#0C0C0C")
            : Mix(Color.Parse(input.IsDark ? "#1A1A23" : "#FFFFFF"), accent, input.IsDark ? 0.024 : 0.0));
        SetWindowBrush("StudioLine", input.IsBlack
            ? Color.Parse("#242424")
            : Mix(Color.Parse(input.IsDark ? "#30303B" : "#ECEEF5"), accent, 0.055));
        SetWindowBrush("StudioTint", input.IsBlack
            ? Mix(Color.Parse("#0A0A0A"), accent, 0.15)
            : Mix(Color.Parse(input.IsDark ? "#1C1C29" : "#FFFFFF"), accent, input.IsDark ? 0.15 : 0.095));
        SetWindowBrush("StudioAccent", accent);
        SetWindowBrush("StudioOnAccent", onAccent);
        SetWindowBrush("StudioGlow", input.IsDefaultPreset ? accent : input.PresetBright);

        window.Resources["StudioStage"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.1, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.9, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new(Mix(Color.Parse("#0C1026"), input.PresetInk, 0.72), 0),
                new(input.PresetInk, 0.42),
                new(input.PresetGlow, 1),
            },
        };
    }

    private static void SetBrush(string key, Color color) => ManagedResources[key] = new SolidColorBrush(color);

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Color Mix(Color source, Color target, double ratio)
    {
        byte Blend(byte a, byte b) => (byte)Math.Clamp(Math.Round(a + (b - a) * ratio), 0, 255);
        return Color.FromRgb(Blend(source.R, target.R), Blend(source.G, target.G), Blend(source.B, target.B));
    }

    // WCAG relative luminance check to keep foreground text legible on any accent color
    private static Color GetContrastingForeground(Color color)
    {
        static double Linearize(byte channel)
        {
            var s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        var luminance = 0.2126 * Linearize(color.R) + 0.7152 * Linearize(color.G) + 0.0722 * Linearize(color.B);
        return luminance > 0.22 ? DarkOnAccent : Colors.White;
    }
}
