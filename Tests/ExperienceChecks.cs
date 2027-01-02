using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using playroom.Views;
using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Checks public media with a local uploader and an independent playback engine.</summary>
internal static class ExperienceChecks
{
    public static async Task CheckThemesAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "appearance.json"));
        var sampleBg = CreateTestPng(directory, "custom-bg.png");
        static bool IsAlphabetical(IReadOnlyList<DokiTheme> list)
        {
            for (var i = 1; i < list.Count; i++)
            {
                var cmp = StringComparer.InvariantCultureIgnoreCase.Compare(list[i - 1].Name, list[i].Name);
                if (cmp == 0)
                    cmp = StringComparer.InvariantCultureIgnoreCase.Compare(list[i - 1].Group, list[i].Group);
                if (cmp > 0) return false;
            }
            return true;
        }

        string selectedDokiId;
        using (var vm = new MainWindowViewModel(() => { }, null, settings))
        {
            Check(vm.Presets.Select(p => p.Accent).SequenceEqual(["#03B6FE", "#FF3287", "#FECA01"]) &&
                  vm.AccentChoices is [SystemAccentOption, StudioPreset, StudioPreset, StudioPreset, CustomAccentOption],
                "the accent row is System, the three logo colors and a custom color");
            Check(vm.ThemePreference == ThemePreference.Black && vm.Preset.Name == "Blue" && vm.Preset.IsSelected && vm.Presets.Count(p => p.IsSelected) == 1 &&
                  !vm.IsDokiTheme && vm.ShowsAccentPicker && vm.Background == BackgroundSource.None &&
                  !vm.IsSystemAccentSelected && !vm.IsCustomAccentSelected,
                "first launch uses the black theme and logo blue with one selected circle and no background");

            // accent choices work on Black (AMOLED) and only one circle is ever selected
            Check(vm.IsAmoledBlack && vm.ShowsAccentPicker, "Black (AMOLED) theme keeps the accent picker");
            vm.ToggleCustomAccentEditorCommand.Execute(null);
            Check(vm.IsCustomAccentEditorOpen, "custom accent editor opens from the + circle");
            Check(vm.CustomAccentDraftColor.ToRgb() == Color.Parse("#03B6FE"), "the picker opens on the saved custom color");
            vm.CustomAccentDraftColor = new HsvColor(1, 120, 1, 1);
            Check(vm.CustomAccentDraft == "#00FF00" && vm.AccentMode == AccentSource.Default,
                "picking a color fills in the hex without applying it");
            vm.CustomAccentDraftColor = new HsvColor(1, 120, 0, 0);
            Check(vm.CustomAccentDraft == "#000000" && vm.CustomAccentDraftColor.H == 120, "picking black keeps the hue");
            vm.CustomAccentDraft = "#FF0000";
            Check(vm.CustomAccentDraftColor == new HsvColor(1, 0, 1, 1), "typing a hex moves the picker");
            vm.CustomAccentDraft = "bad";
            Check(vm.CustomAccentDraftColor == new HsvColor(1, 0, 1, 1), "an unfinished hex leaves the picker alone");
            vm.SaveCustomAccentCommand.Execute(null);
            Check(vm.HasStatusError && vm.AccentMode == AccentSource.Default && vm.IsCustomAccentEditorOpen,
                "invalid custom accent hex rejected");
            vm.CustomAccentDraft = "#E11D48";
            vm.SaveCustomAccentCommand.Execute(null);
            Check(vm.IsCustomAccentSelected && vm.CustomAccent == "#E11D48" && !vm.IsCustomAccentEditorOpen &&
                  vm.Presets.All(p => !p.IsSelected) && !vm.IsSystemAccentSelected,
                "custom accent is the only selected circle");
            var pink = vm.Presets.Single(p => p.Name == "Pink");
            vm.SelectPresetCommand.Execute(pink);
            Check(vm.Preset == pink && pink.IsSelected && vm.Presets.Count(p => p.IsSelected) == 1 &&
                  !vm.IsCustomAccentSelected && !vm.IsSystemAccentSelected,
                "logo color circle works on Black and is the only selected circle");
            vm.SelectSystemAccentCommand.Execute(null);
            Check(vm.IsSystemAccentSelected && vm.AccentMode == AccentSource.System && vm.Presets.All(p => !p.IsSelected),
                "system accent is the only selected circle");
            vm.SelectPresetCommand.Execute(pink);

            // test Doki theme catalog, alphabetical ordering, filter, selection, and local custom background image
            Check(vm.DokiThemes.Count >= 50 && vm.FilteredDokiThemes.Length == vm.DokiThemes.Count,
                "embedded Doki Theme catalog loaded");
            Check(IsAlphabetical(vm.DokiThemes) && IsAlphabetical(vm.FilteredDokiThemes),
                "Doki themes are sorted alphabetically when unfiltered");
            vm.DokiFilter = "re zero";
            Check(vm.FilteredDokiThemes.Length >= 3 && IsAlphabetical(vm.FilteredDokiThemes),
                "Doki filter keeps results sorted alphabetically");
            vm.DokiFilter = "zero two";
            Check(vm.FilteredDokiThemes.Length > 0 &&
                  IsAlphabetical(vm.FilteredDokiThemes) &&
                  vm.FilteredDokiThemes.All(t => t.Name.Contains("Zero Two", StringComparison.OrdinalIgnoreCase) ||
                      t.DisplayName.Contains("Zero Two", StringComparison.OrdinalIgnoreCase)),
                "Doki filter narrows themes by character in alphabetical order");
            var doki = vm.FilteredDokiThemes[0];
            selectedDokiId = doki.Id;
            vm.SelectedDokiTheme = doki;
            Check(vm.IsDokiTheme && vm.ThemePreference == ThemePreference.Doki && !vm.ShowsAccentPicker &&
                  vm.Background == BackgroundSource.None,
                "picking a Doki theme switches Theme to Doki, hides the Accent row, and skips auto-downloading artwork");
            vm.DokiFilter = "no theme matches this";
            Check(vm.FilteredDokiThemes.Contains(doki), "filtering keeps the selected Doki theme in the list");
            vm.SelectedDokiTheme = null;
            Check(vm.SelectedDokiTheme == doki && vm.IsDokiTheme, "the Doki list cannot clear the theme while Doki is active");
            vm.DokiFilter = "";
            vm.Background = BackgroundSource.DokiArtwork;
            Check(vm.Background == BackgroundSource.DokiArtwork && vm.IsBackgroundDokiArtwork, "Doki artwork background selected");
            vm.ThemePreference = ThemePreference.Light;
            Check(!vm.IsDokiTheme && vm.Background == BackgroundSource.None && vm.ShowsAccentPicker && pink.IsSelected,
                "leaving Doki drops the artwork background and restores the accent picker");
            vm.ThemePreference = ThemePreference.Doki;
            Check(vm.SelectedDokiTheme == doki, "returning to Doki restores the last Doki theme");
            vm.SetCustomBackground(sampleBg);
            Check(vm.Background == BackgroundSource.Image && vm.IsBackgroundImage && vm.CustomBackgroundName == "custom-bg.png",
                "choosing an image selects the Image background");
            var goneBg = CreateTestPng(directory, "gone-bg.png");
            vm.SetCustomBackground(goneBg);
            vm.Background = BackgroundSource.None;
            File.Delete(goneBg);
            Check(!vm.CanReuseCustomBackground, "a deleted background image is not reused by the Image option");
            vm.SetCustomBackground(sampleBg);
            Check(vm.CanReuseCustomBackground, "an existing background image is reused by the Image option");
        }
        using var restored = new MainWindowViewModel(() => { }, null, settings);
        Check(restored.Preset.Name == "Pink" && restored.AccentMode == AccentSource.Default &&
            restored.ThemePreference == ThemePreference.Doki &&
            restored.CustomAccent == "#E11D48" &&
            restored.SelectedDokiTheme?.Id == selectedDokiId &&
            restored.FilteredDokiThemes.Contains(restored.SelectedDokiTheme) &&
            IsAlphabetical(restored.FilteredDokiThemes) &&
            restored.Background == BackgroundSource.Image,
            "theme, accent, Doki theme and background survive restart");
        restored.ClearCustomBackgroundCommand.Execute(null);
        Check(!restored.HasCustomBackground && !restored.HasWindowBackgroundImage &&
            restored.Background == BackgroundSource.None, "clearing custom background removes image");
        restored.ThemePreference = ThemePreference.System;
        CheckRolePermissions();
        await CheckVideoQualityMenuAsync(directory);
        await CheckBackgroundSurfacesAsync(directory);
        await CheckVideoFullscreenAsync(directory);
        await CheckControlsAsync(directory);
        await CheckUnreadChatIndicatorAsync(directory);
        await CheckUpdateCheckerAsync(directory);
    }

    private static async Task CheckUpdateCheckerAsync(DirectoryInfo directory)
    {
        // version parsing and GitHub releases selection
        const string sampleReleases = """
            [
              { "tag_name": "v0.9", "draft": true, "prerelease": true, "html_url": "https://github.com/type-3-fun-studio/playroom/releases/tag/v0.9" },
              { "tag_name": "v0.5-jellyfin.2", "draft": false, "prerelease": true, "html_url": "https://github.com/type-3-fun-studio/playroom/releases/tag/v0.5-jellyfin.2" },
              { "tag_name": "v0.5-other.1", "draft": false, "prerelease": true, "html_url": "https://github.com/type-3-fun-studio/playroom/releases/tag/v0.5-other.1" },
              { "tag_name": "v0.4.1", "draft": false, "prerelease": true, "html_url": "https://github.com/type-3-fun-studio/playroom/releases/tag/v0.4.1" },
              { "tag_name": "v0.4", "draft": false, "prerelease": true, "html_url": "https://github.com/type-3-fun-studio/playroom/releases/tag/v0.4" },
              { "tag_name": "v0.3", "draft": false, "prerelease": true, "html_url": "https://github.com/type-3-fun-studio/playroom/releases/tag/v0.3" }
            ]
            """;

        Check(UpdateChecker.FindNewerRelease(sampleReleases, "v0.4.1") is null,
            "v0.4.1 ignores draft releases and suffixed branch previews like v0.5-jellyfin.2");
        var found = UpdateChecker.FindNewerRelease(sampleReleases, "v0.4.0");
        Check(found is { TagName: "v0.4.1", IsPrerelease: true, ReleaseUrl: "https://github.com/type-3-fun-studio/playroom/releases/tag/v0.4.1" },
            "mainline v0.4.0 picks v0.4.1 and skips suffixed v0.5-jellyfin.2");
        var jellyfinNext = UpdateChecker.FindNewerRelease(sampleReleases, "v0.5.0-jellyfin.1");
        Check(jellyfinNext is { TagName: "v0.5-jellyfin.2", IsPrerelease: true },
            "suffixed jellyfin build follows newer jellyfin previews and skips unrelated channels");

        const string stableVsPrerelease = """
            [
              { "tag_name": "v0.4.0-rc.1", "draft": false, "prerelease": true, "html_url": "https://evil.example/phish" },
              { "tag_name": "v0.4.0", "draft": false, "prerelease": false, "html_url": "https://github.com/type-3-fun-studio/playroom/releases/tag/v0.4.0" }
            ]
            """;
        var stable = UpdateChecker.FindNewerRelease(stableVsPrerelease, "v0.4.0-rc.1");
        Check(stable is { TagName: "v0.4.0", IsPrerelease: false },
            "stable release sorts ahead of same-version prerelease");
        Check(UpdateChecker.SanitizeReleaseUrl("https://evil.example/phish") == UpdateChecker.ReleasesPageUrl,
            "untrusted release URL falls back to official GitHub releases page");

        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "update-check.json"));
        using var vm = new MainWindowViewModel(() => { }, new FakeMediaPlayer(), settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            var badge = window.FindControl<Border>("UpdateStatusBadge")!;
            Check(!vm.HasUpdateAvailable && !badge.IsEffectivelyVisible,
                "update badge starts hidden before a check finds a newer release");

            vm.UpdateFetcher = (_, _) => Task.FromResult<UpdateInfo?>(
                new UpdateInfo("v0.4", "https://github.com/type-3-fun-studio/playroom/releases/tag/v0.4", IsPrerelease: true, []));
            await vm.CheckForUpdatesAsync(userInitiated: false);
            window.UpdateLayout();

            Check(vm.HasUpdateAvailable && vm.ShowStatusBarUpdate &&
                  vm.UpdateLabel == "New prerelease available" &&
                  vm.UpdateAboutLabel == "New prerelease available (v0.4)" &&
                  badge.IsEffectivelyVisible,
                "newer prerelease shows 'New prerelease available' in status bar");

            window.FindControl<TabControl>("WideTabControl")!.SelectedItem = window.FindControl<TabItem>("WideSettingsTab");
            window.UpdateLayout();
            var aboutButton = window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Name == "AboutUpdateButton" && b.IsEffectivelyVisible);
            Check(aboutButton is not null, "Settings About section shows the prerelease update link");

            vm.DismissUpdateCommand.Execute(null);
            window.UpdateLayout();
            Check(!vm.ShowStatusBarUpdate && !badge.IsEffectivelyVisible && vm.HasUpdateAvailable &&
                  aboutButton!.IsEffectivelyVisible,
                "dismissing status bar update hides the badge while keeping the About link");

            vm.UpdateFetcher = (_, _) => Task.FromResult<UpdateInfo?>(null);
            await vm.CheckForUpdatesAsync(userInitiated: true);
            Check(!vm.HasUpdateAvailable && vm.UpdateCheckStatus == "Up to date",
                "manual check when up to date clears update notice and reports Up to date");

            vm.UpdateFetcher = (_, _) => throw new System.Net.Http.HttpRequestException("offline");
            await vm.CheckForUpdatesAsync(userInitiated: false);
            Check(vm.UpdateCheckStatus == "Up to date",
                "silent startup check does not overwrite status on network error");
            await vm.CheckForUpdatesAsync(userInitiated: true);
            Check(vm.UpdateCheckStatus == "Could not check for updates.",
                "manual check reports network failure cleanly");

            // filtering Doki themes must not trigger full-tree resource broadcasts, and theme switches batch into one
            vm.ThemePreference = ThemePreference.Doki;
            var firstDoki = vm.DokiThemes[0];
            var sameVariantDoki = vm.DokiThemes.First(t => !ReferenceEquals(t, firstDoki) && t.Dark == firstDoki.Dark);
            vm.SelectedDokiTheme = firstDoki;
            window.UpdateLayout();

            var resourceChanges = 0;
            void CountResourcesChanged(object? s, ResourcesChangedEventArgs e) => resourceChanges++;
            Application.Current!.ResourcesChanged += CountResourcesChanged;
            try
            {
                foreach (var query in new[] { "a", "as", "z", "" })
                {
                    vm.DokiFilter = query;
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                }
                Check(resourceChanges == 0 && vm.SelectedDokiTheme == firstDoki,
                    $"filtering Doki themes emits zero ResourcesChanged broadcasts (got {resourceChanges})");

                vm.SelectedDokiTheme = sameVariantDoki;
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Check(resourceChanges is >= 1 and <= 2,
                    $"switching Doki themes applies resources in a single dictionary swap (got {resourceChanges})");
            }
            finally
            {
                Application.Current!.ResourcesChanged -= CountResourcesChanged;
            }

            Console.WriteLine("PASS: GitHub prerelease update checker and UI notice");
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task CheckUnreadChatIndicatorAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "unread-chat.json"));
        using var vm = new MainWindowViewModel(() => { }, new FakeMediaPlayer(), settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            await Until(() => window.FindControl<TabControl>("WideTabControl") is { IsEffectivelyVisible: true },
                "wide tab control visible");
            var wideTabs = window.FindControl<TabControl>("WideTabControl")!;
            var wideChatTab = window.FindControl<TabItem>("WideChatTab")!;
            var wideSettingsTab = window.FindControl<TabItem>("WideSettingsTab")!;
            var wideDot = window.FindControl<Control>("WideChatUnreadDot")!;
            var compactTabs = window.FindControl<TabControl>("CompactTabControl")!;
            var compactChatTab = window.FindControl<TabItem>("CompactChatTab")!;
            var compactRoomTab = window.FindControl<TabItem>("CompactRoomTab")!;
            var compactDot = window.FindControl<Control>("CompactChatUnreadDot")!;

            // system messages should not trigger the unread indicator
            vm.ApplyChatMessage(new RoomMessage("room", "Alice joined.", DateTimeOffset.UtcNow, System: true));
            Check(!vm.HasUnreadChatMessages && !wideDot.IsVisible, "system message keeps chat indicator hidden");

            // user chat message while on another tab shows the indicator
            vm.ApplyChatMessage(new RoomMessage("Alice", "hello!", DateTimeOffset.UtcNow));
            Check(vm.HasUnreadChatMessages && wideDot.IsVisible, "unread dot appears when chat tab is closed");

            // opening the chat tab clears the indicator
            wideTabs.SelectedItem = wideChatTab;
            await Until(() => !vm.HasUnreadChatMessages && !wideDot.IsVisible,
                "opening chat tab clears unread indicator");

            // messages arriving while chat tab is open do not trigger the indicator
            vm.ApplyChatMessage(new RoomMessage("Alice", "still here?", DateTimeOffset.UtcNow));
            Check(!vm.HasUnreadChatMessages && !wideDot.IsVisible, "open chat tab suppresses unread indicator");

            // switching to compact layout and another tab shows the compact indicator on new messages
            wideTabs.SelectedItem = wideSettingsTab;
            window.Width = 600;
            await Until(() => compactTabs.IsEffectivelyVisible, "compact tab control visible");
            compactTabs.SelectedItem = compactRoomTab;
            vm.ApplyChatMessage(new RoomMessage("Bob", "hey there", DateTimeOffset.UtcNow));
            Check(vm.HasUnreadChatMessages && compactDot.IsVisible, "compact chat tab shows unread indicator");

            compactTabs.SelectedItem = compactChatTab;
            await Until(() => !vm.HasUnreadChatMessages && !compactDot.IsVisible,
                "opening compact chat tab clears unread indicator");
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task CheckVideoQualityMenuAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "quality-menu.json"));
        using var vm = new MainWindowViewModel(() => { }, new FakeMediaPlayer(), settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            var match = new VideoMatch("https://www.youtube.com/watch?v=aqz-KE_bpKQ", "Big Buck Bunny", "Blender", "Blender", "10:00", "1K views");
            vm.SetMatchesForTest([match]);
            vm.DiscoverOpen = true;
            await Until(() => window.GetVisualDescendants().OfType<DropDownButton>()
                .Any(b => b.IsEffectivelyVisible && Equals(b.Content, "+ Video")), "video quality DropDownButton visible");
            var button = window.GetVisualDescendants().OfType<DropDownButton>()
                .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "+ Video"));
            var flyout = button.Flyout as MenuFlyout
                ?? throw new InvalidOperationException("Expected MenuFlyout on + Video DropDownButton");
            flyout.ShowAt(button);
            await Task.Delay(50);
            var items = flyout.Items.OfType<MenuItem>().ToArray();
            Check(items.Length == LinkImport.Qualities.Length &&
                  items[0].Header as string == "2160p" &&
                  items[^1].Header as string == "360p",
                $"video quality menu shows all {LinkImport.Qualities.Length} resolutions (got {items.Length})");
            Check(items.All(i => i.Bounds.Width > 20 && i.Bounds.Height > 10),
                $"every quality MenuItem renders with non-empty bounds ({items[0].Bounds.Width:0.#}x{items[0].Bounds.Height:0.#})");
            Check(items.All(i => ReferenceEquals(i.CommandParameter, match) ||
                                 ReferenceEquals((i.DataContext as VideoMatchViewModel)?.Match, match)),
                "every quality MenuItem resolves the search result VideoMatch");
            flyout.Hide();
            vm.DiscoverOpen = false;
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckRolePermissions()
    {
        foreach (var role in Enum.GetValues<RoomRole>())
        {
            var summary = role.PermissionsSummary();
            Check(summary.Contains("control playback", StringComparison.OrdinalIgnoreCase) == role.CanControlPlayback(),
                $"{role} summary matches CanControlPlayback");
            Check(summary.Contains("edit queue", StringComparison.OrdinalIgnoreCase) == role.CanEditQueue(),
                $"{role} summary matches CanEditQueue");
            Check(summary.Contains("add tracks", StringComparison.OrdinalIgnoreCase) == role.CanAddMedia(),
                $"{role} summary matches CanAddMedia");
            Check(summary.Contains("manage members", StringComparison.OrdinalIgnoreCase) == role.CanManageMembers(),
                $"{role} summary matches CanManageMembers");
            var converted = RoomRoleConverters.PermissionsSummary.Convert(role, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture);
            Check(Equals(converted, summary), $"{role} converter matches PermissionsSummary");
        }
        Check(RoomRole.Guest.PermissionsSummary().Contains("Listen", StringComparison.OrdinalIgnoreCase),
            "Guest summary explains listen-only access");

        var room = new RoomViewModel("Study room", RoomConnectionKind.JoinedWithCode, "ABCD-123", "", false);
        var local = new RoomMemberViewModel("Alex", RoomRole.Guest, isLocal: true);
        room.AddMember(local);
        var summaryChanged = false;
        room.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(RoomViewModel.LocalRoleSummary)) summaryChanged = true; };
        Check(room.HasLocalMember && room.LocalRoleSummary.Contains("Guest") &&
              room.LocalRoleSummary.Contains(RoomRole.Guest.PermissionsSummary()),
            "RoomViewModel exposes local role summary");
        local.Role = RoomRole.Member;
        Check(summaryChanged && room.LocalRoleSummary.Contains("Member") &&
              room.LocalRoleSummary.Contains(RoomRole.Member.PermissionsSummary()) &&
              local.RoleTooltip.Contains(RoomRole.Member.PermissionsSummary()),
            "local role summary and tooltip update live when role changes");

        // HostedRoom denial messages name the needed role and action while keeping 'role'
        var hosted = new HostedRoom("Host", "Room", "");
        var guestId = Guid.NewGuid();
        hosted.Join(guestId, new JoinRequest("Listener", "", null, RoomSession.Protocol));
        var addDenied = hosted.Apply(guestId, new RoomCommand(RoomAction.Add), _ => false).Error ?? "";
        var queueDenied = hosted.Apply(guestId, new RoomCommand(RoomAction.Clear), _ => false).Error ?? "";
        var playDenied = hosted.Apply(guestId, new RoomCommand(RoomAction.Play), _ => false).Error ?? "";
        var memberDenied = hosted.Apply(guestId, new RoomCommand(RoomAction.Kick, hosted.OwnerId), _ => false).Error ?? "";
        Check(addDenied.Contains("role") && addDenied.Contains("Member") && addDenied.Contains("add"),
            $"Add denial names required role ({addDenied})");
        Check(queueDenied.Contains("role") && queueDenied.Contains("Admin") && queueDenied.Contains("queue"),
            $"Queue edit denial names required role ({queueDenied})");
        Check(playDenied.Contains("role") && playDenied.Contains("Admin") && playDenied.Contains("playback"),
            $"Playback denial names required role ({playDenied})");
        Check(memberDenied.Contains("role") && memberDenied.Contains("Owner") && memberDenied.Contains("members"),
            $"Member management denial names required role ({memberDenied})");

        // the default role applies to new arrivals only
        RoomRole RoleOf(Guid id) => hosted.Snapshot(id).Members!.Single(m => m.Id == id).Role;
        hosted.NewMemberRole = RoomRole.Admin;
        var friend = Guid.NewGuid();
        hosted.Join(friend, new JoinRequest("Friend", "", null, RoomSession.Protocol));
        Check(RoleOf(friend) == RoomRole.Admin && RoleOf(guestId) == RoomRole.Guest,
            "changing the default role leaves people already here alone");
        var ticket = hosted.Snapshot(friend).Welcome!.ReconnectToken;
        hosted.NewMemberRole = RoomRole.Guest;
        hosted.Leave(friend, _ => false, interrupted: true);
        var returned = Guid.NewGuid();
        hosted.Join(returned, new JoinRequest("Friend", "", null, RoomSession.Protocol, ticket));
        Check(RoleOf(returned) == RoomRole.Admin, "reconnecting keeps the earlier role");
        hosted.NewMemberRole = RoomRole.Owner;
        var stranger = Guid.NewGuid();
        hosted.Join(stranger, new JoinRequest("Stranger", "", null, RoomSession.Protocol));
        Check(RoleOf(stranger) == RoomRole.Guest, "nobody joins as Owner");
    }

    private static async Task CheckBackgroundSurfacesAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bg-surfaces.json"));
        using var vm = new MainWindowViewModel(() => { }, new FakeMediaPlayer(), settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            static Color ResourceColor(Window w, string key)
            {
                Check(w.TryFindResource(key, w.ActualThemeVariant, out var value) && value is ISolidColorBrush brush,
                    $"resource '{key}' resolves to a SolidColorBrush");
                return ((ISolidColorBrush)value!).Color;
            }

            // without a background image, opaque surfaces and transparent tab/list backgrounds stay unchanged
            vm.ThemePreference = ThemePreference.Gray;
            window.UpdateLayout();
            Check(ResourceColor(window, "PlayroomSurfaceBackground").A == 0xFF &&
                  ResourceColor(window, "PlayroomToolbarBackground").A == 0xFF &&
                  ResourceColor(window, "PlayroomCardBackground").A == 0xFF &&
                  ResourceColor(window, "PlayroomModalBackground").A == 0xFF &&
                  ResourceColor(window, "PlayroomTabStripBackground").A == 0x00 &&
                  ResourceColor(window, "PlayroomListBackground").A == 0x00,
                "without background image, all primary surfaces are opaque and tab/list slots stay transparent");

            // System follows the OS between light and black, while Gray keeps its own surfaces
            Check(ResourceColor(window, "PlayroomWindowBackground") == Color.Parse("#16161A"), "Gray keeps dark gray surfaces");
            vm.ThemePreference = ThemePreference.Black;
            Check(ResourceColor(window, "PlayroomWindowBackground") == Colors.Black, "Black uses pure black surfaces");
            vm.ThemePreference = ThemePreference.System;
            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            Check(ResourceColor(window, "PlayroomWindowBackground") == Colors.Black &&
                  ResourceColor(window, "SemiColorBackground0") == Colors.Black, "System uses black surfaces when the OS is dark");
            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            Check(ResourceColor(window, "PlayroomWindowBackground") == Colors.White, "System uses white surfaces when the OS is light");

            // each logo color stays exact on black and keeps readable contrast on light and gray
            foreach (var preset in vm.Presets)
            {
                vm.SelectPresetCommand.Execute(preset);
                vm.ThemePreference = ThemePreference.Black;
                Check(ResourceColor(window, "PlayroomAccent") == Color.Parse(preset.Accent), $"{preset.Name} is unchanged on Black");
                Check(ResourceColor(window, "RadioButtonButtonCheckedForeground") == Color.Parse(preset.Accent),
                    $"the selected option uses {preset.Name} on Black");
                foreach (var theme in new[] { ThemePreference.Light, ThemePreference.Gray })
                {
                    vm.ThemePreference = theme;
                    Check(ThemeAccentResolver.ContrastRatio(ResourceColor(window, "PlayroomAccent"),
                            ResourceColor(window, "PlayroomWindowBackground")) >= 4.5, $"{preset.Name} is readable on {theme}");
                }
            }

            // exercise custom background across Light, Gray, Black AMOLED and Doki at low & high opacity
            var sampleBg = CreateTestPng(directory, "surfaces-bg.png");
            vm.SetCustomBackground(sampleBg);
            await Until(() => vm.HasWindowBackgroundImage, "custom background image loaded for surface checks");
            vm.CreateRoomCommand.Execute(null);
            window.UpdateLayout();

            var doki = vm.DokiThemes.First(t => t.Name.Contains("Zero Two", StringComparison.OrdinalIgnoreCase));
            var scenarios = new (string Label, ThemePreference Theme, DokiTheme? Doki, double Opacity)[]
            {
                ("Light 10%", ThemePreference.Light, null, 0.10),
                ("Light 100%", ThemePreference.Light, null, 1.00),
                ("Gray 30%", ThemePreference.Gray, null, 0.30),
                ("Gray 100%", ThemePreference.Gray, null, 1.00),
                ("AMOLED 30%", ThemePreference.Black, null, 0.30),
                ("AMOLED 100%", ThemePreference.Black, null, 1.00),
                ("Doki 30%", ThemePreference.Doki, doki, 0.30),
                ("Doki 100%", ThemePreference.Doki, doki, 1.00),
            };

            byte? lowAlpha = null;
            byte? highAlpha = null;
            foreach (var s in scenarios)
            {
                if (s.Doki is not null) vm.SelectedDokiTheme = s.Doki;
                vm.ThemePreference = s.Theme;
                vm.BackgroundOpacity = s.Opacity;
                window.UpdateLayout();

                var surface = ResourceColor(window, "PlayroomSurfaceBackground");
                var toolbar = ResourceColor(window, "PlayroomToolbarBackground");
                var tabStrip = ResourceColor(window, "PlayroomTabStripBackground");
                var card = ResourceColor(window, "PlayroomCardBackground");
                var list = ResourceColor(window, "PlayroomListBackground");
                var modal = ResourceColor(window, "PlayroomModalBackground");
                var fill0 = ResourceColor(window, "SemiColorFill0");
                var fill1 = ResourceColor(window, "SemiColorFill1");

                Check(surface.A == toolbar.A && toolbar.A == tabStrip.A && surface.A is >= 0x98 and <= 0xF2,
                    $"{s.Label}: surface, toolbar and tab strip share one translucency ({surface.A})");
                Check(card == list && card.A <= 0x20,
                    $"{s.Label}: nested cards and lists use a light tint without stacking ({card.A})");
                Check(modal.A >= 0xF0, $"{s.Label}: modals stay nearly opaque ({modal.A})");
                Check(fill0.A is > 0 and <= 0x40 && fill1.A is > 0 and <= 0x40,
                    $"{s.Label}: Semi control fills stay consistently translucent ({fill0.A}, {fill1.A})");

                if (s.Label == "Gray 30%") lowAlpha = surface.A;
                if (s.Label == "Gray 100%") highAlpha = surface.A;
            }
            Check(lowAlpha > highAlpha, $"higher background opacity lowers surface veil ({lowAlpha} -> {highAlpha})");

            // verify TabControl header panel uses PlayroomTabStripBackground without painting behind tab content
            var wideTabs = window.FindControl<TabControl>("WideTabControl")!;
            var dockPanels = wideTabs.GetVisualDescendants().OfType<DockPanel>().First().Children.OfType<Panel>().ToList();
            Check(dockPanels.Count >= 2 &&
                  dockPanels[0].Background is ISolidColorBrush headerBrush &&
                  headerBrush.Color == ResourceColor(window, "PlayroomTabStripBackground") &&
                  dockPanels[1].Background is null,
                "TabControl paints header strip with PlayroomTabStripBackground without stacking behind tab content");

            // verify no PlayroomToolbarBackground border sits inside a PlayroomSurfaceBackground ancestor
            var surfaceBrush = (ISolidColorBrush)window.FindResource("PlayroomSurfaceBackground")!;
            var toolbarBrush = (ISolidColorBrush)window.FindResource("PlayroomToolbarBackground")!;
            var toolbars = window.GetVisualDescendants().OfType<Border>()
                .Where(b => ReferenceEquals(b.Background, toolbarBrush))
                .ToList();
            Check(toolbars.Count >= 4, $"found toolbar borders to audit ({toolbars.Count})");
            foreach (var bar in toolbars)
            {
                var stacked = bar.GetVisualAncestors().OfType<Panel>().Any(p => ReferenceEquals(p.Background, surfaceBrush)) ||
                              bar.GetVisualAncestors().OfType<Border>().Any(b => ReferenceEquals(b.Background, surfaceBrush)) ||
                              bar.GetVisualAncestors().OfType<ScrollViewer>().Any(sv => ReferenceEquals(sv.Background, surfaceBrush));
                Check(!stacked, "toolbar surface does not stack on PlayroomSurfaceBackground");
            }

            vm.ClearCustomBackgroundCommand.Execute(null);
            vm.ThemePreference = ThemePreference.System;
            vm.LeaveRoomCommand.Execute(null);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task CheckVideoFullscreenAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "fullscreen.json"));
        var player = new FakeMediaPlayer();
        using var vm = new MainWindowViewModel(() => { }, player, settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            var sampleVideo = Path.Combine(directory.FullName, "sample.mp4");
            File.WriteAllBytes(sampleVideo, [0x00, 0x00, 0x00, 0x18]);
            var sampleAudio = CreateTestWav(directory, "sample-audio.wav", seconds: 10);
            vm.CreateRoomCommand.Execute(null);
            await vm.AddLocalFilesAsync([sampleVideo]);
            await Until(() => vm.Queue.Count == 1, "video added to room queue");
            vm.PlayTrackCommand.Execute(vm.Queue[0]);
            await Until(() => player.IsPlaying, "video started playing after room preparation");

            var overlay = window.FindControl<Panel>("FullscreenVideoOverlay")
                ?? throw new InvalidOperationException("FullscreenVideoOverlay not found");
            var wideTabs = window.FindControl<TabControl>("WideTabControl")
                ?? throw new InvalidOperationException("WideTabControl not found");

            await Until(() => window.GetVisualDescendants().OfType<VideoScreen>()
                              .SingleOrDefault(s => s.IsEffectivelyVisible)?.FindAncestorOfType<Border>()?.Bounds.Height > 0,
                "inline video visible");
            var inlineScreen = window.GetVisualDescendants().OfType<VideoScreen>().Single(s => s.IsEffectivelyVisible);
            var inlineContainer = inlineScreen.FindAncestorOfType<Border>()
                ?? throw new InvalidOperationException("Inline video container not found");
            Check(vm.Player.HasVideo && vm.ShowInlineVideo && !vm.ShowVideoLarge &&
                  vm.VideoViewMode == VideoViewMode.Inline && !overlay.IsVisible,
                "normal video playback shows inline video only");
            Check(Math.Abs(inlineContainer.Bounds.Height - 220) <= 1,
                $"inline video container is 220px tall (got {inlineContainer.Bounds.Height:0.#})");

            // enter in-window maximize via T shortcut without changing WindowState
            Check(window.WindowState == WindowState.Normal, "window starts in Normal state");
            window.KeyPressQwerty(PhysicalKey.T, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.T, RawInputModifiers.None);
            await Until(() => overlay.IsEffectivelyVisible &&
                              Math.Abs(overlay.Bounds.Width - window.ClientSize.Width) <= 1 &&
                              Math.Abs(overlay.Bounds.Height - window.ClientSize.Height) <= 1,
                "in-window video overlay fills client area");
            Check(vm.IsVideoWindowMaximized && !vm.IsVideoFullscreen && vm.ShowVideoLarge &&
                  !vm.ShowInlineVideo && window.WindowState == WindowState.Normal,
                "in-window maximize keeps WindowState normal");
            var topBar = window.FindControl<Border>("FullscreenTopBar")!;
            var overlayTitle = window.FindControl<TextBlock>("VideoOverlayTitle")!;
            var titleBar = window.FindControl<ThemeVariantScope>("TitleBarArea")!;
            Check(!topBar.IsVisible, "in-window video leaves no empty gradient under the system title bar");

            // resizing and maximizing the window while in in-window mode keeps the overlay active and sized
            window.Width = 1080;
            window.Height = 620;
            await Until(() => Math.Abs(overlay.Bounds.Width - 1080) <= 1 && Math.Abs(overlay.Bounds.Height - 620) <= 1,
                "in-window video overlay resizes with the window");
            window.WindowState = WindowState.Maximized;
            Check(vm.IsVideoWindowMaximized && window.WindowState == WindowState.Maximized,
                "user can maximize the window while in in-window video mode");

            window.DrawsTitleBar = true;
            Check(titleBar.IsEffectivelyVisible && !topBar.IsVisible,
                "playroom's title bar is the only title in windowed video");
            vm.Player.RoomWaitingText = "Waiting for Alex";
            Check(overlayTitle.IsEffectivelyVisible && overlayTitle.Text == "Waiting for Alex",
                "in-window video still shows waiting messages without repeating the title");
            vm.Player.RoomWaitingText = "";
            Check(!topBar.IsVisible, "the gradient disappears when the waiting message clears");

            // switch from in-window -> fullscreen (saves Maximized pre-fullscreen state)
            vm.TheaterCommand.Execute(null);
            await Until(() => vm.IsVideoFullscreen && window.WindowState == WindowState.FullScreen &&
                              overlay.IsEffectivelyVisible &&
                              Math.Abs(overlay.Bounds.Width - window.ClientSize.Width) <= 1 &&
                              Math.Abs(overlay.Bounds.Height - window.ClientSize.Height) <= 1,
                "switching in-window to fullscreen enters OS fullscreen");
            Check(!titleBar.IsVisible && overlayTitle.IsEffectivelyVisible && overlayTitle.Text == vm.Player.CurrentTrack!.DisplayTitle,
                "fullscreen moves the video title into the overlay");
            var fullscreenScreen = window.GetVisualDescendants().OfType<VideoScreen>().Single(s => s.IsEffectivelyVisible);
            Check(vm.ShowVideoLarge && !vm.ShowInlineVideo && !ReferenceEquals(fullscreenScreen, inlineScreen),
                "fullscreen switches to dedicated VideoScreen");
            Check(overlay.Bounds.Height > 300 &&
                  Math.Abs(overlay.Bounds.Width - window.ClientSize.Width) <= 1 &&
                  Math.Abs(overlay.Bounds.Height - window.ClientSize.Height) <= 1,
                $"fullscreen video container fills window instead of 220px bar ({overlay.Bounds.Width:0.#}x{overlay.Bounds.Height:0.#})");

            var controls = window.FindControl<Panel>("FullscreenControls")!;
            window.MouseMove(new Point(310, 260));
            await Until(() => !controls.IsVisible,
                "fullscreen hides both bars with the pointer still over the video");
            window.MouseMove(new Point(320, 260));
            await Until(() => controls.IsVisible, "motion restores fullscreen controls");
            var volume = window.FindControl<Slider>("FullscreenVolumeSlider")!;
            var thumb = volume.GetVisualDescendants().OfType<Thumb>().Single();
            var center = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;
            window.MouseMove(center);
            window.MouseDown(center, MouseButton.Left);
            await Task.Delay(2900);
            Check(controls.IsVisible, "stationary drag keeps controls visible");
            window.MouseUp(center, MouseButton.Left);
            vm.Player.PlayPauseCommand.Execute(null);
            await Until(() => !vm.Player.IsPlaying && !controls.IsVisible, "paused frames also hide the overlay");

            // switch from fullscreen -> in-window restores the pre-fullscreen Maximized WindowState
            vm.MaximizeVideoCommand.Execute(null);
            Check(vm.IsVideoWindowMaximized && !vm.IsVideoFullscreen && vm.ShowVideoLarge &&
                  overlay.IsEffectivelyVisible && window.WindowState == WindowState.Maximized,
                "switching fullscreen to in-window restores prior Maximized window state");
            Check(titleBar.IsEffectivelyVisible && !topBar.IsVisible, "returning to windowed video removes the overlay title");

            // Esc leaves in-window mode without changing WindowState
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            await Until(() => !overlay.IsVisible &&
                              window.GetVisualDescendants().OfType<VideoScreen>().Count(s => s.IsEffectivelyVisible) == 1,
                "Esc exits in-window mode and restores inline video");
            var restoredScreen = window.GetVisualDescendants().OfType<VideoScreen>().Single(s => s.IsEffectivelyVisible);
            Check(!vm.ShowVideoLarge && vm.ShowInlineVideo && ReferenceEquals(restoredScreen, inlineScreen) &&
                  wideTabs.IsEffectivelyVisible && window.WindowState == WindowState.Maximized,
                "exiting in-window mode restores inline video and keeps window state");

            // entering and leaving fullscreen from Normal restores Normal state
            window.WindowState = WindowState.Normal;
            vm.TheaterCommand.Execute(null);
            Check(vm.IsVideoFullscreen && window.WindowState == WindowState.FullScreen, "fullscreen entered from Normal");
            vm.TheaterCommand.Execute(null);
            Check(vm.VideoViewMode == VideoViewMode.Inline && window.WindowState == WindowState.Normal,
                "exiting fullscreen restores Normal window state");

            // mode ends when video ends
            vm.Player.PlayPauseCommand.Execute(null);
            await Until(() => player.IsPlaying, "video resumed before end check");
            vm.MaximizeVideoCommand.Execute(null);
            Check(vm.IsVideoWindowMaximized, "entered in-window mode before video end");
            player.RaiseEnded();
            await Until(() => !vm.Player.HasVideo && vm.VideoViewMode == VideoViewMode.Inline && !overlay.IsVisible,
                "video ending exits in-window maximize mode");

            // mode ends when switching to audio
            await vm.AddLocalFilesAsync([sampleAudio]);
            await Until(() => vm.Queue.Count == 2, "audio track added alongside video");
            vm.PlayTrackCommand.Execute(vm.Queue[0]);
            await Until(() => vm.Player.HasVideo, "video active again");
            vm.MaximizeVideoCommand.Execute(null);
            Check(vm.IsVideoWindowMaximized, "entered in-window mode before audio switch");
            vm.PlayTrackCommand.Execute(vm.Queue[1]);
            await Until(() => !vm.Player.HasVideo && vm.VideoViewMode == VideoViewMode.Inline && !overlay.IsVisible,
                "switching to audio exits in-window maximize mode");

            // mode ends when leaving the room
            vm.PlayTrackCommand.Execute(vm.Queue[0]);
            await Until(() => vm.Player.HasVideo, "video active before clear and leave checks");
            vm.ClearQueueCommand.Execute(null);
            Check(vm.IsClearQueuePending && vm.ClearQueueMessage.Contains("everyone"), "room clear explains its scope");
            await vm.AddLocalFilesAsync([sampleVideo]);
            vm.ConfirmClearQueueCommand.Execute(null);
            Check(!vm.IsClearQueuePending && vm.Queue.Count == 3, "queue changes invalidate a pending confirmation");

            vm.MaximizeVideoCommand.Execute(null);
            Check(vm.IsVideoWindowMaximized && overlay.IsVisible, "in-window maximize active before leaving room");
            vm.LeaveRoomCommand.Execute(null);
            Check(vm.VideoViewMode == VideoViewMode.Inline && !vm.ShowVideoLarge && !overlay.IsVisible,
                "leaving room exits in-window maximize mode");
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task CheckControlsAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "controls.json"));
        var wavPath = CreateTestWav(directory, "controls-check.wav", seconds: 30);
        var player = new FakeMediaPlayer();
        using var vm = new MainWindowViewModel(() => { }, player, settings);
        var window = new MainWindow { DataContext = vm };
        window.Show();
        window.UpdateLayout();
        try
        {
            // inspect playback sliders and verify tooltip placement and Semi.Avalonia template descendants
            var seekSlider = window.FindControl<Slider>("SeekSlider")!;
            var volumeSlider = window.FindControl<Slider>("VolumeSlider")!;
            Check(ToolTip.GetPlacement(seekSlider) == PlacementMode.Top && ToolTip.GetVerticalOffset(seekSlider) < 0,
                "seek slider tooltip opens above the bottom bar");
            Check(ToolTip.GetPlacement(volumeSlider) == PlacementMode.Top && ToolTip.GetVerticalOffset(volumeSlider) < 0,
                "volume slider tooltip opens above the bottom bar");

            // check Semi.Avalonia Slider visual tree for any internal ToolTip attached to Thumb/Track descendants
            foreach (var slider in new[] { seekSlider, volumeSlider })
            {
                var descendants = slider.GetVisualDescendants().OfType<Control>().ToList();
                Check(descendants.OfType<Thumb>().Any(), $"{slider.Name} template instantiated Thumb");
                foreach (var descendant in descendants)
                {
                    var tip = ToolTip.GetTip(descendant);
                    if (tip is not null)
                    {
                        Check(ToolTip.GetPlacement(descendant) == PlacementMode.Top &&
                              ToolTip.GetVerticalOffset(descendant) < 0,
                            $"internal slider descendant {descendant.GetType().Name} tooltip is placed above slider");
                    }
                }
            }

            // verify playback bar buttons also place tooltips above the bar
            var transportButtons = window.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && ToolTip.GetTip(b) is string tip &&
                            (tip.StartsWith("Previous", StringComparison.Ordinal) ||
                             tip.StartsWith("Play / Pause", StringComparison.Ordinal) ||
                             tip.StartsWith("Next", StringComparison.Ordinal) ||
                             tip.Contains("Mute", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            Check(transportButtons.Count == 4 &&
                  transportButtons.All(b => ToolTip.GetPlacement(b) == PlacementMode.Top && ToolTip.GetVerticalOffset(b) < 0),
                "playback bar buttons place tooltips above the bottom bar");

            // test wheel scrolling on sliders even when tooltips are open
            vm.SetLocalMode(true);
            await vm.AddLocalFilesAsync([wavPath]);
            vm.Player.PlayPauseCommand.Execute(null);
            Check(vm.Player.IsPlaying && vm.CanSeek, "local track loaded and playing for control checks");
            vm.ClearQueueCommand.Execute(null);
            var cancel = window.FindControl<Button>("CancelClearQueueButton")!;
            await Until(() => cancel.IsFocused, "clear confirmation focuses cancel");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Check(!vm.IsClearQueuePending && vm.Queue.Count == 1 && vm.Player.IsPlaying,
                "Escape cancels clearing without interrupting solo playback");

            var positionBefore = vm.Player.Position;
            ToolTip.SetIsOpen(seekSlider, true);
            RaiseWheel(seekSlider, deltaY: 1);
            Check(!ToolTip.GetIsOpen(seekSlider), "scrolling seek slider dismisses its open tooltip");
            Check(Math.Abs((vm.Player.Position - positionBefore) - 5) < 0.01,
                $"seek slider wheel tick advances position once by 5s (was {positionBefore}, now {vm.Player.Position})");

            var volumeBefore = vm.Player.Volume;
            ToolTip.SetIsOpen(volumeSlider, true);
            RaiseWheel(volumeSlider, deltaY: 1);
            Check(!ToolTip.GetIsOpen(volumeSlider), "scrolling volume slider dismisses its open tooltip");
            Check(Math.Abs((vm.Player.Volume - volumeBefore) - 5) < 0.01,
                $"volume slider wheel tick adjusts volume once by 5 (was {volumeBefore}, now {vm.Player.Volume})");

            // test Space key when Button, ComboBox, TabItem are focused: always toggles Play/Pause and never clicks button
            var buttonClicked = false;
            var testButton = new Button { Content = "Focus target" };
            testButton.Click += (_, _) => buttonClicked = true;
            var testCombo = new ComboBox { ItemsSource = new[] { "A", "B" } };
            var testTab = new TabItem { Header = "TestTab" };
            var testTextBox = new TextBox { Text = "hello" };
            var hostPanel = new StackPanel { Children = { testButton, testCombo, new TabControl { Items = { testTab } }, testTextBox } };
            var rootPanel = (Panel)window.Content!;
            rootPanel.Children.Add(hostPanel);
            window.UpdateLayout();

            testButton.Focus();
            var playingBefore = vm.Player.IsPlaying;
            var (btnDown, btnUp) = RaiseSpace(testButton);
            Check(btnDown.Handled && btnUp.Handled, "Space key down and up are handled on focused Button");
            Check(vm.Player.IsPlaying != playingBefore && !buttonClicked,
                "Space toggles Play/Pause and does not click focused Button");

            testCombo.Focus();
            playingBefore = vm.Player.IsPlaying;
            var (comboDown, comboUp) = RaiseSpace(testCombo);
            Check(comboDown.Handled && comboUp.Handled && vm.Player.IsPlaying != playingBefore,
                "Space toggles Play/Pause on focused ComboBox");

            testTab.Focus();
            playingBefore = vm.Player.IsPlaying;
            var (tabDown, tabUp) = RaiseSpace(testTab);
            Check(tabDown.Handled && tabUp.Handled && vm.Player.IsPlaying != playingBefore,
                "Space toggles Play/Pause on focused TabItem");

            // test Space key when DiscoverOpen is true: toggles Play/Pause on Button, does not intercept on TextBox
            vm.DiscoverOpen = true;
            testButton.Focus();
            playingBefore = vm.Player.IsPlaying;
            var (discBtnDown, discBtnUp) = RaiseSpace(testButton);
            Check(discBtnDown.Handled && discBtnUp.Handled && vm.Player.IsPlaying != playingBefore && !buttonClicked,
                "Space toggles Play/Pause over Discovery modal when Button is focused");

            testTextBox.Focus();
            playingBefore = vm.Player.IsPlaying;
            var discTextDown = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Space,
                KeyModifiers = KeyModifiers.None,
                Source = testTextBox,
            };
            testTextBox.RaiseEvent(discTextDown);
            Check(!discTextDown.Handled && vm.Player.IsPlaying == playingBefore,
                "Space is not intercepted for Play/Pause when TextBox is focused in Discovery modal");
            vm.DiscoverOpen = false;

            // test Space key when TextBox is focused normally: does not mark handled for Play/Pause
            testTextBox.Focus();
            playingBefore = vm.Player.IsPlaying;
            var textDown = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Space,
                KeyModifiers = KeyModifiers.None,
                Source = testTextBox,
            };
            testTextBox.RaiseEvent(textDown);
            Check(!textDown.Handled && vm.Player.IsPlaying == playingBefore,
                "Space is not intercepted for Play/Pause when TextBox is focused");

            vm.ClearQueueCommand.Execute(null);
            vm.ConfirmClearQueueCommand.Execute(null);
            Check(!vm.IsClearQueuePending && vm.Queue.Count == 0 && !vm.Player.IsPlaying,
                "confirmed solo clear stops playback and empties the queue");

            // test Space key when playback cannot be controlled still blocks Button activation
            vm.SetLocalMode(false);
            Check(!vm.CanControlPlayback, "playback disabled outside room");
            testButton.Focus();
            var (blockedDown, blockedUp) = RaiseSpace(testButton);
            Check(blockedDown.Handled && blockedUp.Handled && !buttonClicked,
                "Space still prevents focused Button click when playback control is unavailable");

            // switching between local and online mode always asks for confirmation
            vm.ToggleLocalModeCommand.Execute(null);
            Check(vm.IsLocalModePending && !vm.IsLocalMode && !vm.IsLocalModeConfirmDanger &&
                  vm.LocalModeTitle == "Switch to local mode?" &&
                  vm.LocalModeConfirmLabel == "Switch to local mode",
                "enabling local mode outside a room prompts for confirmation");
            var cancelLocalMode = window.FindControl<Button>("CancelLocalModeButton")!;
            await Until(() => cancelLocalMode.IsFocused, "mode confirmation focuses cancel");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.UpdateLayout();
            Check(!vm.IsLocalModePending && !vm.IsLocalMode,
                "Escape cancels switching to local mode outside a room");

            vm.ToggleLocalModeCommand.Execute(null);
            vm.ConfirmLocalModeCommand.Execute(null);
            window.UpdateLayout();
            Check(!vm.IsLocalModePending && vm.IsLocalMode,
                "confirming switches from online mode to local mode outside a room");

            // queue smart bar hides the action button when empty (unless tools still need setup)
            var importActionButton = window.FindControl<TabControl>("CompactTabControl")!
                .GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Name == "ImportActionButton");
            Check(importActionButton is not null &&
                  importActionButton.IsEffectivelyVisible == vm.NeedsTool,
                "empty queue search bar hides the no-op action button");
            vm.LinkDraft = "daft punk";
            window.UpdateLayout();
            Check(importActionButton!.IsEffectivelyVisible &&
                  (string?)importActionButton.Content == "Search",
                "typing a search query shows the Search button");
            vm.LinkDraft = "";
            window.UpdateLayout();
            Check(importActionButton.IsEffectivelyVisible == vm.NeedsTool,
                "clearing the search bar hides the action button again");

            // open Settings tab so the LocalModeToggle in SettingsView is realized
            window.KeyPressQwerty(PhysicalKey.Comma, RawInputModifiers.Control);
            window.KeyReleaseQwerty(PhysicalKey.Comma, RawInputModifiers.Control);
            window.UpdateLayout();
            var localModeToggle = window.GetVisualDescendants().OfType<ToggleSwitch>()
                .FirstOrDefault(t => t.Name == "LocalModeToggle" && t.IsEffectivelyVisible);
            Check(localModeToggle is not null && localModeToggle.IsChecked == true,
                "Settings local mode toggle is checked while in local mode");

            // switching from local mode to online mode also confirms (empty queue)
            localModeToggle!.IsChecked = false;
            window.UpdateLayout();
            Check(vm.IsLocalModePending && vm.IsLocalMode && !vm.IsLocalModeConfirmDanger &&
                  vm.LocalModeTitle == "Switch to online mode?" &&
                  vm.LocalModeConfirmLabel == "Switch to online mode",
                "switching to online mode from an empty local session prompts");
            await Until(() => localModeToggle.IsChecked == true,
                "local mode toggle stays checked while online switch confirmation is open");
            await Until(() => cancelLocalMode.IsFocused, "online switch confirmation focuses cancel");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.UpdateLayout();
            Check(!vm.IsLocalModePending && vm.IsLocalMode && localModeToggle.IsChecked == true,
                "Escape cancels switching to online mode and keeps local mode");

            // switching from local mode to online mode with queued tracks warns about clearing queue
            await vm.AddLocalFilesAsync([wavPath]);
            localModeToggle.IsChecked = false;
            window.UpdateLayout();
            Check(vm.IsLocalModePending && vm.IsLocalMode && vm.IsLocalModeConfirmDanger &&
                  vm.LocalModeMessage.Contains("clear", StringComparison.OrdinalIgnoreCase),
                "switching to online mode with queued tracks warns and marks confirm as danger");
            vm.ConfirmLocalModeCommand.Execute(null);
            window.UpdateLayout();
            Check(!vm.IsLocalModePending && !vm.IsLocalMode && vm.Queue.Count == 0 && localModeToggle.IsChecked == false,
                "confirming switches from local mode to online mode and clears local queue");

            vm.NewRoomNameDraft = "Local Mode Check";
            vm.CreateRoomCommand.Execute(null);
            await Until(() => vm.IsInNetworkedRoom, "host room created for local mode confirmation check");

            // re-locate toggle in the wide Settings tab now that online mode is active
            window.KeyPressQwerty(PhysicalKey.Comma, RawInputModifiers.Control);
            window.KeyReleaseQwerty(PhysicalKey.Comma, RawInputModifiers.Control);
            window.UpdateLayout();
            localModeToggle = window.GetVisualDescendants().OfType<ToggleSwitch>()
                .FirstOrDefault(t => t.Name == "LocalModeToggle" && t.IsEffectivelyVisible);
            Check(localModeToggle is not null && localModeToggle.IsChecked == false,
                "Settings local mode toggle starts unchecked in a networked room");

            localModeToggle!.IsChecked = true;
            window.UpdateLayout();
            Check(vm.IsLocalModePending && !vm.IsLocalMode && vm.IsInNetworkedRoom && vm.IsLocalModeConfirmDanger &&
                  vm.LocalModeMessage.Contains("close", StringComparison.OrdinalIgnoreCase),
                "enabling local mode while hosting prompts and explains that the room will close");
            await Until(() => localModeToggle.IsChecked == false,
                "local mode toggle stays unchecked while confirmation modal is open");

            await Until(() => cancelLocalMode.IsFocused, "local mode confirmation focuses cancel");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.UpdateLayout();
            Check(!vm.IsLocalModePending && !vm.IsLocalMode && vm.IsInNetworkedRoom && localModeToggle.IsChecked == false,
                "Escape cancels local mode confirmation and keeps the user in the room");

            vm.ToggleLocalModeCommand.Execute(null);
            Check(vm.IsLocalModePending && !vm.IsLocalMode && vm.IsInNetworkedRoom,
                "ToggleLocalModeCommand also prompts when in a networked room");
            vm.ConfirmLocalModeCommand.Execute(null);
            window.UpdateLayout();
            localModeToggle = window.GetVisualDescendants().OfType<ToggleSwitch>()
                .FirstOrDefault(t => t.Name == "LocalModeToggle" && t.IsEffectivelyVisible);
            Check(!vm.IsLocalModePending && vm.IsLocalMode && !vm.IsInNetworkedRoom && localModeToggle?.IsChecked == true,
                "confirming local mode leaves the room and enables local mode");

            vm.IsLocalMode = false;
            Check(vm.IsLocalModePending && vm.IsLocalMode, "setting IsLocalMode to false always prompts");
            vm.ConfirmLocalModeCommand.Execute(null);
            Check(!vm.IsLocalMode && !vm.IsLocalModePending, "confirming disables local mode");

            Console.WriteLine("PASS: slider scroll tooltips and Space playback shortcut");
        }
        finally
        {
            window.Close();
        }
    }

    private static (KeyEventArgs Down, KeyEventArgs Up) RaiseSpace(InputElement target)
    {
        var down = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Space,
            KeyModifiers = KeyModifiers.None,
            Source = target,
        };
        target.RaiseEvent(down);

        var up = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyUpEvent,
            Key = Key.Space,
            KeyModifiers = KeyModifiers.None,
            Source = target,
        };
        target.RaiseEvent(up);

        return (down, up);
    }

    private static void RaiseWheel(Control target, double deltaY)
    {
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        var args = new PointerWheelEventArgs(
            target,
            pointer,
            target,
            new Point(4, 4),
            0,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other),
            KeyModifiers.None,
            new Vector(0, deltaY));
        target.RaiseEvent(args);
    }

    private static string CreateTestWav(DirectoryInfo directory, string name, int seconds)
    {
        var path = Path.Combine(directory.FullName, name);
        const int sampleRate = 8000;
        var dataSize = sampleRate * 2 * seconds;
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataSize);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataSize);
        writer.Write(new byte[dataSize]);
        return path;
    }

    /// <summary>Synchronous in-memory media player for deterministic headless UI control checks.</summary>
    private sealed class FakeMediaPlayer : IMediaPlayer
    {
        private bool _isPlaying;
        private TimeSpan _position;
        private TimeSpan _duration = TimeSpan.FromSeconds(30);

        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPlaying => _isPlaying;
        public TimeSpan Position => _position;
        public TimeSpan Duration => _duration;

        public event Action<TimeSpan>? PositionChanged;
        public event Action<TimeSpan>? DurationChanged;
        public event Action<bool>? PlaybackStateChanged;
        public event Action<bool>? BufferingChanged
        {
            add { }
            remove { }
        }
        public event Action? MediaEnded;
        public void RaiseEnded() => MediaEnded?.Invoke();
        public event Action<string>? PlaybackError
        {
            add { }
            remove { }
        }
        public event Action<int, bool>? ExternalAudioChanged
        {
            add { }
            remove { }
        }
        public event Action<MediaQualityInfo?>? MediaQualityChanged
        {
            add { }
            remove { }
        }

        public bool Play(MediaSource source, TimeSpan? startPosition = null)
        {
            _duration = TimeSpan.FromSeconds(30);
            _position = startPosition ?? TimeSpan.Zero;
            _isPlaying = true;
            DurationChanged?.Invoke(_duration);
            PositionChanged?.Invoke(_position);
            PlaybackStateChanged?.Invoke(true);
            return true;
        }

        public void Pause()
        {
            _isPlaying = false;
            PlaybackStateChanged?.Invoke(false);
        }

        public void Resume()
        {
            _isPlaying = true;
            PlaybackStateChanged?.Invoke(true);
        }

        public void Stop()
        {
            _isPlaying = false;
            _position = TimeSpan.Zero;
            PlaybackStateChanged?.Invoke(false);
        }

        public void Seek(TimeSpan position)
        {
            _position = position;
            PositionChanged?.Invoke(_position);
        }
        public void SetVolume(int volume) { }
        public void SetMute(bool isMuted) { }
        public void Dispose() { }
    }

    private static string CreateTestPng(DirectoryInfo directory, string name)
    {
        var path = Path.Combine(directory.FullName, name);
        // valid 1x1 RGBA PNG that works without Skia in headless smoke tests
        byte[] png =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
            0x89, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x44, 0x41,
            0x54, 0x78, 0x9C, 0x63, 0xF8, 0xCF, 0xC0, 0xF0,
            0x1F, 0x00, 0x05, 0x00, 0x01, 0xFF, 0x89, 0x99,
            0x3D, 0x1D, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45,
            0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82
        ];
        File.WriteAllBytes(path, png);
        return path;
    }

    public static async Task PreviewAsync(MainWindowViewModel vm, MainWindow window, string audio, string folder,
        string? sample)
    {
        Directory.CreateDirectory(folder);
        async Task SaveAsync(string name)
        {
            await Task.Delay(350);
            using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame");
            frame.Save(Path.Combine(folder, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        }

        window.DrawsTitleBar = true;
        vm.ThemePreference = ThemePreference.Light;
        await SaveAsync("home");
        var wideTabs = window.FindControl<TabControl>("WideTabControl")!;
        wideTabs.SelectedItem = window.FindControl<TabItem>("WideSettingsTab");
        foreach (var theme in new[] { ThemePreference.Light, ThemePreference.Gray, ThemePreference.Black })
        {
            vm.ThemePreference = theme;
            foreach (var preset in vm.Presets)
            {
                vm.SelectPresetCommand.Execute(preset);
                await SaveAsync($"settings-{theme}-{preset.Name}".ToLowerInvariant());
            }
        }
        vm.ToggleCustomAccentEditorCommand.Execute(null);
        vm.CustomAccentDraft = "#8A5CF6";
        window.Height = 760;
        foreach (var theme in new[] { ThemePreference.Light, ThemePreference.Gray, ThemePreference.Black })
        {
            vm.ThemePreference = theme;
            await SaveAsync($"picker-{theme}".ToLowerInvariant());
        }
        window.Height = 560;
        vm.CustomAccentDraft = "#E11D48";
        vm.SaveCustomAccentCommand.Execute(null);
        await SaveAsync("amoled-settings");
        var doki = vm.DokiThemes.First(t => t.Name.Contains("Zero Two", StringComparison.OrdinalIgnoreCase));
        vm.SelectedDokiTheme = doki;
        await SaveAsync("doki-settings");
        var bgPath = CreateTestPng(new DirectoryInfo(folder), "sample-bg.png");
        vm.SetCustomBackground(bgPath);
        await Until(() => vm.HasWindowBackgroundImage, "Skia decoded local custom background image");
        vm.ClearCustomBackgroundCommand.Execute(null);
        File.Delete(bgPath);
        wideTabs.SelectedItem = window.FindControl<TabItem>("WideRoomTab");
        vm.NewRoomNameDraft = "Late night radio";
        vm.CreateRoomCommand.Execute(null);
        await vm.AddLocalFilesAsync([audio, audio, audio]);
        vm.Player.PlayPauseCommand.Execute(null);
        await SaveAsync("room");
        vm.LinkDraft = "https://youtu.be/aqz-KE_bpKQ";
        await CheckQualityPickersAsync(vm, window);
        vm.LinkDraft = "daft punk";
        await SaveAsync("draft");
        if (!LinkImport.NeedsSetup)
        {
            // a long link error must fit the statusbar without trimming
            vm.LinkDraft = "https://localtest.me/clip.mp4";
            await ((IAsyncRelayCommand)vm.ImportCommand).ExecuteAsync(null);
            Check(vm.HasStatusError, "local network link shows a statusbar error");
            await SaveAsync("status-error");
            vm.ClearStatusError();
        }
        vm.LinkDraft = "";
        vm.ImportFormat = "Audio only";
        vm.DiscoverOpen = true;
        await SaveAsync("discover");
        vm.DiscoverOpen = false;
        if (sample != null)
        {
            await vm.AddLocalFilesAsync([sample]);
            vm.PlayTrackCommand.Execute(vm.Queue.Last());
            await Until(() => vm.Player.Position > .5, "video in preview");
            vm.Player.Position = 40;
            await Task.Delay(750);
            await SaveAsync("video");
            vm.ShowVideoLarge = true;
            await SaveAsync("expanded");
            await Until(() => !window.FindControl<Panel>("FullscreenControls")!.IsVisible, "fullscreen idle preview");
            await SaveAsync("expanded-idle");
            vm.VideoViewMode = VideoViewMode.Window;
            await SaveAsync("video-window");
        }
        vm.LeaveRoomCommand.Execute(null);
        await PreviewNamesAsync(vm, window, audio, SaveAsync);
        await PreviewSyncDetailsAsync(vm, window, sample ?? audio, folder, SaveAsync);
        Check(vm.Player.Position == 0 && !vm.Player.HasVideo && !vm.ShowVideoLarge, "leave resets video and seek bar");
        vm.SelectPresetCommand.Execute(vm.Presets.Single(p => p.Name == "Pink"));
        window.Width = 560;
        window.Height = 650;
        await SaveAsync("compact");
        vm.SetLocalMode(true);
        await SaveAsync("solo");
    }

    // the join screen and an online room, with the code coming from a local Worker
    public static async Task PreviewRoomSetupAsync(MainWindowViewModel vm, MainWindow window, string folder, string service)
    {
        Directory.CreateDirectory(folder);
        async Task SaveAsync(string name)
        {
            await Task.Delay(350);
            using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame");
            frame.Save(Path.Combine(folder, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        }

        vm.SignalingUrlDraft = service;
        vm.SaveSignalingUrlCommand.Execute(null);
        foreach (var (name, width, height) in new[] { ("wide", 960, 560), ("compact", 560, 650), ("smallest", 520, 440) })
        {
            window.Width = width;
            window.Height = height;
            vm.ThemePreference = name == "wide" ? ThemePreference.Light : ThemePreference.Gray;
            await SaveAsync($"setup-{name}");
            vm.IsLocalHostingOpen = true;
            await SaveAsync($"setup-{name}-local");
            window.GetVisualDescendants().OfType<InfoTip>().First(t => t.IsEffectivelyVisible).Focus(NavigationMethod.Tab);
            await SaveAsync($"setup-{name}-tip");
            vm.IsLocalHostingOpen = false;
            vm.NewRoomNameDraft = "Movie night";
            vm.NewRoomPasswordDraft = "popcorn";
            await ((IAsyncRelayCommand)vm.CreateOnlineRoomCommand).ExecuteAsync(null);
            Check(vm.HasInternetCode, $"{name} preview has an invite code");
            await SaveAsync($"online-{name}");
            vm.IsConnectionDetailsOpen = true;
            await SaveAsync($"online-{name}-details");
            vm.StopSignalingCommand.Execute(null);
            await SaveAsync($"online-{name}-stopped");
            vm.LeaveRoomCommand.Execute(null);
        }

        // tall enough to show every settings section at once
        window.Width = 960;
        window.Height = 1400;
        vm.SelectedDokiTheme = vm.DokiThemes.First(t => t.Name.Contains("Zero Two", StringComparison.OrdinalIgnoreCase));
        await SaveAsync("setup-doki");
        window.FindControl<TabControl>("WideTabControl")!.SelectedItem = window.FindControl<TabItem>("WideSettingsTab");
        await SaveAsync("settings");

        // the same page for someone with saved Jellyfin servers
        var saved = new JsonSettingsService(Path.Combine(folder, "jellyfin-preview.json"));
        saved.Save(new AppSettings("Alex", Theme: ThemePreference.Gray, JellyfinServers:
        [
            new("one", "Living room", "https://media.example.com", "u1", "alex", "token"),
            new("two", "Attic", "http://192.168.1.10:8096", "u2", "alex", "token"),
        ]));
        using var signedIn = new MainWindowViewModel(() => { }, null, saved);
        window.DataContext = signedIn;
        await SaveAsync("settings-jellyfin");
        signedIn.IsAddingJellyfinServer = true;
        await SaveAsync("settings-jellyfin-add");
        window.DataContext = vm;
    }

    // a small room with automatic name colors in the member list, chat and activity label, then the color picker
    private static async Task PreviewNamesAsync(MainWindowViewModel vm, MainWindow window, string audio,
        Func<string, Task> saveAsync)
    {
        vm.CreateRoomCommand.Execute(null);
        await vm.AddLocalFilesAsync([audio]);
        var port = int.Parse(vm.CurrentRoom!.LanAddress.Split(':')[1]);
        var friends = new List<RoomSession>();
        foreach (var name in new[] { "Mara", "Theo", "Ines", "Jonas", "Priya", "Sam", "Lena" })
        {
            var friend = await RoomSession.JoinAsync(name, "", null, port, CancellationToken.None);
            friend.Start();
            friend.Request(new(RoomAction.Chat, Text: $"hi, it's {name}"));
            friends.Add(friend);
        }

        await Until(() => vm.CurrentRoom.Members.Count == 8 && vm.ChatMessages.Count(m => !m.IsSystem) == 7, "preview friends joined");
        vm.ChatDraft = "popcorn's ready";
        vm.SendChatMessageCommand.Execute(null);
        var tabs = window.FindControl<TabControl>("WideTabControl")!;
        var themes = new (string Name, Action Apply)[]
        {
            ("light", () => vm.ThemePreference = ThemePreference.Light),
            ("gray", () => vm.ThemePreference = ThemePreference.Gray),
            ("doki", () => vm.SelectedDokiTheme =
                vm.DokiThemes.First(t => t.Name.Contains("Zero Two", StringComparison.OrdinalIgnoreCase))),
        };
        foreach (var (theme, apply) in themes)
        {
            apply();
            tabs.SelectedItem = window.FindControl<TabItem>("WideRoomTab");
            friends[1].Request(new(vm.Player.IsPlaying ? RoomAction.Pause : RoomAction.Play, vm.Queue[0].Id));
            await saveAsync($"names-room-{theme}");
            tabs.SelectedItem = window.FindControl<TabItem>("WideChatTab");
            await saveAsync($"names-chat-{theme}");
            tabs.SelectedItem = window.FindControl<TabItem>("WideSettingsTab");
            await Task.Delay(100);
            var picker = window.GetVisualDescendants().OfType<Button>()
                .First(b => b.Name == "NameColorButton" && b.IsEffectivelyVisible);
            picker.Flyout!.ShowAt(picker);
            await saveAsync($"names-picker-{theme}");
            picker.Flyout.Hide();
        }

        tabs.SelectedItem = window.FindControl<TabItem>("WideRoomTab");
        friends.ForEach(f => f.Dispose());
        vm.LeaveRoomCommand.Execute(null);
    }

    // joins a real room as a guest, then fills the two minutes before it with made-up numbers for the charts
    private static async Task PreviewSyncDetailsAsync(MainWindowViewModel vm, MainWindow window, string media, string folder,
        Func<string, Task> saveAsync)
    {
        using var engine = new LibVlcMediaPlayer();
        using var host = new MainWindowViewModel(() => { }, engine,
            new JsonSettingsService(Path.Combine(folder, "sync-preview.json")));
        host.CreateRoomCommand.Execute(null);
        await host.AddLocalFilesAsync([media]);
        vm.JoinCodeDraft = host.CurrentRoom!.JoinCode;
        await ((IAsyncRelayCommand)vm.JoinWithCodeCommand).ExecuteAsync(null);
        Check(vm.CurrentRoom is { IsHost: false, IsLocal: false }, "preview guest joined");
        host.PlayTrackCommand.Execute(host.Queue[0]);
        await Until(() => vm.Player.Position > 1, "preview guest playing");

        vm.Preset = vm.Presets.First();
        vm.SelectedDokiTheme = null;
        vm.SyncDetails.History.Clear();
        var now = Environment.TickCount64;
        for (var age = 118; age > 0; age--)
        {
            var slow = age is > 48 and < 75;
            var speed = (slow ? 620_000 : 3_400_000) + 350_000 * Math.Sin(age / 3d);
            var stalled = age is > 52 and < 60;
            vm.SyncDetails.History.Add(new SyncSample(now - age * 1000, speed, 0,
                slow ? Math.Max(0, (age - 59) * 2.4) : Math.Min(54, (118 - age) * 1.6 + 8),
                age is > 90 and < 95 ? null : stalled ? -60 * (60 - age) : 14 * Math.Sin(age / 5d),
                42 + 9 * Math.Sin(age / 2d) + (slow ? 60 : 0), stalled));
        }

        vm.OpenSyncDetails(null);
        foreach (var theme in new[] { ThemePreference.Light, ThemePreference.Gray, ThemePreference.Black })
        {
            vm.ThemePreference = theme;
            await saveAsync($"sync-{theme}".ToLowerInvariant());
        }

        foreach (var theme in new[] { ThemePreference.Light, ThemePreference.Gray })
        {
            vm.ThemePreference = theme;
            // start right after a live refresh, so the next one cannot replace the made-up state before the capture
            var previous = vm.SyncDetails.LastSnapshot;
            await Until(() => vm.SyncDetails.LastSnapshot != previous, "sync details refreshed");
            var live = vm.SyncDetails.LastSnapshot!;
            var slow = live.Transfer! with
            {
                CachedPercent = 12, PendingFetches = 4, RecentBytesPerSecond = 90_000, BufferedAheadSeconds = 2,
                IsReadAheadWindowFull = false, ReachedEnd = false,
            };
            vm.SyncDetails.ApplySnapshot(live with { Transfer = slow }, vm.Player.CurrentTrack);
            await saveAsync($"sync-warning-{theme}".ToLowerInvariant());
            vm.SyncDetails.ApplySnapshot(live with { Transfer = slow with { RecentTimeouts = 2 } }, vm.Player.CurrentTrack);
            await saveAsync($"sync-problem-{theme}".ToLowerInvariant());
        }

        vm.SyncDetails.Charts[0].HoverTick = vm.SyncDetails.History.Samples[60].TickMs;
        await saveAsync("sync-hover");
        vm.SyncDetails.Charts[0].HoverTick = null;
        var rows = window.FindControl<Border>("SyncDetailsPanel")!.GetVisualDescendants().OfType<ScrollViewer>().First();
        rows.ScrollToEnd();
        await saveAsync("sync-rows");
        rows.ScrollToHome();
        if (vm.Player.HasVideo)
        {
            vm.ShowVideoLarge = true;
            await saveAsync("sync-expanded");
            vm.ShowVideoLarge = false;
        }

        vm.SyncDetails.Close();
        vm.LeaveRoomCommand.Execute(null);
        host.LeaveRoomCommand.Execute(null);
        File.Delete(Path.Combine(folder, "sync-preview.json"));
    }

    // needs real fonts, so it runs with the rendered previews
    private static async Task CheckQualityPickersAsync(MainWindowViewModel vm, MainWindow window)
    {
        var (selected, format) = (vm.VideoQuality, vm.ImportFormat);
        foreach (var choice in vm.ImportFormats)
        {
            vm.ImportFormat = choice;
            await Task.Delay(50);
            var pickers = window.GetVisualDescendants().OfType<ComboBox>()
                .Where(c => c.IsEffectivelyVisible && (ReferenceEquals(c.ItemsSource, vm.VideoQualities) ||
                    ReferenceEquals(c.ItemsSource, vm.ImportFormats))).ToArray();
            Check(pickers.Length > 0, "quality picker shown");
            foreach (var picker in pickers)
            {
                var shown = (string)picker.SelectedItem!;
                var text = picker.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == shown);
                var needed = text.TextLayout.WidthIncludingTrailingWhitespace;
                var available = text.GetVisualAncestors().TakeWhile(v => v != picker).Min(v => v.Bounds.Width);
                Check(needed <= available, $"{shown} fits its picker ({needed:0.#} of {available:0.#} px, picker {picker.Bounds.Width:0.#})");
            }
        }
        vm.VideoQuality = selected;
        vm.ImportFormat = format;
    }

    internal static async Task LinkAsync(MainWindowViewModel host, MainWindow window, LibVlcMediaPlayer player, DirectoryInfo directory,
        string url, string? service)
    {
        host.CreateRoomCommand.Execute(null);
        Check(host.CurrentRoom?.IsHost == true && !host.NeedsTool, "room and link helper ready");
        var remoteEngine = new LibVlcMediaPlayer();
        using var remote = new MainWindowViewModel(() => { }, remoteEngine,
            new JsonSettingsService(Path.Combine(directory.FullName, "links.json")));
        if (service != null)
        {
            Check(SignalingClient.ServiceUri(service).IsLoopback, "isolated test signaling service");
            foreach (var vm in new[] { host, remote })
            {
                vm.SignalingUrlDraft = service;
                vm.SaveSignalingUrlCommand.Execute(null);
            }
            await ((IAsyncRelayCommand)host.StartSignalingCommand).ExecuteAsync(null);
            Check(host.HasInternetCode, "internet invite for provider test");
        }
        remote.JoinCodeDraft = service != null ? host.InternetCode : host.CurrentRoom!.JoinCode;
        await ((IAsyncRelayCommand)remote.JoinWithCodeCommand).ExecuteAsync(null);
        var kind = service == null ? RoomConnectionKind.JoinedWithCode : RoomConnectionKind.JoinedOverWebRtc;
        Check(remote.CurrentRoom?.ConnectionKind == kind && !remote.CanAddMedia, $"invite opened as listener ({kind})");
        host.LinkDraft = "https://open.spotify.com/album/4aawyAB9vmqN3uQ7FjRGTy?si=test";
        await ((IAsyncRelayCommand)host.ImportCommand).ExecuteAsync(null);
        Check(host.SearchError && host.SearchHint.Contains("Albums") && host.Matches.Length == 0, "Spotify album explains what works");
        host.LinkDraft = "https://open.spotify.com/track/4cOdK2wGLETKBW3PvgPWqT?si=test";
        await ((IAsyncRelayCommand)host.ImportCommand).ExecuteAsync(null);
        Check(host.SearchText == "Rick Astley Never Gonna Give You Up" && host.Matches.Length > 0 && host.Queue.Count == 0,
            $"Spotify song finds YouTube matches without queueing: {host.Matches.FirstOrDefault()?.Title ?? host.SearchHint}");
        host.DiscoverOpen = false;
        remote.LinkDraft = url;
        await ((IAsyncRelayCommand)remote.ImportCommand).ExecuteAsync(null);
        Check(host.Queue.Count == 0, "listener import blocked");
        if (url.EndsWith("aqz-KE-bpKQ", StringComparison.Ordinal))
        {
            host.SearchText = "Big Buck Bunny Blender Foundation";
            await ((IAsyncRelayCommand)host.SearchCommand).ExecuteAsync(null);
            Check(host.Matches.Length > 0 && host.Queue.Count == 0 && remote.Queue.Count == 0, "search does not enqueue without review");
            var selected = host.Matches.FirstOrDefault(m => m.Url == url);
            if (selected != null) await ((IAsyncRelayCommand)host.AddMatchAsVideoCommand).ExecuteAsync(selected);
            else
            {
                host.LinkDraft = url;
                await ((IAsyncRelayCommand)host.ImportCommand).ExecuteAsync(null);
            }
        }
        else
        {
            host.LinkDraft = url;
            await ((IAsyncRelayCommand)host.ImportCommand).ExecuteAsync(null);
        }
        Check(host.Queue.Count == 1, $"provider returned playable media {host.StatusError}".Trim());
        await Until(() => remote.Queue.Count == 1, "link shared with listener");
        // soundcloud and direct audio file links play as songs
        var linkPath = new Uri(url).AbsolutePath;
        var audioFile = AudioMetadataReader.IsSupportedAudioFile(linkPath) &&
            !MediaSource.VideoExtension(Path.GetExtension(linkPath));
        var video = MediaLink.Parse(url).Provider != "SoundCloud" && !audioFile;
        var path = host.Queue[0].Source.Location;
        Check(host.Queue[0].Title == remote.Queue[0].Title && remote.Queue[0].Source.IsVideo == video &&
            remote.Queue[0].IsRemote && new Uri(remote.Queue[0].Source.Location).IsLoopback,
            "remote item has the same title, media type and a local proxy");
        host.Player.PlayPauseCommand.Execute(null);
        await Until(() => (!video || player.Frames.Displayed > 4 && remoteEngine.Frames.Displayed > 4) &&
            player.Position.TotalMilliseconds > 300 && remoteEngine.Position.TotalMilliseconds > 300,
            "both engines started playback");
        if (video)
            await Until(() => window.GetVisualDescendants().OfType<VideoScreen>()
                .Any(screen => screen.IsEffectivelyVisible && screen.Source?.Size.Width > 0),
                "decoded video reached the desktop player");
        await Until(() => Math.Abs((player.Position - remoteEngine.Position).TotalMilliseconds) < 400,
            "timeline aligned");
        host.Player.PlayPauseCommand.Execute(null);
        await Until(() => !remote.Player.IsPlaying, "paused for everyone");
        if (video)
        {
            var wideScreen = window.GetVisualDescendants().OfType<VideoScreen>().Single(s => s.IsEffectivelyVisible);
            window.Width = 600;
            await Until(() => window.ClientSize.Width < 700 && window.GetVisualDescendants().OfType<VideoScreen>()
                .Any(s => s != wideScreen && s.IsEffectivelyVisible && s.Source != null), "paused video visible in compact layout");
            window.Width = 1200;
        }
        host.Player.Position = 3;
        await Until(() => Math.Abs(remote.Player.Position - 3) < 0.1, "remote paused seek");
        if (url.EndsWith("aqz-KE-bpKQ", StringComparison.Ordinal))
        {
            Check(host.CanChangeQuality && !remote.CanChangeQuality, "only uploader with queue control can change quality");
            Check(host.Queue[0].Album?.Contains("1080p") == true, $"1080p selected, got {host.Queue[0].Album}");
            var screen = window.GetVisualDescendants().OfType<VideoScreen>().First(s => s.IsEffectivelyVisible);
            await Until(() => screen.Source?.Size.Width >= 1900, "Full HD video reached the desktop");
            host.VideoQuality = "360p";
            await ((IAsyncRelayCommand)host.ChangeQualityCommand).ExecuteAsync(null);
            await Until(() => !File.Exists(path) && remote.Queue.SingleOrDefault()?.Album?.Contains("360p") == true,
                "room switched to 360p without creating another entry");
            Check(!remote.Player.IsPlaying && Math.Abs(remote.Player.Position - 3) < .1, "quality change kept paused position");
            path = host.Queue[0].Source.Location;
        }
        host.Player.PlayPauseCommand.Execute(null);
        await Until(() => remoteEngine.IsPlaying && remoteEngine.Position.TotalSeconds > 3, "playback resumed at seek");
        host.ClearQueueCommand.Execute(null);
        host.ConfirmClearQueueCommand.Execute(null);
        await Until(() => !File.Exists(path) && remote.Queue.Count == 0, "clearing releases the temporary source");
        host.LeaveRoomCommand.Execute(null);
        Console.WriteLine($"PASS: shared {MediaLink.Parse(url).Provider} playback");
    }
}
