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

/// <summary>A named accent color selectable in Settings.</summary>
public sealed class StudioPreset(string name, string accent) : ViewModelBase
{
    private bool _isSelected;

    public string Name { get; } = name;
    public string Accent { get; } = accent;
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
    // the three colors in Assets/playroom.svg
    public StudioPreset[] Presets { get; } =
    [
        new(AppSettings.DefaultPreset, AppSettings.DefaultAccent),
        new("Pink", "#FF3287"),
        new("Yellow", "#FECA01"),
    ];

    // the whole accent row in display order: system, logo colors, custom
    private object[]? _accentChoices;
    public object[] AccentChoices => _accentChoices ??= [new SystemAccentOption(), .. Presets, new CustomAccentOption()];

    private StudioPreset _preset = null!;
    private ICommand? _selectPresetCommand;

    // picks a logo color as the accent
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

    // accent state: a logo color (Default), the system accent, or a custom hex
    private AccentSource _accentMode;
    private string _customAccent = AppSettings.DefaultAccent;
    private string _customAccentDraft = AppSettings.DefaultAccent;
    private HsvColor _customAccentDraftColor = Color.Parse(AppSettings.DefaultAccent).ToHsv();
    private bool _isCustomAccentEditorOpen;

    public bool IsAmoledBlack => ThemePreference == ThemePreference.Black;
    public bool IsDokiTheme => ThemePreference == ThemePreference.Doki;
    public bool ShowsAccentPicker => !IsDokiTheme;
    public bool IsSystemAccentSelected => AccentMode == AccentSource.System;
    public bool IsCustomAccentSelected => AccentMode == AccentSource.Custom;
    public bool IsSystemAccentAvailable => ThemeAccentResolver.GetSystemAccentColor() is not null;

    // the system circle shows the OS accent, or the logo blue when the OS has none
    private Color SystemAccentColor => ThemeAccentResolver.GetSystemAccentColor() ?? Color.Parse(AppSettings.DefaultAccent);
    public IBrush SystemAccentBrush => new SolidColorBrush(SystemAccentColor);
    public IBrush SystemAccentCheckBrush => new SolidColorBrush(ThemeAccentResolver.ContrastingForeground(SystemAccentColor));

    public string SystemAccentTip => IsSystemAccentAvailable ? "System accent" : "System accent (unavailable here, uses playroom blue)";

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

            return AccentMode == AccentSource.Default ? Preset.Accent : AppSettings.DefaultAccent;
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
        set
        {
            if (!SetProperty(ref _customAccentDraft, value)) return;
            // a complete hex moves the picker; half-typed text leaves it alone
            if (ThemeAccentResolver.TryParseHexColor(value, out var color) && color != _customAccentDraftColor.ToRgb())
            {
                SetCustomAccentDraftColor(color.ToHsv());
            }
        }
    }

    // the picker's color; kept as HSV so the hue survives black, white and gray
    public HsvColor CustomAccentDraftColor
    {
        get => _customAccentDraftColor;
        set
        {
            if (!SetCustomAccentDraftColor(value)) return;
            var color = value.ToRgb();
            CustomAccentDraft = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        }
    }

    public IBrush CustomAccentDraftBrush => new SolidColorBrush(_customAccentDraftColor.ToRgb());

    private bool SetCustomAccentDraftColor(HsvColor color)
    {
        if (!SetProperty(ref _customAccentDraftColor, color, nameof(CustomAccentDraftColor))) return false;
        OnPropertyChanged(nameof(CustomAccentDraftBrush));
        return true;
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
    public bool IsThemeGray => ThemePreference == ThemePreference.Gray;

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
            ShowStatusError("Enter a hex color like #03B6FE.");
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
        OnPropertyChanged(nameof(IsThemeGray));
        OnPropertyChanged(nameof(EffectiveAccentHex));
    }

    // refreshes every property derived from the accent choice
    private void OnAccentChanged()
    {
        UpdateSwatchSelections();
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
