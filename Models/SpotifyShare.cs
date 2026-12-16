using System;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace playroom.Models;

/// <summary>A Spotify link for explicit opening by individual listeners, separate from media offers.</summary>
public sealed record SpotifyShare(Guid Id, string Url, string Title, string AddedBy)
{
    internal const int Maximum = 50;
    [JsonIgnore] public string Subtitle => $"Spotify {Kind(Url)}  ·  {AddedBy}";
    private static string Kind(string url) => new Uri(url).Segments[1].TrimEnd('/') switch
    {
        "track" => "track",
        "album" => "album",
        "playlist" => "playlist",
        "artist" => "artist",
        "show" => "show",
        "episode" => "episode",
        "audiobook" => "audiobook",
        "chapter" => "chapter",
        "jam" or "socialsession" => "Jam",
        "user" => "profile",
        _ => "link"
    };

    internal static string FallbackTitle(string url) => $"Spotify {Kind(url)} · {url[^6..]}";

    internal static string? Parse(string? input)
    {
        if (input is not { Length: > 0 and <= 2048 }) return null;
        var raw = input.Trim();
        if (raw.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase))
            raw = "https://open.spotify.com/" + raw[8..].Replace(':', '/');
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length != 0 || !uri.IsDefaultPort) return null;
        var path = uri.AbsolutePath.Trim('/');
        if (uri.IdnHost is "spotify.link" or "spotify.app.link" or "spoti.fi" &&
            Regex.IsMatch(path, @"^[A-Za-z0-9_-]{3,160}$"))
            return $"https://{uri.IdnHost}/{path}";
        if (uri.IdnHost != "open.spotify.com") return null;
        path = Regex.Replace(path, @"^(?:intl-[a-zA-Z-]{2,12}/)?(?:embed/)?", "");
        path = Regex.Replace(path, @"^user/[\w.-]+/playlist/", "playlist/");
        if (!Regex.IsMatch(path, @"^(?:(?:track|album|playlist|artist|show|episode|audiobook|chapter|concert)/[A-Za-z0-9]{22}|(?:jam|socialsession|user|blend)/[A-Za-z0-9_.-]{2,180})$")) return null;
        return $"https://open.spotify.com/{path}";
    }

    internal bool IsValid() => Id != Guid.Empty && Url != null && Url == Parse(Url) &&
        Title is { Length: > 0 and <= 180 } && !Title.Any(char.IsControl) &&
        AddedBy is { Length: > 0 and <= 48 } && !AddedBy.Any(char.IsControl);
}
