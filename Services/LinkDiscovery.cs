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

/// <summary>One unqueued YouTube search result. Only the chosen public URL is imported.</summary>
public sealed record VideoMatch(
    string Url,
    string Title,
    string Subtitle,
    string Channel = "",
    string DurationText = "",
    string ViewsText = "",
    string ThumbnailUrl = "");

/// <summary>Public link previews and independent searches requested by the local user.</summary>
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

    public static async Task<string> SpotifyTitleAsync(string url, CancellationToken token)
    {
        // Only the person explicitly sharing a link requests its preview.
        if (url.StartsWith("https://open.spotify.com/", StringComparison.Ordinal) &&
            !url.Contains("/socialsession/") && !url.Contains("/jam/"))
        {
            try
            {
                var response = await PreviewClient.GetStringAsync(
                    "https://open.spotify.com/oembed?url=" + Uri.EscapeDataString(url), token);
                using var preview = JsonDocument.Parse(response);
                if (preview.RootElement.TryGetProperty("title", out var title) &&
                    title.ValueKind == JsonValueKind.String && Clean(title.GetString()) is { Length: > 0 } text)
                    return text;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
            }
        }
        return SpotifyShare.FallbackTitle(url);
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

    private static string Clean(string? field)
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
        var matches = new List<VideoMatch>();
        foreach (var line in (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line);
            var item = doc.RootElement;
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
        return matches.ToArray();
    }
}
