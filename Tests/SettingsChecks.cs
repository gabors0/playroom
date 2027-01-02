using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Exercises first run, upgrades and unwritable profiles without touching the actual profile.</summary>
internal static class SettingsChecks
{
    internal static void Run(DirectoryInfo directory)
    {
        var fresh = Path.Combine(directory.FullName, "New profile");
        Check(AppPaths.InProfile("") == null && AppPaths.InProfile("relative") == null &&
              AppPaths.InProfile(fresh) == Path.Combine(fresh, "playroom") && !Directory.Exists(fresh),
            "first run can use a missing profile folder without falling back to the launch directory");
        var nested = new JsonSettingsService(Path.Combine(AppPaths.InProfile(fresh)!, "settings.json"));
        nested.Save(new AppSettings("First"));
        Check(nested.Load().UserName == "First", "first save creates missing profile directories");
        var path = Path.Combine(directory.FullName, "preferences.json");
        var settings = new JsonSettingsService(path);
        Check(settings.Load() == new AppSettings() with { AppearanceVersion = 2 }, "first launch without a settings file");
        File.WriteAllText(path, """{"UserName":"Listener","Theme":2}""");
        Check(settings.Load() is { UserName: "Listener", Theme: ThemePreference.Light,
                SignalingUrl: AppSettings.DefaultSignalingUrl, Preset: "Blue",
                VideoQuality: 1080, AccentMode: AccentSource.Default, CustomAccent: "#03B6FE",
                AudioOnly: false },
            "existing settings retain their values and pick up new defaults");
        File.WriteAllText(path, """{"Theme":2,"DokiThemeId":"13adffd9-acbe-47af-8101-fa71269a4c5c","Preset":"Aurora","AccentMode":2,"ShowDokiArtwork":true}""");
        Check(settings.Load() is { Theme: ThemePreference.Doki, DokiThemeId: "13adffd9-acbe-47af-8101-fa71269a4c5c", AccentMode: AccentSource.Custom,
                CustomAccent: "#51EDB2", Preset: "Blue", Background: BackgroundSource.DokiArtwork, AppearanceVersion: 2 },
            "legacy Doki, palette and artwork settings migrate to the new appearance model");
        File.WriteAllText(path, """{"Theme":3,"DokiThemeId":"abc"}""");
        Check(settings.Load() is { Theme: ThemePreference.Black, DokiThemeId: "abc" }, "legacy Black + Doki stays Black");
        File.WriteAllText(path, """{"Theme":3,"DokiThemeId":"13adffd9-acbe-47af-8101-fa71269a4c5c","ShowDokiArtwork":true}""");
        Check(settings.Load() is { Theme: ThemePreference.Black, Background: BackgroundSource.None },
            "legacy Black + Doki artwork does not keep a hidden Doki artwork background");
        File.WriteAllText(path, """{"Theme":2,"DokiThemeId":"not-in-catalog"}""");
        Check(settings.Load().Theme == ThemePreference.Light, "legacy unknown Doki id keeps the saved theme");
        File.WriteAllText(path, """{"Theme":1,"DokiThemeId":"abc","AppearanceVersion":1}""");
        Check(settings.Load().Theme == ThemePreference.Gray, "the saved Dark theme stays gray and the Doki migration runs only once");
        File.WriteAllText(path, """{"Theme":2,"Preset":"Iris","AppearanceVersion":1}""");
        Check(settings.Load() is { AccentMode: AccentSource.Custom, CustomAccent: "#6646D7", Preset: "Blue" },
            "a removed accent keeps its light shade as the custom color");
        File.WriteAllText(path, """{"Theme":1,"Preset":"Iris","AppearanceVersion":1}""");
        Check(settings.Load() is { AccentMode: AccentSource.Custom, CustomAccent: "#BDABFF" },
            "a removed accent keeps its bright shade on dark themes");
        File.WriteAllText(path, """{"Theme":0,"Preset":"Default","CustomAccent":"#E11D48","AppearanceVersion":1}""");
        Check(settings.Load() is { Theme: ThemePreference.System, AccentMode: AccentSource.Default, Preset: "Blue", CustomAccent: "#E11D48" },
            "the old default accent becomes the logo blue and a saved System theme stays");
        File.WriteAllText(path, """{"Preset":"Iris","AccentMode":1,"CustomAccent":"#E11D48","AppearanceVersion":1}""");
        Check(settings.Load() is { AccentMode: AccentSource.System, CustomAccent: "#E11D48" },
            "an unused removed accent does not replace the system accent or the saved custom color");
        File.WriteAllText(path, """{"Preset":"Pink","AppearanceVersion":2}""");
        Check(settings.Load() is { Theme: ThemePreference.Black, Preset: "Pink", AccentMode: AccentSource.Default },
            "a logo accent survives restart");
        File.WriteAllText(path, """{"Background":2,"CustomBackgroundPath":"/missing/x.png","AppearanceVersion":1}""");
        Check(settings.Load().Background == BackgroundSource.None, "image background with a missing file loads as None");
        File.WriteAllText(path, """{"SignalingUrl":""}""");
        using (var vm = new MainWindowViewModel(() => { }, null, settings))
        {
            Check(vm.HasSignalingService && vm.SignalingUrlDraft == AppSettings.DefaultSignalingUrl &&
                  !vm.ResetSignalingUrlCommand.CanExecute(null),
                "legacy blank server picks up the default");
            vm.SignalingUrlDraft = "https://draft.test";
            Check(vm.ResetSignalingUrlCommand.CanExecute(null), "editing the signaling draft enables reset");
            vm.ResetSignalingUrlCommand.Execute(null);
            Check(vm.SignalingUrlDraft == AppSettings.DefaultSignalingUrl && !vm.ResetSignalingUrlCommand.CanExecute(null),
                "reset restores the default signaling draft");
            vm.SignalingUrlDraft = "";
            vm.SaveSignalingUrlCommand.Execute(null);
            Check(settings.Load() is { SignalingUrl: "", SignalingDisabled: true } &&
                  vm.ResetSignalingUrlCommand.CanExecute(null),
                "explicitly disabling online invites survives restart");
            vm.SignalingUrlDraft = "https://example.test";
            vm.SaveSignalingUrlCommand.Execute(null);
            Check(settings.Load().SignalingUrl == "https://example.test" && vm.ResetSignalingUrlCommand.CanExecute(null),
                "custom signaling server persists");
            vm.ResetSignalingUrlCommand.Execute(null);
            Check(vm.HasSignalingService && vm.SignalingUrlDraft == AppSettings.DefaultSignalingUrl &&
                  !vm.ResetSignalingUrlCommand.CanExecute(null) &&
                  settings.Load() is { SignalingUrl: AppSettings.DefaultSignalingUrl, SignalingDisabled: false },
                "resetting a custom signaling server restores and persists the default");
        }
        Check(settings.Load().NewMemberRole == RoomRole.Admin, "new people join as Admin unless the host picks another role");
        foreach (var unusable in new[] { 0, 42 })
        {
            File.WriteAllText(path, $$"""{"NewMemberRole":{{unusable}}}""");
            Check(settings.Load().NewMemberRole == RoomRole.Admin, $"saved role {unusable} cannot be handed out");
        }
        using (var vm = new MainWindowViewModel(() => { }, null, settings))
        {
            vm.NewMemberRole = RoomRole.Owner;
            Check(vm.NewMemberRole == RoomRole.Admin, "ownership is never a default role");
            vm.NewMemberRole = RoomRole.Guest;
            Check(settings.Load().NewMemberRole == RoomRole.Guest, "default role is remembered");
        }

        File.WriteAllText(path, "{");
        Check(settings.Load() == new AppSettings() with { AppearanceVersion = 2 }, "truncated preferences recover without crashing");
        File.WriteAllText(path, """
            {"UserName":null,"Theme":79,"LocalMode":true,"SignalingUrl":"relative","Preset":null,"VideoQuality":-1,"AccentMode":99,"CustomAccent":"not-a-color","SubtitleScale":-10,"SubtitleFont":"Bad\nFont","SubtitleBackgroundColor":"nope","SubtitleBackgroundOpacity":-20}
            """);
        using (var vm = new MainWindowViewModel(() => { }, null, settings))
        {
            Check(vm.UserName == "Guest" && vm.ThemePreference == ThemePreference.Black && vm.IsLocalMode &&
                  !vm.HasSignalingService && vm.Preset == vm.Presets[0] && vm.Preset.Name == "Blue" &&
                  vm.VideoQuality == "1080p" && vm.AccentMode == AccentSource.Default && vm.CustomAccent == "#03B6FE" &&
                  vm.SubtitleScale == AppSettings.DefaultSubtitleScale && !vm.CanResetSubtitleScale &&
                  vm.SubtitleFont == AppSettings.DefaultSubtitleFont &&
                  vm.SubtitleBackgroundColor == AppSettings.DefaultSubtitleBackgroundColor &&
                  vm.SubtitleBackgroundOpacity == AppSettings.DefaultSubtitleBackgroundOpacity &&
                  !vm.CanResetSubtitleStyle,
                "bad fields fall back independently while local mode survives");
            Check(!vm.Player.IsEngineAvailable && vm.Player.EngineWarning.Length != 0, "missing engine has an explanation");
            vm.SubtitleScale = 150;
            Check(vm.SubtitleScale == 150 && vm.SubtitleScaleText == "150%" && vm.CanResetSubtitleScale &&
                  vm.CanResetSubtitleStyle && settings.Load().SubtitleScale == 150,
                "subtitle size persists and enables reset");
            vm.ResetSubtitleScaleCommand.Execute(null);
            Check(vm.SubtitleScale == 100 && !vm.CanResetSubtitleScale && settings.Load().SubtitleScale == 100,
                "resetting subtitle size restores 100%");

            // picking a subtitle background swatch while opacity is 0% auto-enables visible opacity
            var navy = vm.SubtitleBackgroundPresets.Single(p => p.Name == "Navy");
            vm.SelectSubtitleBackgroundColorCommand.Execute(navy);
            Check(vm.SubtitleBackgroundColor == "#0F172A" &&
                  vm.SubtitleBackgroundOpacity == AppSettings.DefaultEnabledSubtitleBackgroundOpacity &&
                  vm.SubtitleBackgroundOpacityText == "75%" &&
                  vm.CanResetSubtitleStyle &&
                  settings.Load() is { SubtitleBackgroundColor: "#0F172A", SubtitleBackgroundOpacity: 75 },
                "picking a subtitle background swatch at 0% auto-enables 75% opacity and persists");

            // changing background opacity and font persists and keeps custom font option selectable
            vm.SubtitleBackgroundOpacity = 40;
            vm.SelectSubtitleBackgroundColorCommand.Execute(vm.SubtitleBackgroundPresets.Single(p => p.Name == "Forest"));
            Check(vm.SubtitleBackgroundColor == "#052E16" && vm.SubtitleBackgroundOpacity == 40,
                "switching subtitle background swatch preserves non-zero opacity");
            vm.SubtitleFont = "Fira Sans";
            Check(vm.SubtitleFont == "Fira Sans" && vm.SelectedSubtitleFont?.Value == "Fira Sans" &&
                  settings.Load().SubtitleFont == "Fira Sans",
                "subtitle font persists and syncs ComboBox selection");

            // custom subtitle background hex validation and save
            vm.ToggleCustomSubtitleBackgroundEditorCommand.Execute(null);
            vm.CustomSubtitleBackgroundDraft = "not-hex";
            vm.SaveCustomSubtitleBackgroundCommand.Execute(null);
            Check(vm.HasStatusError && vm.SubtitleBackgroundColor == "#052E16",
                "invalid custom subtitle background hex is rejected");
            vm.CustomSubtitleBackgroundDraft = "112233";
            vm.SaveCustomSubtitleBackgroundCommand.Execute(null);
            Check(!vm.HasStatusError && vm.SubtitleBackgroundColor == "#112233" &&
                  vm.IsCustomSubtitleBackgroundSelected && !vm.IsCustomSubtitleBackgroundEditorOpen &&
                  settings.Load().SubtitleBackgroundColor == "#112233",
                "valid custom subtitle background hex normalizes, selects custom ring, and persists");

            vm.ResetSubtitleStyleCommand.Execute(null);
            Check(vm.SubtitleScale == AppSettings.DefaultSubtitleScale &&
                  vm.SubtitleFont == AppSettings.DefaultSubtitleFont &&
                  vm.SubtitleBackgroundColor == AppSettings.DefaultSubtitleBackgroundColor &&
                  vm.SubtitleBackgroundOpacity == AppSettings.DefaultSubtitleBackgroundOpacity &&
                  !vm.CanResetSubtitleStyle &&
                  settings.Load() is
                  {
                      SubtitleScale: AppSettings.DefaultSubtitleScale,
                      SubtitleFont: AppSettings.DefaultSubtitleFont,
                      SubtitleBackgroundColor: AppSettings.DefaultSubtitleBackgroundColor,
                      SubtitleBackgroundOpacity: AppSettings.DefaultSubtitleBackgroundOpacity,
                  },
                "resetting subtitle style restores all subtitle defaults");
        }
        File.WriteAllText(path, """{"SubtitleScale":999,"SubtitleFont":"Custom Test Font","SubtitleBackgroundColor":"ff8800","SubtitleBackgroundOpacity":250}""");
        Check(settings.Load() is
            {
                SubtitleScale: AppSettings.MaxSubtitleScale,
                SubtitleFont: "Custom Test Font",
                SubtitleBackgroundColor: "#FF8800",
                SubtitleBackgroundOpacity: AppSettings.MaxSubtitleBackgroundOpacity,
            },
            "out-of-range subtitle settings clamp and normalize cleanly");

        // LibVLC subtitle CLI option generation
        var defaultOpts = LibVlcMediaPlayer.BuildLibVlcOptions(SubtitleStyle.Default);
        Check(!defaultOpts.Any(o => o.StartsWith("--sub-text-scale=", StringComparison.Ordinal)) &&
              !defaultOpts.Any(o => o.StartsWith("--freetype-", StringComparison.Ordinal)),
            "default subtitle style omits optional scale and freetype flags");
        var customOpts = LibVlcMediaPlayer.BuildLibVlcOptions(new SubtitleStyle(135, "DejaVu Sans", "#112233", 50));
        Check(customOpts.Contains("--sub-text-scale=135") &&
              customOpts.Contains("--freetype-font=DejaVu Sans") &&
              customOpts.Contains("--freetype-background-opacity=128") &&
              customOpts.Contains($"--freetype-background-color={0x112233}"),
            "custom subtitle style emits exact LibVLC scale, font, opacity, and RGB flags");
        var noFreetypeOpts = LibVlcMediaPlayer.BuildLibVlcOptions(
            new SubtitleStyle(135, "DejaVu Sans", "#112233", 50), includeFreetypeOptions: false);
        Check(noFreetypeOpts.Contains("--sub-text-scale=135") &&
              !noFreetypeOpts.Any(o => o.StartsWith("--freetype-", StringComparison.Ordinal)),
            "fallback without freetype keeps scale while omitting freetype flags");

        // Black (AMOLED) theme, custom accent, AudioOnly, and Doki / background image persistence
        settings.Save(new AppSettings("Listener", ThemePreference.Black, AccentMode: AccentSource.Custom, CustomAccent: "e11d48",
            DokiThemeId: "13adffd9-acbe-47af-8101-fa71269a4c5c", ShowDokiArtwork: true, CustomBackgroundPath: "bad\npath",
            BackgroundOpacity: 0.45, AudioOnly: true));
        var loadedAmoled = settings.Load();
        Check(loadedAmoled is { Theme: ThemePreference.Black, AccentMode: AccentSource.Custom, CustomAccent: "#E11D48",
                DokiThemeId: "13adffd9-acbe-47af-8101-fa71269a4c5c", ShowDokiArtwork: true, CustomBackgroundPath: "",
                BackgroundOpacity: 0.45, AudioOnly: true, Background: BackgroundSource.None, AppearanceVersion: 2 },
            "AMOLED black theme, custom accent, opacity, AudioOnly, and Doki fields normalize and persist");
        using (var vm = new MainWindowViewModel(() => { }, null, settings))
        {
            Check(vm.AppVersionLabel == "v0.9.0" && !vm.AppVersionLabel.Contains('+'),
                $"app version label reads assembly version without metadata suffix (got {vm.AppVersionLabel})");
            Check(vm.AudioOnly && vm.ImportFormat == "Audio only", "AudioOnly preference loads into the format picker");
            vm.ImportFormat = "1080p";
            Check(!vm.AudioOnly && vm.ImportFormat == "1080p" && !settings.Load().AudioOnly,
                "picking a resolution turns AudioOnly off and persists");
        }

        // PNG magic-byte verification
        Check(DokiThemeService.IsPngBytes([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00]) &&
              !DokiThemeService.IsPngBytes([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x00, 0x00, 0x00]),
            "Doki artwork validator checks PNG file signature");

        settings.Save(new AppSettings("Writer"));
        Parallel.For(0, 12, i =>
        {
            settings.Save(new AppSettings($"Writer {i}"));
            if (!settings.Load().UserName.StartsWith("Writer", StringComparison.Ordinal))
                throw new InvalidOperationException("Concurrent read saw an incomplete settings file.");
        });
        Check(!directory.EnumerateFiles(".settings-*.tmp").Any(), "concurrent saves leave only complete JSON");

        var destination = Path.Combine(directory.FullName, "blocked.json");
        var obstruction = Directory.CreateDirectory(destination);
        using var retry = new MainWindowViewModel(() => { }, null, new JsonSettingsService(destination));
        retry.UserNameDraft = "Retry";
        retry.SaveUserNameCommand.Execute(null);
        Check(retry.SettingsUnsaved && retry.HasStatusError && !retry.IsUserNameSaved &&
              retry.UserName == "Retry" && !directory.EnumerateFiles(".settings-*.tmp").Any(),
            "a failed replacement keeps changes in memory without claiming success");
        obstruction.Delete();
        retry.SaveUserNameCommand.Execute(null);
        Check(!retry.SettingsUnsaved && retry.IsUserNameSaved && new JsonSettingsService(destination).Load().UserName == "Retry",
            "retry persists the current session when storage recovers");
    }
}
