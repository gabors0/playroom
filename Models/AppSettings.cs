namespace playroom.Models;

/// <summary>
/// All preferences stored locally for this installation of playroom.
/// Add future user preferences here.
/// </summary>
public sealed record AppSettings(
    string UserName = "Guest",
    ThemePreference Theme = ThemePreference.Black,
    bool LocalMode = false,
    string SignalingUrl = AppSettings.DefaultSignalingUrl,
    string Preset = AppSettings.DefaultPreset,
    int VideoQuality = 1080,
    AccentSource AccentMode = AccentSource.Default,
    string CustomAccent = AppSettings.DefaultAccent,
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
    bool UpdateAutomatically = true,
    bool SystemTitleBar = false)
{
    public const string DefaultSignalingUrl = "https://playroom.gs0.workers.dev";
    // the logo's blue, used until another accent is picked
    public const string DefaultPreset = "Blue";
    public const string DefaultAccent = "#03B6FE";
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
    // light, or black when the OS is dark
    System = 0,
    // dark gray surfaces; saved as "Dark" before black became the default
    Gray = 1,
    Light = 2,
    Black = 3,
    Doki = 4,
}

/// <summary>
/// Selects where the accent color comes from on non-Doki themes.
/// </summary>
public enum AccentSource
{
    // the logo color named by AppSettings.Preset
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
