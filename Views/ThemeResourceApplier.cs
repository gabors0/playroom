using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using playroom.Models;
using playroom.Services;

namespace playroom.Views;

/// <summary>Authentic Doki Theme surface and accent palette tokens.</summary>
internal readonly record struct DokiPaletteColors(
    bool IsDark,
    Color Accent,
    Color BaseBackground,
    Color HeaderColor,
    Color SecondaryBackground,
    Color BorderColor,
    Color ForegroundColor,
    Color InfoForeground);

/// <summary>Inputs needed to compute and apply runtime theme, AMOLED black, Doki palette and accent resources.</summary>
internal readonly record struct ThemePaletteInput(
    bool IsDark,
    bool IsBlack,
    bool UseAccentOverride,
    Color? AccentOverride,
    Color PresetAccent,
    Color PresetBright,
    Color PresetInk = default,
    Color PresetGlow = default,
    bool HasBackgroundImage = false,
    DokiPaletteColors? DokiPalette = null,
    double BackgroundOpacity = 0.30);

/// <summary>Applies runtime Semi.Avalonia accent, AMOLED black, Doki palette and playroom surface resources.</summary>
internal static class ThemeResourceApplier
{
    private static readonly Color StockSemiLightBlue = Color.Parse("#0064FA");
    private static readonly Color StockSemiDarkBlue = Color.Parse("#54A9FF");
    private static readonly Color DarkOnAccent = Color.Parse("#121522");
    // dark translucent backdrops used by inline and fullscreen video overlay controls
    private static readonly Color VideoOverlaySurface = Color.Parse("#121212");
    private static readonly Color VideoOverlayButtonSurface = Color.Parse("#0D1020");

    // member name colors for light and dark backgrounds
    private static readonly (NameColor Name, Color Light, Color Bright)[] NameShades =
    [
        (NameColor.Red, Color.Parse("#C62828"), Color.Parse("#FF8A80")),
        (NameColor.Orange, Color.Parse("#B54708"), Color.Parse("#FFAB66")),
        (NameColor.Yellow, Color.Parse("#856000"), Color.Parse("#FFD95E")),
        (NameColor.Green, Color.Parse("#2A7A35"), Color.Parse("#86DB8C")),
        (NameColor.Teal, Color.Parse("#00756D"), Color.Parse("#58DECF")),
        (NameColor.Blue, Color.Parse("#1C5BCB"), Color.Parse("#7DB3FF")),
        (NameColor.Purple, Color.Parse("#6B3FCC"), Color.Parse("#C0A3FF")),
        (NameColor.Pink, Color.Parse("#B3186D"), Color.Parse("#FF8CCB")),
    ];

    // active theme-scoped provider updated in place inside Application.Resources.MergedDictionaries
    private static ThemeResourceProvider? _managedResources;
    private static ThemePaletteInput? _lastInput;

