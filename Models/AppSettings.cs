namespace playroom.Models;

/// <summary>
/// All preferences stored locally for this installation of playroom.
/// Add future user preferences here.
/// </summary>
public sealed record AppSettings(
    string UserName = "Guest",
    ThemePreference Theme = ThemePreference.System,
    bool LocalMode = false,
    string SignalingUrl = AppSettings.DefaultSignalingUrl,
    string Preset = "Default",
    int VideoQuality = 1080,
    AccentSource AccentMode = AccentSource.Default,
    string CustomAccent = "#0064FA",
    string DokiThemeId = "",
    bool ShowDokiArtwork = false,
    string CustomBackgroundPath = "",
    double BackgroundOpacity = 0.30,
    bool AudioOnly = false,
    bool SignalingDisabled = false,
    bool ShowMediaQuality = false,
    BackgroundSource Background = BackgroundSource.None,
    int AppearanceVersion = 0,
    JellyfinServerProfile[]? JellyfinServers = null,
    string JellyfinDeviceId = "",
    int SubtitleScale = AppSettings.DefaultSubtitleScale,
    RoomRole NewMemberRole = RoomRole.Admin,
    NameColor NameColor = NameColor.Auto,
    bool UpdateAutomatically = true)
{
    public const string DefaultSignalingUrl = "https://playroom.gs0.workers.dev";
    public const int DefaultSubtitleScale = 100;
    public const int MinSubtitleScale = 50;
    public const int MaxSubtitleScale = 200;
}

/// <summary>
/// Saved Jellyfin server credentials for direct playback, stored locally only.
/// </summary>
public sealed record JellyfinServerProfile(
    string ServerId,
    string ServerName,
    string BaseUrl,
    string UserId,
    string UserName,
    string AccessToken);

/// <summary>
/// Selects the base color scheme applied to the desktop window.
/// </summary>
public enum ThemePreference
{
    System = 0,
    Dark = 1,
    Light = 2,
    Black = 3,
    Doki = 4,
}

/// <summary>
/// Selects where the accent color comes from on non-Doki themes.
/// </summary>
public enum AccentSource
{
    // the palette color named by AppSettings.Preset
    Default = 0,
    System = 1,
    Custom = 2,
}

/// <summary>
/// Selects the image shown behind the main window.
/// </summary>
public enum BackgroundSource
{
    None = 0,
    DokiArtwork = 1,
    Image = 2,
}
