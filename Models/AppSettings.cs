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
    bool ShowMediaQuality = false)
{
    public const string DefaultSignalingUrl = "https://playroom.gs0.workers.dev";
}

/// <summary>
/// Selects the base color scheme applied to the desktop window.
/// </summary>
public enum ThemePreference
{
    System = 0,
    Dark = 1,
    Light = 2,
    Black = 3,
}

/// <summary>
/// Selects which accent color drives the Default theme.
/// </summary>
public enum AccentSource
{
    Default = 0,
    System = 1,
    Custom = 2,
}