    public static void Apply(Window window, ThemePaletteInput input)
    {
        if (window.Resources.ContainsKey("SemiColorPrimary"))
        {
            window.Resources.Remove("SemiColorPrimary");
        }

        var app = Application.Current;
        if (_lastInput == input &&
            _managedResources is not null &&
            (app is null || app.Resources.MergedDictionaries.Contains(_managedResources)))
        {
            return;
        }

        // build dictionaries off-tree and emit a single ResourcesChanged broadcast on swap;
        // theme-scoped Semi overrides keep dark video overlay scopes dark in Light/Doki modes
        var resources = new Dictionary<object, object?>();
        var effectiveIsDark = input.IsBlack || (input.DokiPalette?.IsDark ?? input.IsDark);
        var activeVariant = effectiveIsDark ? ThemeVariant.Dark : ThemeVariant.Light;
        var activeThemeResources = new Dictionary<object, object?>();
        Dictionary<object, object?>? darkOverlayResources = null;

        var rawAccent = input.DokiPalette is { } dokiAccentPalette
            ? dokiAccentPalette.Accent
            : input.UseAccentOverride
                ? input.AccentOverride
                : input.IsDark ? input.PresetBright : input.PresetAccent;

        // resolve surfaces first so every accent color can be verified for WCAG contrast against actual backgrounds
        ResolveBaseSurfaces(input, rawAccent ?? (effectiveIsDark ? StockSemiDarkBlue : StockSemiLightBlue),
            out var baseWindowColor, out var toolbarBaseColor, out var cardBaseColor);

        Color playroomAccent;
        Color playroomOnAccent;
        Color playroomAccentTint;

        if (rawAccent is { } requestedAccent)
        {
            // enforce at least 4.5:1 WCAG contrast on the window, toolbar and card backgrounds while preserving hue
            var accent = effectiveIsDark
                ? ThemeAccentResolver.EnsureContrast(
                    requestedAccent, 4.5, baseWindowColor, toolbarBaseColor, cardBaseColor, VideoOverlaySurface)
                : ThemeAccentResolver.EnsureContrast(
                    requestedAccent, 4.5, baseWindowColor, toolbarBaseColor, cardBaseColor);
            var onAccent = ThemeAccentResolver.ContrastingForeground(accent);
            var lightTint = WithAlpha(accent, effectiveIsDark ? (byte)0x33 : (byte)0x1F);

            playroomAccent = accent;
            playroomOnAccent = onAccent;
            playroomAccentTint = lightTint;

            ApplyAccentResources(activeThemeResources, accent, effectiveIsDark);

            // keep accents readable on dark video overlays when the app window uses a Light or Light Doki palette
            if (!effectiveIsDark)
            {
                var darkSeed = input.DokiPalette is { } dokiPaletteForOverlay
                    ? dokiPaletteForOverlay.Accent
                    : input.UseAccentOverride
                        ? requestedAccent
                        : input.PresetBright;
                var darkOverlayAccent = ThemeAccentResolver.EnsureContrast(
                    darkSeed, 4.5, VideoOverlaySurface, VideoOverlayButtonSurface);
                darkOverlayResources = new Dictionary<object, object?>();
                ApplyAccentResources(darkOverlayResources, darkOverlayAccent, isDark: true);
            }
        }
        else
        {
            // default preset with no override keeps stock Semi primary blue untouched
            playroomAccent = effectiveIsDark ? StockSemiDarkBlue : StockSemiLightBlue;
            playroomOnAccent = effectiveIsDark ? DarkOnAccent : Colors.White;
            playroomAccentTint = WithAlpha(playroomAccent, effectiveIsDark ? (byte)0x33 : (byte)0x1F);
        }

        SetBrush(resources, "PlayroomAccent", playroomAccent);
        SetBrush(resources, "PlayroomOnAccent", playroomOnAccent);
        SetBrush(resources, "PlayroomAccentTint", playroomAccentTint);

        if (input.IsBlack)
        {
            // AMOLED black keeps true black surfaces even when paired with a Doki character accent
            ApplyBlackSurfaces(activeThemeResources);
        }
        else if (input.DokiPalette is { } doki)
        {
            ApplyDokiSurfaces(activeThemeResources, doki);
        }

        ApplyPlayroomSurfaces(resources, activeThemeResources, input, effectiveIsDark,
            baseWindowColor, toolbarBaseColor, cardBaseColor);

        foreach (var (name, light, bright) in NameShades)
        {
            SetBrush(resources, NameColorBrush.ResourceKey(name), ThemeAccentResolver.EnsureContrast(
                effectiveIsDark ? bright : light, 4.5, baseWindowColor, toolbarBaseColor, cardBaseColor));
            SetBrush(resources, NameColorBrush.ResourceKey(name, onDark: true), bright);
        }

        // keep disabled seek slider tracks visible against PlayroomToolbarBackground across all themes
        var disabledTrack = WithAlpha(effectiveIsDark ? Colors.White : Colors.Black,
            effectiveIsDark ? (byte)0x38 : (byte)0x2E);
        SetBrush(activeThemeResources, "SliderTrackDisabledBackground", disabledTrack);
        if (!effectiveIsDark)
        {
            // Semi's ButtonRadioButton uses white for its checked background in Light mode, which blends into light surfaces
            SetBrush(activeThemeResources, "RadioButtonButtonCheckedBackground", WithAlpha(playroomAccent, 0x22));
            darkOverlayResources ??= new Dictionary<object, object?>();
            SetBrush(darkOverlayResources, "SliderTrackDisabledBackground", WithAlpha(Colors.White, 0x38));
        }

        if (app is not null)
        {
            var merged = app.Resources.MergedDictionaries;
            if (_managedResources is { } existing && merged.Contains(existing))
            {
                existing.Update(resources, activeVariant, activeThemeResources, darkOverlayResources);
            }
            else
            {
                var provider = new ThemeResourceProvider();
                provider.Update(resources, activeVariant, activeThemeResources, darkOverlayResources);
                merged.Add(provider);
                _managedResources = provider;
            }
        }
        else
        {
            _managedResources ??= new ThemeResourceProvider();
            _managedResources.Update(resources, activeVariant, activeThemeResources, darkOverlayResources);
        }

        _lastInput = input;
    }

