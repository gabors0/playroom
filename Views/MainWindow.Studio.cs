using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using playroom.Models;
using playroom.Services;
using playroom.ViewModels;

namespace playroom.Views;

/// <summary>Palette resources, drop targets and clipboard actions for the desktop shell.</summary>
public partial class MainWindow
{
    private void InitializeStudio()
    {
        ActualThemeVariantChanged += (_, _) => ApplyPalette();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnStudioDragOver);
        AddHandler(DragDrop.DropEvent, OnStudioDrop);
    }

    private void ApplyPalette()
    {
        if (_viewModel == null) return;
        var preset = _viewModel.Preset;
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        var color = Color.Parse(dark ? preset.Bright : preset.Accent);
        var glow = Color.Parse(preset.Glow);
        var ink = Color.Parse(preset.Ink);
        static Color Mix(string source, Color tint, double ratio)
        {
            var c = Color.Parse(source);
            byte Blend(byte a, byte b) => (byte)(a + (b - a) * ratio);
            return Color.FromRgb(Blend(c.R, tint.R), Blend(c.G, tint.G), Blend(c.B, tint.B));
        }
        void Brush(string key, Color value) => Resources[key] = new SolidColorBrush(value);
        Brush("StudioBase", Mix(dark ? "#101017" : "#F6F7FB", color, dark ? .035 : .044));
        Brush("StudioPanel", Mix(dark ? "#1A1A23" : "#FFFFFF", color, dark ? .024 : 0));
        Brush("StudioLine", Mix(dark ? "#30303B" : "#ECEEF5", color, .055));
        Brush("StudioTint", Mix(dark ? "#1C1C29" : "#FFFFFF", color, dark ? .15 : .095));
        Brush("StudioAccent", color);
        Brush("StudioOnAccent", Color.Parse(dark ? "#121522" : "#FFFFFF"));
        Brush("SemiColorPrimary", color);
        Brush("StudioGlow", Color.Parse(preset.Bright));
        Resources["StudioStage"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, .1, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, .9, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new(Mix("#0C1026", ink, .72), 0), new(ink, .42), new(glow, 1)
            }
        };
    }

    private void OnThemesClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel != null) _viewModel.ThemesOpen = !_viewModel.ThemesOpen;
    }

    private void DismissDiscovery(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel != null) _viewModel.DiscoverOpen = false;
    }

    private async void OnOpenSpotify(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SpotifyShare link } || SpotifyShare.Parse(link.Url) != link.Url) return;
        await OpenLinkAsync((Button)sender, link.Url);
    }

    private async void OnPreviewMatch(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: VideoMatch match } ||
            _viewModel?.Matches.Contains(match) != true) return;
        await OpenLinkAsync((Button)sender, match.Url);
    }

    private async System.Threading.Tasks.Task OpenLinkAsync(Button button, string url)
    {
        try
        {
            if (await Launcher.LaunchUriAsync(new Uri(url))) return;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        if (await TryCopyTextAsync(url))
        {
            var label = button.Content;
            button.Content = "Link copied";
            await System.Threading.Tasks.Task.Delay(1600);
            button.Content = label;
        }
    }

    private void OnThemeGroupClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel != null) _viewModel.ColorGallery = sender is Button { Tag: "colors" };
    }

    private void OnDismissError(object? sender, RoutedEventArgs e) => _viewModel?.ClearStatusError();

    private void DismissThemes(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel != null) _viewModel.ThemesOpen = false;
    }

    private async void OnInviteClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button && _viewModel is { InviteLink.Length: > 0 } vm &&
            await TryCopyTextAsync(vm.InviteLink))
        {
            button.Content = "Link copied";
            await System.Threading.Tasks.Task.Delay(1600);
            button.Content = "Copy invite link";
        }
    }

    private void OnStudioDragOver(object? sender, DragEventArgs e)
    {
        var allowed = _viewModel?.CanAddMedia == true && e.DataTransfer.Contains(DataFormat.File) ||
            e.DataTransfer.Contains(DataFormat.Text);
        e.DragEffects = allowed ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnStudioDrop(object? sender, DragEventArgs e)
    {
        if (_viewModel is not { } vm) return;
        e.Handled = true;
        var paths = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>()
            .Select(f => f.TryGetLocalPath()).OfType<string>().ToArray();
        if (paths is { Length: > 0 } && vm.CanAddMedia)
        {
            await vm.AddLocalFilesAsync(paths);
            return;
        }

        if (e.DataTransfer.TryGetText()?.Trim() is not { Length: > 0 and <= 2048 } text) return;
        if (text.StartsWith("playroom://", StringComparison.OrdinalIgnoreCase) && !vm.IsUserInRoom)
        {
            vm.JoinForm = true;
            vm.JoinInput = text;
            SelectSection(Section.Room);
        }
        else if (vm.CanAddMedia && (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase)))
        {
            vm.LinkDraft = text;
            FocusQueue();
        }
    }
}
