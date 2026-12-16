using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using playroom.Models;

namespace playroom.Services;

/// <summary>One unqueued YouTube search result. Only the chosen public URL is imported.</summary>
public sealed record VideoMatch(string Url, string Title, string Subtitle);

/// <summary>Public link previews and independent searches requested by the local user.</summary>
internal static partial class LinkImport
{
    private static readonly HttpClient PreviewClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(5),
        MaxResponseContentBufferSize = 128 * 1024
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
            "--flat-playlist", "--skip-download", "--playlist-end", "6",
            "--print", "%(.{title,channel,uploader,duration,id,live_status})j", "--", "ytsearch6:" + Clean(query)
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
            var time = item.TryGetProperty("duration", out var duration) && duration.ValueKind == JsonValueKind.Number &&
                duration.TryGetInt32(out var seconds) && seconds > 0 ? $"  ·  {seconds / 60}:{seconds % 60:00}" : "";
            matches.Add(new VideoMatch("https://www.youtube.com/watch?v=" + id, Field("title"), channel + time));
        }
        return matches.ToArray();
    }
}