    private static void ResolveBaseSurfaces(ThemePaletteInput input, Color accent,
        out Color baseWindowColor, out Color toolbarBaseColor, out Color cardBaseColor)
    {
        if (input.IsBlack)
        {
            baseWindowColor = Colors.Black;
            toolbarBaseColor = Color.Parse("#0A0A0A");
            cardBaseColor = Color.Parse("#0C0C0C");
        }
        else if (input.DokiPalette is { } doki)
        {
            baseWindowColor = doki.BaseBackground;
            toolbarBaseColor = doki.HeaderColor;
            cardBaseColor = doki.SecondaryBackground;
        }
        else
        {
            baseWindowColor = input.IsDark
                ? input.UseAccentOverride ? Color.Parse("#16161A") : Mix(Color.Parse("#16161A"), accent, 0.03)
                : input.UseAccentOverride ? Colors.White : Mix(Colors.White, accent, 0.03);

            toolbarBaseColor = input.IsDark
                ? input.UseAccentOverride ? Color.Parse("#1E1E24") : Mix(Color.Parse("#1E1E24"), accent, 0.03)
                : input.UseAccentOverride ? Color.Parse("#F7F8FA") : Mix(Color.Parse("#F7F8FA"), accent, 0.03);

            cardBaseColor = input.IsDark
                ? input.UseAccentOverride ? Color.Parse("#202027") : Mix(Color.Parse("#202027"), accent, 0.025)
                : Colors.White;
        }
    }

    private static void ApplyBlackSurfaces(Dictionary<object, object?> resources)
    {
        SetBrush(resources, "SemiColorBackground0", Color.Parse("#000000"));
        SetBrush(resources, "SemiColorBackground1", Color.Parse("#070707"));
        SetBrush(resources, "SemiColorBackground2", Color.Parse("#0E0E0E"));
        SetBrush(resources, "SemiColorBackground3", Color.Parse("#141414"));
        SetBrush(resources, "SemiColorBackground4", Color.Parse("#1A1A1A"));
        SetBrush(resources, "SemiColorNavBackground", Color.Parse("#000000"));
        SetBrush(resources, "SemiColorFill0", Color.Parse("#0A0A0A"));
        SetBrush(resources, "SemiColorFill1", Color.Parse("#141414"));
        SetBrush(resources, "SemiColorFill2", Color.Parse("#1E1E1E"));
        SetBrush(resources, "SemiColorBorder", Color.Parse("#242424"));
        SetBrush(resources, "SemiColorOverlayBackground", Color.Parse("#CC000000"));
        SetBrush(resources, "SemiColorText0", Color.Parse("#F5F5F5"));
        SetBrush(resources, "SemiColorText1", Color.Parse("#D8D8D8"));
        SetBrush(resources, "SemiColorText2", Color.Parse("#9E9E9E"));
        SetBrush(resources, "SemiColorText3", Color.Parse("#6E6E6E"));
    }

    private static void ApplyDokiSurfaces(Dictionary<object, object?> resources, DokiPaletteColors doki)
    {
        var text0 = ThemeAccentResolver.EnsureContrast(doki.ForegroundColor, 7.0, doki.BaseBackground, doki.HeaderColor);
        var text2 = ThemeAccentResolver.EnsureContrast(doki.InfoForeground, 4.5, doki.BaseBackground, doki.HeaderColor);
        var text3 = ThemeAccentResolver.EnsureContrast(Mix(text2, doki.BaseBackground, 0.18), 3.2, doki.BaseBackground);

        SetBrush(resources, "SemiColorBackground0", doki.BaseBackground);
        SetBrush(resources, "SemiColorBackground1", doki.SecondaryBackground);
        SetBrush(resources, "SemiColorBackground2", doki.HeaderColor);
        SetBrush(resources, "SemiColorBackground3", Mix(doki.SecondaryBackground, text0, 0.05));
        SetBrush(resources, "SemiColorBackground4", Mix(doki.SecondaryBackground, text0, 0.09));
        SetBrush(resources, "SemiColorNavBackground", doki.HeaderColor);
        SetBrush(resources, "SemiColorFill0", doki.HeaderColor);
        SetBrush(resources, "SemiColorFill1", Mix(doki.HeaderColor, text0, 0.07));
        SetBrush(resources, "SemiColorFill2", Mix(doki.HeaderColor, text0, 0.13));
        SetBrush(resources, "SemiColorBorder", doki.BorderColor);
        SetBrush(resources, "SemiColorText0", text0);
        SetBrush(resources, "SemiColorText1", Mix(text0, doki.BaseBackground, 0.10));
        SetBrush(resources, "SemiColorText2", text2);
        SetBrush(resources, "SemiColorText3", text3);
    }

