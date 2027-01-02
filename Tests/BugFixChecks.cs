using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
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
        await CheckStatusBarNarrowBoundsAsync(directory);
        CheckRoomViewMinHeightScrollable(directory);
        await CheckSettingsViewNoHorizontalClippingAsync(directory);
        await CheckEmptyQueueTransportDisabledAsync(directory);
        await CheckNarrowVideoHeaderAndSearchModalAsync(directory);
        CheckLightThemeSelectedPillBackground(directory);
        CheckQueueSearchPlaceholderFits(directory);
        await CheckAccessibilityAndTruncationTooltipsAsync(directory);
        await CheckHiddenVideoScreenStopsTimerAsync(directory);
        CheckSystemAccentRefreshNotifiesProperties(directory);
        await CheckJellyfinServerListAsync(directory);
        await CheckWebRtcConcurrentControlAndFileFlowControlAsync();
        await CheckNonLeftClickOnSeekSliderIgnoredAsync(directory);
        await CheckQueuedLinkDrainsAfterSingleImportAsync(directory);
        await CheckVideoOverlayBlocksBehindShortcutsAsync(directory);
        CheckSubtitleFourCcMapping();
        await CheckClockProbeHighRttDoesNotStarveAsync();
        await CheckLibVlcSeekWhenEndedPreservesTargetAsync(directory);
        CheckLibVlcLogAfterDisposeSafe();
        CheckLibVlcStaleLengthCallbackIgnored();
        CheckLinuxSleepInhibitorDisposeTimeoutSafe();
        CheckOfferDurationBoundsAndSeekClamping();
        await CheckPublicOnlyProxyBlocksSsrfAsync();
        await CheckUnknownDurationDoesNotClampPositionAsync(directory);
        await CheckDokiArtworkStatusClearsAfterThemeSwitchAsync(directory);
        await CheckDemotionToGuestClosesSearchAndCancelsImportAsync(directory);
        await CheckSearchControlsDisabledDuringDownloadAsync(directory);
        await CheckStickyPauseActivityUpdatesOnSeekAndClearsOnSkipAsync(directory);
        CheckLinkDiscoveryIgnoresBlankAndNonJsonStdout();
        await CheckLibVlcInstantSubtitleStyleReloadAsync(directory);
        CheckSettingsTempFileCreatedWith0600Mode(directory);
        await CheckLibVlcPauseResumeStopSafeDuringDisposeAsync(directory);
        await CheckArrowKeyPassthroughAndHttpDropAsync(directory);
        await CheckFullscreenControlsOnlyShowForFunctionalKeysAsync(directory);
        await CheckFullscreenTabCannotFocusHiddenUiAsync(directory);
        await CheckSpacePauseAfterClickingVideoAndSubtitlePersistenceAsync(directory);
        await CheckCreateRoomDefaultsToOnlineAsync(directory);
    }

    // the main button goes online, a dead service still leaves a usable room, and no service falls back to local hosting
    private static async Task CheckCreateRoomDefaultsToOnlineAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "create-online.json"));
        using var vm = new MainWindowViewModel(() => { }, new TestMediaPlayer(), settings);
        vm.SignalingUrlDraft = "http://127.0.0.1:1";
        vm.SaveSignalingUrlCommand.Execute(null);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            Button Named(string name) => window.GetVisualDescendants().OfType<Button>()
                .First(b => b.Name == name && b.FindAncestorOfType<TabControl>()?.Name == "WideTabControl");
            void Layout()
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }

            Layout();
            var create = Named("CreateRoomButton");
            Check(create.IsEffectivelyVisible && ReferenceEquals(create.Command, vm.CreateOnlineRoomCommand) &&
                  !vm.IsLocalHostingOpen, "Create room is the online path and local hosting starts folded");

            var tip = window.GetVisualDescendants().OfType<InfoTip>().First(t => t.IsEffectivelyVisible);
            Check(Equals(ToolTip.GetTip(tip), tip.Text) && !string.IsNullOrEmpty(tip.Text), "info tip carries its text");
            tip.Focus(NavigationMethod.Tab);
            Check(ToolTip.GetIsOpen(tip), "keyboard focus opens an info tip");
            create.Focus(NavigationMethod.Tab);
            Check(!ToolTip.GetIsOpen(tip), "leaving an info tip closes it");

            var chevron = window.GetVisualDescendants().OfType<ToggleButton>()
                .First(t => t.Classes.Contains("fold") && t.IsEffectivelyVisible)
                .GetVisualDescendants().OfType<PathIcon>().Single();
            var folded = chevron.Data;
            vm.IsLocalHostingOpen = true;
            Layout();
            Check(folded is not null && !Equals(chevron.Data, folded), "an open fold turns its chevron");
            vm.IsLocalHostingOpen = false;

            await ((IAsyncRelayCommand)vm.CreateOnlineRoomCommand).ExecuteAsync(null);
            Layout();
            Check(vm.CurrentRoom is { IsHost: true } && !vm.IsSignaling && vm.HasStatusError &&
                  Named("CreateInviteButton").IsEffectivelyVisible,
                "an unreachable service keeps the room and offers the invite code again");
            vm.LeaveRoomCommand.Execute(null);

            vm.SignalingUrlDraft = "";
            vm.SaveSignalingUrlCommand.Execute(null);
            Layout();
            Check(vm.IsLocalHostingOpen && !create.IsEffectivelyVisible, "local hosting unfolds without a service");
            await ((IAsyncRelayCommand)vm.CreateOnlineRoomCommand).ExecuteAsync(null);
            Check(vm.CurrentRoom is { IsHost: true } && !vm.IsSignaling && !vm.HasStatusError && vm.IsConnectionDetailsOpen,
                "without a service a room opens locally with its details shown");
            vm.LeaveRoomCommand.Execute(null);
        }
        finally
        {
            window.Close();
        }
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

            vm.ThemePreference = ThemePreference.Gray;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(FindVisibleRadio("Gray").IsChecked == true &&
                  FindVisibleRadio("Light").IsChecked != true,
                "Gray theme pill remains checked after wide->compact->wide switch");

            vm.ThemePreference = ThemePreference.Doki;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(FindVisibleRadio("Doki").IsChecked == true &&
                  FindVisibleRadio("Gray").IsChecked != true,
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
            var fullscreenSeek = window.FindControl<BufferedSlider>("FullscreenSeekSlider")!;
            var inlineVideoBorder = window.GetVisualDescendants().OfType<Border>()
                .First(b => b.Classes.Contains("videoSurface"));
            var inlineQualityCombo = inlineVideoBorder.GetVisualDescendants().OfType<ComboBox>().First();
            var inlineCaptionsButton = inlineVideoBorder.GetVisualDescendants().OfType<Button>()
                .First(b => b.Name == "InlineSubtitleTrackButton");

            var lightDoki = vm.DokiThemes.First(t => !t.Dark);
            var yellow = vm.Presets.Single(p => p.Name == "Yellow");
            var bgPath = CreateTinyPng(directory, "bug2-bg.png");

            // 1. Light + Yellow (darkened on the window, bright on the overlay)
            vm.ThemePreference = ThemePreference.Light;
            vm.SelectPresetCommand.Execute(yellow);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            void AssertOverlayLegible(string label)
            {
                Check(window.ActualThemeVariant == ThemeVariant.Light, $"{label}: window stays Light");
                Check(inlineQualityCombo.ActualThemeVariant == ThemeVariant.Dark, $"{label}: inline quality ComboBox is Dark");
                Check(inlineCaptionsButton.ActualThemeVariant == ThemeVariant.Dark, $"{label}: inline captions button is Dark");
                Check(fullscreenControls.ActualThemeVariant == ThemeVariant.Dark, $"{label}: fullscreen controls are Dark");

                var overlayText = CompositeOver(ResolveBrushColor(inlineQualityCombo, "SemiColorText0"), overlayBg);
                var fsText = CompositeOver(ResolveBrushColor(fullscreenControls, "SemiColorText0"), overlayBg);
                var overlayPrimary = CompositeOver(ResolveBrushColor(inlineCaptionsButton, "SemiColorPrimary"), buttonBg);
                var fsSliderPrimary = CompositeOver(ResolveBrushColor(fullscreenSeek, "SliderTrackForeground"), overlayBg);
                var overlayBg0 = ResolveBrushColor(fullscreenControls, "SemiColorBackground0");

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

            AssertOverlayLegible("Light + Yellow");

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
                ("Gray", ThemePreference.Gray, null),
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

    // bug 4: narrow windows keep StatusText visible and keep the error dismiss (x) button inside window bounds
    private static async Task CheckStatusBarNarrowBoundsAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug4-statusbar.json"));
        var player = new TestMediaPlayer();
        using var vm = new MainWindowViewModel(() => { }, player, settings);
        var window = new MainWindow { DataContext = vm, Width = 520, Height = 440 };
        window.Show();
        try
        {
            var statusText = window.FindControl<TextBlock>("StatusBarText")!;
            var dismissButton = window.FindControl<Button>("DismissStatusErrorButton")!;
            var updateBadge = window.FindControl<Border>("UpdateStatusBadge")!;
            var qualityBadge = window.FindControl<Border>("StatusMediaQualityBadge")!;

            // trigger a long error alongside an update notice on the narrowest supported window (520px)
            vm.UpdateFetcher = (_, _) => Task.FromResult<UpdateInfo?>(
                new UpdateInfo("v9.9.9", "https://github.com/type-3-fun-studio/playroom/releases/tag/v9.9.9", IsPrerelease: true, []));
            await vm.CheckForUpdatesAsync(userInitiated: false);
            player.RaiseError(new string('E', 240));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var dismissRight = dismissButton.TranslatePoint(new Point(dismissButton.Bounds.Width, 0), window)!.Value.X;
            var statusLeft = statusText.TranslatePoint(new Point(0, 0), window)!.Value.X;
            var statusRight = statusText.TranslatePoint(new Point(statusText.Bounds.Width, 0), window)!.Value.X;

            Check(updateBadge.IsEffectivelyVisible, "update badge visible during narrow status bar check");
            Check(statusText.Bounds.Width >= 70 && statusLeft >= 0 && statusRight <= window.ClientSize.Width,
                $"StatusText stays visible on 520px window (width={statusText.Bounds.Width:0.#}px)");
            Check(dismissButton.IsEffectivelyVisible && dismissButton.Bounds.Width >= 10 &&
                  dismissRight <= window.ClientSize.Width + 0.5,
                $"error dismiss button stays inside 520px window (right={dismissRight:0.#} <= {window.ClientSize.Width:0.#})");

            // the playback message takes priority when the quality and update badges compete for space
            vm.ClearStatusError();
            vm.ShowMediaQuality = true;
            vm.SetLocalMode(true);
            var longFile = CreateSilence(directory, name: new string('A', 90) + ".wav", seconds: 4);
            await vm.AddLocalFilesAsync([longFile]);
            vm.Player.PlayPauseCommand.Execute(null);
            player.RaiseQuality(new MediaQualityInfo(
                IsVideo: true, VideoCodec: "H.264", VideoWidth: 1920, VideoHeight: 1080,
                FrameRate: 60, AudioCodec: "FLAC", IsLossless: true,
                SampleRateHz: 48000, BitsPerSample: 24, AudioBitrateKbps: 1411));
            vm.Player.RoomWaitingText = "Waiting for Alex";
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var state = window.FindControl<TextBlock>("StatusPlaybackState")!;
            var qualityRight = qualityBadge.TranslatePoint(new Point(qualityBadge.Bounds.Width, 0), window)!.Value.X;
            var updateLeft = updateBadge.TranslatePoint(default, window)!.Value.X;
            Check(state.IsEffectivelyVisible && qualityBadge.Bounds.Width > 0 && qualityRight <= updateLeft + 0.5,
                "playback state and quality badge fit before the update notice at 520px");
            Check(statusText.Bounds.Width >= 70,
                $"StatusText stays visible alongside playback and update details ({statusText.Bounds.Width:0.#}px)");

            vm.Player.RoomWaitingText = "";
            window.Width = 960;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var qualityText = (TextBlock)qualityBadge.Child!;
            Check(qualityBadge.IsEffectivelyVisible && qualityBadge.Bounds.Width > 150 &&
                  qualityText.TextLayout.TextLines.All(line => !line.HasCollapsed),
                $"full quality summary fits at 960px ({qualityBadge.Bounds.Width:0.#}px, {qualityText.Text})");

            // clear update notice and check again with long error
            window.Width = 520;
            vm.DismissUpdateCommand.Execute(null);
            player.RaiseError(new string('E', 240));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var dismissRightNoUpdate = dismissButton.TranslatePoint(new Point(dismissButton.Bounds.Width, 0), window)!.Value.X;
            Check(statusText.Bounds.Width >= 100 && dismissRightNoUpdate <= window.ClientSize.Width + 0.5,
                $"StatusText ({statusText.Bounds.Width:0.#}px) and dismiss button ({dismissRightNoUpdate:0.#}px) fit at 520px");
        }
        finally
        {
            window.Close();
        }
    }

    // bug 5: RoomView scrolls vertically at MinHeight (440px) so Members never collapses and Leave room is never clipped
    private static void CheckRoomViewMinHeightScrollable(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug5-roomview.json"));
        using var vm = new MainWindowViewModel(() => { }, null, settings);
        vm.SignalingUrlDraft = "https://playroom.gs0.workers.dev";
        vm.SaveSignalingUrlCommand.Execute(null);
        var window = new MainWindow { DataContext = vm, Width = 520, Height = 440 };
        window.Show();
        try
        {
            vm.CreateRoomCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Check(vm.CanOfferInternetCode, "online invite section is active during Bug 5 check");

            var scrollViewer = window.GetVisualDescendants().OfType<ScrollViewer>()
                .FirstOrDefault(sv => sv.Name == "RoomScrollViewer" && sv.IsEffectivelyVisible);
            var membersList = window.GetVisualDescendants().OfType<ListBox>()
                .FirstOrDefault(lb => lb.Name == "RoomMembersListBox" && lb.IsEffectivelyVisible);
            var leaveButton = window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Name == "LeaveRoomButton" && b.IsEffectivelyVisible);

            Check(scrollViewer is not null, "RoomView is wrapped in a visible ScrollViewer");
            Check(membersList is not null && membersList.Bounds.Height >= 96,
                $"Room members list keeps usable height at 520x440 (height={membersList?.Bounds.Height:0.#}px)");
            Check(leaveButton is not null && leaveButton.Bounds.Height >= 28,
                $"Leave room button keeps full height at 520x440 (height={leaveButton?.Bounds.Height:0.#}px)");
            // verify Leave room button is reachable within the ScrollViewer extent
            var leaveBottom = leaveButton!.TranslatePoint(new Point(0, leaveButton!.Bounds.Height), scrollViewer!.Content as Visual ?? scrollViewer)!.Value.Y;
            Check(leaveBottom <= scrollViewer.Extent.Height + 1,
                $"Leave room button fits inside RoomView scroll extent ({leaveBottom:0.#} <= {scrollViewer.Extent.Height:0.#})");

            vm.LeaveRoomCommand.Execute(null);
        }
        finally
        {
            window.Close();
        }
    }

    // bug 6: SettingsView controls stay inside viewport at 800px wide breakpoint and MinWidth=320 right pane
    private static async Task CheckSettingsViewNoHorizontalClippingAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug6-settings-clip.json"));
        using var vm = new MainWindowViewModel(() => { }, null, settings);
        var window = new MainWindow { DataContext = vm, Width = 800, Height = 560 };
        window.Show();
        try
        {
            var wideMain = window.FindControl<Grid>("WideMainContent")!;
            var wideTabs = window.FindControl<TabControl>("WideTabControl")!;
            var wideSettings = window.FindControl<TabItem>("WideSettingsTab")!;
            wideTabs.SelectedItem = wideSettings;

            vm.SubtitleScale = 120;
            vm.ThemePreference = ThemePreference.Doki;
            var bgPath = CreateTinyPng(directory, "bug6-bg.png");
            vm.SetCustomBackground(bgPath);
            await Until(() => vm.HasWindowBackgroundImage, "Bug 6 background loaded");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            void AssertFitsInsideSettings(string scenario)
            {
                var sv = window.GetVisualDescendants().OfType<ScrollViewer>()
                    .Single(s => s.Name == "SettingsScrollViewer" && s.IsEffectivelyVisible);
                var maxRight = sv.Viewport.Width + 0.5;

                void CheckControlFits(Control? control, string label)
                {
                    Check(control is not null && control.IsEffectivelyVisible, $"{scenario}: {label} is visible");
                    var right = control!.TranslatePoint(new Point(control!.Bounds.Width, 0), sv)!.Value.X;
                    Check(control.Bounds.Width > 0 && right <= maxRight,
                        $"{scenario}: {label} stays inside Settings viewport ({right:0.#} <= {sv.Viewport.Width:0.#})");
                }

                CheckControlFits(
                    sv.GetVisualDescendants().OfType<RadioButton>().Single(r => Equals(r.Content, "Doki")),
                    "Doki radio button");
                CheckControlFits(
                    sv.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SubtitleResetButton"),
                    "Subtitle Reset button");
                CheckControlFits(
                    sv.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SubtitlePreviewBackdrop"),
                    "Subtitle Preview backdrop");
                CheckControlFits(
                    sv.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "SubtitleFontComboBox"),
                    "Subtitle Font ComboBox");
                CheckControlFits(
                    sv.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "SubtitleBackgroundOpacityText"),
                    "Subtitle Opacity value");
                CheckControlFits(
                    sv.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "DokiThemeComboBox"),
                    "Doki ComboBox");
                CheckControlFits(
                    sv.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "BackgroundOpacityValueText"),
                    "Background Opacity value");
                CheckControlFits(
                    sv.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SaveUserNameButton"),
                    "Username Save button");
            }

            AssertFitsInsideSettings("Wide 800px");

            // simulate dragging the GridSplitter so the right Settings pane narrows to its 320px MinWidth
            wideMain.ColumnDefinitions[0].Width = new GridLength(475, GridUnitType.Pixel);
            wideMain.ColumnDefinitions[2].Width = new GridLength(320, GridUnitType.Pixel);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertFitsInsideSettings("Narrow splitter 320px");

            // the accent picker drags to a new color and fits the narrowest pane
            vm.ThemePreference = ThemePreference.Black;
            vm.ToggleCustomAccentEditorCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var editor = window.GetVisualDescendants().OfType<StackPanel>()
                .Single(p => p.Name == "CustomAccentEditor" && p.IsEffectivelyVisible);
            var settingsView = editor.FindAncestorOfType<ScrollViewer>()!;
            foreach (var control in editor.Children.Concat(editor.Children.OfType<WrapPanel>().Single().Children))
            {
                var right = control.TranslatePoint(new Point(control.Bounds.Width, 0), settingsView)!.Value.X;
                Check(control.Bounds is { Width: > 0, Height: > 0 } && right <= settingsView.Viewport.Width + 0.5,
                    $"accent picker {control.GetType().Name} fits a 320px pane ({right:0.#} <= {settingsView.Viewport.Width:0.#})");
            }
            editor.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var hue = editor.Children.OfType<ColorSlider>().Single();
            // a quarter along, away from the thumb
            var quarter = hue.TranslatePoint(new Point(hue.Bounds.Width / 4, hue.Bounds.Height / 2), window)!.Value;
            window.MouseDown(quarter, MouseButton.Left);
            window.MouseUp(quarter, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Check(Math.Abs(vm.CustomAccentDraftColor.H - 90) < 25,
                $"clicking the hue slider changes the draft ({vm.CustomAccentDraft}, hue {vm.CustomAccentDraftColor.H:0})");
            var area = editor.Children.OfType<ColorSpectrum>().Single();
            var center = area.TranslatePoint(new Point(area.Bounds.Width * .5, area.Bounds.Height * .5), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Check(Math.Abs(vm.CustomAccentDraftColor.S - .5) < .1 && Math.Abs(vm.CustomAccentDraftColor.V - .5) < .1,
                $"clicking the color area changes the draft ({vm.CustomAccentDraft})");

            vm.ClearCustomBackgroundCommand.Execute(null);
            vm.ThemePreference = ThemePreference.System;
        }
        finally
        {
            window.Close();
        }
    }

    // bug 7: empty-queue transport buttons are disabled in both hosted rooms and Local mode until a track is queued
    private static async Task CheckEmptyQueueTransportDisabledAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug7-transport.json"));
        var player = new TestMediaPlayer();
        using var vm = new MainWindowViewModel(() => { }, player, settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            Button[] TransportButtons() => window.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible &&
                            (ReferenceEquals(b.Command, vm.Player.PreviousCommand) ||
                             ReferenceEquals(b.Command, vm.Player.PlayPauseCommand) ||
                             ReferenceEquals(b.Command, vm.Player.NextCommand)))
                .ToArray();

            vm.CreateRoomCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var buttons = TransportButtons();
            Check(buttons.Length == 3, $"found 3 visible transport buttons (got {buttons.Length})");
            Check(vm.CanControlPlayback && buttons.All(b => !b.IsEffectivelyEnabled),
                "hosted room with empty queue disables Previous, Play/Pause, and Next");

            var sample = CreateSilence(directory, name: "bug7-track.wav", seconds: 4);
            await vm.AddLocalFilesAsync([sample]);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(buttons.All(b => b.IsEffectivelyEnabled),
                "adding a track enables Previous, Play/Pause, and Next");

            vm.ClearQueueCommand.Execute(null);
            vm.ConfirmClearQueueCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(buttons.All(b => !b.IsEffectivelyEnabled),
                "clearing the room queue disables transport buttons again");

            vm.LeaveRoomCommand.Execute(null);
            vm.SetLocalMode(true);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(vm.CanControlPlayback && TransportButtons().All(b => !b.IsEffectivelyEnabled),
                "local mode with empty queue disables transport buttons");
        }
        finally
        {
            window.Close();
        }
    }

    // bug 8: inline video header does not overlap at 300px queue pane, and YouTube Search titles stay readable at 520px
    private static async Task CheckNarrowVideoHeaderAndSearchModalAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug8-crowding.json"));
        var player = new TestMediaPlayer();
        using var vm = new MainWindowViewModel(() => { }, player, settings);
        var window = new MainWindow { DataContext = vm, Width = 800, Height = 560 };
        window.Show();
        try
        {
            var wideMain = window.FindControl<Grid>("WideMainContent")!;
            var sampleVideo = Path.Combine(directory.FullName, "bug8-video.mp4");
            File.WriteAllBytes(sampleVideo, [0x00, 0x00, 0x00, 0x18]);
            vm.CreateRoomCommand.Execute(null);
            await vm.AddLocalFilesAsync([sampleVideo]);
            vm.PlayTrackCommand.Execute(vm.Queue[0]);
            player.RaiseTracks(new MediaTracksSnapshot(
                AudioTracks: [new(1, "English"), new(2, "Japanese")],
                ActiveAudioTrackId: 1,
                SubtitleTracks: [new(-1, "Off", IsOff: true), new(1, "English (SRT)")],
                ActiveSubtitleTrackId: 1));

            // narrow queue pane to MinWidth=300
            wideMain.ColumnDefinitions[0].Width = new GridLength(300, GridUnitType.Pixel);
            wideMain.ColumnDefinitions[2].Width = new GridLength(495, GridUnitType.Pixel);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var videoSurface = window.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("videoSurface") && b.IsEffectivelyVisible);
            var qualityBar = videoSurface.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Name == "InlineQualityBar");
            var actionsPanel = videoSurface.GetVisualDescendants().OfType<StackPanel>()
                .Single(s => s.Name == "InlineVideoActions");

            // force quality bar visible as it is for yt-dlp videos
            qualityBar.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var qualityRight = qualityBar.TranslatePoint(new Point(qualityBar.Bounds.Width, 0), videoSurface)!.Value.X;
            var actionsLeft = actionsPanel.TranslatePoint(new Point(0, 0), videoSurface)!.Value.X;
            var actionsRight = actionsPanel.TranslatePoint(new Point(actionsPanel.Bounds.Width, 0), videoSurface)!.Value.X;

            Check(qualityRight <= actionsLeft + 0.5,
                $"inline video quality bar does not overlap action buttons at 300px ({qualityRight:0.#} <= {actionsLeft:0.#})");
            Check(actionsRight <= videoSurface.Bounds.Width + 0.5,
                $"inline video action buttons fit inside 300px pane ({actionsRight:0.#} <= {videoSurface.Bounds.Width:0.#})");

            // check YouTube Search modal row layout at MinWidth=520
            window.Width = 520;
            vm.SetMatchesForTest([
                new VideoMatch(
                    "https://www.youtube.com/watch?v=aqz-KE_bpKQ",
                    "Big Buck Bunny 60fps 4K Official Blender Foundation Short Film",
                    "Blender", "Blender", "10:34", "12M views")
            ]);
            vm.DiscoverOpen = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var titleBlock = window.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Name == "MatchTitleText" && t.IsEffectivelyVisible);
            var videoButton = window.GetVisualDescendants().OfType<DropDownButton>()
                .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "+ Video"));
            var audioButton = window.GetVisualDescendants().OfType<Button>()
                .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "+ Audio"));

            Check(titleBlock.Bounds.Width >= 220,
                $"YouTube Search result title keeps generous width at 520px (width={titleBlock.Bounds.Width:0.#}px)");
            var videoRight = videoButton.TranslatePoint(new Point(videoButton.Bounds.Width, 0), window)!.Value.X;
            var audioRight = audioButton.TranslatePoint(new Point(audioButton.Bounds.Width, 0), window)!.Value.X;
            Check(videoRight <= window.ClientSize.Width - 20 && audioRight <= window.ClientSize.Width - 20,
                $"YouTube Search action buttons fit cleanly inside 520px modal (videoRight={videoRight:0.#}, audioRight={audioRight:0.#})");

            vm.DiscoverOpen = false;
            vm.LeaveRoomCommand.Execute(null);
        }
        finally
        {
            window.Close();
        }
    }

    // bug 9: selected Theme pill in Light and Light Doki themes has a distinct filled pill background
    private static void CheckLightThemeSelectedPillBackground(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug9-light-pill.json"));
        using var vm = new MainWindowViewModel(() => { }, null, settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            static Color CompositeOver(Color fg, Color bg)
            {
                var a = fg.A / 255.0;
                return Color.FromRgb(
                    (byte)Math.Round(fg.R * a + bg.R * (1 - a)),
                    (byte)Math.Round(fg.G * a + bg.G * (1 - a)),
                    (byte)Math.Round(fg.B * a + bg.B * (1 - a)));
            }

            window.FindControl<TabControl>("WideTabControl")!.SelectedItem = window.FindControl<TabItem>("WideSettingsTab");
            vm.ThemePreference = ThemePreference.Light;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var lightPill = window.GetVisualDescendants().OfType<RadioButton>()
                .Single(r => r.IsEffectivelyVisible && Equals(r.Content, "Light"));
            Check(lightPill.IsChecked == true, "Light theme pill is checked");
            Check(window.TryFindResource("PlayroomSurfaceBackground", window.ActualThemeVariant, out var bgObj) &&
                  bgObj is ISolidColorBrush surfaceBrush, "resolved Light PlayroomSurfaceBackground");
            var surfaceColor = ((ISolidColorBrush)bgObj!).Color;

            // inspect the actual rendered background on the checked ButtonRadioButton or its template presenter
            var rawPillBrush = lightPill.Background as ISolidColorBrush ??
                lightPill.GetVisualDescendants()
                    .Select(v => v switch
                    {
                        Border b => b.Background as ISolidColorBrush,
                        ContentPresenter cp => cp.Background as ISolidColorBrush,
                        Panel p => p.Background as ISolidColorBrush,
                        _ => null,
                    })
                    .FirstOrDefault(sb => sb is { Color.A: > 0 });
            Check(rawPillBrush is { Color.A: > 0 },
                $"checked Light pill renders a non-transparent fill (bg={lightPill.Background}, resolved={rawPillBrush?.Color})");
            var rawPill = rawPillBrush!.Color;
            var renderedPill = CompositeOver(rawPill, surfaceColor);
            var delta = Math.Abs(renderedPill.R - surfaceColor.R) +
                        Math.Abs(renderedPill.G - surfaceColor.G) +
                        Math.Abs(renderedPill.B - surfaceColor.B);
            Check(delta >= 30,
                $"checked Light Theme pill contrasts visually against white surface (pill={renderedPill}, surface={surfaceColor}, delta={delta})");

            vm.ThemePreference = ThemePreference.System;
        }
        finally
        {
            window.Close();
        }
    }

    // bug 10: queue search/link bar placeholder fits without clipping at the default 960px width
    private static void CheckQueueSearchPlaceholderFits(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug10-placeholder.json"));
        using var vm = new MainWindowViewModel(() => { }, null, settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            vm.CreateRoomCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var box = window.GetVisualDescendants().OfType<TextBox>()
                .Single(tb => tb.Name == "QueueLinkBox" && tb.IsEffectivelyVisible);
            var placeholder = box.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(tb => tb.Text == box.PlaceholderText);
            Check(placeholder is not null && !string.IsNullOrEmpty(box.PlaceholderText),
                "QueueLinkBox renders its placeholder TextBlock");
            var availableWidth = box.Bounds.Width;
            if (vm.NeedsTool && box.Parent is Grid row)
            {
                // headless mock glyphs are fixed 1em squares, which inflates the "Set up links" button by ~70px compared to desktop fonts
                var proportionalButtonWidth = vm.ImportLabel.Length * box.FontSize * 0.55 + 26;
                availableWidth = Math.Max(availableWidth, row.Bounds.Width - proportionalButtonWidth);
            }
            // headless mock glyphs are fixed 1em squares; keep placeholder concise so proportional desktop fonts (~0.55em) fit even at 300px
            Check(box.PlaceholderText!.Length <= 35 && box.PlaceholderText.Length * box.FontSize * 0.58 <= availableWidth - 16,
                $"QueueLinkBox placeholder is concise enough to avoid clipping at 960px (len={box.PlaceholderText.Length}, boxWidth={box.Bounds.Width:0.#}px, available={availableWidth:0.#}px)");

            vm.LeaveRoomCommand.Execute(null);
        }
        finally
        {
            window.Close();
        }
    }

    // bug 11: App.Name, DokiTheme.ToString(), and truncation tooltips on ellipsized fields
    private static async Task CheckAccessibilityAndTruncationTooltipsAsync(DirectoryInfo directory)
    {
        Check(Application.Current?.Name == "playroom",
            $"Application.Name is 'playroom' (got '{Application.Current?.Name}')");

        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug11-a11y.json"));
        using var vm = new MainWindowViewModel(() => { }, null, settings);
        var doki = vm.DokiThemes[0];
        Check(doki.ToString() == doki.Label && !doki.ToString().Contains("WallpaperPath"),
            $"DokiTheme.ToString() returns readable Label ('{doki}')");

        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            vm.NewRoomNameDraft = "Very Long Accessibility Room Name";
            vm.UserName = "LongMemberName";
            vm.CreateRoomCommand.Execute(null);
            vm.ApplyChatMessage(new RoomMessage("LongChatSender", "hello", DateTimeOffset.UtcNow));

            var bgPath = CreateTinyPng(directory, "very-long-background-image-name.png");
            vm.SetCustomBackground(bgPath);
            await Until(() => vm.HasWindowBackgroundImage, "Bug 11 background loaded");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // room name & member display name tooltips
            var roomNameTb = window.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.IsEffectivelyVisible && t.Text == "Very Long Accessibility Room Name");
            Check(Equals(ToolTip.GetTip(roomNameTb), "Very Long Accessibility Room Name"),
                "CurrentRoom.Name has matching ToolTip.Tip");

            var memberTb = window.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.IsEffectivelyVisible && t.Text?.Contains("LongMemberName") == true);
            Check(Equals(ToolTip.GetTip(memberTb), memberTb.Text),
                "Room member DisplayName has matching ToolTip.Tip");

            // chat sender tooltip
            window.FindControl<TabControl>("WideTabControl")!.SelectedItem = window.FindControl<TabItem>("WideChatTab");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var chatSenderTb = window.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.IsEffectivelyVisible && t.Text == "LongChatSender");
            Check(Equals(ToolTip.GetTip(chatSenderTb), "LongChatSender"),
                "Chat SenderName has matching ToolTip.Tip");

            // custom background filename tooltip
            window.FindControl<TabControl>("WideTabControl")!.SelectedItem = window.FindControl<TabItem>("WideSettingsTab");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var bgNameTb = window.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.IsEffectivelyVisible && t.Text == "very-long-background-image-name.png");
            Check(Equals(ToolTip.GetTip(bgNameTb), "very-long-background-image-name.png"),
                "CustomBackgroundName has matching ToolTip.Tip");

            // fullscreen top bar title tooltip
            var fsControls = window.FindControl<Panel>("FullscreenControls")!;
            var fsTitleTb = fsControls.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.TextTrimming == TextTrimming.CharacterEllipsis && t.FontWeight == FontWeight.SemiBold);
            Check(ToolTip.GetTip(fsTitleTb) is not null, "Fullscreen top bar NowPlayingText binds ToolTip.Tip");

            vm.ClearCustomBackgroundCommand.Execute(null);
            vm.LeaveRoomCommand.Execute(null);
        }
        finally
        {
            window.Close();
        }
    }

    // bug 12: hidden VideoScreen stops its 33ms timer and releases its bitmap across wide<->compact switches
    private static async Task CheckHiddenVideoScreenStopsTimerAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug12-videoscreen.json"));
        var player = new TestMediaPlayer();
        using var vm = new MainWindowViewModel(() => { }, player, settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            var sampleVideo = Path.Combine(directory.FullName, "bug12-video.mp4");
            File.WriteAllBytes(sampleVideo, [0x00, 0x00, 0x00, 0x18]);
            vm.CreateRoomCommand.Execute(null);
            await vm.AddLocalFilesAsync([sampleVideo]);
            vm.PlayTrackCommand.Execute(vm.Queue[0]);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            void AssertOnlyVisibleVideoScreenActive(string state)
            {
                var screens = window.GetVisualDescendants().OfType<VideoScreen>().ToArray();
                var visible = screens.Where(s => s.IsEffectivelyVisible).ToArray();
                var hidden = screens.Where(s => !s.IsEffectivelyVisible).ToArray();
                Check(visible.Length == 1 && visible[0].IsTimerRunning,
                    $"{state}: exactly 1 visible VideoScreen runs its timer (visible={visible.Length})");
                Check(hidden.All(s => !s.IsTimerRunning && !s.HasAllocatedBitmap && s.Source is null),
                    $"{state}: all {hidden.Length} hidden VideoScreen instances stopped timer and released bitmaps");
            }

            AssertOnlyVisibleVideoScreenActive("Wide inline");

            // switch to compact layout (< 800px)
            window.Width = 640;
            await Until(() => window.FindControl<TabControl>("CompactTabControl")!.IsEffectivelyVisible,
                "Bug 12 switched to compact layout");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertOnlyVisibleVideoScreenActive("Compact inline");

            // switch back to wide layout (>= 800px)
            window.Width = 960;
            await Until(() => window.FindControl<Grid>("WideMainContent")!.IsEffectivelyVisible,
                "Bug 12 switched back to wide layout");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertOnlyVisibleVideoScreenActive("Restored wide inline");

            vm.LeaveRoomCommand.Execute(null);
        }
        finally
        {
            window.Close();
        }
    }

    // bug 13: OS accent color change refreshes swatch, check brush, tooltip, availability and EffectiveAccentHex
    private static void CheckSystemAccentRefreshNotifiesProperties(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug13-system-accent.json"));
        using var vm = new MainWindowViewModel(() => { }, null, settings);
        var changed = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        vm.PropertyChanged += (_, e) => { if (e.PropertyName is not null) changed.Add(e.PropertyName); };

        vm.RefreshSystemAccent();
        string[] expected =
        [
            nameof(MainWindowViewModel.IsSystemAccentAvailable),
            nameof(MainWindowViewModel.SystemAccentBrush),
            nameof(MainWindowViewModel.SystemAccentCheckBrush),
            nameof(MainWindowViewModel.SystemAccentTip),
            nameof(MainWindowViewModel.EffectiveAccentHex),
        ];
        Check(expected.All(changed.Contains),
            $"RefreshSystemAccent raised PropertyChanged for all system accent properties ({string.Join(", ", changed)})");
    }

    // bug 14: saved Jellyfin servers are plain evenly spaced rows that stack no surface over a background image
    private static async Task CheckJellyfinServerListAsync(DirectoryInfo directory)
    {
        var settingsPath = Path.Combine(directory.FullName, "bug14-jellyfin-card.json");
        var settings = new JsonSettingsService(settingsPath);
        settings.Save(new AppSettings
        {
            JellyfinServers =
            [
                new JellyfinServerProfile("srv1", "Home Jellyfin", "http://192.168.1.50:8096", "u1", "Alice", "tok123"),
                new JellyfinServerProfile("srv2", "Cloud", "https://media.example.com", "u2", "Bob", "tok456"),
            ],
        });

        using var vm = new MainWindowViewModel(() => { }, null, settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            window.FindControl<TabControl>("WideTabControl")!.SelectedItem = window.FindControl<TabItem>("WideSettingsTab");
            var bgPath = CreateTinyPng(directory, "bug14-bg.png");
            vm.SetCustomBackground(bgPath);
            await Until(() => vm.HasWindowBackgroundImage, "Bug 14 background loaded");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var list = window.GetVisualDescendants().OfType<ItemsControl>()
                .Single(c => c.Name == "JellyfinServerList" && c.IsEffectivelyVisible);
            var form = window.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "JellyfinSignInForm" &&
                p.GetVisualParent() == list.GetVisualParent());
            Check(!list.GetVisualDescendants().OfType<Border>().Any(b => b.TemplatedParent is null && b.Background is not null),
                "Jellyfin server rows add no surface of their own");
            Check(vm.JellyfinServers[0].Subtitle == "Alice · http://192.168.1.50:8096" &&
                  vm.JellyfinServers[1].Subtitle == "Bob · media.example.com", "server rows only shorten https addresses");
            Check(!form.IsVisible, "the sign-in form folds away once a server is saved");

            vm.IsAddingJellyfinServer = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var rows = list.GetVisualDescendants().OfType<Grid>().Where(g => g.DataContext is JellyfinServerItemViewModel).ToArray();
            double Top(Control control) => control.TranslatePoint(default, window)!.Value.Y;
            var fold = ((Panel)list.GetVisualParent()!).Children.OfType<ToggleButton>().Single();
            var gaps = new[]
            {
                Top(rows[1]) - Top(rows[0]) - rows[0].Bounds.Height,
                Top(fold) - Top(rows[1]) - rows[1].Bounds.Height,
                Top(form) - Top(fold) - fold.Bounds.Height,
            };
            Check(form.IsVisible && gaps.All(gap => Math.Abs(gap - 8) < 1),
                $"Jellyfin rows, fold and form are evenly spaced ({string.Join(", ", gaps.Select(g => g.ToString("F0")))})");
            foreach (var server in vm.JellyfinServers.ToArray()) server.RemoveCommand.Execute(null);
            Check(vm.ShowJellyfinSignIn && !vm.IsAddingJellyfinServer, "removing the last server brings the form back");

            vm.ClearCustomBackgroundCommand.Execute(null);
        }
        finally
        {
            window.Close();
        }
    }

    // bug 15: concurrent control + file bursts up to each pipe's budget must not drop the WebRTC connection
    private static async Task CheckWebRtcConcurrentControlAndFileFlowControlAsync()
    {
        var hostSetup = new WebRtcSetup();
        var guestSetup = new WebRtcSetup();
        using var host = new WebRtcRoomTransport(hostSetup, useStun: false);
        using var guest = new WebRtcRoomTransport(guestSetup, useStun: false);
        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));

        static async Task RelayAsync(WebRtcSetup source, WebRtcRoomTransport target, bool targetIsHost,
            TaskCompletionSource opened, System.Threading.CancellationToken ct)
        {
            var described = false;
            var early = new System.Collections.Generic.List<(string Candidate, string Mid)>();
            await foreach (var (local, frame) in source.Events.ReadAllAsync(ct))
            {
                if (frame is null)
                {
                    opened.TrySetResult();
                    return;
                }

                if (!local) continue;
                if (frame.Type is "offer" or "answer" && frame.Sdp is { } sdp)
                {
                    target.ApplyDescription(sdp, targetIsHost);
                    described = true;
                    foreach (var item in early) target.AddCandidate(item.Candidate, item.Mid);
                    early.Clear();
                }
                else if (frame.Type == "ice" && frame.Candidate is { Length: > 0 } candidate)
                {
                    var mid = frame.SdpMid ?? "0";
                    if (described) target.AddCandidate(candidate, mid);
                    else early.Add((candidate, mid));
                }
            }
        }

        var hostOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guestOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var relay1 = RelayAsync(hostSetup, guest, targetIsHost: false, hostOpened, cts.Token);
        var relay2 = RelayAsync(guestSetup, host, targetIsHost: true, guestOpened, cts.Token);
        host.Offer();
        await Task.WhenAll(hostOpened.Task, guestOpened.Task).WaitAsync(cts.Token);

        // blast 32 file chunks (full _files window, ~7.6 MiB base64 JSON) + 12 control packets (~2.4 MiB) concurrently
        // BEFORE the receiver reads a single packet: 44 frames > old shared cap of 32, and ~10 MiB > old shared 8 MiB cap
        var filePayload = new byte[175 * 1024];
        var controlPayload = new string('c', 200 * 1024);
        var sends = new System.Collections.Generic.List<Task>(44);
        for (var i = 0; i < 32; i++)
        {
            sends.Add(host.SendAsync(new RoomPacket(Data: new ChunkData(Guid.NewGuid(), filePayload))));
        }

        for (var i = 0; i < 12; i++)
        {
            sends.Add(host.SendAsync(new RoomPacket(
                Update: new RoomUpdate(Message: new RoomMessage("Host", controlPayload, DateTimeOffset.UtcNow)))));
        }

        // let the sender fill both pipes while the receiver is briefly lagged
        await Task.Delay(350, cts.Token);
        Check(!guest.Closed.IsCancellationRequested && !host.Closed.IsCancellationRequested,
            "WebRTC peers stay connected with 44 frames and >8 MiB queued across control + files pipes");

        var receivedFiles = 0;
        var receivedControl = 0;
        for (var i = 0; i < 44; i++)
        {
            var packet = await guest.ReceiveAsync<RoomPacket>(cts.Token);
            if (packet.Data is not null) receivedFiles++;
            else if (packet.Update?.Message is not null) receivedControl++;
        }

        await Task.WhenAll(sends).WaitAsync(cts.Token);
        Check(receivedFiles == 32 && receivedControl == 12 && !guest.Closed.IsCancellationRequested,
            $"WebRTC delivered all concurrent traffic cleanly (files={receivedFiles}, control={receivedControl})");

        hostSetup.Stop();
        guestSetup.Stop();
        await Task.WhenAll(relay1, relay2);
    }

    // bug 16: right-click and middle-click on SeekSlider must not stick _isSeeking or fire a seek
    private static async Task CheckNonLeftClickOnSeekSliderIgnoredAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug16-seek-click.json"));
        var player = new TestMediaPlayer();
        using var vm = new MainWindowViewModel(() => { }, player, settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            vm.SetLocalMode(true);
            var sample = CreateSilence(directory, name: "bug16.wav", seconds: 30);
            await vm.AddLocalFilesAsync([sample]);
            vm.Player.PlayPauseCommand.Execute(null);
            player.RaisePosition(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var seekSlider = window.FindControl<BufferedSlider>("SeekSlider")!;
            var seekCount = 0;
            vm.Player.Seeked += _ => seekCount++;

            var sliderMid = seekSlider.TranslatePoint(new Point(seekSlider.Bounds.Width * 0.5, seekSlider.Bounds.Height * 0.5), window)!.Value;
            var outside = new Point(10, 10);

            // right-click on slider, drag off, and release
            window.MouseMove(sliderMid);
            window.MouseDown(sliderMid, MouseButton.Right);
            window.MouseMove(outside);
            window.MouseUp(outside, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();

            // right-click and release directly on slider
            window.MouseMove(sliderMid);
            window.MouseDown(sliderMid, MouseButton.Right);
            window.MouseUp(sliderMid, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();

            // middle-click on slider, drag off, and release
            window.MouseMove(sliderMid);
            window.MouseDown(sliderMid, MouseButton.Middle);
            window.MouseMove(outside);
            window.MouseUp(outside, MouseButton.Middle);
            Dispatcher.UIThread.RunJobs();

            Check(seekCount == 0, $"right/middle clicks on SeekSlider fired 0 seeks (got {seekCount})");

            // verify engine position updates are NOT frozen (_isSeeking must still be false)
            player.RaisePosition(TimeSpan.FromSeconds(12));
            Dispatcher.UIThread.RunJobs();
            Check(Math.Abs(vm.Player.Position - 12) < 0.01,
                $"Player.Position still updates after non-left seek clicks (pos={vm.Player.Position:0.##})");

            // verify normal left-click seek still works
            var leftPoint = seekSlider.TranslatePoint(new Point(seekSlider.Bounds.Width * 0.75, seekSlider.Bounds.Height * 0.5), window)!.Value;
            window.MouseMove(leftPoint);
            window.MouseDown(leftPoint, MouseButton.Left);
            window.MouseUp(leftPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Check(seekCount >= 1, $"left-click on SeekSlider still commits seek (seeks={seekCount})");
        }
        finally
        {
            window.Close();
        }
    }

    // bug 17: links queued while RunSingleImportAsync (e.g. quality change) is active drain automatically and never deadlock
    private static async Task CheckQueuedLinkDrainsAfterSingleImportAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug17-pending-drain.json"));
        var player = new TestMediaPlayer();
        using var vm = new MainWindowViewModel(() => { }, player, settings);
        vm.SetLocalMode(true);

        var videoPath1 = Path.Combine(directory.FullName, "bug17-v1.mp4");
        var videoPath2 = Path.Combine(directory.FullName, "bug17-v2.mp4");
        var audioPath = CreateSilence(directory, name: "bug17-a1.wav", seconds: 4);
        File.WriteAllBytes(videoPath1, [0x00, 0x00, 0x00, 0x18]);
        File.WriteAllBytes(videoPath2, [0x00, 0x00, 0x00, 0x18]);

        static LocalTrack MakeLocalTrack(string path, string title, MediaLink link)
        {
            var ext = Path.GetExtension(path);
            var offer = new MediaOffer(Guid.NewGuid(), new FileInfo(path).Length, ext,
                new TrackMetadata(title, "Channel", null, TimeSpan.FromSeconds(10), Path.GetFileName(path)));
            return new LocalTrack(path, offer, File.GetLastWriteTimeUtc(path), Import: null, Link: link);
        }

        TaskCompletionSource? qualityGate = null;
        var callIndex = 0;
        vm.LinkPreparer = async (link, quality, _, token, audioOnly) =>
        {
            var n = System.Threading.Interlocked.Increment(ref callIndex);
            if (n == 1)
            {
                return MakeLocalTrack(videoPath1, "Initial Video", link);
            }

            if (n == 2)
            {
                await qualityGate!.Task.WaitAsync(token);
                return MakeLocalTrack(videoPath2, "Initial Video 720p", link);
            }

            return MakeLocalTrack(audioPath, "Queued Search Song", link);
        };

        // 1. Add initial video link and start playing so CanChangeQuality is true
        vm.LinkDraft = "https://www.youtube.com/watch?v=aqz-KE_bpKQ";
        await ((IAsyncRelayCommand)vm.ImportCommand).ExecuteAsync(null);
        Check(vm.Queue.Count == 1, "Bug 17 initial video link imported");
        vm.PlayTrackCommand.Execute(vm.Queue[0]);
        Check(vm.CanChangeQuality, "Bug 17 CanChangeQuality is enabled");

        // 2. Start a quality change (enters RunSingleImportAsync and pauses on qualityGate)
        qualityGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.VideoQuality = "720p";
        var qualityTask = ((IAsyncRelayCommand)vm.ChangeQualityCommand).ExecuteAsync(null);
        await Until(() => vm.IsImporting, "Bug 17 quality change is in flight");

        // 3. While RunSingleImportAsync holds _import, queue a YouTube Search match
        var match = new VideoMatch("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "Queued Search Song", "Artist", "Artist", "3:33", "1M");
        vm.SetMatchesForTest([match]);
        var addMatchTask = ((IAsyncRelayCommand)vm.AddMatchAsAudioCommand).ExecuteAsync(match);
        await Until(() => vm.MatchItems[0].IsAdding && vm.QueuedImportCount == 1,
            "Bug 17 search match queued behind in-flight quality change");

        // 4. Release the quality change; the queued match MUST drain automatically without deadlocking
        qualityGate.SetResult();
        await Task.WhenAll(qualityTask, addMatchTask).WaitAsync(TimeSpan.FromSeconds(5));
        await Until(() => !vm.IsImporting, "Bug 17 import pipeline became idle after draining");

        Check(vm.Queue.Count == 2 && vm.Queue[1].Title == "Queued Search Song",
            $"queued search match drained and added to queue (count={vm.Queue.Count})");
        Check(!vm.MatchItems[0].IsAdding && vm.MatchItems[0].IsAdded && vm.QueuedImportCount == 0,
            "search match resolved cleanly with IsAdded=true and QueuedImportCount=0");

        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            var overlay = window.FindControl<Panel>("FullscreenVideoOverlay")!;
            var topBar = window.FindControl<Border>("FullscreenTopBar")!;
            vm.MaximizeVideoCommand.Execute(null);
            Check(overlay.IsEffectivelyVisible && !topBar.IsVisible, "linked video has no quality bar in windowed playback");
            vm.TheaterCommand.Execute(null);
            Check(topBar.IsEffectivelyVisible && !topBar.GetVisualDescendants().Any(c => c is ComboBox or Button),
                "fullscreen linked video keeps the title without a quality picker or Apply button");
            vm.TheaterCommand.Execute(null);
            Check(window.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && b.Command == vm.ChangeQualityCommand),
                "returning to inline video restores the quality controls");
        }
        finally
        {
            window.Close();
        }
    }

    // bug 18: section/focus shortcuts (Ctrl+1..4, Ctrl+,, Ctrl+Tab, /) are blocked while FullscreenVideoOverlay is shown
    private static async Task CheckVideoOverlayBlocksBehindShortcutsAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug18-overlay-keys.json"));
        var player = new TestMediaPlayer();
        using var vm = new MainWindowViewModel(() => { }, player, settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            var sampleVideo = Path.Combine(directory.FullName, "bug18-video.mp4");
            File.WriteAllBytes(sampleVideo, [0x00, 0x00, 0x00, 0x18]);
            vm.CreateRoomCommand.Execute(null);
            await vm.AddLocalFilesAsync([sampleVideo]);
            vm.PlayTrackCommand.Execute(vm.Queue[0]);
            await Until(() => vm.Player.IsPlaying && vm.Player.HasVideo, "Bug 18 video playing");

            var wideTabs = window.FindControl<TabControl>("WideTabControl")!;
            var initialTab = wideTabs.SelectedItem;
            var overlay = window.FindControl<Panel>("FullscreenVideoOverlay")!;

            // enter maximized in-window video via T
            window.KeyPressQwerty(PhysicalKey.T, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.T, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Check(vm.ShowVideoLarge && overlay.IsEffectivelyVisible, "Bug 18 entered maximized video overlay");

            var primaryMod = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
            // press /, Ctrl+3, Ctrl+1, Ctrl+2, Ctrl+4, Ctrl+,, Ctrl+Tab
            window.KeyPressQwerty(PhysicalKey.Slash, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Slash, RawInputModifiers.None);
            foreach (var key in new[] { PhysicalKey.Digit3, PhysicalKey.Digit1, PhysicalKey.Digit2, PhysicalKey.Digit4, PhysicalKey.Comma, PhysicalKey.Tab })
            {
                window.KeyPressQwerty(key, primaryMod);
                window.KeyReleaseQwerty(key, primaryMod);
            }

            Dispatcher.UIThread.RunJobs();
            var focused = window.FocusManager?.GetFocusedElement() as Control;
            Check(ReferenceEquals(wideTabs.SelectedItem, initialTab),
                "section shortcuts did not switch tabs behind FullscreenVideoOverlay");
            Check(focused is null || ReferenceEquals(focused, overlay) || overlay.IsVisualAncestorOf(focused),
                $"focus stayed inside FullscreenVideoOverlay (focused={focused?.Name ?? focused?.GetType().Name})");

            // video shortcuts (Space, M) still work, and Delete does not remove track from hidden QueueListBox
            var playingBefore = vm.Player.IsPlaying;
            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Delete, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Check(vm.Player.IsPlaying != playingBefore && vm.Queue.Count == 1,
                "Space still toggles playback and Delete does not remove tracks while video overlay is active");

            vm.LeaveRoomCommand.Execute(null);
        }
        finally
        {
            window.Close();
        }
    }

    // bug 19: trimmed subtitle FourCC codes for SRT, SSA/ASS, WebVTT, and VobSub resolve cleanly
    private static void CheckSubtitleFourCcMapping()
    {
        static uint FourCc(string s) =>
            (uint)s[0] | ((uint)s[1] << 8) | ((uint)s[2] << 16) | ((uint)s[3] << 24);

        var cases = new (string Code, string Expected)[]
        {
            ("srt ", "SRT"),
            ("subt", "SRT"),
            ("utf8", "SRT"),
            ("ssa ", "ASS"),
            ("ass ", "ASS"),
            ("vtt ", "WebVTT"),
            ("wvtt", "WebVTT"),
            ("spu ", "VobSub"),
            ("dvds", "VobSub"),
            ("pgss", "PGS"),
            ("tx3g", "Timed Text"),
            ("ttml", "TTML"),
        };

        foreach (var (code, expected) in cases)
        {
            var actual = MediaTracksSnapshot.ParseSubtitleFourCc(FourCc(code));
            Check(actual == expected, $"FourCC '{code}' maps to '{expected}' (got '{actual}')");
        }
    }

    // bug 20: clock probes wait for replies so links with RTT > 350 ms still collect clock samples
    private static async Task CheckClockProbeHighRttDoesNotStarveAsync()
    {
        using var transport = new DelayedProbeTransport(rttMs: 450);
        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var session = await RoomSession.AdmitAsync(
            transport,
            new JoinRequest("Guest", "", null, RoomSession.Protocol),
            RoomConnectionKind.JoinedOverWebRtc,
            cts.Token);
        Check(session.Clock.SampleCount == 1, "initial join records 1 clock sample");
        session.Start();

        // with 450 ms RTT + 350 ms delay between probes, 2 additional probes should complete well within ~2.5s
        await Until(() => session.Clock.SampleCount >= 3,
            $"high-RTT (450 ms) clock probes collect samples without starving (samples={session.Clock.SampleCount})");
        Check(session.Clock.LastRoundTripMs is >= 400 and <= 1500,
            $"high-RTT clock probe recorded realistic RTT ({session.Clock.LastRoundTripMs} ms)");
    }

    private sealed class DelayedProbeTransport(int rttMs) : IRoomTransport
    {
        private readonly System.Threading.Channels.Channel<object> _incoming =
            System.Threading.Channels.Channel.CreateUnbounded<object>();
        private readonly System.Threading.CancellationTokenSource _closed = new();
        private readonly Guid _memberId = Guid.NewGuid();

        public Task SendAsync<T>(T message)
        {
            if (message is JoinRequest)
            {
                var now = Environment.TickCount64;
                var welcome = new Welcome(_memberId, "High RTT Room", "ABCD-123", HasPassword: false,
                    Protocol: RoomSession.Protocol, ReconnectToken: Guid.NewGuid(), Stamp: new ClockStamp(now, now));
                var snapshot = new RoomUpdate(
                    Welcome: welcome,
                    Members: [new RoomMember(_memberId, "Guest", RoomRole.Guest)],
                    Queue: [],
                    Playback: Playback.Stopped,
                    Buffering: new RoomBuffering(true, false, []));
                _incoming.Writer.TryWrite(snapshot);
            }
            else if (message is RoomPacket { ProbeMs: { } probe })
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(rttMs, _closed.Token);
                        var now = Environment.TickCount64;
                        _incoming.Writer.TryWrite(new RoomPacket(ProbeMs: probe, Stamp: new ClockStamp(now, now)));
                    }
                    catch (OperationCanceledException)
                    {
                    }
                });
            }

            return Task.CompletedTask;
        }

        public async Task<T> ReceiveAsync<T>(System.Threading.CancellationToken cancellation = default) where T : class
        {
            using var linked = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(cancellation, _closed.Token);
            var item = await _incoming.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
            return (T)item;
        }

        public void Dispose()
        {
            _closed.Cancel();
            _incoming.Writer.TryComplete();
            _closed.Dispose();
        }
    }

    // bug 21: LibVlcMediaPlayer.Seek() in Ended state preserves the seek target when resumed
    private static async Task CheckLibVlcSeekWhenEndedPreservesTargetAsync(DirectoryInfo directory)
    {
        using var vlc = new LibVlcMediaPlayer();
        Check(vlc.IsAvailable, "LibVLC available for Bug 21 check");

        var wavPath = CreateSilence(directory, name: "bug21-ended-seek.wav", seconds: 6);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vlc.MediaEnded += () => ended.TrySetResult();

        // start near the end so the clip finishes quickly and enters VLCState.Ended
        Check(vlc.Play(MediaSource.FromFile(wavPath), TimeSpan.FromSeconds(5.4)),
            "Bug 21 started short playback near end");
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);

        // seek while in VLCState.Ended and then resume; playback must honor 2.5s instead of restarting at 0:00
        vlc.Seek(TimeSpan.FromSeconds(2.5));
        vlc.Resume();

        await Until(() => vlc.IsPlaying && vlc.Position.TotalSeconds >= 2.2,
            $"LibVLC resumed near sought position after Ended state (pos={vlc.Position.TotalSeconds:0.##}s)");
        Check(vlc.Position.TotalSeconds is >= 2.2 and <= 4.5,
            $"LibVLC honored seek target after Ended state ({vlc.Position.TotalSeconds:0.##}s)");
        vlc.Stop();
    }

    // bug 22: late OnLibVlcLog callback arriving after Dispose() never touches the disposed native LibVLC instance
    private static void CheckLibVlcLogAfterDisposeSafe()
    {
        var vlc = new LibVlcMediaPlayer();
        Check(vlc.IsAvailable, "LibVLC available for Bug 22 check");
        vlc.Dispose();
        // before the fix this unsubscribed _libVlc.Log after native disposal (libvlc_log_unset(NULL))
        vlc.HandleTextRendererLog("main", "using text renderer module \"tdummy\"");
        vlc.HandleTextRendererLog("main", "using text renderer module \"freetype\"");
        Check(true, "late LibVLC log callbacks after Dispose() are safely ignored");
    }

    // bug 23: stale or post-dispose OnLengthChanged callbacks never overwrite Duration or emit DurationChanged
    private static void CheckLibVlcStaleLengthCallbackIgnored()
    {
        using var vlc = new LibVlcMediaPlayer();
        Check(vlc.IsAvailable, "LibVLC available for Bug 23 check");

        var emitted = 0;
        vlc.DurationChanged += _ => emitted++;

        // generation -1 does not match current _playbackId (0)
        vlc.ApplyLengthChanged(gen: -1, TimeSpan.FromSeconds(99));
        Check(emitted == 0 && vlc.Duration == TimeSpan.Zero,
            "stale generation length update is ignored");

        vlc.Stop(); // bumps _playbackId to 1
        vlc.ApplyLengthChanged(gen: 0, TimeSpan.FromSeconds(77));
        Check(emitted == 0 && vlc.Duration == TimeSpan.Zero,
            "previous-track generation length update after Stop() is ignored");

        vlc.Dispose();
        vlc.ApplyLengthChanged(gen: 2, TimeSpan.FromSeconds(55));
        Check(emitted == 0 && vlc.Duration == TimeSpan.Zero,
            "post-dispose length update is ignored");
    }

    // bug 24: LinuxSleepInhibitor.Dispose() handles _gate.Wait timeout without SemaphoreFullException or premature semaphore disposal
    private static void CheckLinuxSleepInhibitorDisposeTimeoutSafe()
    {
        var inhibitor = new LinuxSleepInhibitor(TimeSpan.FromMilliseconds(40));
        // hold _gate as if SyncAsync is blocked on a slow D-Bus Inhibit call
        Check(inhibitor.GateForTest.Wait(0), "acquired LinuxSleepInhibitor gate for timeout test");
        try
        {
            inhibitor.Dispose();
            Check(inhibitor.GateForTest.CurrentCount == 0,
                "Dispose() on timeout did not spuriously release or dispose held semaphore");
        }
        finally
        {
            inhibitor.GateForTest.Release();
        }

        Check(inhibitor.GateForTest.CurrentCount == 1,
            "in-flight holder released gate cleanly after timed-out Dispose()");
    }

    // bug 25: IsValidOffer bounds Metadata.Duration and HostedRoom.Select clamps seeks safely below ValidateUpdate limit
    private static void CheckOfferDurationBoundsAndSeekClamping()
    {
        static MediaOffer OfferWithDuration(TimeSpan duration) =>
            new(Guid.NewGuid(), 1024, ".mp3", new TrackMetadata("Clip", null, null, duration, "clip.mp3"));

        Check(!AudioMetadataReader.IsValidOffer(OfferWithDuration(TimeSpan.MaxValue)),
            "IsValidOffer rejects TimeSpan.MaxValue duration");
        Check(!AudioMetadataReader.IsValidOffer(OfferWithDuration(TimeSpan.FromDays(8))),
            "IsValidOffer rejects duration exceeding MaxTrackDuration");
        Check(AudioMetadataReader.IsValidOffer(OfferWithDuration(TimeSpan.Zero)) &&
              AudioMetadataReader.IsValidOffer(OfferWithDuration(AudioMetadataReader.MaxTrackDuration)),
            "IsValidOffer accepts durations within [0, MaxTrackDuration]");

        var room = new HostedRoom("Owner", "Bounds Room", "");
        var badAdd = room.Apply(room.OwnerId, new(RoomAction.Add, Tracks: [OfferWithDuration(TimeSpan.MaxValue)]), _ => false);
        Check(badAdd.Error is not null && badAdd.Queue is null,
            "HostedRoom rejects MediaOffer with out-of-range duration");

        var validAdd = room.Apply(room.OwnerId, new(RoomAction.Add, Tracks: [OfferWithDuration(TimeSpan.FromMinutes(3))]), _ => false);
        var trackId = validAdd.Queue![0].Id;
        room.Apply(room.OwnerId, new(RoomAction.Play, trackId), _ => false);
        var seek = room.Apply(room.OwnerId, new(RoomAction.Seek, trackId, PositionMs: long.MaxValue), _ => false);
        Check(seek.Playback is { PositionMs: <= 180_000 } &&
              seek.Playback.PositionMs <= (long)TimeSpan.MaxValue.TotalMilliseconds / 2,
            $"HostedRoom clamps huge seek to track duration ({seek.Playback?.PositionMs} ms)");
    }

    // bug 26: PublicOnlyHttpProxy blocks loopback, LAN, link-local, and dual-homed DNS targets for both HTTP and CONNECT
    private static async Task CheckPublicOnlyProxyBlocksSsrfAsync()
    {
        // start a local secret listener simulating localhost Jellyfin / LocalMediaProxy
        var secretListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        secretListener.Start();
        var secretPort = ((System.Net.IPEndPoint)secretListener.LocalEndpoint).Port;
        var secretHits = 0;
        using var secretStop = new System.Threading.CancellationTokenSource();
        var acceptTask = Task.Run(async () =>
        {
            try
            {
                while (!secretStop.IsCancellationRequested)
                {
                    using var c = await secretListener.AcceptTcpClientAsync(secretStop.Token);
                    System.Threading.Interlocked.Increment(ref secretHits);
                }
            }
            catch { }
        });

        try
        {
            static Task<System.Net.IPAddress[]> FakeDns(string host, System.Threading.CancellationToken _) => host switch
            {
                "evil-redirect.test" => Task.FromResult(new[] { System.Net.IPAddress.Loopback }),
                "lan-server.test" => Task.FromResult(new[] { System.Net.IPAddress.Parse("192.168.1.10") }),
                "metadata.test" => Task.FromResult(new[] { System.Net.IPAddress.Parse("169.254.169.254") }),
                "dual-homed.test" => Task.FromResult(new[]
                {
                    System.Net.IPAddress.Parse("93.184.215.14"),
                    System.Net.IPAddress.Loopback,
                }),
                _ => Task.FromResult(Array.Empty<System.Net.IPAddress>()),
            };

            using var proxy = new PublicOnlyHttpProxy(FakeDns);

            static async Task<string> SendRawProxyRequestAsync(int port, string rawRequest)
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                await tcp.ConnectAsync(System.Net.IPAddress.Loopback, port);
                var stream = tcp.GetStream();
                var reqBytes = System.Text.Encoding.ASCII.GetBytes(rawRequest);
                await stream.WriteAsync(reqBytes);
                await stream.FlushAsync();
                var buf = new byte[256];
                var n = await stream.ReadAsync(buf);
                return System.Text.Encoding.ASCII.GetString(buf, 0, n);
            }

            var blockedRequests = new (string Label, string Raw)[]
            {
                ("HTTP loopback IP", $"GET http://127.0.0.1:{secretPort}/secret HTTP/1.1\r\nHost: 127.0.0.1:{secretPort}\r\n\r\n"),
                ("CONNECT loopback IP", $"CONNECT 127.0.0.1:{secretPort} HTTP/1.1\r\nHost: 127.0.0.1:{secretPort}\r\n\r\n"),
                ("CONNECT IPv6 loopback", "CONNECT [::1]:8096 HTTP/1.1\r\nHost: [::1]:8096\r\n\r\n"),
                ("HTTP DNS->loopback redirect", $"GET http://evil-redirect.test:{secretPort}/clip.mp4 HTTP/1.1\r\nHost: evil-redirect.test\r\n\r\n"),
                ("HTTP DNS->LAN Jellyfin", "GET http://lan-server.test:8096/Items/1 HTTP/1.1\r\nHost: lan-server.test:8096\r\n\r\n"),
                ("HTTP DNS->link-local metadata", "GET http://metadata.test/latest/meta-data/ HTTP/1.1\r\nHost: metadata.test\r\n\r\n"),
                ("CONNECT dual-homed public+loopback DNS", "CONNECT dual-homed.test:443 HTTP/1.1\r\nHost: dual-homed.test:443\r\n\r\n"),
            };

            foreach (var (label, raw) in blockedRequests)
            {
                var reply = await SendRawProxyRequestAsync(proxy.Port, raw);
                Check(reply.StartsWith("HTTP/1.1 403", StringComparison.Ordinal),
                    $"PublicOnlyHttpProxy blocked {label} ({reply.Split("\r\n")[0]})");
            }

            Check(secretHits == 0 && proxy.BlockedRequests == blockedRequests.Length,
                $"local secret listener received 0 hits and proxy recorded {proxy.BlockedRequests} blocks");

            // verify BuildDownloadArguments passes --proxy before -- when given a proxy URI
            var webLink = MediaLink.Parse("https://example.com/watch/clip");
            var args = LinkImport.BuildDownloadArguments(webLink, 720, audioOnly: false,
                "/usr/bin/ffmpeg", "deno:/usr/bin/deno", proxyUri: proxy.ProxyUri);
            var proxyIdx = Array.IndexOf(args, "--proxy");
            var sepIdx = Array.IndexOf(args, "--");
            Check(proxyIdx >= 0 && proxyIdx + 1 < sepIdx && args[proxyIdx + 1] == proxy.ProxyUri,
                "LinkImport.BuildDownloadArguments wires --proxy before -- for generic web pages");
        }
        finally
        {
            secretStop.Cancel();
            secretListener.Stop();
            await acceptTask;
        }
    }

    // bug 27: unknown-duration tracks (Duration == 0) must not have Position clamped back to 1.0s by SeekSlider
    private static async Task CheckUnknownDurationDoesNotClampPositionAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug27-unknown-dur.json"));
        var player = new TestMediaPlayer();
        player.SetDuration(TimeSpan.Zero);
        using var vm = new MainWindowViewModel(() => { }, player, settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            vm.SetLocalMode(true);
            var unknownFile = Path.Combine(directory.FullName, "bug27-stream.mp4");
            File.WriteAllBytes(unknownFile, [0x00, 0x00, 0x00, 0x18]);
            await vm.AddLocalFilesAsync([unknownFile]);
            Check(vm.Queue[0].Duration == TimeSpan.Zero, "Bug 27 test track starts with unknown duration (0)");

            vm.PlayTrackCommand.Execute(vm.Queue[0]);
            player.RaisePosition(TimeSpan.FromSeconds(12.5));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var seekSlider = window.FindControl<BufferedSlider>("SeekSlider")!;
            Check(!vm.CanSeek && !seekSlider.IsEnabled, "SeekSlider stays disabled while duration is unknown");
            Check(Math.Abs(vm.Player.Position - 12.5) < 0.01 && vm.Player.TimeText == "0:12 / --:--",
                $"unknown-duration Position and TimeText are not clamped to 1s (pos={vm.Player.Position:0.##}, text='{vm.Player.TimeText}')");

            // once the engine discovers the actual duration, SeekSlider adopts the full range and current position
            player.SetDuration(TimeSpan.FromSeconds(60));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(vm.CanSeek && Math.Abs(seekSlider.Maximum - 60) < 0.01 && Math.Abs(seekSlider.Value - 12.5) < 0.01,
                $"SeekSlider syncs to real duration once discovered (max={seekSlider.Maximum:0.#}, val={seekSlider.Value:0.##})");
        }
        finally
        {
            window.Close();
        }
    }

    // bug 28: switching SelectedDokiTheme while artwork is downloading clears ArtworkStatus once download completes
    private static async Task CheckDokiArtworkStatusClearsAfterThemeSwitchAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug28-doki-status.json"));
        using var vm = new MainWindowViewModel(() => { }, null, settings);
        vm.ThemePreference = ThemePreference.Doki;
        var first = vm.DokiThemes[0];
        var second = vm.DokiThemes[1];
        vm.SelectedDokiTheme = first;

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.DokiArtworkDownloader = (_, token) => gate.Task.WaitAsync(token);

        var downloadTask = ((IAsyncRelayCommand)vm.DownloadDokiArtworkCommand).ExecuteAsync(null);
        await Until(() => vm.IsDownloadingArtwork && vm.ArtworkStatus.Contains(first.Name, StringComparison.Ordinal),
            "Bug 28 artwork download started for first theme");

        // switch to second theme while first theme's artwork is still downloading
        vm.SelectedDokiTheme = second;
        gate.SetResult();
        await downloadTask.WaitAsync(TimeSpan.FromSeconds(5));

        Check(!vm.IsDownloadingArtwork && !vm.HasArtworkStatus && vm.ArtworkStatus == "",
            $"ArtworkStatus cleared after switching Doki themes mid-download (status='{vm.ArtworkStatus}')");
    }

    // bug 29: demoting a member to Guest closes the YouTube Search modal and cancels any in-flight link import
    private static async Task CheckDemotionToGuestClosesSearchAndCancelsImportAsync(DirectoryInfo directory)
    {
        var hostSettings = new JsonSettingsService(Path.Combine(directory.FullName, "bug29-host.json"));
        var guestSettings = new JsonSettingsService(Path.Combine(directory.FullName, "bug29-guest.json"));
        using var host = new MainWindowViewModel(() => { }, new TestMediaPlayer(), hostSettings);
        using var client = new MainWindowViewModel(() => { }, new TestMediaPlayer(), guestSettings);

        host.UserName = "Owner";
        host.CreateRoomCommand.Execute(null);
        Check(host.CurrentRoom?.IsHost == true, "Bug 29 host room created");
        // changed after the room opened, so this also proves the live room picks it up
        host.NewMemberRole = RoomRole.Member;

        client.UserName = "MemberOne";
        client.JoinCodeDraft = host.CurrentRoom!.JoinCode;
        await ((IAsyncRelayCommand)client.JoinWithCodeCommand).ExecuteAsync(null);
        await Until(() => host.CurrentRoom.Members.Count == 2 && client.CurrentRoom?.Members.Count == 2,
            "Bug 29 client joined room");

        var memberEntry = host.CurrentRoom.Members.Single(m => !m.IsLocal);
        Check(memberEntry.Role == RoomRole.Member && client.CanAddMedia && !client.CanControlPlayback,
            "Bug 29 client joined with the role picked in the open room");

        var importCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.LinkPreparer = async (_, _, _, token, _) =>
        {
            var tcs = new TaskCompletionSource<LocalTrack>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = token.Register(() =>
            {
                importCanceled.TrySetResult(true);
                tcs.TrySetCanceled(token);
            });
            return await tcs.Task;
        };

        client.DiscoverOpen = true;
        client.LinkDraft = "https://www.youtube.com/watch?v=aqz-KE_bpKQ";
        var importTask = ((IAsyncRelayCommand)client.ImportCommand).ExecuteAsync(null);
        await Until(() => client.IsImporting && client.DiscoverOpen,
            "Bug 29 Member has Search open and an import in flight");

        // demote Member back to Guest
        memberEntry.SelectedRole = RoomRole.Guest;
        await Until(() => !client.CanAddMedia && !client.DiscoverOpen && !client.IsImporting,
            "demoting to Guest closes YouTube Search modal and stops in-flight import");
        Check(await importCanceled.Task.WaitAsync(TimeSpan.FromSeconds(3)),
            "in-flight import CancellationToken was canceled upon demotion to Guest");
        await importTask.WaitAsync(TimeSpan.FromSeconds(3));

        client.LeaveRoomCommand.Execute(null);
        host.LeaveRoomCommand.Execute(null);
    }

    // bug 30: Search inputs and Search button are disabled while downloading (while queuing direct links stays enabled)
    private static async Task CheckSearchControlsDisabledDuringDownloadAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug30-search-gate.json"));
        using var vm = new MainWindowViewModel(() => { }, new TestMediaPlayer(), settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            vm.CreateRoomCommand.Execute(null);
            var wav = CreateSilence(directory, name: "bug30.wav", seconds: 4);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.LinkPreparer = async (link, _, _, token, _) =>
            {
                await gate.Task.WaitAsync(token);
                var offer = new MediaOffer(Guid.NewGuid(), new FileInfo(wav).Length, ".wav",
                    new TrackMetadata("Song", "Artist", null, TimeSpan.FromSeconds(4), Path.GetFileName(wav)));
                return new LocalTrack(wav, offer, File.GetLastWriteTimeUtc(wav), Import: null, Link: link);
            };

            vm.LinkDraft = "https://www.youtube.com/watch?v=aqz-KE_bpKQ";
            var importTask = ((IAsyncRelayCommand)vm.ImportCommand).ExecuteAsync(null);
            await Until(() => vm.IsImporting, "Bug 30 download started");

            // open YouTube Search modal during active download
            vm.DiscoverOpen = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var modalSearchBox = window.FindControl<TextBox>("DiscoverySearchBox")!;
            var modalSearchButton = window.FindControl<Button>("DiscoverySearchButton")!;
            Check(!modalSearchBox.IsEffectivelyEnabled && !modalSearchButton.IsEffectivelyEnabled,
                "YouTube Search modal input and Search button are disabled during active download");

            vm.DiscoverOpen = false;
            vm.LinkDraft = "daft punk";
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var queueActionBtn = window.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Name == "ImportActionButton" && b.IsEffectivelyVisible);
            Check(!queueActionBtn.IsEffectivelyEnabled && Equals(queueActionBtn.Content, "Search"),
                "queue Search button is disabled for search queries while a download is running");

            // direct YouTube URL stays enabled so additional links can still be queued
            vm.LinkDraft = "https://www.youtube.com/watch?v=dQw4w9WgXcQ";
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(queueActionBtn.IsEffectivelyEnabled,
                "queue Add button stays enabled for direct URLs while downloading");

            // finish download and confirm search controls re-enable
            vm.LinkDraft = "daft punk";
            gate.SetResult();
            await importTask.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => !vm.IsImporting, "Bug 30 download finished");
            vm.DiscoverOpen = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(modalSearchBox.IsEffectivelyEnabled && modalSearchButton.IsEffectivelyEnabled && queueActionBtn.IsEffectivelyEnabled,
                "search inputs and buttons re-enable once download finishes");

            vm.DiscoverOpen = false;
            vm.LeaveRoomCommand.Execute(null);
        }
        finally
        {
            window.Close();
        }
    }

    // bug 31: sticky pause pill updates timestamp on paused seek and clears when skipping to another track while paused
    private static async Task CheckStickyPauseActivityUpdatesOnSeekAndClearsOnSkipAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug31-activity.json"));
        using var vm = new MainWindowViewModel(() => { }, new TestMediaPlayer(), settings);
        var alice = Guid.NewGuid();
        var track1 = Guid.NewGuid();
        var track2 = Guid.NewGuid();

        // pause track 1 at 0:05
        vm.ApplyPlaybackActivity(new RoomUpdate(
            Playback: new Playback(track1, false, 5_000, 0),
            Activity: new PlaybackActivity(alice, "Alice", PlaybackActivityKind.Pause, 5_000)));
        Check(vm.PlaybackActivity is { IsPause: true } && vm.PlaybackActivity.Detail == "paused at 0:05",
            "Bug 31 initial pause pill shows 0:05");

        // seek forward to 0:42 on the same track while paused -> returning pause pill must show 0:42 (not stale 0:05)
        vm.ApplyPlaybackActivity(new RoomUpdate(
            Playback: new Playback(track1, false, 42_000, 0),
            Activity: new PlaybackActivity(alice, "Alice", PlaybackActivityKind.SeekForward, 42_000)));
        Check(vm.PlaybackActivity is { IsSeekForward: true }, "Bug 31 transient seek pill shown");
        await Until(() => vm.PlaybackActivity is { IsPause: true },
            "Bug 31 pause pill returned after paused seek");
        Check(vm.PlaybackActivity!.Detail == "paused at 0:42",
            $"returning pause pill updated to new seek timestamp ('{vm.PlaybackActivity.Detail}')");

        // skip to track 2 while paused -> transient skip pill fades to null instead of reverting to track 1's pause pill
        vm.ApplyPlaybackActivity(new RoomUpdate(
            Playback: new Playback(track2, false, 0, 0),
            Activity: new PlaybackActivity(alice, "Alice", PlaybackActivityKind.Next, 0)));
        Check(vm.PlaybackActivity is { IsNext: true }, "Bug 31 transient next-track pill shown");
        await Until(() => vm.PlaybackActivity is null,
            "skipping to another track while paused clears the previous track's sticky pause pill");
    }

    // bug 32: LinkDiscovery search parsing skips blank \r\n lines, yt-dlp warnings, and malformed JSON
    private static void CheckLinkDiscoveryIgnoresBlankAndNonJsonStdout()
    {
        var stdout = string.Join("\r\n",
            "",
            "   ",
            "WARNING: [youtube] Falling back to generic extractor",
            "{broken json line",
            "[1, 2, 3]",
            "{\"id\":\"dQw4w9WgXcQ\",\"title\":\"First Track\",\"channel\":\"Chan\",\"duration\":212,\"view_count\":1500}",
            "{\"id\":\"live1234567\",\"title\":\"Live Stream\",\"live_status\":\"is_live\"}",
            "{\"id\":\"abcdefghijk\",\"title\":\"Second Track\",\"uploader\":\"Uploader\",\"duration\":65,\"view_count\":42}",
            "");

        var matches = LinkImport.ParseSearchOutput(stdout);
        Check(matches.Length == 2, $"expected 2 parsed matches (got {matches.Length})");
        Check(matches[0].Url == "https://www.youtube.com/watch?v=dQw4w9WgXcQ" && matches[0].Title == "First Track",
            "first valid JSON line parsed despite preceding blank/warning/malformed lines");
        Check(matches[1].Url == "https://www.youtube.com/watch?v=abcdefghijk" && matches[1].Title == "Second Track",
            "second valid JSON line parsed with CRLF endings");
    }

    // bug 33: settings temp file is created directly with 0600 permissions on Unix (no post-write chmod TOCTOU window)
    private static void CheckSettingsTempFileCreatedWith0600Mode(DirectoryInfo directory)
    {
        var options = JsonSettingsService.CreateTempFileOptions();
        Check(options.Mode == FileMode.CreateNew && options.Access == FileAccess.Write && options.Share == FileShare.None,
            "settings temp file options use CreateNew/Write/None");

        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode expected = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Check(options.UnixCreateMode == expected,
                $"UnixCreateMode is set to 0600 at open time (got {options.UnixCreateMode})");

            var path = Path.Combine(directory.FullName, "bug33-settings.json");
            var service = new JsonSettingsService(path);
            service.Save(new AppSettings { UserName = "SecretUser" });

            var mode = File.GetUnixFileMode(path);
            Check(mode == expected, $"saved settings file has 0600 mode (got {mode})");
        }
    }

    // bug 34: volatile _disposed and in-lock re-checks make Pause/Resume/Stop safe under concurrent Dispose
    private static async Task CheckLibVlcPauseResumeStopSafeDuringDisposeAsync(DirectoryInfo directory)
    {
        var wavPath = CreateSilence(directory, name: "bug34-tone.wav", seconds: 2);
        var source = MediaSource.FromFile(wavPath);

        for (var i = 0; i < 4; i++)
        {
            var player = new LibVlcMediaPlayer();
            if (!player.IsAvailable)
            {
                player.Dispose();
                return;
            }

            player.SetMute(true);
            player.Play(source);
            using var startGate = new ManualResetEventSlim(false);
            var tasks = new[]
            {
                Task.Run(() => { startGate.Wait(); for (var k = 0; k < 20; k++) player.Pause(); }),
                Task.Run(() => { startGate.Wait(); for (var k = 0; k < 20; k++) player.Resume(); }),
                Task.Run(() => { startGate.Wait(); for (var k = 0; k < 20; k++) player.Stop(); }),
                Task.Run(() => { startGate.Wait(); player.Dispose(); }),
            };
            startGate.Set();
            await Task.WhenAll(tasks);

            // post-dispose calls remain safe no-ops
            player.Pause();
            player.Resume();
            player.Stop();
            player.Seek(TimeSpan.FromSeconds(1));
        }

        Check(true, "LibVlcMediaPlayer Pause/Resume/Stop completed cleanly during and after concurrent Dispose");
    }

    // bug 35: RadioButton/SelectableTextBlock and !CanSeek do not swallow Left/Right arrows, and OnStudioDrop accepts http:// URLs
    private static async Task CheckArrowKeyPassthroughAndHttpDropAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug35-input.json"));
        var player = new TestMediaPlayer();
        player.SetDuration(TimeSpan.FromSeconds(60));
        using var vm = new MainWindowViewModel(() => { }, player, settings);
        var window = new MainWindow { DataContext = vm, Width = 1120, Height = 760 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // 1. When !CanSeek (empty queue), Left/Right arrows must NOT be swallowed by MainWindow
            Check(!vm.CanSeek, "Bug 35 starts with !CanSeek");
            var anyButton = window.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible && b.Focusable);
            anyButton.Focus();
            Dispatcher.UIThread.RunJobs();

            var noSeekRight = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right, KeyModifiers = KeyModifiers.None };
            anyButton.RaiseEvent(noSeekRight);
            Check(!noSeekRight.Handled, "Right arrow is not marked Handled when !CanSeek");

            var noSeekLeft = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Left, KeyModifiers = KeyModifiers.None };
            anyButton.RaiseEvent(noSeekLeft);
            Check(!noSeekLeft.Handled, "Left arrow is not marked Handled when !CanSeek");

            // Load a seekable track in solo mode so CanSeek == true
            vm.SetLocalMode(true);
            var wavPath = CreateSilence(directory, name: "bug35-track.wav", seconds: 15);
            await vm.AddLocalFilesAsync([wavPath]);
            vm.PlayTrackCommand.Execute(vm.Queue[0]);
            await Until(() => vm.CanSeek, "Bug 35 track is seekable in solo mode");
            vm.SeekBy(5);
            Dispatcher.UIThread.RunJobs();

            // 2. Positive control: focused normal button with CanSeek == true DOES seek on Right arrow
            anyButton.Focus();
            Dispatcher.UIThread.RunJobs();
            var posBefore = player.Position;
            var seekRight = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right, KeyModifiers = KeyModifiers.None };
            anyButton.RaiseEvent(seekRight);
            Check(seekRight.Handled && player.Position > posBefore,
                "Right arrow still seeks when a regular Button is focused and CanSeek is true");

            // 3. Focused RadioButton in Settings must NOT have Left/Right intercepted even while CanSeek is true
            // (local mode uses CompactTabControl)
            var compactTabs = window.FindControl<TabControl>("CompactTabControl")!;
            compactTabs.SelectedItem = window.FindControl<TabItem>("CompactSettingsTab")!;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var radio = window.GetVisualDescendants().OfType<RadioButton>().First(r => r.IsEffectivelyVisible);
            radio.Focus();
            Dispatcher.UIThread.RunJobs();
            var radioPosBefore = player.Position;
            var radioRight = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right, KeyModifiers = KeyModifiers.None };
            radio.RaiseEvent(radioRight);
            Check(!radioRight.Handled && player.Position == radioPosBefore,
                "focused RadioButton receives Right arrow without triggering seek");

            // 4. Focused SelectableTextBlock must NOT have Left/Right intercepted even while CanSeek is true
            vm.SetLocalMode(false);
            var wideTabs = window.FindControl<TabControl>("WideTabControl")!;
            wideTabs.SelectedItem = window.FindControl<TabItem>("WideRoomTab")!;
            vm.CreateRoomCommand.Execute(null);
            await Until(() => vm.IsUserInRoom, "Bug 35 room created for SelectableTextBlock check");
            await vm.AddLocalFilesAsync([wavPath]);
            await Until(() => vm.Queue.Count > 0, "Bug 35 room track queued");
            vm.PlayTrackCommand.Execute(vm.Queue[0]);
            await Until(() => vm.CanSeek, "Bug 35 room track is seekable");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var selectable = window.GetVisualDescendants().OfType<SelectableTextBlock>().First(t => t.IsEffectivelyVisible);
            selectable.Focus();
            Dispatcher.UIThread.RunJobs();
            var textPosBefore = player.Position;
            var textLeft = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Left, KeyModifiers = KeyModifiers.None };
            selectable.RaiseEvent(textLeft);
            Check(!textLeft.Handled && player.Position == textPosBefore,
                "focused SelectableTextBlock receives Left arrow without triggering seek");

            // 5. Dropping an http:// LAN Jellyfin URL onto MainWindow populates LinkDraft
            const string lanJellyfinUrl = "http://192.168.1.50:8096/web/#/details?id=abc123";
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateText(lanJellyfinUrl));
            var dropArgs = new DragEventArgs(DragDrop.DropEvent, data, window, new Point(20, 20), KeyModifiers.None);
            window.RaiseEvent(dropArgs);
            Dispatcher.UIThread.RunJobs();
            Check(vm.LinkDraft == lanJellyfinUrl,
                $"OnStudioDrop accepts http:// LAN Jellyfin URL (got '{vm.LinkDraft}')");

            Check(!MainWindow.IsDroppableLink("not a link") &&
                  MainWindow.IsDroppableLink("https://example.com/v") &&
                  MainWindow.IsDroppableLink("http://10.0.0.5:8096/x") &&
                  MainWindow.IsDroppableLink("spotify:track:123"),
                "IsDroppableLink accepts https://, http://, and spotify: while rejecting plain text");

            vm.LeaveRoomCommand.Execute(null);
        }
        finally
        {
            window.Close();
        }
    }

    // long enough that a busy machine never hides the controls between a key press and its check
    private static readonly TimeSpan FullscreenControlsStay = TimeSpan.FromMinutes(1);

    // lets the real idle timer hide the controls now, then keeps the next reveal on screen again
    private static async Task HideFullscreenControlsAsync(MainWindow window, Panel controls, string step)
    {
        window.FullscreenIdleTimeout = TimeSpan.FromMilliseconds(20);
        await Until(() => !controls.IsVisible, step);
        window.FullscreenIdleTimeout = FullscreenControlsStay;
    }

    // fullscreen controls stay hidden on keys with no function, and reveal on functional shortcuts
    private static async Task CheckFullscreenControlsOnlyShowForFunctionalKeysAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "fullscreen-keys.json"));
        var player = new TestMediaPlayer();
        using var vm = new MainWindowViewModel(() => { }, player, settings);
        var window = new MainWindow
        {
            DataContext = vm,
            Width = 960,
            Height = 560,
            FullscreenIdleTimeout = FullscreenControlsStay,
        };
        window.Show();
        try
        {
            var video1 = Path.Combine(directory.FullName, "fs-keys-1.mp4");
            var video2 = Path.Combine(directory.FullName, "fs-keys-2.mp4");
            File.WriteAllBytes(video1, [0x00, 0x00, 0x00, 0x18]);
            File.WriteAllBytes(video2, [0x00, 0x00, 0x00, 0x18]);

            vm.CreateRoomCommand.Execute(null);
            await vm.AddLocalFilesAsync([video1, video2]);
            vm.PlayTrackCommand.Execute(vm.Queue[0]);
            await Until(() => vm.Player.IsPlaying && vm.Player.HasVideo && vm.CanSeek, "fullscreen-keys video playing");

            var controls = window.FindControl<Panel>("FullscreenControls")!;
            var primaryMod = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

            vm.VideoViewMode = VideoViewMode.Fullscreen;
            Dispatcher.UIThread.RunJobs();
            Check(vm.IsVideoFullscreen && controls.IsVisible, "entering fullscreen shows controls initially");

            Task WaitHidden(string label) =>
                HideFullscreenControlsAsync(window, controls, $"fullscreen controls hid before {label}");

            void TapKey(PhysicalKey key, RawInputModifiers mods = RawInputModifiers.None)
            {
                window.KeyPressQwerty(key, mods);
                window.KeyReleaseQwerty(key, mods);
                Dispatcher.UIThread.RunJobs();
            }

            await WaitHidden("non-functional key checks");

            // plain unbound keys, modifiers, navigation keys, and C with no subtitle tracks must not reveal controls
            foreach (var key in new[]
                     {
                         PhysicalKey.A, PhysicalKey.B, PhysicalKey.G, PhysicalKey.H, PhysicalKey.W, PhysicalKey.Z,
                         PhysicalKey.Digit1, PhysicalKey.ArrowUp, PhysicalKey.ArrowDown, PhysicalKey.Tab,
                         PhysicalKey.Enter, PhysicalKey.ShiftLeft, PhysicalKey.ControlLeft, PhysicalKey.AltLeft,
                         PhysicalKey.Slash, PhysicalKey.C,
                     })
            {
                TapKey(key);
                Check(!controls.IsVisible, $"pressing {key} without a function kept fullscreen controls hidden");
            }

            // inline-only shortcuts suppressed in fullscreen and non-shortcut modified keys must not reveal controls
            foreach (var (key, mods) in new[]
                     {
                         (PhysicalKey.Digit1, primaryMod),
                         (PhysicalKey.Digit2, primaryMod),
                         (PhysicalKey.Digit3, primaryMod),
                         (PhysicalKey.Digit4, primaryMod),
                         (PhysicalKey.Comma, primaryMod),
                         (PhysicalKey.Tab, primaryMod),
                         (PhysicalKey.O, primaryMod),
                         (PhysicalKey.M, RawInputModifiers.Shift),
                         (PhysicalKey.K, RawInputModifiers.Shift),
                         (PhysicalKey.M, primaryMod),
                     })
            {
                TapKey(key, mods);
                Check(!controls.IsVisible, $"pressing {mods}+{key} without a fullscreen function kept controls hidden");
            }

            // functional shortcuts stay working and reveal controls
            var mutedBefore = vm.Player.IsMuted;
            TapKey(PhysicalKey.M);
            Check(vm.Player.IsMuted != mutedBefore && controls.IsVisible, "M toggles mute and shows controls");
            await WaitHidden("Ctrl+Up check");

            var volumeBefore = vm.Player.Volume;
            TapKey(PhysicalKey.ArrowUp, primaryMod);
            Check(vm.Player.Volume > volumeBefore && controls.IsVisible, "Ctrl+Up raises volume and shows controls");
            await WaitHidden("Ctrl+Down check");

            volumeBefore = vm.Player.Volume;
            TapKey(PhysicalKey.ArrowDown, primaryMod);
            Check(vm.Player.Volume < volumeBefore && controls.IsVisible, "Ctrl+Down lowers volume and shows controls");
            await WaitHidden("seek forward check");

            player.RaisePosition(TimeSpan.FromSeconds(10));
            Dispatcher.UIThread.RunJobs();
            var posBefore = vm.Player.Position;
            TapKey(PhysicalKey.ArrowRight);
            Check(vm.Player.Position > posBefore && controls.IsVisible, "Right arrow seeks forward and shows controls");
            await WaitHidden("seek backward check");

            posBefore = vm.Player.Position;
            TapKey(PhysicalKey.ArrowLeft);
            Check(vm.Player.Position < posBefore && controls.IsVisible, "Left arrow seeks backward and shows controls");
            await WaitHidden("L seek check");

            posBefore = vm.Player.Position;
            TapKey(PhysicalKey.L);
            Check(vm.Player.Position > posBefore && controls.IsVisible, "L seeks forward and shows controls");
            await WaitHidden("J seek check");

            posBefore = vm.Player.Position;
            TapKey(PhysicalKey.J);
            Check(vm.Player.Position < posBefore && controls.IsVisible, "J seeks backward and shows controls");
            await WaitHidden("Space check");

            var playingBefore = vm.Player.IsPlaying;
            TapKey(PhysicalKey.Space);
            Check(vm.Player.IsPlaying != playingBefore && controls.IsVisible, "Space toggles playback and shows controls");
            await WaitHidden("K check");

            playingBefore = vm.Player.IsPlaying;
            TapKey(PhysicalKey.K);
            Check(vm.Player.IsPlaying != playingBefore && controls.IsVisible, "K toggles playback and shows controls");
            await WaitHidden("C with captions check");

            // C becomes functional once captions exist
            player.RaiseTracks(new MediaTracksSnapshot(
                AudioTracks: [],
                ActiveAudioTrackId: -1,
                SubtitleTracks: [new MediaTrackOption(-1, "Off", IsOff: true), new MediaTrackOption(1, "English", "en", "SRT")],
                ActiveSubtitleTrackId: -1));
            Dispatcher.UIThread.RunJobs();
            Check(vm.Player.HasSubtitleTracks, "subtitle tracks snapshot enabled HasSubtitleTracks");
            await WaitHidden("C toggle captions check");
            TapKey(PhysicalKey.C);
            Check(vm.Player.AreSubtitlesActive && controls.IsVisible, "C toggles captions and shows controls when captions exist");
            await WaitHidden("P restart check");

            player.RaisePosition(TimeSpan.FromSeconds(10));
            Dispatcher.UIThread.RunJobs();
            TapKey(PhysicalKey.P);
            Check(vm.Player.Position < 1 && controls.IsVisible, "P restarts track and shows controls");
            await WaitHidden("N next track check");

            var trackBefore = vm.Player.CurrentTrack;
            TapKey(PhysicalKey.N);
            Check(!ReferenceEquals(vm.Player.CurrentTrack, trackBefore) && controls.IsVisible,
                "N advances to next track and shows controls");
            await WaitHidden("T switch to in-window check");

            // T switches fullscreen -> in-window and shows controls
            TapKey(PhysicalKey.T);
            Check(vm.IsVideoWindowMaximized && controls.IsVisible, "T switches to in-window mode and shows controls");
            await WaitHidden("in-window non-functional key check");

            TapKey(PhysicalKey.A);
            Check(!controls.IsVisible, "unbound key in in-window video mode also keeps controls hidden");

            // Esc exits video overlay
            TapKey(PhysicalKey.Escape);
            Check(vm.VideoViewMode == VideoViewMode.Inline && !vm.ShowVideoLarge, "Esc exits video overlay");

            // Guest without playback control: playback/seek keys do not reveal controls, local volume/mute keys still do
            vm.LeaveRoomCommand.Execute(null);

            using var host = new MainWindowViewModel(() => { }, new TestMediaPlayer(),
                new JsonSettingsService(Path.Combine(directory.FullName, "fullscreen-keys-host.json")));
            host.UserName = "Host";
            host.NewMemberRole = RoomRole.Guest;
            host.CreateRoomCommand.Execute(null);
            await host.AddLocalFilesAsync([video1]);

            vm.UserName = "GuestViewer";
            vm.JoinCodeDraft = host.CurrentRoom!.JoinCode;
            await ((IAsyncRelayCommand)vm.JoinWithCodeCommand).ExecuteAsync(null);
            await Until(() => host.CurrentRoom.Members.Count == 2 && vm.Queue.Count == 1,
                "fullscreen-keys guest joined room");

            host.PlayTrackCommand.Execute(host.Queue[0]);
            await Until(() => vm.Player.HasVideo && !vm.CanControlPlayback && !vm.CanSeek,
                "fullscreen-keys guest received video track without playback permission");

            vm.VideoViewMode = VideoViewMode.Fullscreen;
            Dispatcher.UIThread.RunJobs();
            await WaitHidden("guest non-functional playback keys check");

            foreach (var key in new[] { PhysicalKey.Space, PhysicalKey.K, PhysicalKey.J, PhysicalKey.L, PhysicalKey.ArrowLeft, PhysicalKey.ArrowRight, PhysicalKey.P, PhysicalKey.N })
            {
                TapKey(key);
                Check(!controls.IsVisible, $"guest pressing {key} without playback permission kept controls hidden");
            }

            // local volume/mute still works for Guest and shows controls
            var guestMutedBefore = vm.Player.IsMuted;
            TapKey(PhysicalKey.M);
            Check(vm.Player.IsMuted != guestMutedBefore && controls.IsVisible,
                "guest pressing M toggles local mute and shows controls");

            vm.LeaveRoomCommand.Execute(null);
            host.LeaveRoomCommand.Execute(null);
        }
        finally
        {
            window.Close();
        }
    }

    // Tab and Shift+Tab while FullscreenVideoOverlay covers the window must never focus hidden desktop controls
    private static async Task CheckFullscreenTabCannotFocusHiddenUiAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "fullscreen-tab-focus.json"));
        var player = new TestMediaPlayer();
        using var vm = new MainWindowViewModel(() => { }, player, settings);
        var window = new MainWindow
        {
            DataContext = vm,
            Width = 960,
            Height = 560,
            FullscreenIdleTimeout = FullscreenControlsStay,
        };
        window.Show();
        try
        {
            var video = Path.Combine(directory.FullName, "fs-tab.mp4");
            File.WriteAllBytes(video, [0x00, 0x00, 0x00, 0x18]);

            vm.CreateRoomCommand.Execute(null);
            await vm.AddLocalFilesAsync([video]);
            vm.PlayTrackCommand.Execute(vm.Queue[0]);
            await Until(() => vm.Player.IsPlaying && vm.Player.HasVideo && vm.CanSeek, "fullscreen-tab video playing");

            var overlay = window.FindControl<Panel>("FullscreenVideoOverlay")!;
            var controls = window.FindControl<Panel>("FullscreenControls")!;
            var syncPanel = window.FindControl<Border>("SyncDetailsPanel")!;
            var seekSlider = window.FindControl<BufferedSlider>("SeekSlider")!;
            var wideMain = window.FindControl<Grid>("WideMainContent")!;
            var queueLinkBox = wideMain.GetVisualDescendants().OfType<TextBox>()
                .First(tb => tb.Name == "QueueLinkBox" && tb.IsEffectivelyVisible);

            Check(overlay.FocusAdorner is null, "FullscreenVideoOverlay disables FocusAdorner so Tab cannot outline the video edge");

            void TapTab(bool shift = false)
            {
                var mods = shift ? RawInputModifiers.Shift : RawInputModifiers.None;
                window.KeyPressQwerty(PhysicalKey.Tab, mods);
                window.KeyReleaseQwerty(PhysicalKey.Tab, mods);
                Dispatcher.UIThread.RunJobs();
            }

            bool IsAllowedFocus(Control? focused, bool allowSyncDetails) =>
                focused is null ||
                ReferenceEquals(focused, overlay) ||
                (overlay.IsVisualAncestorOf(focused) && focused.IsEffectivelyVisible) ||
                (allowSyncDetails && syncPanel.IsVisualAncestorOf(focused) && focused.IsEffectivelyVisible);

            void AssertTabStaysVisible(string phase, bool allowSyncDetails = false)
            {
                for (var i = 0; i < 12; i++)
                {
                    TapTab(shift: false);
                    var focused = window.FocusManager?.GetFocusedElement() as Control;
                    Check(IsAllowedFocus(focused, allowSyncDetails),
                        $"{phase}: Tab #{i + 1} stayed off covered UI (focused={focused?.Name ?? focused?.GetType().Name ?? "null"})");
                }

                for (var i = 0; i < 12; i++)
                {
                    TapTab(shift: true);
                    var focused = window.FocusManager?.GetFocusedElement() as Control;
                    Check(IsAllowedFocus(focused, allowSyncDetails),
                        $"{phase}: Shift+Tab #{i + 1} stayed off covered UI (focused={focused?.Name ?? focused?.GetType().Name ?? "null"})");
                }
            }

            // focus an underlying control via Tab before entering fullscreen so its focus must be cleared
            queueLinkBox.Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            Check(ReferenceEquals(window.FocusManager?.GetFocusedElement(), queueLinkBox),
                "QueueLinkBox focused before entering fullscreen");

            foreach (var mode in new[] { VideoViewMode.Fullscreen, VideoViewMode.Window })
            {
                vm.VideoViewMode = mode;
                Dispatcher.UIThread.RunJobs();

                var initialFocus = window.FocusManager?.GetFocusedElement() as Control;
                Check(IsAllowedFocus(initialFocus, allowSyncDetails: false),
                    $"{mode}: entering overlay cleared behind-video focus (focused={initialFocus?.Name ?? initialFocus?.GetType().Name ?? "null"})");

                // controls visible: Tab and Shift+Tab only visit visible overlay controls
                Check(controls.IsVisible, $"{mode}: controls visible initially");
                AssertTabStaysVisible($"{mode} controls visible");

                // controls auto-hidden: Tab and Shift+Tab never reach covered controls or reveal controls
                await HideFullscreenControlsAsync(window, controls, $"{mode}: controls auto-hid");
                AssertTabStaysVisible($"{mode} controls hidden");
                Check(!controls.IsVisible, $"{mode}: Tab/Shift+Tab kept hidden controls hidden");

                // sync details open over video: Tab only visits overlay or visible sync details, never covered UI
                vm.ToggleSyncDetailsCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Check(vm.SyncDetails.IsOpen && syncPanel.IsEffectivelyVisible, $"{mode}: sync details opened over video");
                AssertTabStaysVisible($"{mode} sync details open", allowSyncDetails: true);
                vm.SyncDetails.Close();
                Dispatcher.UIThread.RunJobs();
            }

            // compact layout while in fullscreen also blocks covered controls
            window.Width = 600;
            Dispatcher.UIThread.RunJobs();
            vm.VideoViewMode = VideoViewMode.Fullscreen;
            Dispatcher.UIThread.RunJobs();
            await HideFullscreenControlsAsync(window, controls, "compact fullscreen controls auto-hid");
            AssertTabStaysVisible("compact fullscreen hidden");

            // exiting back to inline restores main desktop controls to visible & focusable
            vm.VideoViewMode = VideoViewMode.Inline;
            window.Width = 960;
            Dispatcher.UIThread.RunJobs();
            Check(wideMain.IsEffectivelyVisible && wideMain.IsEffectivelyEnabled && seekSlider.IsEffectivelyVisible,
                "exiting fullscreen restores main UI controls");
            queueLinkBox.Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            Check(ReferenceEquals(window.FocusManager?.GetFocusedElement(), queueLinkBox),
                "QueueLinkBox is focusable again after exiting fullscreen");

            vm.LeaveRoomCommand.Execute(null);
        }
        finally
        {
            window.Close();
        }
    }

    // clicking the inline video or non-focusable chrome unfocuses text inputs so Space pauses,
    // and double-seeking or reloading the same video preserves caption selection
    private static async Task CheckSpacePauseAfterClickingVideoAndSubtitlePersistenceAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "space-subs.json"));
        var player = new TestMediaPlayer();
        using var vm = new MainWindowViewModel(() => { }, player, settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            var video = Path.Combine(directory.FullName, "space-subs.mp4");
            File.WriteAllBytes(video, [0x00, 0x00, 0x00, 0x18]);

            vm.CreateRoomCommand.Execute(null);
            await vm.AddLocalFilesAsync([video]);
            vm.PlayTrackCommand.Execute(vm.Queue[0]);
            await Until(() => vm.Player.IsPlaying && vm.Player.HasVideo && vm.CanSeek, "space-subs video playing");

            var wideMain = window.FindControl<Grid>("WideMainContent")!;
            var queueLinkBox = wideMain.GetVisualDescendants().OfType<TextBox>()
                .First(tb => tb.Name == "QueueLinkBox" && tb.IsEffectivelyVisible);
            var inlineVideo = wideMain.GetVisualDescendants().OfType<Border>()
                .First(b => b.Classes.Contains("videoSurface") && b.IsEffectivelyVisible);

            // 1. Space does not pause while typing inside QueueLinkBox, then immediately pauses after clicking the video
            queueLinkBox.Focus();
            Dispatcher.UIThread.RunJobs();
            Check(ReferenceEquals(window.FocusManager?.GetFocusedElement(), queueLinkBox), "QueueLinkBox focused");

            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Check(vm.Player.IsPlaying, "Space while QueueLinkBox focused did not pause playback");

            var videoCenter = inlineVideo.TranslatePoint(
                new Point(inlineVideo.Bounds.Width / 2, inlineVideo.Bounds.Height / 2), window)!.Value;
            window.MouseDown(videoCenter, MouseButton.Left);
            window.MouseUp(videoCenter, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Check(!ReferenceEquals(window.FocusManager?.GetFocusedElement(), queueLinkBox),
                "clicking inline video cleared QueueLinkBox focus");

            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Check(!vm.Player.IsPlaying, "Space paused video immediately after clicking inline video");

            // resume for subtitle persistence checks
            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            await Until(() => vm.Player.IsPlaying && player.IsPlaying, "video resumed for subtitle persistence checks");

            // 2. Rapid double-seek in a room does not Stop() the player or drop active captions
            var subs = new MediaTracksSnapshot(
                AudioTracks: [new MediaTrackOption(1, "English", "en", "AAC")],
                ActiveAudioTrackId: 1,
                SubtitleTracks:
                [
                    new MediaTrackOption(-1, "Off", IsOff: true),
                    new MediaTrackOption(3, "English (auto)", "en", "Timed Text"),
                ],
                ActiveSubtitleTrackId: -1);
            player.RaiseTracks(subs);
            Dispatcher.UIThread.RunJobs();

            Check(vm.Player.SelectSubtitleTrack(3) && vm.Player.AreSubtitlesActive, "enabled English auto-captions");
            var stopsBefore = player.StopCount;

            // two rapid seeks within StartLeadMs (350 ms)
            vm.SeekBy(5);
            Dispatcher.UIThread.RunJobs();
            vm.SeekBy(5);
            Dispatcher.UIThread.RunJobs();

            await Until(() => player.IsPlaying, "double-seek finished scheduled resume");
            Check(player.StopCount == stopsBefore,
                $"rapid double-seek did not stop/reload loaded video (stops={player.StopCount - stopsBefore})");
            Check(vm.Player.AreSubtitlesActive, "rapid double-seek kept captions active");

            // 3. Same-video quality replacement (ReplaceLocalVideo) restores active captions when tracks re-arrive
            vm.LeaveRoomCommand.Execute(null);
            vm.SetLocalMode(true);
            await vm.AddLocalFilesAsync([video]);
            vm.PlayTrackCommand.Execute(vm.Queue[0]);
            await Until(() => vm.Player.IsPlaying && vm.Player.HasVideo, "solo video playing");

            player.RaiseTracks(subs);
            Dispatcher.UIThread.RunJobs();
            Check(vm.Player.SelectSubtitleTrack(3) && vm.Player.AreSubtitlesActive, "solo captions enabled");

            var meta = new TrackMetadata(vm.Queue[0].Title, vm.Queue[0].Artist, vm.Queue[0].Album,
                vm.Queue[0].Duration, vm.Queue[0].FileName);
            var replacement = new QueueTrackViewModel(MediaSource.FromFile(video), meta, vm.UserName);
            vm.Player.ReplaceLocalVideo(replacement);
            Dispatcher.UIThread.RunJobs();
            // LibVLC opens the replacement with default active subtitle -1
            player.RaiseTracks(subs);
            Dispatcher.UIThread.RunJobs();
            Check(vm.Player.AreSubtitlesActive && player.LastSubtitleTrackId == 3,
                $"ReplaceLocalVideo restored caption track 3 (active={vm.Player.AreSubtitlesActive}, last={player.LastSubtitleTrackId})");

            // 4. Stale PlaybackStateChanged(true) queued before solo Space pause cannot overwrite IsPlaying back to true
            player.RaisePlaybackState(true);
            vm.Player.PlayPauseCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Check(!vm.Player.IsPlaying, "stale solo PlaybackStateChanged(true) did not undo Space pause");

            vm.LeaveRoomCommand.Execute(null);
        }
        finally
        {
            window.Close();
        }
    }

    internal sealed class TestMediaPlayer : IMediaPlayer
    {
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPlaying { get; private set; }
        public TimeSpan Position { get; private set; }
        public TimeSpan Duration { get; private set; } = TimeSpan.FromSeconds(30);
        public MediaTracksSnapshot Tracks { get; private set; } = MediaTracksSnapshot.Empty;

        public event Action<TimeSpan>? PositionChanged;
        public event Action<TimeSpan>? DurationChanged;
        public event Action<bool>? PlaybackStateChanged;
        public event Action<bool>? BufferingChanged { add { } remove { } }
        public event Action? MediaEnded;
        public event Action<string>? PlaybackError;
        public event Action<int, bool>? ExternalAudioChanged { add { } remove { } }
        public event Action<MediaQualityInfo?>? MediaQualityChanged;
        public event Action<MediaTracksSnapshot>? TracksChanged;

        public bool Play(MediaSource source, TimeSpan? startPosition = null)
        {
            Position = startPosition ?? TimeSpan.Zero;
            IsPlaying = true;
            PlaybackStateChanged?.Invoke(true);
            PositionChanged?.Invoke(Position);
            DurationChanged?.Invoke(Duration);
            return true;
        }

        public void Pause()
        {
            IsPlaying = false;
            PlaybackStateChanged?.Invoke(false);
        }

        public void Resume()
        {
            IsPlaying = true;
            PlaybackStateChanged?.Invoke(true);
        }

        public int StopCount { get; private set; }
        public int LastSubtitleTrackId { get; private set; } = -1;

        public void Stop()
        {
            StopCount++;
            IsPlaying = false;
            Position = TimeSpan.Zero;
            PlaybackStateChanged?.Invoke(false);
        }

        public void Seek(TimeSpan position)
        {
            Position = position;
            PositionChanged?.Invoke(position);
        }

        public void SetVolume(int volume) { }
        public void SetMute(bool isMuted) { }
        public bool SetSubtitleTrack(int trackId)
        {
            LastSubtitleTrackId = trackId;
            return true;
        }
        public void Dispose() { }

        public void RaisePlaybackState(bool playing) => PlaybackStateChanged?.Invoke(playing);

        public void SetDuration(TimeSpan duration)
        {
            Duration = duration;
            DurationChanged?.Invoke(duration);
        }

        public void RaisePosition(TimeSpan position)
        {
            Position = position;
            PositionChanged?.Invoke(position);
        }

        public void RaiseError(string message) => PlaybackError?.Invoke(message);
        public void RaiseQuality(MediaQualityInfo? quality) => MediaQualityChanged?.Invoke(quality);
        public void RaiseTracks(MediaTracksSnapshot tracks)
        {
            Tracks = tracks;
            TracksChanged?.Invoke(tracks);
        }
        public void RaiseEnded() => MediaEnded?.Invoke();
    }

    // live subtitle style changes reload LibVLC seamlessly while preserving playback state, position, and track selection
    private static async Task CheckLibVlcInstantSubtitleStyleReloadAsync(DirectoryInfo directory)
    {
        var srtPath = Path.Combine(directory.FullName, "sub-reload.srt");
        var mkvPath = Path.Combine(directory.FullName, "sub-reload.mkv");
        File.WriteAllText(srtPath, "1\n00:00:00,000 --> 00:00:08,000\nHello subtitle reload test\n");

        var muxed = false;
        try
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = $"-y -f lavfi -i color=c=black:s=160x90:r=10:d=8 -f lavfi -i anullsrc=r=8000:cl=mono -i \"{srtPath}\" -t 8 -map 0:v -map 1:a -map 2:s -c:v mpeg4 -c:a pcm_s16le -c:s srt -disposition:s:0 default \"{mkvPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (proc is not null)
            {
                await proc.WaitForExitAsync();
                muxed = proc.ExitCode == 0 && File.Exists(mkvPath);
            }
        }
        catch
        {
            muxed = false;
        }

        if (!muxed)
        {
            Console.WriteLine("skipping live LibVLC subtitle reload check (ffmpeg unavailable)");
            return;
        }

        using var vlc = new LibVlcMediaPlayer { SubtitleReloadDebounceMs = 50 };
        if (!vlc.IsAvailable)
        {
            return;
        }

        var ended = 0;
        var errors = 0;
        vlc.MediaEnded += () => System.Threading.Interlocked.Increment(ref ended);
        vlc.PlaybackError += _ => System.Threading.Interlocked.Increment(ref errors);

        Check(vlc.Play(MediaSource.FromFile(mkvPath)), "live subtitle test started video");
        await Until(() => vlc.IsPlaying && vlc.Tracks.SubtitleTracks.Any(t => !t.IsOff),
            "live subtitle test discovered subtitle track");

        var subTrack = vlc.Tracks.SubtitleTracks.First(t => !t.IsOff);
        if (vlc.Tracks.ActiveSubtitleTrackId != subTrack.Id)
        {
            Check(vlc.SetSubtitleTrack(subTrack.Id), "enabled subtitle track");
        }

        vlc.Seek(TimeSpan.FromSeconds(2.5));
        await Until(() => vlc.Position >= TimeSpan.FromSeconds(2.0), "live subtitle test reached 2s");

        // 1. Live style update while playing
        var playingStyle = new SubtitleStyle(140, "Sans", "#0F172A", 80);
        vlc.SetSubtitleStyle(playingStyle);
        await Until(() => vlc.SubtitleReloadCount >= 1 && vlc.AppliedSubtitleStyle == playingStyle,
            "subtitle style change applied live while playing");
        await Until(() => vlc.IsPlaying && vlc.Position >= TimeSpan.FromSeconds(1.8),
            "live subtitle reload preserved playing state and position");
        Check(vlc.Tracks.ActiveSubtitleTrackId >= 0 &&
              vlc.Tracks.SubtitleTracks.Any(t => !t.IsOff && t.Id == vlc.Tracks.ActiveSubtitleTrackId) &&
              ended == 0 && errors == 0,
            $"live subtitle reload kept active track without spurious end/error (spu={vlc.Tracks.ActiveSubtitleTrackId}, ended={ended}, errors={errors})");

        // 2. Live style update while paused stays paused
        vlc.Pause();
        await Until(() => !vlc.IsPlaying, "live subtitle test paused");
        var pausedStyle = new SubtitleStyle(160, "Sans", "#000000", 50);
        vlc.SetSubtitleStyle(pausedStyle);
        await Until(() => vlc.SubtitleReloadCount >= 2 && vlc.AppliedSubtitleStyle == pausedStyle,
            "subtitle style change applied live while paused");
        await Task.Delay(350);
        Check(!vlc.IsPlaying && ended == 0 && errors == 0,
            $"live subtitle reload while paused stayed paused (playing={vlc.IsPlaying}, ended={ended}, errors={errors})");

        // 3. Changing style while subtitles are Off skips reload until subtitles are turned back On
        Check(vlc.SetSubtitleTrack(-1), "turned subtitles off");
        var reloadsBeforeOffChange = vlc.SubtitleReloadCount;
        var deferredStyle = new SubtitleStyle(115, "", "#000000", 0);
        vlc.SetSubtitleStyle(deferredStyle);
        await Task.Delay(200);
        Check(vlc.SubtitleReloadCount == reloadsBeforeOffChange,
            "changing subtitle style while captions are off does not reload playback unnecessarily");

        var currentSubTrack = vlc.Tracks.SubtitleTracks.First(t => !t.IsOff);
        Check(vlc.SetSubtitleTrack(currentSubTrack.Id), "re-enabled subtitle track after off-state style change");
        await Until(() => vlc.SubtitleReloadCount > reloadsBeforeOffChange && vlc.AppliedSubtitleStyle == deferredStyle,
            "enabling captions after an off-state style change immediately applies the updated style");

        vlc.Stop();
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
