using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>A selectable quick accent swatch for Settings.</summary>
public sealed class AccentSwatch(string hex) : ViewModelBase
{
    private bool _isSelected;

    public string Hex { get; } = hex;
    public IBrush Brush { get; } = new SolidColorBrush(Color.Parse(hex));
    public IBrush CheckBrush { get; } = new SolidColorBrush(ThemeAccentResolver.ContrastingForeground(Color.Parse(hex)));

    public bool IsSelected
    {
        get => _isSelected;
        internal set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>A named single-color palette selectable in Settings.</summary>
public sealed class StudioPreset(string name, string accent, string bright) : ViewModelBase
{
    private bool _isSelected;

    public string Name { get; } = name;
    public string Accent { get; } = accent;
    public string Bright { get; } = bright;
    public IBrush Swatch { get; } = new SolidColorBrush(Color.Parse(accent));
    public IBrush CheckBrush { get; } = new SolidColorBrush(ThemeAccentResolver.ContrastingForeground(Color.Parse(accent)));

    public bool IsSelected
    {
        get => _isSelected;
        internal set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>Local appearance preferences. Theme selections stay on this device.</summary>
public partial class MainWindowViewModel
{
    public StudioPreset[] Presets { get; } =
    [
        new("Default", "#0064FA", "#54A9FF"),
        new("Iris", "#6646D7", "#BDABFF"),
        new("Lagoon", "#006E82", "#57D7E8"),
        new("Amber", "#AC5209", "#FFBE6C"),
        new("Graphite", "#384659", "#C3CEDE"),
        .. ColorPresets.Create()
    ];

    private StudioPreset _preset = null!;
    private ICommand? _selectPresetCommand;

    // selects a single-color palette from the inline swatch row
    public ICommand SelectPresetCommand => _selectPresetCommand ??= new RelayCommand<StudioPreset>(p =>
    {
        if (p == null) return;
        SelectedDokiTheme = null;
        Preset = p;
    });

    public StudioPreset Preset
    {
        get => _preset;
        set
        {
            if (value == null || !SetProperty(ref _preset, value)) return;
            SaveSettings(_settings with { Preset = value.Name });
            UpdateSwatchSelections();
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
    public bool CanCustomizeAccent => IsDefaultPreset && !HasDokiTheme;
    public IReadOnlyList<AccentSource> AccentModes { get; } = Enum.GetValues<AccentSource>();
    public string[] QuickAccentSwatches => ThemeAccentResolver.QuickSwatches;
    public AccentSwatch[] AccentSwatches { get; } = ThemeAccentResolver.QuickSwatches
        .Select(hex => new AccentSwatch(hex)).ToArray();
    public bool IsCustomAccentMode => CanCustomizeAccent && AccentMode == AccentSource.Custom;
    public bool IsSystemAccentAvailable => ThemeAccentResolver.GetSystemAccentColor() is not null;
    public bool HasAccentHint => AccentHint.Length > 0;

    public string AccentHint => HasDokiTheme
        ? "Clear the Doki theme or switch to Default to use a system or custom accent color."
        : !IsDefaultPreset
            ? "Switch to the Default theme to use a system or custom accent color."
            : AccentMode == AccentSource.System && !IsSystemAccentAvailable
                ? "System accent unavailable here; using default blue."
                : string.Empty;

    public string EffectiveAccentHex
    {
        get
        {
            if (SelectedDokiTheme is { } doki) return doki.Accent;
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
            UpdateSwatchSelections();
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
            UpdateSwatchSelections();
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

    // keeps the active ring and checkmark in sync across palette and accent swatch circles
    internal void UpdateSwatchSelections()
    {
        foreach (var preset in Presets)
        {
            preset.IsSelected = !HasDokiTheme && ReferenceEquals(preset, _preset);
        }

        foreach (var swatch in AccentSwatches)
        {
            swatch.IsSelected = IsCustomAccentMode &&
                string.Equals(swatch.Hex, _customAccent, StringComparison.OrdinalIgnoreCase);
        }
    }
}