    private static void ApplyAccentResources(Dictionary<object, object?> target, Color accent, bool isDark)
    {
        var hover = Mix(accent, isDark ? Colors.White : Colors.Black, 0.12);
        var active = Mix(accent, isDark ? Colors.White : Colors.Black, 0.22);
        var disabled = WithAlpha(accent, 0x66);
        var lightTint = WithAlpha(accent, isDark ? (byte)0x33 : (byte)0x1F);
        var lightHover = WithAlpha(accent, isDark ? (byte)0x44 : (byte)0x2E);
        var lightActive = WithAlpha(accent, isDark ? (byte)0x55 : (byte)0x3D);
        var onAccent = ThemeAccentResolver.ContrastingForeground(accent);

        // Semi primary and link tokens
        SetBrush(target, "SemiColorPrimary", accent);
        SetBrush(target, "SemiColorPrimaryPointerover", hover);
        SetBrush(target, "SemiColorPrimaryActive", active);
        SetBrush(target, "SemiColorPrimaryDisabled", disabled);
        SetBrush(target, "SemiColorPrimaryLight", lightTint);
        SetBrush(target, "SemiColorPrimaryLightPointerover", lightHover);
        SetBrush(target, "SemiColorPrimaryLightActive", lightActive);
        SetBrush(target, "SemiColorFocusBorder", accent);
        SetBrush(target, "SemiColorLink", accent);
        SetBrush(target, "SemiColorLinkPointerover", hover);
        SetBrush(target, "SemiColorLinkActive", active);

        // Semi.Avalonia 12 control-specific accent tokens
        SetBrush(target, "SliderTrackForeground", accent);
        SetBrush(target, "SliderTrackDisabledForeground", disabled);
        SetBrush(target, "SliderThumbBorderBrush", accent);
        SetBrush(target, "SliderThumbDisabledBorderBrush", disabled);
        SetBrush(target, "SliderThumbPointeroverBorderBrush", hover);
        SetBrush(target, "SliderThumbPressedBorderBrush", active);

        SetBrush(target, "TabItemLinePipeSelectedBackground", accent);
        SetBrush(target, "TabItemLineHeaderSelectedForeground", accent);
        SetBrush(target, "TabItemIconSelectedForeground", accent);

        SetBrush(target, "CheckBoxCheckedDefaultBackground", accent);
        SetBrush(target, "CheckBoxCheckedDefaultBorderBrush", accent);
        SetBrush(target, "CheckBoxCheckedPointeroverBackground", hover);
        SetBrush(target, "CheckBoxCheckedPointeroverBorderBrush", hover);
        SetBrush(target, "CheckBoxCheckedPressedBackground", active);
        SetBrush(target, "CheckBoxCheckedPressedBorderBrush", active);
        SetBrush(target, "CheckBoxGlyphFill", onAccent);

        SetBrush(target, "ToggleSwitchContainerCheckedDefaultBackground", accent);
        SetBrush(target, "ToggleSwitchContainerCheckedPointeroverBackground", hover);
        SetBrush(target, "ToggleSwitchContainerCheckedPressedBackground", active);

        SetBrush(target, "ProgressBarPrimaryForeground", accent);
        SetBrush(target, "ProgressBarIndicatorBrush", accent);

        SetBrush(target, "ButtonDefaultPrimaryForeground", accent);
        SetBrush(target, "ButtonOutlineColorfulPrimaryBorderBrush", accent);
        SetBrush(target, "ButtonOutlineColorfulPrimaryForeground", accent);
    }

