using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using playroom.Models;

namespace playroom.Services;

/// <summary>
/// Stores preferences that belong to this installation of the app.
/// </summary>
public sealed class JsonSettingsService
{
    private const string SettingsFileName = "settings.json";
    private const int CurrentAppearanceVersion = 2;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
    };

    private readonly string _settingsPath;

    public JsonSettingsService()
        : this(AppPaths.Data is { } folder ? Path.Combine(folder, SettingsFileName) : "")
    {
    }

    // Keeping the path injectable makes this class easy to test without using a real profile folder.
    internal JsonSettingsService(string settingsPath)
    {
        _settingsPath = settingsPath;
    }

    // maps the old palette/accent/Doki/background rows onto the single theme, accent and background choices
    private static AppSettings MigrateAppearance(AppSettings stored, string? dokiThemeId, string? customBackgroundPath)
    {
        // only a Doki theme that still exists replaces the saved light/dark choice
        var knownDoki = !string.IsNullOrEmpty(dokiThemeId) && DokiThemeService.LoadCatalog()
            .Any(t => string.Equals(t.Id, dokiThemeId, StringComparison.OrdinalIgnoreCase));
        var theme = knownDoki && stored.Theme != ThemePreference.Black ? ThemePreference.Doki : stored.Theme;
        var accentMode = stored.Preset is { } preset && RemovedPresets.ContainsKey(preset)
            ? AccentSource.Default
            : stored.AccentMode;
        var background = DokiThemeService.IsValidLocalImage(customBackgroundPath)
            ? BackgroundSource.Image
            : stored.ShowDokiArtwork && theme == ThemePreference.Doki ? BackgroundSource.DokiArtwork : BackgroundSource.None;
        return stored with { Theme = theme, AccentMode = accentMode, Background = background };
    }

    // the accent circles removed in appearance version 2, with their light and dark shades
    private static readonly Dictionary<string, (string Light, string Bright)> RemovedPresets = new()
    {
        ["Iris"] = ("#6646D7", "#BDABFF"),
        ["Lagoon"] = ("#006E82", "#57D7E8"),
        ["Amber"] = ("#AC5209", "#FFBE6C"),
        ["Graphite"] = ("#384659", "#C3CEDE"),
        ["Cherry"] = ("#AC183E", "#FF738F"),
        ["Sunset"] = ("#B43D1A", "#FF9469"),
        ["Mocha"] = ("#79503F", "#E7BD9B"),
        ["Solstice"] = ("#82600A", "#FFDD63"),
        ["Lime"] = ("#526A07", "#C1F953"),
        ["Forest"] = ("#24643D", "#8FD186"),
        ["Aurora"] = ("#026951", "#51EDB2"),
        ["Glacier"] = ("#14628A", "#A3E5FF"),
        ["Dusk"] = ("#554A9F", "#A9ABFF"),
        ["Orchid"] = ("#843698", "#DE94FC"),
        ["Neon"] = ("#AC136E", "#FF70C7"),
    };

    // keeps a removed accent circle in use as the custom color; the old default blue becomes the logo blue
    private static AppSettings MigrateRemovedPreset(AppSettings stored)
    {
        if (stored.AccentMode == AccentSource.Default && stored.Preset is { } name &&
            RemovedPresets.TryGetValue(name, out var shades))
        {
            stored = stored with
            {
                AccentMode = AccentSource.Custom,
                CustomAccent = stored.Theme == ThemePreference.Light ? shades.Light : shades.Bright,
            };
        }

        return stored with { Preset = AppSettings.DefaultPreset };
    }

    public AppSettings Load()
    {
        try
        {
            var stored = WithProfileAccess(() => File.Exists(_settingsPath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsPath)) ?? new AppSettings()
                : new AppSettings());
            var name = stored.UserName?.Trim();
            var dokiThemeId = stored.DokiThemeId?.Trim();
            var customBackgroundPath = stored.CustomBackgroundPath?.Trim();
            // older profiles saved a blank address even when the user never configured a server
            var service = stored.SignalingDisabled ? "" : AppSettings.DefaultSignalingUrl;
            if (!stored.SignalingDisabled && !string.IsNullOrWhiteSpace(stored.SignalingUrl))
            {
                try { service = SignalingClient.ServiceUri(stored.SignalingUrl).GetLeftPart(UriPartial.Authority); }
                catch (InvalidDataException) { service = ""; }
            }

            if (stored.AppearanceVersion < 1)
            {
                stored = MigrateAppearance(stored, dokiThemeId, customBackgroundPath);
            }

            if (stored.AppearanceVersion < 2)
            {
                stored = MigrateRemovedPreset(stored);
            }

            var background = Enum.IsDefined(stored.Background) ? stored.Background : BackgroundSource.None;
            if ((background == BackgroundSource.Image && !DokiThemeService.IsValidLocalImage(customBackgroundPath)) ||
                (background == BackgroundSource.DokiArtwork && stored.Theme != ThemePreference.Doki))
            {
                background = BackgroundSource.None;
            }

            return stored with
            {
                Background = background,
                AppearanceVersion = CurrentAppearanceVersion,
                UserName = name is { Length: > 0 and <= 48 } && !name.Any(char.IsControl)
                    ? name : "Guest",
                Theme = Enum.IsDefined(stored.Theme) ? stored.Theme : ThemePreference.Black,
                SignalingUrl = service,
                SignalingDisabled = service.Length == 0,
                Preset = string.IsNullOrWhiteSpace(stored.Preset) ? AppSettings.DefaultPreset : stored.Preset,
                VideoQuality = Array.IndexOf(LinkImport.Qualities, stored.VideoQuality) >= 0 ? stored.VideoQuality : 1080,
                AccentMode = Enum.IsDefined(stored.AccentMode) ? stored.AccentMode : AccentSource.Default,
                CustomAccent = ThemeAccentResolver.NormalizeHex(stored.CustomAccent),
                DokiThemeId = dokiThemeId is { Length: > 0 and <= 64 } && !dokiThemeId.Any(char.IsControl)
                    ? dokiThemeId : "",
                CustomBackgroundPath = customBackgroundPath is { Length: > 0 and <= 1024 } && !customBackgroundPath.Any(char.IsControl)
                    ? customBackgroundPath : "",
                BackgroundOpacity = double.IsFinite(stored.BackgroundOpacity) && stored.BackgroundOpacity > 0
                    ? Math.Clamp(stored.BackgroundOpacity, 0.05, 1.0)
                    : 0.30,
                JellyfinServers = NormalizeJellyfinServers(stored.JellyfinServers),
                JellyfinDeviceId = AudioMetadataReader.IsValidJellyfinId(stored.JellyfinDeviceId?.Trim(), 64)
                    ? stored.JellyfinDeviceId!.Trim() : "",
                NameColor = Enum.IsDefined(stored.NameColor) ? stored.NameColor : NameColor.Auto,
                NewMemberRole = stored.NewMemberRole.CanBeAssigned() ? stored.NewMemberRole : RoomRole.Admin,
                SubtitleScale = stored.SubtitleScale <= 0
                    ? AppSettings.DefaultSubtitleScale
                    : Math.Clamp(stored.SubtitleScale, AppSettings.MinSubtitleScale, AppSettings.MaxSubtitleScale),
                SubtitleFont = SubtitleStyle.NormalizeFont(stored.SubtitleFont),
                SubtitleBackgroundColor = ThemeAccentResolver.NormalizeHex(
                    stored.SubtitleBackgroundColor, AppSettings.DefaultSubtitleBackgroundColor),
                SubtitleBackgroundOpacity = Math.Clamp(
                    stored.SubtitleBackgroundOpacity,
                    AppSettings.MinSubtitleBackgroundOpacity,
                    AppSettings.MaxSubtitleBackgroundOpacity),
            };
        }
        catch (IOException)
        {
            return new AppSettings() with { AppearanceVersion = CurrentAppearanceVersion };
        }
        catch (UnauthorizedAccessException)
        {
            return new AppSettings() with { AppearanceVersion = CurrentAppearanceVersion };
        }
        catch (JsonException)
        {
            return new AppSettings() with { AppearanceVersion = CurrentAppearanceVersion };
        }
    }

    public void Save(AppSettings settings)
    {
        var directory = Path.GetDirectoryName(_settingsPath);

        if (string.IsNullOrEmpty(directory))
        {
            throw new IOException("No user folder is available for settings.");
        }

        Directory.CreateDirectory(directory);
        // Keep the last complete file readable even when two windows save at once.
        var temporary = Path.Combine(directory, $".settings-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporary, CreateTempFileOptions()))
            {
                JsonSerializer.Serialize(file, settings, SerializerOptions);
                file.Flush(flushToDisk: true);
            }
            WithProfileAccess(() =>
            {
                File.Move(temporary, _settingsPath, overwrite: true);
                return true;
            });
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static FileStreamOptions CreateTempFileOptions()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
        {
            // settings may hold local Jellyfin access tokens; create the file user-readable only from the start
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return options;
    }

    private static JellyfinServerProfile[]? NormalizeJellyfinServers(JellyfinServerProfile[]? servers)
    {
        if (servers is not { Length: > 0 })
        {
            return null;
        }

        var byId = new System.Collections.Generic.Dictionary<string, JellyfinServerProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in servers)
        {
            if (server is null)
            {
                continue;
            }

            var serverId = server.ServerId?.Trim() ?? "";
            var userId = server.UserId?.Trim() ?? "";
            var token = server.AccessToken?.Trim() ?? "";
            if (!AudioMetadataReader.IsValidJellyfinId(serverId, 64) ||
                !AudioMetadataReader.IsValidJellyfinId(userId, 64) ||
                token.Length is 0 or > 512 || token.Any(char.IsControl) ||
                !JellyfinClient.TryNormalizeBaseUrl(server.BaseUrl, out var baseUrl))
            {
                continue;
            }

            var serverName = server.ServerName?.Trim() ?? "";
            if (serverName.Length == 0 || serverName.Length > 80 || serverName.Any(char.IsControl))
            {
                serverName = new Uri(baseUrl).IdnHost;
            }

            var userName = server.UserName?.Trim() ?? "";
            if (userName.Length == 0 || userName.Length > 80 || userName.Any(char.IsControl))
            {
                userName = "Jellyfin user";
            }

            byId[serverId] = new JellyfinServerProfile(serverId, serverName, baseUrl, userId, userName, token);
        }

        return byId.Count == 0 ? null : byId.Values.ToArray();
    }

    // On Windows a pending delete can block the next rename while another instance reads the file.
    private static T WithProfileAccess<T>(Func<T> operation)
    {
        if (!OperatingSystem.IsWindows()) return operation();
        using var access = new Mutex(false, @"Local\playroom-settings");
        try
        {
            if (!access.WaitOne(500)) throw new IOException("Settings are busy.");
        }
        catch (AbandonedMutexException) { /* the previous writer closed and we now own the mutex */ }

        try { return operation(); }
        finally { access.ReleaseMutex(); }
    }
}
