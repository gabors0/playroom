using System.Text.Json.Serialization;
using Avalonia.Media;

namespace playroom.Models;

/// <summary>
/// A Doki Theme color palette and optional artwork metadata from the embedded catalog.
/// </summary>
public sealed record DokiTheme(
    string Id,
    string Name,
    string DisplayName,
    string Group,
    bool Dark,
    string Accent,
    string BaseBackground,
    string HeaderColor,
    string SecondaryBackground,
    string BorderColor,
    string ForegroundColor,
    string InfoForeground,
    string StickerPath,
    string WallpaperPath)
{
    [JsonIgnore]
    public string Label => string.IsNullOrWhiteSpace(Group) ? Name : $"{Name} · {Group}";

    [JsonIgnore]
    public IBrush AccentBrush => _accentBrush ??= new SolidColorBrush(Color.Parse(Accent));
    private IBrush? _accentBrush;

    [JsonIgnore]
    public string PreferredAssetPath => !string.IsNullOrWhiteSpace(WallpaperPath) ? WallpaperPath : StickerPath;
}
