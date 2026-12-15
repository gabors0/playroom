namespace playroom.Models;

/// <summary>
/// All preferences stored locally for this installation of playroom.
/// Add future user preferences here.
/// </summary>
public sealed record AppSettings(
    string UserName = "Guest",
    ThemePreference Theme = ThemePreference.System,
    bool LocalMode = false,
    string SignalingUrl = "");

public enum ThemePreference
{
    System,
    Dark,
    Light,
}
