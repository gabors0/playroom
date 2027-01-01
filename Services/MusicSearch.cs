using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace playroom.Services;

/// <summary>Finds album versions of songs on YouTube Music, which often sound better than old video uploads.</summary>
internal static class MusicSearch
{
    internal const string Unavailable = "Song search is unavailable. Try again or choose Videos.";
    private const int MaxResults = 10;

    // selects the Songs filter of the public YouTube Music search
    private const string SongsFilter = "EgWKAQIIAWoKEAkQBRAKEAMQBA==";

    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

    public static async Task<VideoMatch[]> SearchAsync(string query, CancellationToken token)
    {
        var body = JsonSerializer.Serialize(new
        {
            context = new { client = new { clientName = "WEB_REMIX", clientVersion = "1.20261201.01.00", hl = "en" } },
            query = LinkImport.Clean(query),
            @params = SongsFilter
        });
        using var request = new HttpRequestMessage(HttpMethod.Post,
            "https://music.youtube.com/youtubei/v1/search?prettyPrint=false")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Origin", "https://music.youtube.com");
        try
        {
            using var response = await Client.SendAsync(request, token);
            response.EnsureSuccessStatusCode();
            return Parse(await response.Content.ReadAsStringAsync(token));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            token.ThrowIfCancellationRequested();
            throw new InvalidDataException(Unavailable, ex);
        }
    }

    // reads song rows and skips anything without a playable id, so unrelated layout changes are harmless
    internal static VideoMatch[] Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var songs = new List<VideoMatch>();
        foreach (var row in Rows(doc.RootElement))
        {
            if (ReadSong(row) is { } song && songs.All(s => s.Url != song.Url)) songs.Add(song);
            if (songs.Count == MaxResults) break;
        }
        return songs.ToArray();
    }

    private static IEnumerable<JsonElement> Rows(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name == "musicResponsiveListItemRenderer") yield return property.Value;
                else foreach (var row in Rows(property.Value)) yield return row;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                foreach (var row in Rows(item)) yield return row;
        }
    }

    private static VideoMatch? ReadSong(JsonElement row)
    {
        if (Get(row, "playlistItemData", "videoId") is not { ValueKind: JsonValueKind.String } value ||
            value.GetString() is not { } id || !Regex.IsMatch(id, @"^[A-Za-z0-9_-]{11}$") ||
            Get(row, "flexColumns") is not { ValueKind: JsonValueKind.Array } columns) return null;

        var texts = columns.EnumerateArray().Select(ColumnText).ToArray();
        if (texts.Length == 0 || LinkImport.Clean(texts[0]) is not { Length: > 0 } title) return null;

        // the second column is "artist • album • 5:04", where the album can be missing
        var details = (texts.Length > 1 ? texts[1] : "").Split(" • ", StringSplitOptions.RemoveEmptyEntries)
            .Select(LinkImport.Clean).Where(part => part.Length > 0).ToList();
        var duration = "";
        if (details.Count > 0 && Regex.IsMatch(details[^1], @"^\d+(:\d{2}){1,2}$"))
        {
            duration = details[^1];
            details.RemoveAt(details.Count - 1);
        }
        var artist = details.Count > 0 ? details[0] : "";
        var album = details.Count > 1 ? details[1] : "";
        var plays = texts.Length > 2 ? LinkImport.Clean(texts[2]) : "";
        return new VideoMatch("https://www.youtube.com/watch?v=" + id, title,
            LinkImport.BuildMatchSubtitle(artist, plays, duration), artist, duration, plays,
            $"https://i.ytimg.com/vi/{id}/mqdefault.jpg", album, IsSong: true);
    }

    private static string ColumnText(JsonElement column) =>
        Get(column, "musicResponsiveListItemFlexColumnRenderer", "text", "runs") is { ValueKind: JsonValueKind.Array } runs
            ? string.Concat(runs.EnumerateArray().Select(run =>
                Get(run, "text") is { ValueKind: JsonValueKind.String } text ? text.GetString() : ""))
            : "";

    private static JsonElement? Get(JsonElement element, params string[] path)
    {
        foreach (var key in path)
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(key, out element)) return null;
        return element;
    }
}
