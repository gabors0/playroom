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
        Check(settings.Load() == new AppSettings(), "first launch without a settings file");
        File.WriteAllText(path, """{"UserName":"Listener","Theme":2}""");
        Check(settings.Load() is { UserName: "Listener", Theme: ThemePreference.Light, VideoQuality: 1080, ShowCharacter: true },
            "existing settings retain their values and pick up new defaults");
        File.WriteAllText(path, "{");
        Check(settings.Load() == new AppSettings(), "truncated preferences recover without crashing");
        File.WriteAllText(path, """
            {"UserName":null,"Theme":79,"LocalMode":true,"SignalingUrl":"relative","Preset":null,"VideoQuality":-1}
            """);
        using (var vm = new MainWindowViewModel(() => { }, null, settings))
        {
            Check(vm.UserName == "Guest" && vm.ThemePreference == ThemePreference.System && vm.IsLocalMode &&
                  !vm.HasSignalingService && vm.Preset == vm.Presets[0] && vm.VideoQuality == "1080p",
                "bad fields fall back independently while local mode survives");
            Check(!vm.Player.IsEngineAvailable && vm.Player.EngineWarning.Length != 0, "missing engine has an explanation");
        }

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
