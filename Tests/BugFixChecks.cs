using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using playroom.Views;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Regression checks for visual, layout, and functional bug fixes.</summary>
internal static class BugFixChecks
{
    public static async Task RunAsync(DirectoryInfo directory)
    {
        await CheckSettingsRadioGroupsAcrossLayoutSwitchesAsync(directory);
        await CheckVideoOverlayContrastInLightThemesAsync(directory);
        CheckDisabledSeekTrackVisibility(directory);
    }

    // bug 1: removing explicit GroupName keeps wide and compact SettingsView radio buttons independent
    private static async Task CheckSettingsRadioGroupsAcrossLayoutSwitchesAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug1-radios.json"));
        using var vm = new MainWindowViewModel(() => { }, null, settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            var wideTabs = window.FindControl<TabControl>("WideTabControl")!;
            var wideSettings = window.FindControl<TabItem>("WideSettingsTab")!;
            var compactTabs = window.FindControl<TabControl>("CompactTabControl")!;

            wideTabs.SelectedItem = wideSettings;
            window.UpdateLayout();

            // cross the 800px breakpoint into compact mode and back so both SettingsView trees stay attached
            window.Width = 700;
            await Until(() => compactTabs.IsEffectivelyVisible, "switched to compact settings layout");
            window.UpdateLayout();

            window.Width = 960;
            await Until(() => wideTabs.IsEffectivelyVisible, "switched back to wide settings layout");
            window.UpdateLayout();

            RadioButton FindVisibleRadio(string label) =>
                window.GetVisualDescendants().OfType<RadioButton>()
                    .Single(r => r.IsEffectivelyVisible && Equals(r.Content, label));

            vm.ThemePreference = ThemePreference.Dark;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(FindVisibleRadio("Dark").IsChecked == true &&
                  FindVisibleRadio("Light").IsChecked != true,
                "Dark theme pill remains checked after wide->compact->wide switch");

            vm.ThemePreference = ThemePreference.Doki;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(FindVisibleRadio("Doki").IsChecked == true &&
                  FindVisibleRadio("Dark").IsChecked != true,
                "Doki theme pill remains checked after switching themes");

            vm.Background = BackgroundSource.DokiArtwork;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(FindVisibleRadio("Doki artwork").IsChecked == true &&
                  FindVisibleRadio("None").IsChecked != true,
                "Doki artwork background pill remains checked across duplicated SettingsView");

            vm.Background = BackgroundSource.None;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(FindVisibleRadio("None").IsChecked == true &&
                  FindVisibleRadio("Doki artwork").IsChecked != true,
                "None background pill remains checked across duplicated SettingsView");
        }
        finally
        {
            window.Close();
        }
    }

    // bug 2: inline & fullscreen video overlay controls stay dark and legible across Light, Light Doki, and Background-Image themes
    private static async Task CheckVideoOverlayContrastInLightThemesAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug2-overlay-contrast.json"));
        using var vm = new MainWindowViewModel(() => { }, null, settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            static Color ResolveBrushColor(Control control, string key)
            {
                Check(control.TryFindResource(key, control.ActualThemeVariant, out var value) && value is ISolidColorBrush brush,
                    $"resource '{key}' resolves on {control.GetType().Name} ({control.ActualThemeVariant})");
                return ((ISolidColorBrush)value!).Color;
            }

            static Color CompositeOver(Color fg, Color bg)
            {
                var a = fg.A / 255.0;
                return Color.FromRgb(
                    (byte)Math.Round(fg.R * a + bg.R * (1 - a)),
                    (byte)Math.Round(fg.G * a + bg.G * (1 - a)),
                    (byte)Math.Round(fg.B * a + bg.B * (1 - a)));
            }

            var overlayBg = Color.Parse("#121212");
            var buttonBg = Color.Parse("#0D1020");

            var fullscreenControls = window.FindControl<Panel>("FullscreenControls")!;
            var fullscreenQuality = window.FindControl<ComboBox>("FullscreenQuality")!;
            var fullscreenSeek = window.FindControl<BufferedSlider>("FullscreenSeekSlider")!;
            var inlineVideoBorder = window.GetVisualDescendants().OfType<Border>()
                .First(b => b.Classes.Contains("videoSurface"));
            var inlineQualityCombo = inlineVideoBorder.GetVisualDescendants().OfType<ComboBox>().First();
            var inlineCaptionsButton = inlineVideoBorder.GetVisualDescendants().OfType<Button>()
                .First(b => b.Name == "InlineSubtitleTrackButton");

            var lightDoki = vm.DokiThemes.First(t => !t.Dark);
            var graphite = vm.Presets.Single(p => p.Name == "Graphite");
            var bgPath = CreateTinyPng(directory, "bug2-bg.png");

            // 1. Light + Graphite (dark Light-mode accent)
            vm.ThemePreference = ThemePreference.Light;
            vm.SelectPresetCommand.Execute(graphite);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            void AssertOverlayLegible(string label)
            {
                Check(window.ActualThemeVariant == ThemeVariant.Light, $"{label}: window stays Light");
                Check(inlineQualityCombo.ActualThemeVariant == ThemeVariant.Dark, $"{label}: inline quality ComboBox is Dark");
                Check(inlineCaptionsButton.ActualThemeVariant == ThemeVariant.Dark, $"{label}: inline captions button is Dark");
                Check(fullscreenControls.ActualThemeVariant == ThemeVariant.Dark, $"{label}: fullscreen controls are Dark");
                Check(fullscreenQuality.ActualThemeVariant == ThemeVariant.Dark, $"{label}: fullscreen quality ComboBox is Dark");

                var overlayText = CompositeOver(ResolveBrushColor(inlineQualityCombo, "SemiColorText0"), overlayBg);
                var fsText = CompositeOver(ResolveBrushColor(fullscreenQuality, "SemiColorText0"), overlayBg);
                var overlayPrimary = CompositeOver(ResolveBrushColor(inlineCaptionsButton, "SemiColorPrimary"), buttonBg);
                var fsSliderPrimary = CompositeOver(ResolveBrushColor(fullscreenSeek, "SliderTrackForeground"), overlayBg);
                var overlayBg0 = ResolveBrushColor(fullscreenQuality, "SemiColorBackground0");

                Check(ThemeAccentResolver.ContrastRatio(overlayText, overlayBg) >= 4.5,
                    $"{label}: inline overlay SemiColorText0 contrasts on dark backdrop ({overlayText})");
                Check(ThemeAccentResolver.ContrastRatio(fsText, overlayBg) >= 4.5,
                    $"{label}: fullscreen overlay SemiColorText0 contrasts on dark backdrop ({fsText})");
                Check(ThemeAccentResolver.ContrastRatio(overlayPrimary, buttonBg) >= 4.5,
                    $"{label}: active captions SemiColorPrimary contrasts on dark video button ({overlayPrimary})");
                Check(ThemeAccentResolver.ContrastRatio(fsSliderPrimary, overlayBg) >= 4.5,
                    $"{label}: fullscreen seek SliderTrackForeground contrasts on dark bar ({fsSliderPrimary})");
                // dark overlay SemiColorBackground0 must stay dark (not polluted by Light Doki's light base background)
                Check(ThemeAccentResolver.ContrastRatio(overlayBg0, Colors.White) >= 4.5,
                    $"{label}: dark overlay SemiColorBackground0 stays dark ({overlayBg0})");
            }

            AssertOverlayLegible("Light + Graphite");

            // 2. Light Doki theme
            vm.SelectedDokiTheme = lightDoki;
            vm.ThemePreference = ThemePreference.Doki;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertOverlayLegible($"Light Doki ({lightDoki.Name})");

            // verify main window still received Light Doki's light surface & dark text
            var windowText = ResolveBrushColor(window, "SemiColorText0");
            var windowBg = ResolveBrushColor(window, "SemiColorBackground0");
            Check(ThemeAccentResolver.ContrastRatio(windowText, windowBg) >= 4.5 &&
                  ThemeAccentResolver.ContrastRatio(windowBg, Colors.Black) >= 4.5,
                $"Light Doki ({lightDoki.Name}): main window retains Light Doki background ({windowBg}) and text ({windowText})");

            // 3. Light Doki + custom background image
            vm.SetCustomBackground(bgPath);
            await Until(() => vm.HasWindowBackgroundImage, "Bug 2 custom background loaded");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertOverlayLegible($"Light Doki + Background Image ({lightDoki.Name})");

            // 4. Light + Background Image + dark custom hex accent
            vm.ThemePreference = ThemePreference.Light;
            vm.CustomAccent = "#1E293B";
            vm.AccentMode = AccentSource.Custom;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertOverlayLegible("Light + Background Image + Dark Custom Accent");

            vm.ClearCustomBackgroundCommand.Execute(null);
            vm.ThemePreference = ThemePreference.System;
        }
        finally
        {
            window.Close();
        }
    }

    // bug 3: disabled seek slider track must contrast visibly against the playback toolbar in Dark, Light, Black, and Doki
    private static void CheckDisabledSeekTrackVisibility(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug3-disabled-seek.json"));
        using var vm = new MainWindowViewModel(() => { }, null, settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            static Color CompositeOver(Color fg, Color bg, double extraOpacity = 1.0)
            {
                var a = (fg.A / 255.0) * extraOpacity;
                return Color.FromRgb(
                    (byte)Math.Round(fg.R * a + bg.R * (1 - a)),
                    (byte)Math.Round(fg.G * a + bg.G * (1 - a)),
                    (byte)Math.Round(fg.B * a + bg.B * (1 - a)));
            }

            var seekSlider = window.FindControl<BufferedSlider>("SeekSlider")!;
            Check(!seekSlider.IsEnabled, "SeekSlider starts disabled when queue is empty");

            var themes = new (string Label, ThemePreference Theme, DokiTheme? Doki)[]
            {
                ("Dark", ThemePreference.Dark, null),
                ("Light", ThemePreference.Light, null),
                ("Black", ThemePreference.Black, null),
                ("Doki Dark", ThemePreference.Doki, vm.DokiThemes.First(t => t.Dark)),
                ("Doki Light", ThemePreference.Doki, vm.DokiThemes.First(t => !t.Dark)),
            };

            foreach (var (label, theme, doki) in themes)
            {
                if (doki is not null) vm.SelectedDokiTheme = doki;
                vm.ThemePreference = theme;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                Check(window.TryFindResource("PlayroomToolbarBackground", window.ActualThemeVariant, out var tbVal) &&
                      tbVal is ISolidColorBrush tbBrush, $"{label}: resolved PlayroomToolbarBackground");
                var toolbarColor = ((ISolidColorBrush)tbVal!).Color;

                var increaseButton = seekSlider.GetVisualDescendants().OfType<RepeatButton>()
                    .FirstOrDefault(b => b.Name == "PART_IncreaseButton");
                Check(increaseButton is not null, $"{label}: SeekSlider has PART_IncreaseButton");
                var trackBg = increaseButton!.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(b => b.Name == "TrackBackground");
                Check(trackBg is not null && trackBg.IsEffectivelyVisible && trackBg.Bounds.Width > 50,
                    $"{label}: PART_IncreaseButton TrackBackground exists and spans track ({trackBg?.Bounds.Width:0.#}px)");
                Check(trackBg!.Background is ISolidColorBrush, $"{label}: TrackBackground has a SolidColorBrush");

                // compute effective opacity along ancestors up to SeekSlider
                var opacity = 1.0;
                for (Visual? v = trackBg; v is not null; v = v.GetVisualParent())
                {
                    opacity *= v.Opacity;
                    if (ReferenceEquals(v, seekSlider)) break;
                }

                var rawColor = ((ISolidColorBrush)trackBg.Background!).Color;
                var rendered = CompositeOver(rawColor, toolbarColor, opacity);
                var contrast = ThemeAccentResolver.ContrastRatio(rendered, toolbarColor);
                Check(contrast >= 1.35,
                    $"{label}: disabled seek track contrasts visibly on toolbar (raw={rawColor}, op={opacity:0.##}, rendered={rendered}, bg={toolbarColor}, ratio={contrast:0.##})");
            }

            vm.ThemePreference = ThemePreference.System;
        }
        finally
        {
            window.Close();
        }
    }

    private static string CreateTinyPng(DirectoryInfo directory, string fileName)
    {
        var path = Path.Combine(directory.FullName, fileName);
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        File.WriteAllBytes(path, png);
        return path;
    }
}
