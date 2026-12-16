using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Input;
using Avalonia;
using Avalonia.Media;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>A selectable quick accent swatch for Settings.</summary>
public sealed record AccentSwatch(string Hex, IBrush Brush);

/// <summary>A named color palette for the desktop theme gallery.</summary>
public sealed record StudioPreset(string Name, string Series, string Accent, string Bright,
    string Ink, string Glow)
{
    public IBrush Swatch { get; } = new LinearGradientBrush
    {
        StartPoint = RelativePoint.TopLeft,
        EndPoint = RelativePoint.BottomRight,
        GradientStops = new GradientStops
        {
            new(Color.Parse(Ink), 0), new(Color.Parse(Glow), .6), new(Color.Parse(Bright), 1)
        }
    };
}

/// <summary>Local appearance preferences. Theme selections stay on this device.</summary>
public partial class MainWindowViewModel
{
    public StudioPreset[] Presets { get; } =
    [
        new("Default", "Classic Semi theme", "#0064FA", "#54A9FF", "#161B26", "#2A3A59"),
        new("Iris", "Velvet violet", "#6646D7", "#BDABFF", "#25165B", "#7251CF"),
        new("Lagoon", "Ocean blue", "#006E82", "#57D7E8", "#072F50", "#1485A1"),
        new("Amber", "Golden hour", "#AC5209", "#FFBE6C", "#522236", "#D58025"),
        new("Graphite", "Monochrome", "#384659", "#C3CEDE", "#171B28", "#525F77"),
        .. ColorPresets.Create()
    ];

    public string ThemeSearchHint => "Search themes";

    private StudioPreset _preset = null!;
    private bool _themesOpen;
    private string _themeFilter = "";
    public StudioPreset[] GalleryItems { get; private set; } = [];

    public StudioPreset? GallerySelection
    {
        get => GalleryItems.Contains(Preset) ? Preset : null;
        set
        {
            if (value != null && GalleryItems.Contains(value)) Preset = value;
        }
    }

    private void RefreshGallery()
    {
        var search = ThemeFilter.Trim();
        bool Matches(string text) => CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, search,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreSymbols) >= 0;
        // keep the active palette when the list is hidden or filtered
        GalleryItems = ThemesOpen ? Presets.Where(p => Matches(p.Name) || Matches(p.Series)).ToArray() : [];
        OnPropertyChanged(nameof(GalleryItems));
        OnPropertyChanged(nameof(GallerySelection));
    }

    public string ThemeFilter
    {
        get => _themeFilter;
        set
        {
            if (!SetProperty(ref _themeFilter, value)) return;
            RefreshGallery();
        }
    }

    public StudioPreset Preset
    {
        get => _preset;
        set
        {
            if (value == null || !SetProperty(ref _preset, value)) return;
            SaveSettings(_settings with { Preset = value.Name });
            OnPropertyChanged(nameof(GallerySelection));
            OnPropertyChanged(nameof(IsDefaultPreset));
            OnPropertyChanged(nameof(CanCustomizeAccent));
            OnPropertyChanged(nameof(IsCustomAccentMode));
            OnPropertyChanged(nameof(AccentHint));
            OnPropertyChanged(nameof(HasAccentHint));
            OnPropertyChanged(nameof(EffectiveAccentHex));
        }
    }

    // default theme and accent customization state
    private AccentSource _accentMode;
    private string _customAccent = "#0064FA";
    private string _customAccentDraft = "#0064FA";

    public bool IsDefaultPreset => Preset.Name == "Default";
    public bool IsAmoledBlack => ThemePreference == ThemePreference.Black;
    public bool CanCustomizeAccent => IsDefaultPreset;
    public IReadOnlyList<AccentSource> AccentModes { get; } = Enum.GetValues<AccentSource>();
    public string[] QuickAccentSwatches => ThemeAccentResolver.QuickSwatches;
    public AccentSwatch[] AccentSwatches { get; } = ThemeAccentResolver.QuickSwatches
        .Select(hex => new AccentSwatch(hex, new SolidColorBrush(Color.Parse(hex)))).ToArray();
    public bool IsCustomAccentMode => CanCustomizeAccent && AccentMode == AccentSource.Custom;
    public bool IsSystemAccentAvailable => ThemeAccentResolver.GetSystemAccentColor() is not null;
    public bool HasAccentHint => AccentHint.Length > 0;

    public string AccentHint => !CanCustomizeAccent
        ? "Switch to the Default theme to use a system or custom accent color."
        : AccentMode == AccentSource.System && !IsSystemAccentAvailable
            ? "System accent unavailable here; using default blue."
            : string.Empty;

    public string EffectiveAccentHex
    {
        get
        {
            if (!IsDefaultPreset) return Preset.Accent;
            if (AccentMode == AccentSource.Custom) return CustomAccent;
            if (AccentMode == AccentSource.System && ThemeAccentResolver.GetSystemAccentColor() is { } system)
            {
                return $"#{system.R:X2}{system.G:X2}{system.B:X2}";
            }

            return "#0064FA";
        }
    }

    public AccentSource AccentMode
    {
        get => _accentMode;
        set
        {
            if (!SetProperty(ref _accentMode, value)) return;
            SaveSettings(_settings with { AccentMode = value });
            OnPropertyChanged(nameof(IsCustomAccentMode));
            OnPropertyChanged(nameof(AccentHint));
            OnPropertyChanged(nameof(HasAccentHint));
            OnPropertyChanged(nameof(EffectiveAccentHex));
        }
    }

    public string CustomAccent
    {
        get => _customAccent;
        set
        {
            var normalized = ThemeAccentResolver.NormalizeHex(value, _customAccent);
            if (!SetProperty(ref _customAccent, normalized)) return;
            SaveSettings(_settings with { CustomAccent = normalized });
            OnPropertyChanged(nameof(EffectiveAccentHex));
        }
    }

    public string CustomAccentDraft
    {
        get => _customAccentDraft;
        set => SetProperty(ref _customAccentDraft, value);
    }

    public ICommand SaveCustomAccentCommand { get; }
    public ICommand SelectAccentSwatchCommand { get; }
    public ICommand UseDefaultThemeCommand { get; }

    private void SaveCustomAccent()
    {
        if (!ThemeAccentResolver.TryParseHexColor(CustomAccentDraft, out var color))
        {
            ShowStatusError("Enter a hex color like #0064FA.");
            return;
        }

        var normalized = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        CustomAccent = normalized;
        CustomAccentDraft = normalized;
        AccentMode = AccentSource.Custom;
        ClearStatusError();
    }

    private void SelectAccentSwatch(string? hex)
    {
        if (!ThemeAccentResolver.TryParseHexColor(hex, out var color))
        {
            return;
        }

        var normalized = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        CustomAccent = normalized;
        CustomAccentDraft = normalized;
        AccentMode = AccentSource.Custom;
        ClearStatusError();
    }

    public bool ThemesOpen
    {
        get => _themesOpen;
        set
        {
            if (value)
            {
                ThemeFilter = "";
            }
            if (!SetProperty(ref _themesOpen, value)) return;
            RefreshGallery();
        }
    }
}
