using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using playroom.Models;

namespace playroom.Services;

/// <summary>One unqueued YouTube or YouTube Music search result. Only the chosen public URL is imported.</summary>
public sealed record VideoMatch(
    string Url,
    string Title,
    string Subtitle,
    string Channel = "",
    string DurationText = "",
    string ViewsText = "",
    string ThumbnailUrl = "",
    string Album = "",
    bool IsSong = false);

/// <summary>Spotify song links, used only to look up a song name for a YouTube search.</summary>
internal static class SpotifyTrack
{
    public static bool IsSpotifyLink(string? input)
    {
        var text = input?.Trim() ?? "";
        return Regex.IsMatch(text, @"^spotify:[a-z]+:\S+$", RegexOptions.IgnoreCase) ||
            Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" &&
            uri.IdnHost is "open.spotify.com" or "spotify.link" or "spotify.app.link" or "spoti.fi";
    }

    // returns the song id, or explains why this kind of link cannot be used
    public static string ParseId(string input)
    {
        var text = input.Trim();
        var path = text.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase)
            ? text[8..].Replace(':', '/')
            : Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.IdnHost == "open.spotify.com"
                ? uri.AbsolutePath.Trim('/')
                : throw new InvalidDataException("Open this short Spotify link in a browser, then copy the full song link.");
        var id = Regex.Match(path, @"^(?:intl-[a-zA-Z-]{2,12}/)?(?:embed/)?track/([A-Za-z0-9]{22})$").Groups[1].Value;
        return id.Length > 0 ? id : throw new InvalidDataException(
            "Only links to single Spotify songs work. Albums, playlists and Jams are not supported.");
    }

    // reads "artist title" from the public embed page
    public static string? ParseQuery(string html)
    {
        var data = Regex.Match(html, @"<script id=""__NEXT_DATA__""[^>]*>(.*?)</script>", RegexOptions.Singleline);
        if (!data.Success) return null;
        try
        {
            using var doc = JsonDocument.Parse(data.Groups[1].Value);
            var song = doc.RootElement;
            foreach (var key in new[] { "props", "pageProps", "state", "data", "entity" })
                if (song.ValueKind != JsonValueKind.Object || !song.TryGetProperty(key, out song)) return null;
            if (Text(song, "name") is not { Length: > 0 } name || !song.TryGetProperty("artists", out var artists) ||
                artists.ValueKind != JsonValueKind.Array) return null;
            var names = artists.EnumerateArray().Select(a => Text(a, "name")).Where(a => a.Length > 0).ToArray();
            return names.Length == 0 ? null : LinkImport.Clean($"{string.Join(" ", names)} {name}");
        }
        catch (JsonException) { return null; }
    }

    private static string Text(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";
}

/// <summary>Song lookups and YouTube searches requested by the local user.</summary>
internal static partial class LinkImport
{
    private static readonly HttpClient PreviewClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(5),
        MaxResponseContentBufferSize = 128 * 1024
    };

    private static readonly HttpClient ThumbnailClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(5),
        MaxResponseContentBufferSize = 512 * 1024
    };

    public static async Task<string> SpotifyQueryAsync(string link, CancellationToken token)
    {
        var id = SpotifyTrack.ParseId(link);
        try
        {
            var page = await PreviewClient.GetStringAsync("https://open.spotify.com/embed/track/" + id, token);
            if (SpotifyTrack.ParseQuery(page) is { } query) return query;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
        }
        throw new InvalidDataException("Could not look up this Spotify song. Search for its title and artist instead.");
    }

    public static async Task<byte[]?> LoadThumbnailBytesAsync(string url, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || !uri.IsDefaultPort ||
            !uri.IdnHost.Equals("i.ytimg.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            return await ThumbnailClient.GetByteArrayAsync(uri, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static string FormatDuration(int seconds)
    {
        if (seconds <= 0) return "";
        if (seconds >= 3600)
            return $"{seconds / 3600}:{seconds % 3600 / 60:00}:{seconds % 60:00}";
        return $"{seconds / 60}:{seconds % 60:00}";
    }

    internal static string FormatViews(long views)
    {
        if (views <= 0) return "";
        if (views >= 1_000_000_000)
            return string.Create(CultureInfo.InvariantCulture, $"{views / 1_000_000_000d:0.#}B views");
        if (views >= 1_000_000)
            return string.Create(CultureInfo.InvariantCulture, $"{views / 1_000_000d:0.#}M views");
        if (views >= 1_000)
            return string.Create(CultureInfo.InvariantCulture, $"{views / 1_000d:0.#}K views");
        return string.Create(CultureInfo.InvariantCulture, $"{views} views");
    }

    internal static string BuildMatchSubtitle(string channel, string viewsText, string durationText) =>
        string.Join("  ·  ", new[] { channel, viewsText, durationText }.Where(s => !string.IsNullOrWhiteSpace(s)));

    internal static string Clean(string? field)
    {
        var text = Regex.Replace(field ?? "", @"[\s\p{C}]+", " ").Trim();
        return text.Length <= 180 ? text : text[..179] + "…";
    }

    public static async Task<VideoMatch[]> SearchAsync(string query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var tool = Find("yt-dlp") ?? throw new InvalidDataException("Set up links before searching.");
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in new[]
        {
            "--ignore-config", "--no-plugin-dirs", "--no-remote-components", "--no-cache-dir",
            "--encoding", "utf-8", "--socket-timeout", "12", "--extractor-retries", "1",
            "--flat-playlist", "--skip-download", "--playlist-end", "10",
            "--print", "%(.{title,channel,uploader,duration,view_count,id,live_status})j", "--", "ytsearch10:" + Clean(query)
        }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Cannot start yt-dlp.");
        process.StandardInput.Close();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        using var registration = deadline.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await errors;
        deadline.Token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0) throw new InvalidDataException("YouTube search failed. Try again or paste a direct link.");
        return ParseSearchOutput(await output);
    }

    internal static VideoMatch[] ParseSearchOutput(string output)
    {
        var matches = new List<VideoMatch>();
        foreach (var rawLine in output.Split('\n'))
        {
            // strip \r/whitespace and skip blank or non-JSON diagnostic lines from yt-dlp
            var line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line[0] != '{') continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }
            using (doc)
            {
                var item = doc.RootElement;
                if (item.ValueKind != JsonValueKind.Object) continue;
                string Field(string key) => item.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String
                    ? Clean(prop.GetString()) : "";
                var id = Field("id");
                if (!Regex.IsMatch(id, @"^[A-Za-z0-9_-]{11}$") || Field("live_status") is "is_live" or "is_upcoming") continue;
                var channel = Field("channel") is { Length: > 0 } name ? name : Field("uploader");
                var durationText = item.TryGetProperty("duration", out var duration) && duration.ValueKind == JsonValueKind.Number &&
                    duration.TryGetDouble(out var seconds) && seconds > 0 ? FormatDuration((int)Math.Round(seconds)) : "";
                var viewsText = item.TryGetProperty("view_count", out var views) && views.ValueKind == JsonValueKind.Number &&
                    views.TryGetInt64(out var count) && count > 0 ? FormatViews(count) : "";
                var subtitle = BuildMatchSubtitle(channel, viewsText, durationText);
                var thumbnailUrl = $"https://i.ytimg.com/vi/{id}/mqdefault.jpg";
                matches.Add(new VideoMatch("https://www.youtube.com/watch?v=" + id, Field("title"), subtitle,
                    channel, durationText, viewsText, thumbnailUrl));
            }
        }
        return matches.ToArray();
    }
}
