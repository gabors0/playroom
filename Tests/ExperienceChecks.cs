using CommunityToolkit.Mvvm.Input;
using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.VisualTree;
using playroom.Views;
using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Checks public media with a local uploader and an independent playback engine.</summary>
internal static class ExperienceChecks
{
    public static void CheckThemes(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "appearance.json"));
        using (var vm = new MainWindowViewModel(() => { }, null, settings))
        {
            Check(vm.Presets.DistinctBy(p => p.Name).Count() == vm.Presets.Length, "unique saved theme names");
            Check(vm.Preset.Name == "Default" && vm.IsDefaultPreset && vm.CanCustomizeAccent && !vm.ShowPortrait,
                "first launch uses the Default classic theme without background artwork");

            // test Black (AMOLED) + custom & system accent controls on Default theme
            vm.ThemePreference = ThemePreference.Black;
            Check(vm.IsAmoledBlack, "Black (AMOLED) theme flag active");
            vm.CustomAccentDraft = "bad";
            vm.SaveCustomAccentCommand.Execute(null);
            Check(vm.HasStatusError && vm.AccentMode == AccentSource.Default, "invalid custom accent hex rejected");
            vm.SelectAccentSwatchCommand.Execute("#E11D48");
            Check(vm.AccentMode == AccentSource.Custom && vm.CustomAccent == "#E11D48" && vm.IsCustomAccentMode,
                "accent swatch switches to custom accent");
            vm.AccentMode = AccentSource.System;
            Check(vm.AccentMode == AccentSource.System && !vm.IsCustomAccentMode, "system accent mode selectable");

            vm.ThemesOpen = true;
            if (vm.HasCharacterThemes)
            {
                vm.ColorGallery = false;
                Check(vm.GalleryItems.Length == 48 && vm.GalleryItems.GroupBy(p => p.Atlas)
                    .All(g => g.Select(p => p.Cell).Order().SequenceEqual(Enumerable.Range(0, 12))),
                    "every portrait has its own slot");
                vm.Preset = vm.GalleryItems.Single(p => p.Name == "Rem");
                Check(!vm.CanCustomizeAccent && vm.ShowPortrait, "character theme enables background portrait");
                vm.ThemeFilter = "doki doki";
                Check(vm.GalleryItems.Length == 4 && vm.Preset.Name == "Rem", "series search preserves selection");
                vm.ThemeFilter = "ubel";
                Check(vm.GalleryItems is [{ Name: "Übel" }], "accent-insensitive theme search");
            }
            else Check(vm.ColorGallery && vm.Preset.Name == "Default" && !vm.ShowPortrait,
                "build without character assets opens on the Default theme");
            vm.ColorGallery = true;
            Check(vm.ThemeFilter == "" && vm.GalleryItems.Length == 17 && vm.GalleryItems.All(p => p.Portrait == null),
                "switching to regular colors resets search and includes Default + 16 colors");
            vm.ColorGallery = false;
            vm.Preset = vm.GalleryItems.Single(p => p.Name == (vm.HasCharacterThemes ? "Miku" : "Aurora"));
            vm.ShowCharacter = false;
            vm.ThemePreference = ThemePreference.Black;
        }
        using var restored = new MainWindowViewModel(() => { }, null, settings);
        Check(restored.Preset.Name == (restored.HasCharacterThemes ? "Miku" : "Aurora") &&
            !restored.ShowPortrait && !restored.ShowCharacter &&
            restored.ThemePreference == ThemePreference.Black &&
            restored.AccentMode == AccentSource.System && restored.CustomAccent == "#E11D48",
            "theme, AMOLED black, accent settings and disabled artwork survive restart");
        restored.UseDefaultThemeCommand.Execute(null);
        Check(restored.IsDefaultPreset && restored.CanCustomizeAccent, "UseDefaultThemeCommand restores Default preset");
        restored.ThemePreference = ThemePreference.System;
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

        if (vm.HasCharacterThemes)
            Check(vm.Presets.Where(p => p.Cell >= 0).All(p => p.Portrait?.Size is { Width: >= 600, Height: >= 600 }),
                "all portraits loaded at high resolution");
        vm.ThemePreference = ThemePreference.Light;
        await SaveAsync("home");
        vm.ThemePreference = ThemePreference.Black;
        vm.SelectAccentSwatchCommand.Execute("#E11D48");
        var wideTabs = window.FindControl<TabControl>("WideTabControl")!;
        wideTabs.SelectedItem = window.FindControl<TabItem>("WideSettingsTab");
        await SaveAsync("amoled-settings");
        wideTabs.SelectedItem = window.FindControl<TabItem>("WideRoomTab");
        var roomTheme = vm.Presets.Single(p => p.Name == (vm.HasCharacterThemes ? "Yuri" : "Iris"));
        vm.Preset = roomTheme;
        await SaveAsync("amoled-character-bg");
        vm.ThemePreference = ThemePreference.Dark;
        vm.ThemesOpen = true;
        await SaveAsync("gallery");
        var list = window.FindControl<ListBox>("ThemeList")!;
        Check(ReferenceEquals(list.SelectedItem, vm.Preset), "gallery highlights the current theme on open");
        vm.ThemeFilter = "zzzzzz";
        Check(list.SelectedItem == null && vm.Preset == roomTheme, "empty search preserves the active palette");
        vm.ThemeFilter = "";
        Check(ReferenceEquals(list.SelectedItem, roomTheme), "clearing search restores the active selection");
        if (vm.HasCharacterThemes)
        {
            vm.Preset = vm.Presets.Single(p => p.Name == "Kaoruko");
            await SaveAsync("encore");
            vm.Preset = vm.Presets.Single(p => p.Name == "Miku");
            await SaveAsync("finale");
            vm.Preset = vm.Presets.Single(p => p.Name == "Übel");
            await SaveAsync("reprise");
            vm.ThemeFilter = "doki doki";
            await SaveAsync("search");
        }
        vm.ColorGallery = true;
        vm.Preset = vm.Presets.Single(p => p.Name == "Aurora");
        await SaveAsync("colors");
        Check(vm.ColorGallery && vm.Preset.Name == "Aurora" && !vm.ShowPortrait, "color theme selection");
        vm.ColorGallery = false;
        vm.Preset = roomTheme;
        vm.ThemesOpen = false;
        vm.NewRoomNameDraft = "Late night radio";
        vm.CreateRoomCommand.Execute(null);
        await vm.AddLocalFilesAsync([audio, audio, audio]);
        vm.Player.PlayPauseCommand.Execute(null);
        await SaveAsync("room");
        vm.SpotifyLinks.Add(new SpotifyShare(Guid.NewGuid(), "https://open.spotify.com/album/4aawyAB9vmqN3uQ7FjRGTy",
            "Global Warming", vm.UserName));
        vm.OpenDiscoveryCommand.Execute("spotify");
        await SaveAsync("spotify");
        vm.OpenDiscoveryCommand.Execute("youtube");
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
        }
        vm.LeaveRoomCommand.Execute(null);
        Check(vm.Player.Position == 0 && !vm.Player.HasVideo && !vm.ShowVideoLarge, "leave resets video and seek bar");
        vm.ShowCharacter = false;
        vm.JoinForm = true;
        window.Width = 560;
        window.Height = 650;
        await SaveAsync("compact");
        vm.ThemesOpen = true;
        await SaveAsync("compactGallery");
        Check(ReferenceEquals(list.SelectedItem, vm.Preset), "reopening the gallery restores the active selection");
        vm.ThemesOpen = false;
        vm.IsLocalMode = true;
        await SaveAsync("solo");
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
        remote.JoinInput = host.InviteLink;
        await ((IAsyncRelayCommand)remote.JoinInputCommand).ExecuteAsync(null);
        var kind = service == null ? RoomConnectionKind.JoinedWithCode : RoomConnectionKind.JoinedOverWebRtc;
        Check(remote.CurrentRoom?.ConnectionKind == kind && !remote.CanAddMedia, $"invite opened as listener ({kind})");
        host.LinkDraft = "https://open.spotify.com/album/4aawyAB9vmqN3uQ7FjRGTy?si=test";
        await ((IAsyncRelayCommand)host.ImportCommand).ExecuteAsync(null);
        await Until(() => remote.SpotifyLinks.Count == 1, "Spotify album shared with listener");
        Check(remote.SpotifyLinks[0].Url.EndsWith("4aawyAB9vmqN3uQ7FjRGTy", StringComparison.Ordinal) &&
            host.Queue.Count == 0, $"Spotify preview, no autoplay: {remote.SpotifyLinks[0].Title}");
        host.RemoveSpotifyCommand.Execute(host.SpotifyLinks[0]);
        await Until(() => remote.SpotifyLinks.Count == 0, "Spotify removal reaches listener");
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
            if (selected != null) await ((IAsyncRelayCommand)host.AddMatchCommand).ExecuteAsync(selected);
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
        var video = MediaLink.Parse(url).Provider != "SoundCloud";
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
        await Until(() => !File.Exists(path) && remote.Queue.Count == 0, "clearing releases the temporary source");
        host.LeaveRoomCommand.Execute(null);
        Console.WriteLine($"PASS: shared {MediaLink.Parse(url).Provider} playback");
    }
}
