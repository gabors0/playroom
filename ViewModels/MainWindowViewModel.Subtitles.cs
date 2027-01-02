using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>One font choice in the subtitle font picker.</summary>
public sealed record SubtitleFontOption(string Value, string Label);

/// <summary>The custom hex circle in the subtitle background row.</summary>
public sealed class CustomSubtitleBackgroundOption;

/// <summary>One named subtitle background color swatch.</summary>
public sealed class SubtitleColorPreset(string name, string hex) : ViewModelBase
{
    private bool _isSelected;

    public string Name { get; } = name;
    public string Hex { get; } = hex;
    public IBrush Swatch { get; } = new SolidColorBrush(Color.Parse(hex));
    public IBrush CheckBrush { get; } = new SolidColorBrush(ThemeAccentResolver.ContrastingForeground(Color.Parse(hex)));

    public bool IsSelected
    {
        get => _isSelected;
        internal set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>Local subtitle appearance preferences (size, font, background color and opacity).</summary>
public partial class MainWindowViewModel
{
    private static readonly SubtitleFontOption DefaultSubtitleFontOption = new(AppSettings.DefaultSubtitleFont, "Default");

    public SubtitleColorPreset[] SubtitleBackgroundPresets { get; } =
    [
        new("Black", "#000000"),
        new("Charcoal", "#1E242E"),
        new("Slate", "#334155"),
        new("Navy", "#0F172A"),
        new("Crimson", "#450A0A"),
        new("Forest", "#052E16"),
        new("Amber", "#451A03"),
        new("White", "#FFFFFF"),
    ];

    private object[]? _subtitleBackgroundChoices;
    public object[] SubtitleBackgroundChoices =>
        _subtitleBackgroundChoices ??= [.. SubtitleBackgroundPresets, new CustomSubtitleBackgroundOption()];

    public IReadOnlyList<SubtitleFontOption> SubtitleFonts { get; private set; } = [DefaultSubtitleFontOption];

    // local text-subtitle scale percentage applied to LibVLC (50% to 200%, default 100%)
    private int _subtitleScale = AppSettings.DefaultSubtitleScale;
    private string _subtitleFont = AppSettings.DefaultSubtitleFont;
    private SubtitleFontOption _selectedSubtitleFont = DefaultSubtitleFontOption;
    private string _subtitleBackgroundColor = AppSettings.DefaultSubtitleBackgroundColor;
    private int _subtitleBackgroundOpacity = AppSettings.DefaultSubtitleBackgroundOpacity;
    private string _customSubtitleBackgroundDraft = AppSettings.DefaultSubtitleBackgroundColor;
    private bool _isCustomSubtitleBackgroundEditorOpen;

    private RelayCommand _resetSubtitleScaleCommand = null!;
    private RelayCommand _resetSubtitleStyleCommand = null!;

    public ICommand ResetSubtitleScaleCommand => _resetSubtitleScaleCommand;
    public ICommand ResetSubtitleStyleCommand => _resetSubtitleStyleCommand;
    public ICommand SelectSubtitleBackgroundColorCommand { get; private set; } = null!;
    public ICommand ToggleCustomSubtitleBackgroundEditorCommand { get; private set; } = null!;
    public ICommand SaveCustomSubtitleBackgroundCommand { get; private set; } = null!;

    public double SubtitleScale
    {
        get => _subtitleScale;
        set
        {
            var clamped = Math.Clamp((int)Math.Round(value), AppSettings.MinSubtitleScale, AppSettings.MaxSubtitleScale);
            if (SetProperty(ref _subtitleScale, clamped))
            {
                CommitSubtitleSettings();
                OnPropertyChanged(nameof(SubtitleScaleText));
                OnPropertyChanged(nameof(SubtitlePreviewFontSize));
                NotifySubtitleResetState();
            }
        }
    }

    public string SubtitleScaleText => $"{_subtitleScale}%";

    public bool CanResetSubtitleScale => _subtitleScale != AppSettings.DefaultSubtitleScale;

    public string SubtitleFont
    {
        get => _subtitleFont;
        set
        {
            var normalized = SubtitleStyle.NormalizeFont(value);
            if (SetProperty(ref _subtitleFont, normalized))
            {
                SyncSelectedSubtitleFont(normalized);
                CommitSubtitleSettings();
                OnPropertyChanged(nameof(SubtitlePreviewFontFamily));
                NotifySubtitleResetState();
            }
        }
    }

    public SubtitleFontOption? SelectedSubtitleFont
    {
        get => _selectedSubtitleFont;
        set
        {
            var target = value ?? DefaultSubtitleFontOption;
            if (!SetProperty(ref _selectedSubtitleFont, target))
            {
                return;
            }

            if (!string.Equals(_subtitleFont, target.Value, StringComparison.Ordinal))
            {
                SubtitleFont = target.Value;
            }
        }
    }

    public string SubtitleBackgroundColor
    {
        get => _subtitleBackgroundColor;
        set
        {
            var normalized = ThemeAccentResolver.NormalizeHex(value, _subtitleBackgroundColor);
            if (SetProperty(ref _subtitleBackgroundColor, normalized))
            {
                UpdateSubtitleBackgroundSwatchSelections();
                CommitSubtitleSettings();
                NotifySubtitleBackgroundColorProperties();
                NotifySubtitleResetState();
            }
        }
    }

    public double SubtitleBackgroundOpacity
    {
        get => _subtitleBackgroundOpacity;
        set
        {
            var clamped = Math.Clamp(
                (int)Math.Round(value),
                AppSettings.MinSubtitleBackgroundOpacity,
                AppSettings.MaxSubtitleBackgroundOpacity);
            if (SetProperty(ref _subtitleBackgroundOpacity, clamped))
            {
                CommitSubtitleSettings();
                OnPropertyChanged(nameof(SubtitleBackgroundOpacityText));
                OnPropertyChanged(nameof(SubtitlePreviewBackgroundBrush));
                NotifySubtitleResetState();
            }
        }
    }

    public string SubtitleBackgroundOpacityText => $"{_subtitleBackgroundOpacity}%";

    public string CustomSubtitleBackgroundDraft
    {
        get => _customSubtitleBackgroundDraft;
        set => SetProperty(ref _customSubtitleBackgroundDraft, value);
    }

    public bool IsCustomSubtitleBackgroundEditorOpen
    {
        get => _isCustomSubtitleBackgroundEditorOpen;
        set => SetProperty(ref _isCustomSubtitleBackgroundEditorOpen, value);
    }

    public bool IsCustomSubtitleBackgroundSelected =>
        !SubtitleBackgroundPresets.Any(p => string.Equals(p.Hex, _subtitleBackgroundColor, StringComparison.OrdinalIgnoreCase));

    public IBrush SubtitleBackgroundSwatchBrush =>
        new SolidColorBrush(Color.Parse(_subtitleBackgroundColor));

    public IBrush SubtitleBackgroundCustomCheckBrush =>
        new SolidColorBrush(ThemeAccentResolver.ContrastingForeground(Color.Parse(_subtitleBackgroundColor)));

    public FontFamily SubtitlePreviewFontFamily =>
        string.IsNullOrEmpty(_subtitleFont) ? FontFamily.Default : new FontFamily(_subtitleFont);

    public double SubtitlePreviewFontSize =>
        Math.Round(14.0 * _subtitleScale / 100.0, 1);

    public IBrush SubtitlePreviewBackgroundBrush
    {
        get
        {
            var rgb = Color.Parse(_subtitleBackgroundColor);
            var alpha = (byte)Math.Round(_subtitleBackgroundOpacity * 255.0 / 100.0);
            return new SolidColorBrush(Color.FromArgb(alpha, rgb.R, rgb.G, rgb.B));
        }
    }

    public bool CanResetSubtitleStyle =>
        _subtitleScale != AppSettings.DefaultSubtitleScale ||
        !string.Equals(_subtitleFont, AppSettings.DefaultSubtitleFont, StringComparison.Ordinal) ||
        !string.Equals(_subtitleBackgroundColor, AppSettings.DefaultSubtitleBackgroundColor, StringComparison.OrdinalIgnoreCase) ||
        _subtitleBackgroundOpacity != AppSettings.DefaultSubtitleBackgroundOpacity;

    internal SubtitleStyle CurrentSubtitleStyle =>
        new SubtitleStyle(_subtitleScale, _subtitleFont, _subtitleBackgroundColor, _subtitleBackgroundOpacity).Normalize();

    private void InitializeSubtitles()
    {
        _subtitleScale = _settings.SubtitleScale;
        _subtitleFont = _settings.SubtitleFont;
        _subtitleBackgroundColor = _settings.SubtitleBackgroundColor;
        _subtitleBackgroundOpacity = _settings.SubtitleBackgroundOpacity;
        _customSubtitleBackgroundDraft = _subtitleBackgroundColor;

        SubtitleFonts = LoadSubtitleFonts(_subtitleFont);
        SyncSelectedSubtitleFont(_subtitleFont);
        UpdateSubtitleBackgroundSwatchSelections();

        _resetSubtitleScaleCommand = new RelayCommand(
            () => SubtitleScale = AppSettings.DefaultSubtitleScale,
            () => CanResetSubtitleScale);
        _resetSubtitleStyleCommand = new RelayCommand(
            ResetSubtitleStyle,
            () => CanResetSubtitleStyle);
        SelectSubtitleBackgroundColorCommand = new RelayCommand<SubtitleColorPreset>(SelectSubtitleBackgroundPreset);
        ToggleCustomSubtitleBackgroundEditorCommand = new RelayCommand(() =>
        {
            IsCustomSubtitleBackgroundEditorOpen = !IsCustomSubtitleBackgroundEditorOpen;
            if (IsCustomSubtitleBackgroundEditorOpen)
            {
                CustomSubtitleBackgroundDraft = _subtitleBackgroundColor;
            }
        });
        SaveCustomSubtitleBackgroundCommand = new RelayCommand(SaveCustomSubtitleBackground);
    }

    private void SelectSubtitleBackgroundPreset(SubtitleColorPreset? preset)
    {
        if (preset is null)
        {
            return;
        }

        IsCustomSubtitleBackgroundEditorOpen = false;
        ApplySubtitleBackgroundChoice(preset.Hex);
    }

    private void SaveCustomSubtitleBackground()
    {
        if (!ThemeAccentResolver.TryParseHexColor(CustomSubtitleBackgroundDraft, out var color))
        {
            ShowStatusError("Enter a hex color like #000000.");
            return;
        }

        var normalized = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        CustomSubtitleBackgroundDraft = normalized;
        IsCustomSubtitleBackgroundEditorOpen = false;
        ClearStatusError();
        ApplySubtitleBackgroundChoice(normalized);
    }

    // selecting a background color while opacity is 0% makes it immediately visible at a sensible default
    private void ApplySubtitleBackgroundChoice(string normalizedHex)
    {
        var colorChanged = SetProperty(ref _subtitleBackgroundColor, normalizedHex, nameof(SubtitleBackgroundColor));
        var opacityChanged = _subtitleBackgroundOpacity == 0 &&
                             SetProperty(
                                 ref _subtitleBackgroundOpacity,
                                 AppSettings.DefaultEnabledSubtitleBackgroundOpacity,
                                 nameof(SubtitleBackgroundOpacity));

        if (!colorChanged && !opacityChanged)
        {
            return;
        }

        if (colorChanged)
        {
            UpdateSubtitleBackgroundSwatchSelections();
            NotifySubtitleBackgroundColorProperties();
        }

        if (opacityChanged)
        {
            OnPropertyChanged(nameof(SubtitleBackgroundOpacityText));
            if (!colorChanged)
            {
                OnPropertyChanged(nameof(SubtitlePreviewBackgroundBrush));
            }
        }

        CommitSubtitleSettings();
        NotifySubtitleResetState();
    }

    private void ResetSubtitleStyle()
    {
        var changed = false;
        if (SetProperty(ref _subtitleScale, AppSettings.DefaultSubtitleScale, nameof(SubtitleScale)))
        {
            OnPropertyChanged(nameof(SubtitleScaleText));
            OnPropertyChanged(nameof(SubtitlePreviewFontSize));
            changed = true;
        }

        if (SetProperty(ref _subtitleFont, AppSettings.DefaultSubtitleFont, nameof(SubtitleFont)))
        {
            SyncSelectedSubtitleFont(_subtitleFont);
            OnPropertyChanged(nameof(SubtitlePreviewFontFamily));
            changed = true;
        }

        if (SetProperty(ref _subtitleBackgroundColor, AppSettings.DefaultSubtitleBackgroundColor, nameof(SubtitleBackgroundColor)))
        {
            UpdateSubtitleBackgroundSwatchSelections();
            NotifySubtitleBackgroundColorProperties();
            changed = true;
        }

        if (SetProperty(ref _subtitleBackgroundOpacity, AppSettings.DefaultSubtitleBackgroundOpacity, nameof(SubtitleBackgroundOpacity)))
        {
            OnPropertyChanged(nameof(SubtitleBackgroundOpacityText));
            OnPropertyChanged(nameof(SubtitlePreviewBackgroundBrush));
            changed = true;
        }

        IsCustomSubtitleBackgroundEditorOpen = false;
        if (changed)
        {
            CommitSubtitleSettings();
            NotifySubtitleResetState();
        }
    }

    private void CommitSubtitleSettings()
    {
        Player?.SetSubtitleStyle(CurrentSubtitleStyle);
        SaveSettings(_settings with
        {
            SubtitleScale = _subtitleScale,
            SubtitleFont = _subtitleFont,
            SubtitleBackgroundColor = _subtitleBackgroundColor,
            SubtitleBackgroundOpacity = _subtitleBackgroundOpacity,
        });
    }

    private void NotifySubtitleBackgroundColorProperties()
    {
        OnPropertyChanged(nameof(IsCustomSubtitleBackgroundSelected));
        OnPropertyChanged(nameof(SubtitleBackgroundSwatchBrush));
        OnPropertyChanged(nameof(SubtitleBackgroundCustomCheckBrush));
        OnPropertyChanged(nameof(SubtitlePreviewBackgroundBrush));
    }

    private void NotifySubtitleResetState()
    {
        OnPropertyChanged(nameof(CanResetSubtitleScale));
        OnPropertyChanged(nameof(CanResetSubtitleStyle));
        _resetSubtitleScaleCommand.NotifyCanExecuteChanged();
        _resetSubtitleStyleCommand.NotifyCanExecuteChanged();
    }

    private void UpdateSubtitleBackgroundSwatchSelections()
    {
        foreach (var preset in SubtitleBackgroundPresets)
        {
            preset.IsSelected = string.Equals(preset.Hex, _subtitleBackgroundColor, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void SyncSelectedSubtitleFont(string fontName)
    {
        var match = SubtitleFonts.FirstOrDefault(f => string.Equals(f.Value, fontName, StringComparison.OrdinalIgnoreCase));
        if (match is null && !string.IsNullOrEmpty(fontName))
        {
            match = new SubtitleFontOption(fontName, fontName);
            SubtitleFonts = [.. SubtitleFonts, match];
            OnPropertyChanged(nameof(SubtitleFonts));
        }

        var next = match ?? DefaultSubtitleFontOption;
        if (!Equals(_selectedSubtitleFont, next))
        {
            _selectedSubtitleFont = next;
            OnPropertyChanged(nameof(SelectedSubtitleFont));
        }
    }

    private static IReadOnlyList<SubtitleFontOption> LoadSubtitleFonts(string savedFont)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();

        try
        {
            var systemFonts = FontManager.Current?.SystemFonts;
            if (systemFonts is not null)
            {
                foreach (var family in systemFonts)
                {
                    var normalized = SubtitleStyle.NormalizeFont(family.Name);
                    if (normalized.Length > 0 && seen.Add(normalized))
                    {
                        names.Add(normalized);
                    }
                }
            }
        }
        catch
        {
            // headless/test environments without a font backend fall back cleanly to Default
        }

        if (!string.IsNullOrEmpty(savedFont) && seen.Add(savedFont))
        {
            names.Add(savedFont);
        }

        names.Sort(StringComparer.OrdinalIgnoreCase);

        var options = new List<SubtitleFontOption>(names.Count + 1) { DefaultSubtitleFontOption };
        foreach (var name in names)
        {
            options.Add(new SubtitleFontOption(name, name));
        }

        return options;
    }
}
