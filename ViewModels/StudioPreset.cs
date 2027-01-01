using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>The system accent circle in the accent row.</summary>
public sealed class SystemAccentOption;

/// <summary>The custom hex accent circle in the accent row.</summary>
public sealed class CustomAccentOption;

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

    // the whole accent row in display order: system, palette colors, custom
    private object[]? _accentChoices;
    public object[] AccentChoices => _accentChoices ??= [new SystemAccentOption(), .. Presets, new CustomAccentOption()];

    private StudioPreset _preset = null!;
    private ICommand? _selectPresetCommand;

    // picks a palette color as the accent
    public ICommand SelectPresetCommand => _selectPresetCommand ??= new RelayCommand<StudioPreset>(p =>
    {
        if (p == null) return;
        Preset = p;
        AccentMode = AccentSource.Default;
    });

    public StudioPreset Preset
    {
        get => _preset;
        set
        {
            if (value == null || !SetProperty(ref _preset, value)) return;
            SaveSettings(_settings with { Preset = value.Name });
            OnAccentChanged();
        }
    }

    // accent state: a palette color (Default), the system accent, or a custom hex
    private AccentSource _accentMode;
    private string _customAccent = "#0064FA";
    private string _customAccentDraft = "#0064FA";
    private bool _isCustomAccentEditorOpen;

    public bool IsDefaultPreset => Preset.Name == "Default";
    public bool IsAmoledBlack => ThemePreference == ThemePreference.Black;
    public bool IsDokiTheme => ThemePreference == ThemePreference.Doki;
    public bool ShowsAccentPicker => !IsDokiTheme;
    public bool IsSystemAccentSelected => AccentMode == AccentSource.System;
    public bool IsCustomAccentSelected => AccentMode == AccentSource.Custom;
    public bool IsSystemAccentAvailable => ThemeAccentResolver.GetSystemAccentColor() is not null;

    // the system circle shows the OS accent, or the default blue when the OS has none
    private Color SystemAccentColor => ThemeAccentResolver.GetSystemAccentColor() ?? Color.Parse("#0064FA");
    public IBrush SystemAccentBrush => new SolidColorBrush(SystemAccentColor);
    public IBrush SystemAccentCheckBrush => new SolidColorBrush(ThemeAccentResolver.ContrastingForeground(SystemAccentColor));

    public string SystemAccentTip => IsSystemAccentAvailable ? "System accent" : "System accent (unavailable here, uses default blue)";

    public string EffectiveAccentHex
    {
        get
        {
            if (IsDokiTheme && SelectedDokiTheme is { } doki) return doki.Accent;
            if (AccentMode == AccentSource.Custom) return CustomAccent;
            if (AccentMode == AccentSource.System && ThemeAccentResolver.GetSystemAccentColor() is { } system)
            {
                return $"#{system.R:X2}{system.G:X2}{system.B:X2}";
            }

            return AccentMode == AccentSource.Default ? Preset.Accent : "#0064FA";
        }
    }

    public AccentSource AccentMode
    {
        get => _accentMode;
        set
        {
            if (!SetProperty(ref _accentMode, value)) return;
            SaveSettings(_settings with { AccentMode = value });
            OnAccentChanged();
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
            OnAccentChanged();
        }
    }

    public string CustomAccentDraft
    {
        get => _customAccentDraft;
        set => SetProperty(ref _customAccentDraft, value);
    }

    public bool IsCustomAccentEditorOpen
    {
        get => _isCustomAccentEditorOpen;
        set => SetProperty(ref _isCustomAccentEditorOpen, value);
    }

    public ICommand SaveCustomAccentCommand { get; private set; } = null!;
    public ICommand SelectSystemAccentCommand { get; private set; } = null!;
    public ICommand ToggleCustomAccentEditorCommand { get; private set; } = null!;
    public ICommand SetThemeCommand { get; private set; } = null!;

    public bool IsThemeSystem => ThemePreference == ThemePreference.System;
    public bool IsThemeLight => ThemePreference == ThemePreference.Light;
    public bool IsThemeDark => ThemePreference == ThemePreference.Dark;

    internal void InitializeAppearanceCommands()
    {
        SaveCustomAccentCommand = new RelayCommand(SaveCustomAccent);
        SelectSystemAccentCommand = new RelayCommand(() => AccentMode = AccentSource.System);
        ToggleCustomAccentEditorCommand = new RelayCommand(() =>
        {
            IsCustomAccentEditorOpen = !IsCustomAccentEditorOpen;
            if (IsCustomAccentEditorOpen) CustomAccentDraft = CustomAccent;
        });
        SetThemeCommand = new RelayCommand<ThemePreference>(theme => ThemePreference = theme);
    }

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
        IsCustomAccentEditorOpen = false;
        ClearStatusError();
    }

    // refreshes every property derived from the theme choice
    private void OnThemeChanged()
    {
        OnPropertyChanged(nameof(IsAmoledBlack));
        OnPropertyChanged(nameof(IsDokiTheme));
        OnPropertyChanged(nameof(ShowsAccentPicker));
        OnPropertyChanged(nameof(IsThemeSystem));
        OnPropertyChanged(nameof(IsThemeLight));
        OnPropertyChanged(nameof(IsThemeDark));
        OnPropertyChanged(nameof(EffectiveAccentHex));
    }

    // refreshes every property derived from the accent choice
    private void OnAccentChanged()
    {
        UpdateSwatchSelections();
        OnPropertyChanged(nameof(IsDefaultPreset));
        OnPropertyChanged(nameof(IsSystemAccentSelected));
        OnPropertyChanged(nameof(IsCustomAccentSelected));
        OnPropertyChanged(nameof(EffectiveAccentHex));
    }

    // refreshes system-accent swatch, checkmark, tooltip, availability and hex when OS color values change
    internal void RefreshSystemAccent()
    {
        OnPropertyChanged(nameof(IsSystemAccentAvailable));
        OnPropertyChanged(nameof(SystemAccentBrush));
        OnPropertyChanged(nameof(SystemAccentCheckBrush));
        OnPropertyChanged(nameof(SystemAccentTip));
        OnPropertyChanged(nameof(EffectiveAccentHex));
    }

    // keeps the active ring and checkmark on exactly one accent circle
    internal void UpdateSwatchSelections()
    {
        foreach (var preset in Presets)
        {
            preset.IsSelected = AccentMode == AccentSource.Default && ReferenceEquals(preset, _preset);
        }
    }
}
