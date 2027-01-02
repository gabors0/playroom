using System;
using System.Linq;
using playroom.Services;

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
    bool SystemTitleBar = false,
    string SubtitleFont = AppSettings.DefaultSubtitleFont,
    string SubtitleBackgroundColor = AppSettings.DefaultSubtitleBackgroundColor,
    int SubtitleBackgroundOpacity = AppSettings.DefaultSubtitleBackgroundOpacity)
{
    public const string DefaultSignalingUrl = "https://playroom.gs0.workers.dev";
    // the logo's blue, used until another accent is picked
    public const string DefaultPreset = "Blue";
    public const string DefaultAccent = "#03B6FE";
    public const int DefaultSubtitleScale = 100;
    public const int MinSubtitleScale = 50;
    public const int MaxSubtitleScale = 200;
    public const string DefaultSubtitleFont = "";
    public const int MaxSubtitleFontLength = 100;
    public const string DefaultSubtitleBackgroundColor = "#000000";
    public const int DefaultSubtitleBackgroundOpacity = 0;
    public const int MinSubtitleBackgroundOpacity = 0;
    public const int MaxSubtitleBackgroundOpacity = 100;
    public const int DefaultEnabledSubtitleBackgroundOpacity = 75;

    // returns the normalized local subtitle styling snapshot
    public SubtitleStyle ToSubtitleStyle() =>
        new SubtitleStyle(SubtitleScale, SubtitleFont, SubtitleBackgroundColor, SubtitleBackgroundOpacity).Normalize();
}

/// <summary>
/// Local styling applied to plain-text subtitles (SRT, WebVTT) rendered by LibVLC.
/// </summary>
public sealed record SubtitleStyle(
    int Scale = AppSettings.DefaultSubtitleScale,
    string Font = AppSettings.DefaultSubtitleFont,
    string BackgroundColor = AppSettings.DefaultSubtitleBackgroundColor,
    int BackgroundOpacity = AppSettings.DefaultSubtitleBackgroundOpacity)
{
    public static SubtitleStyle Default { get; } = new();

    // LibVLC freetype-background-opacity uses 0..255 alpha
    public int BackgroundOpacityByte =>
        (int)Math.Round(Math.Clamp(BackgroundOpacity, AppSettings.MinSubtitleBackgroundOpacity, AppSettings.MaxSubtitleBackgroundOpacity) * 255.0 / 100.0);

    // LibVLC freetype-background-color uses 24-bit RGB integer
    public int BackgroundColorRgb =>
        ThemeAccentResolver.TryParseHexColor(BackgroundColor, out var color)
            ? (color.R << 16) | (color.G << 8) | color.B
            : 0;

    // normalizes all fields into valid ranges
    public SubtitleStyle Normalize() => new(
        Scale: Math.Clamp(Scale, AppSettings.MinSubtitleScale, AppSettings.MaxSubtitleScale),
        Font: NormalizeFont(Font),
        BackgroundColor: ThemeAccentResolver.NormalizeHex(BackgroundColor, AppSettings.DefaultSubtitleBackgroundColor),
        BackgroundOpacity: Math.Clamp(BackgroundOpacity, AppSettings.MinSubtitleBackgroundOpacity, AppSettings.MaxSubtitleBackgroundOpacity));

    // true when both styles emit identical LibVLC startup flags
    public bool MatchesLibVlcOptions(SubtitleStyle other)
    {
        var a = Normalize();
        var b = other.Normalize();
        if (a.Scale != b.Scale ||
            !string.Equals(a.Font, b.Font, StringComparison.Ordinal) ||
            a.BackgroundOpacityByte != b.BackgroundOpacityByte)
        {
            return false;
        }

        return a.BackgroundOpacityByte == 0 || a.BackgroundColorRgb == b.BackgroundColorRgb;
    }

    // strips whitespace and rejects control characters or overly long font names
    public static string NormalizeFont(string? font)
    {
        var trimmed = font?.Trim() ?? "";
        return trimmed.Length is > 0 and <= AppSettings.MaxSubtitleFontLength && !trimmed.Any(char.IsControl)
            ? trimmed
            : AppSettings.DefaultSubtitleFont;
    }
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