    private static void ApplyPlayroomSurfaces(Dictionary<object, object?> resources, Dictionary<object, object?> activeThemeResources,
        ThemePaletteInput input, bool effectiveIsDark,
        Color baseWindowColor, Color toolbarBaseColor, Color cardBaseColor)
    {
        SetBrush(resources, "PlayroomWindowBackground", baseWindowColor);

        if (input.HasBackgroundImage)
        {
            // map the 5%–100% opacity slider to a single uniform veil across panels, toolbars and tabs
            // so the artwork stays visible without double-darkening or losing text readability at high opacity
            var normalized = (Math.Clamp(input.BackgroundOpacity, 0.05, 1.0) - 0.05) / 0.95;
            var artVisibility = 0.05 + 0.33 * Math.Pow(normalized, 0.72);
            var surfaceAlpha = (byte)Math.Clamp(Math.Round((1.0 - artVisibility) * 255.0), 0x98, 0xF2);

            SetBrush(resources, "PlayroomSurfaceBackground", WithAlpha(baseWindowColor, surfaceAlpha));
            SetBrush(resources, "PlayroomToolbarBackground", WithAlpha(toolbarBaseColor, surfaceAlpha));
            SetBrush(resources, "PlayroomTabStripBackground", WithAlpha(toolbarBaseColor, surfaceAlpha));

            // cards and bordered lists sit on PlayroomSurfaceBackground, so use a light tint instead of stacking a second opaque layer
            var tint = effectiveIsDark ? Colors.White : Colors.Black;
            var cardTint = WithAlpha(tint, effectiveIsDark ? (byte)0x10 : (byte)0x08);
            SetBrush(resources, "PlayroomCardBackground", cardTint);
            SetBrush(resources, "PlayroomListBackground", cardTint);
            SetBrush(resources, "PlayroomModalBackground", WithAlpha(cardBaseColor, 0xF5));

            // keep Semi control fills consistently translucent across Light, Dark, Black AMOLED and Doki themes
            SetBrush(activeThemeResources, "SemiColorFill0", WithAlpha(tint, effectiveIsDark ? (byte)0x1E : (byte)0x10));
            SetBrush(activeThemeResources, "SemiColorFill1", WithAlpha(tint, effectiveIsDark ? (byte)0x2B : (byte)0x1A));
            SetBrush(activeThemeResources, "SemiColorFill2", WithAlpha(tint, effectiveIsDark ? (byte)0x38 : (byte)0x24));

            resources["PlayroomBgArtOpacity"] = 1.0;
        }
        else
        {
            SetBrush(resources, "PlayroomSurfaceBackground", baseWindowColor);
            SetBrush(resources, "PlayroomToolbarBackground", toolbarBaseColor);
            SetBrush(resources, "PlayroomTabStripBackground", Colors.Transparent);
            SetBrush(resources, "PlayroomCardBackground", cardBaseColor);
            SetBrush(resources, "PlayroomListBackground", Colors.Transparent);
            SetBrush(resources, "PlayroomModalBackground", cardBaseColor);
            resources["PlayroomBgArtOpacity"] = 0.0;
        }
    }

    private static void SetBrush(Dictionary<object, object?> resources, string key, Color color) =>
        resources[key] = new SolidColorBrush(color);

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Color Mix(Color source, Color target, double ratio)
    {
        byte Blend(byte a, byte b) => (byte)Math.Clamp(Math.Round(a + (b - a) * ratio), 0, 255);
        return Color.FromRgb(Blend(source.R, target.R), Blend(source.G, target.G), Blend(source.B, target.B));
    }

    /// <summary>
    /// Theme-scoped resource provider that swaps Light, Dark and shared dictionaries in place
    /// so theme changes emit a single ResourcesChanged broadcast.
    /// </summary>
    private sealed class ThemeResourceProvider : ResourceProvider
    {
        private Dictionary<object, object?> _shared = [];
        private ThemeVariant _activeVariant = ThemeVariant.Light;
        private Dictionary<object, object?> _active = [];
        private Dictionary<object, object?>? _darkOverlay;

        public override bool HasResources => _shared.Count > 0 || _active.Count > 0 || _darkOverlay is { Count: > 0 };

        public override bool TryGetResource(object key, ThemeVariant? theme, out object? value)
        {
            if (theme == _activeVariant || theme is null || theme == ThemeVariant.Default)
            {
                if (_active.TryGetValue(key, out value))
                {
                    return true;
                }
            }
            else if (theme == ThemeVariant.Dark && _darkOverlay is not null &&
                     _darkOverlay.TryGetValue(key, out value))
            {
                return true;
            }

            return _shared.TryGetValue(key, out value);
        }

        public void Update(
            Dictionary<object, object?> shared,
            ThemeVariant activeVariant,
            Dictionary<object, object?> active,
            Dictionary<object, object?>? darkOverlay)
        {
            _shared = shared;
            _activeVariant = activeVariant;
            _active = active;
            _darkOverlay = darkOverlay;
            RaiseResourcesChanged();
        }
    }
}
