using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using playroom.Models;
using playroom.Services;
using playroom.ViewModels;

namespace playroom.Views;

/// <summary>Palette resources, drop targets and clipboard actions for the desktop shell.</summary>
public partial class MainWindow
{
    private IPlatformSettings? _platformSettings;
    private readonly HashSet<Button> _copiedLinkButtons = [];

    private void InitializeStudio()
    {
        ActualThemeVariantChanged += OnStudioThemeVariantChanged;
        _platformSettings = Application.Current?.PlatformSettings;
        if (_platformSettings is not null)
        {
            _platformSettings.ColorValuesChanged += OnPlatformColorValuesChanged;
        }

        Closed += OnStudioClosed;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnStudioDragOver);
        AddHandler(DragDrop.DropEvent, OnStudioDrop);
    }

    private void OnStudioClosed(object? sender, EventArgs e)
    {
        ActualThemeVariantChanged -= OnStudioThemeVariantChanged;
        if (_platformSettings is not null)
        {
            _platformSettings.ColorValuesChanged -= OnPlatformColorValuesChanged;
            _platformSettings = null;
        }

        Closed -= OnStudioClosed;
    }

    private void OnStudioThemeVariantChanged(object? sender, EventArgs e) => ApplyPalette();

    private void OnPlatformColorValuesChanged(object? sender, PlatformColorValues e)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplySystemColorValuesChanged();
        }
        else
        {
            Dispatcher.UIThread.Post(ApplySystemColorValuesChanged);
        }
    }

    private void ApplySystemColorValuesChanged()
    {
        _viewModel?.RefreshSystemAccent();
        ApplyPalette();
    }

    private void ApplyPalette()
    {
        if (_viewModel == null) return;
        var preset = _viewModel.Preset;
        var dark = ActualThemeVariant == ThemeVariant.Dark || _viewModel.IsAmoledBlack;
        // palette colors carry a dark-mode variant; system and custom accents override it
        var usePaletteColor = _viewModel.AccentMode == AccentSource.Default && !_viewModel.IsDefaultPreset;
        Color? accentOverride = _viewModel.AccentMode switch
        {
            AccentSource.System => ThemeAccentResolver.GetSystemAccentColor(),
            AccentSource.Custom when ThemeAccentResolver.TryParseHexColor(_viewModel.CustomAccent, out var custom) => custom,
            _ => null,
        };

        DokiPaletteColors? dokiPalette = _viewModel.IsDokiTheme && _viewModel.SelectedDokiTheme is { } doki
            ? new DokiPaletteColors(
                doki.Dark,
                Color.Parse(doki.Accent),
                Color.Parse(doki.BaseBackground),
                Color.Parse(doki.HeaderColor),
                Color.Parse(doki.SecondaryBackground),
                Color.Parse(doki.BorderColor),
                Color.Parse(doki.ForegroundColor),
                Color.Parse(doki.InfoForeground))
            : null;

        var input = new ThemePaletteInput(
            IsDark: dark,
            IsBlack: _viewModel.IsAmoledBlack,
            UseAccentOverride: !usePaletteColor,
            AccentOverride: accentOverride,
            PresetAccent: Color.Parse(preset.Accent),
            PresetBright: Color.Parse(preset.Bright),
            PresetInk: default,
            PresetGlow: default,
            HasBackgroundImage: _viewModel.HasWindowBackgroundImage,
            DokiPalette: dokiPalette,
            BackgroundOpacity: _viewModel.BackgroundOpacity);

        ThemeResourceApplier.Apply(this, input);
    }

    // the Image option reuses the remembered file, or asks for one the first time
    private async void OnBackgroundImageClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null) return;
        if (_viewModel.CanReuseCustomBackground)
        {
            _viewModel.Background = BackgroundSource.Image;
            return;
        }

        await ChooseBackgroundImageAsync();
        // a canceled picker leaves the previous choice, so put the radio buttons back on it
        _viewModel.RefreshBackgroundSelection();
    }

    private async void OnChooseBackgroundImageClick(object? sender, RoutedEventArgs e) => await ChooseBackgroundImageAsync();

    private async Task ChooseBackgroundImageAsync()
    {
        if (_viewModel is null || StorageProvider is not { } storageProvider)
        {
            return;
        }

        var imageType = new FilePickerFileType("Images")
        {
            Patterns = DokiThemeService.SupportedImageExtensions.Select(ext => $"*{ext}").ToArray(),
        };

        var files = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose background image",
            AllowMultiple = false,
            FileTypeFilter = [imageType, FilePickerFileTypes.All],
        });

        var localPath = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(localPath))
        {
            _viewModel.SetCustomBackground(localPath);
        }
    }

    private void DismissDiscovery(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel != null) _viewModel.DiscoverOpen = false;
    }

    private async void OnAddMatchVideoQualityClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string quality } menuItem || _viewModel is not { } vm) return;
        var match = menuItem.CommandParameter as VideoMatch ?? menuItem.DataContext switch
        {
            VideoMatch m => m,
            VideoMatchViewModel item => item.Match,
            _ => null
        };
        if (match == null) return;
        await vm.AddMatchAsVideoAtQualityAsync(match, quality);
    }

    private const string GitHubUrl = "https://github.com/gabors0/playroom";

    private async void OnOpenGitHubClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button) await OpenLinkAsync(button, GitHubUrl);
    }

    private async void OnOpenUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || _viewModel is not { HasUpdateAvailable: true } vm) return;
        if (vm.UpdateOpensLink) await OpenLinkAsync(button, vm.UpdateReleaseUrl);
        else vm.UpdateActionCommand.Execute(null);
    }

    private async void OnPreviewMatch(object? sender, RoutedEventArgs e)
    {
        var match = sender switch
        {
            Button { DataContext: VideoMatch m } => m,
            Button { DataContext: VideoMatchViewModel vm } => vm.Match,
            _ => null
        };
        if (sender is not Button button || match == null || _viewModel?.Matches.Contains(match) != true) return;
        await OpenLinkAsync(button, match.Url);
    }

    private async System.Threading.Tasks.Task OpenLinkAsync(Button button, string url)
    {
        try
        {
            if (await Launcher.LaunchUriAsync(new Uri(url))) return;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        if (await TryCopyTextAsync(url) && _copiedLinkButtons.Add(button))
        {
            var label = button.Content;
            button.Content = "Link copied";
            try
            {
                await System.Threading.Tasks.Task.Delay(1600);
            }
            finally
            {
                button.Content = label;
                _copiedLinkButtons.Remove(button);
            }
        }
    }

    private void OnDismissError(object? sender, RoutedEventArgs e) => _viewModel?.ClearStatusError();

    private void OnStudioDragOver(object? sender, DragEventArgs e)
    {
        var allowed = _viewModel is { HasPendingConfirmation: false, CanAddMedia: true } &&
                      (e.DataTransfer.Contains(DataFormat.File) || e.DataTransfer.Contains(DataFormat.Text));
        e.DragEffects = allowed ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnStudioDrop(object? sender, DragEventArgs e)
    {
        if (_viewModel is not { HasPendingConfirmation: false } vm) return;
        e.Handled = true;
        var paths = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>()
            .Select(f => f.TryGetLocalPath()).OfType<string>().ToArray();
        if (paths is { Length: > 0 } && vm.CanAddMedia)
        {
            await vm.AddLocalFilesAsync(paths);
            return;
        }

        TryAcceptDroppedText(e.DataTransfer.TryGetText());
    }

    internal bool TryAcceptDroppedText(string? rawText)
    {
        if (_viewModel is not { HasPendingConfirmation: false, CanAddMedia: true } vm) return false;
        if (rawText?.Trim() is not { Length: > 0 and <= 2048 } text) return false;
        if (!IsDroppableLink(text)) return false;
        vm.LinkDraft = text;
        FocusQueue();
        return true;
    }

    internal static bool IsDroppableLink(string text) =>
        text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
        text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        text.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase);
}
