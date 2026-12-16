namespace playroom.Models;

/// <summary>
/// All preferences stored locally for this installation of playroom.
/// Add future user preferences here.
/// </summary>
public sealed record AppSettings(
    string UserName = "Guest",
    ThemePreference Theme = ThemePreference.System,
    bool LocalMode = false,
    string SignalingUrl = "",
    string Preset = "Rem",
    bool ShowCharacter = true,
    int VideoQuality = 1080);

public enum ThemePreference
{
    System,
    Dark,
    Light,
}
