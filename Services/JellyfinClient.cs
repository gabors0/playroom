using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using playroom.Models;

namespace playroom.Services;

/// <summary>Parsed Jellyfin web link targeting one item, album or playlist.</summary>
internal sealed record JellyfinLink(string BaseUrl, string ItemId, string? ServerId)
{
    private static readonly Regex WebSuffix = new(@"/web(?:/.*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DirectItemPath = new(@"^(.*?)/(?:Items|Audio|Videos)/([A-Za-z0-9_-]{1,64})(?:/.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // returns true if the input looks like a Jellyfin link (even if no server is signed in yet)
    public static bool TryParse(string? input, IReadOnlyList<JellyfinServerProfile>? servers, out JellyfinLink? link)
    {
        link = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var trimmed = input.Trim();
        if (trimmed.Length > 2048 || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        string? itemId = null;
        string? serverId = null;
        var hasJellyfinRoute = false;

        // Jellyfin web URLs put route and query parameters inside the fragment, e.g. #!/details?id=...&serverId=...
        if (!string.IsNullOrEmpty(uri.Fragment))
        {
            var fragment = uri.Fragment.TrimStart('#');
            var qIndex = fragment.IndexOf('?');
            var route = (qIndex >= 0 ? fragment[..qIndex] : fragment).TrimStart('!', '/');
            var query = qIndex >= 0 ? fragment[(qIndex + 1)..] : "";
            if (route.Equals("details", StringComparison.OrdinalIgnoreCase) ||
                route.Equals("item", StringComparison.OrdinalIgnoreCase) ||
                route.EndsWith("/details", StringComparison.OrdinalIgnoreCase) ||
                route.EndsWith("/item", StringComparison.OrdinalIgnoreCase))
            {
                hasJellyfinRoute = true;
                ParseQuery(query, out itemId, out serverId);
            }
        }

        // fallback: query parameters directly on /details or /item path
        if (itemId is null && !string.IsNullOrEmpty(uri.Query))
        {
            var path = uri.AbsolutePath.TrimEnd('/');
            if (path.EndsWith("/details", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("/item", StringComparison.OrdinalIgnoreCase))
            {
                ParseQuery(uri.Query.TrimStart('?'), out itemId, out serverId);
                if (serverId is not null)
                {
                    hasJellyfinRoute = true;
                }
            }
        }

        string baseUrl;
        if (itemId is null)
        {
            // fallback: /Items/{id}, /Audio/{id}/..., /Videos/{id}/... when matching a saved server
            var match = DirectItemPath.Match(uri.AbsolutePath);
            if (!match.Success)
            {
                return false;
            }

            var prefix = match.Groups[1].Value;
            itemId = match.Groups[2].Value;
            baseUrl = BuildBaseUrl(uri, prefix);
        }
        else
        {
            var path = WebSuffix.Replace(uri.AbsolutePath, "");
            if (path.EndsWith("/details", StringComparison.OrdinalIgnoreCase))
            {
                path = path[..^"/details".Length];
            }
            else if (path.EndsWith("/item", StringComparison.OrdinalIgnoreCase))
            {
                path = path[..^"/item".Length];
            }

            baseUrl = BuildBaseUrl(uri, path);
        }

        if (!AudioMetadataReader.IsValidJellyfinId(itemId, 64))
        {
            return false;
        }

        if (serverId is not null && !AudioMetadataReader.IsValidJellyfinId(serverId, 64))
        {
            serverId = null;
        }

        var matchesSaved = MatchProfile(servers, baseUrl, serverId) is not null;
        if (!matchesSaved && !hasJellyfinRoute)
        {
            return false;
        }

        link = new JellyfinLink(baseUrl, itemId, serverId);
        return true;
    }

    public static JellyfinServerProfile? MatchProfile(IReadOnlyList<JellyfinServerProfile>? servers,
        string? baseUrl, string? serverId)
    {
        if (servers is not { Count: > 0 })
        {
            return null;
        }

        if (!string.IsNullOrEmpty(serverId))
        {
            foreach (var server in servers)
            {
                if (string.Equals(server.ServerId, serverId, StringComparison.OrdinalIgnoreCase))
                {
                    return server;
                }
            }
        }

        if (!string.IsNullOrEmpty(baseUrl))
        {
            foreach (var server in servers)
            {
                if (string.Equals(server.BaseUrl, baseUrl, StringComparison.OrdinalIgnoreCase))
                {
                    return server;
                }
            }
        }

        return null;
    }

    private static string BuildBaseUrl(Uri uri, string path)
    {
        var trimmedPath = path.TrimEnd('/');
        var authority = uri.IsDefaultPort ? $"{uri.Scheme}://{uri.IdnHost}" : $"{uri.Scheme}://{uri.IdnHost}:{uri.Port}";
        return trimmedPath.Length == 0 ? authority : authority + trimmedPath;
    }

    private static void ParseQuery(string query, out string? itemId, out string? serverId)
    {
        itemId = null;
        serverId = null;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = Uri.UnescapeDataString(pair[..eq]);
            var value = Uri.UnescapeDataString(pair[(eq + 1)..]);
            if (key.Equals("id", StringComparison.OrdinalIgnoreCase) && itemId is null)
            {
                itemId = value;
            }
            else if (key.Equals("serverId", StringComparison.OrdinalIgnoreCase) && serverId is null)
            {
                serverId = value;
            }
        }
    }
}

/// <summary>Signals that the local Jellyfin profile cannot serve an item and peer relay should be used.</summary>
internal sealed class JellyfinAccessException : IOException
{
    public JellyfinAccessException(string message) : base(message) { }
}

/// <summary>Talks to Jellyfin servers for authentication, item resolution and static byte-range reads.</summary>
internal static class JellyfinClient
{
    private const long MaxArtworkBytes = 4 * 1024 * 1024;
    private static readonly Regex WebSuffix = new(@"/web(?:/.*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HttpClient ApiHttp = CreateClient(TimeSpan.FromSeconds(15), 8 * 1024 * 1024);
    private static readonly HttpClient StreamHttp = CreateClient(TimeSpan.FromSeconds(30), 16 * 1024 * 1024);

    private static HttpClient CreateClient(TimeSpan timeout, long maxBuffer) =>
        new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = timeout,
            MaxResponseContentBufferSize = maxBuffer,
        };

    // validates and normalizes a Jellyfin base URL, allowing http for local/LAN servers
    public static string NormalizeBaseUrl(string? input)
    {
        var trimmed = input?.Trim() ?? "";
        if (trimmed.Length == 0 || trimmed.Length > 512 || trimmed.Any(char.IsControl))
        {
            throw new InvalidDataException("Enter a valid Jellyfin server URL, e.g. https://media.example.com or http://192.168.1.10:8096.");
        }

        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = "https://" + trimmed;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0 ||
            string.IsNullOrEmpty(uri.Host))
        {
            throw new InvalidDataException("Enter a valid Jellyfin server URL (http:// or https://).");
        }

        var path = WebSuffix.Replace(uri.AbsolutePath, "").TrimEnd('/');
        var authority = uri.IsDefaultPort
            ? $"{uri.Scheme}://{uri.IdnHost}"
            : $"{uri.Scheme}://{uri.IdnHost}:{uri.Port}";
        return path.Length == 0 ? authority : authority + path;
    }

    public static bool TryNormalizeBaseUrl(string? input, out string normalized)
    {
        try
        {
            normalized = NormalizeBaseUrl(input);
            return true;
        }
        catch (InvalidDataException)
        {
            normalized = "";
            return false;
        }
    }

    public static string BuildAuthHeader(string deviceId, string? accessToken = null)
    {
        var version = typeof(JellyfinClient).Assembly.GetName().Version?.ToString(3) ?? "0.3.0";
        var device = SanitizeHeaderValue(Environment.MachineName, "Desktop");
        var safeDeviceId = SanitizeHeaderValue(deviceId, "playroom");
        var header = $"MediaBrowser Client=\"playroom\", Device=\"{device}\", DeviceId=\"{safeDeviceId}\", Version=\"{version}\"";
        if (!string.IsNullOrEmpty(accessToken))
        {
            header += $", Token=\"{SanitizeHeaderValue(accessToken, "")}\"";
        }

        return header;
    }

    // signs in with username and password and returns a local profile without storing the password
    public static async Task<JellyfinServerProfile> AuthenticateAsync(
        string serverUrl,
        string username,
        string password,
        string deviceId,
        CancellationToken cancellation)
    {
        var baseUrl = NormalizeBaseUrl(serverUrl);
        var cleanUser = username?.Trim() ?? "";
        if (cleanUser.Length == 0 || cleanUser.Length > 128 || cleanUser.Any(char.IsControl))
        {
            throw new InvalidDataException("Enter your Jellyfin username.");
        }

        if (string.IsNullOrEmpty(password) || password.Length > 256)
        {
            throw new InvalidDataException("Enter your Jellyfin password.");
        }

        string serverId;
        string serverName;
        try
        {
            using var infoRequest = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/System/Info/Public");
            infoRequest.Headers.TryAddWithoutValidation("Authorization", BuildAuthHeader(deviceId));
            using var infoResponse = await ApiHttp.SendAsync(infoRequest, cancellation).ConfigureAwait(false);
            if (!infoResponse.IsSuccessStatusCode)
            {
                throw new InvalidDataException(DescribeHttpStatus(infoResponse.StatusCode, "Could not reach this Jellyfin server."));
            }

            var infoJson = await infoResponse.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
            using var infoDoc = JsonDocument.Parse(infoJson);
            serverId = ReadString(infoDoc.RootElement, "Id");
            serverName = CleanText(ReadString(infoDoc.RootElement, "ServerName"), 80);
            if (!AudioMetadataReader.IsValidJellyfinId(serverId, 64))
            {
                throw new InvalidDataException("That address does not appear to be a Jellyfin server.");
            }
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
            throw new InvalidDataException("Could not connect to this Jellyfin server. Check the URL and network.");
        }

        try
        {
            using var authRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/Users/AuthenticateByName");
            authRequest.Headers.TryAddWithoutValidation("Authorization", BuildAuthHeader(deviceId));
            authRequest.Content = new StringContent(
                JsonSerializer.Serialize(new { Username = cleanUser, Pw = password }),
                Encoding.UTF8,
                "application/json");
            using var authResponse = await ApiHttp.SendAsync(authRequest, cancellation).ConfigureAwait(false);
            if (authResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new InvalidDataException("Invalid Jellyfin username or password.");
            }

            if (!authResponse.IsSuccessStatusCode)
            {
                throw new InvalidDataException(DescribeHttpStatus(authResponse.StatusCode, "Jellyfin sign-in failed."));
            }

            var authJson = await authResponse.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
            using var authDoc = JsonDocument.Parse(authJson);
            var root = authDoc.RootElement;
            var accessToken = ReadString(root, "AccessToken");
            var authServerId = ReadString(root, "ServerId");
            if (AudioMetadataReader.IsValidJellyfinId(authServerId, 64))
            {
                serverId = authServerId;
            }

            var userId = "";
            var resolvedUserName = cleanUser;
            if (root.TryGetProperty("User", out var userEl) && userEl.ValueKind == JsonValueKind.Object)
            {
                userId = ReadString(userEl, "Id");
                var nameFromServer = CleanText(ReadString(userEl, "Name"), 80);
                if (nameFromServer.Length > 0)
                {
                    resolvedUserName = nameFromServer;
                }
            }

            if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Any(char.IsControl) ||
                !AudioMetadataReader.IsValidJellyfinId(userId, 64))
            {
                throw new InvalidDataException("Jellyfin returned an incomplete sign-in response.");
            }

            if (serverName.Length == 0)
            {
                serverName = new Uri(baseUrl).IdnHost;
            }

            return new JellyfinServerProfile(serverId, serverName, baseUrl, userId, resolvedUserName, accessToken);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
            throw new InvalidDataException("Could not sign in to Jellyfin. Check your connection and try again.");
        }
    }

    // resolves one pasted Jellyfin link into one or more MediaOffers (track, movie, episode, album or playlist)
    public static async Task<List<MediaOffer>> ResolveLinkAsync(
        JellyfinServerProfile profile,
        JellyfinLink link,
        string deviceId,
        int maxTracks,
        CancellationToken cancellation)
    {
        if (maxTracks <= 0)
        {
            throw new InvalidDataException($"Room queues can hold up to {HostedRoom.MaxTracks} tracks.");
        }

        var root = await GetJsonAsync(profile, deviceId,
            $"/Users/{Uri.EscapeDataString(profile.UserId)}/Items/{Uri.EscapeDataString(link.ItemId)}?Fields=MediaSources,Path",
            cancellation).ConfigureAwait(false);
        using (root)
        {
            var item = root.RootElement;
            var type = ReadString(item, "Type");
            var isFolder = item.TryGetProperty("IsFolder", out var folderProp) && folderProp.ValueKind == JsonValueKind.True;

            if (type.Equals("Playlist", StringComparison.OrdinalIgnoreCase))
            {
                using var children = await GetJsonAsync(profile, deviceId,
                    $"/Playlists/{Uri.EscapeDataString(link.ItemId)}/Items?UserId={Uri.EscapeDataString(profile.UserId)}&Fields=MediaSources,Path&Limit={maxTracks}",
                    cancellation).ConfigureAwait(false);
                return ParseCollection(children.RootElement, profile, maxTracks);
            }

            if (isFolder || type is "MusicAlbum" or "Season" or "BoxSet" or "MusicArtist" or "Series" or "Folder" or "CollectionFolder")
            {
                using var children = await GetJsonAsync(profile, deviceId,
                    $"/Users/{Uri.EscapeDataString(profile.UserId)}/Items?ParentId={Uri.EscapeDataString(link.ItemId)}&Recursive=true&IncludeItemTypes=Audio,Movie,Episode,MusicVideo,Video&Fields=MediaSources,Path&SortBy=ParentIndexNumber,IndexNumber,SortName&Limit={maxTracks}",
                    cancellation).ConfigureAwait(false);
                return ParseCollection(children.RootElement, profile, maxTracks);
            }

            var offer = TryParseItemOffer(item, profile);
            if (offer is null)
            {
                throw new InvalidDataException("This Jellyfin item does not have a supported playable media file.");
            }

            return [offer];
        }
    }

    // fetches a contiguous byte range directly from Jellyfin static stream using Authorization headers
    public static async Task<byte[]> FetchRangeAsync(
        JellyfinServerProfile profile,
        string deviceId,
        JellyfinRef item,
        string extension,
        long start,
        long end,
        CancellationToken cancellation)
    {
        var expectedLength = checked((int)(end - start + 1));
        var endpoint = BuildStreamUrl(profile.BaseUrl, item, extension);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.TryAddWithoutValidation("Authorization", BuildAuthHeader(deviceId, profile.AccessToken));
        request.Headers.Range = new RangeHeaderValue(start, end);

        HttpResponseMessage response;
        try
        {
            response = await StreamHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new IOException($"Jellyfin stream request failed: {ex.Message}", ex);
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                throw new JellyfinAccessException($"Jellyfin returned {(int)response.StatusCode}.");
            }

            if (response.StatusCode != HttpStatusCode.PartialContent &&
                !(response.StatusCode == HttpStatusCode.OK && start == 0))
            {
                throw new IOException($"Jellyfin returned HTTP {(int)response.StatusCode}.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            var buffer = new byte[expectedLength];
            var read = 0;
            while (read < expectedLength)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read, expectedLength - read), cancellation)
                    .ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }

            if (read != expectedLength)
            {
                throw new IOException("Jellyfin returned fewer bytes than requested.");
            }

            return buffer;
        }
    }

    // fetches primary cover art for a Jellyfin item when the local user has a matching server profile
    public static async Task<(byte[] Bytes, string? MimeType)?> TryFetchArtworkAsync(
        JellyfinServerProfile profile,
        string deviceId,
        string itemId,
        CancellationToken cancellation)
    {
        if (!AudioMetadataReader.IsValidJellyfinId(itemId, 64))
        {
            return null;
        }

        try
        {
            var url = $"{profile.BaseUrl}/Items/{Uri.EscapeDataString(itemId)}/Images/Primary?maxWidth=512&quality=90";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Authorization", BuildAuthHeader(deviceId, profile.AccessToken));
            using var response = await ApiHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            if (response.Content.Headers.ContentLength is > MaxArtworkBytes)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int n;
            while ((n = await stream.ReadAsync(chunk, cancellation).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + n > MaxArtworkBytes)
                {
                    return null;
                }

                ms.Write(chunk, 0, n);
            }

            if (ms.Length == 0)
            {
                return null;
            }

            return (ms.ToArray(), response.Content.Headers.ContentType?.MediaType);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static string BuildStreamUrl(string baseUrl, JellyfinRef item, string extension)
    {
        var mediaKind = MediaSource.VideoExtension(extension) ? "Videos" : "Audio";
        var url = $"{baseUrl}/{mediaKind}/{Uri.EscapeDataString(item.ItemId)}/stream?static=true";
        if (!string.IsNullOrEmpty(item.MediaSourceId))
        {
            url += $"&mediaSourceId={Uri.EscapeDataString(item.MediaSourceId)}";
        }

        return url;
    }

    private static async Task<JsonDocument> GetJsonAsync(
        JellyfinServerProfile profile,
        string deviceId,
        string relativePath,
        CancellationToken cancellation)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, profile.BaseUrl + relativePath);
            request.Headers.TryAddWithoutValidation("Authorization", BuildAuthHeader(deviceId, profile.AccessToken));
            using var response = await ApiHttp.SendAsync(request, cancellation).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new InvalidDataException("Jellyfin rejected your saved session. Sign in again in Settings.");
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new InvalidDataException("That Jellyfin item was not found on your server.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidDataException(DescribeHttpStatus(response.StatusCode, "Could not load this Jellyfin item."));
            }

            var json = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
            return JsonDocument.Parse(json);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
            throw new InvalidDataException("Could not reach your Jellyfin server. Check the server connection and try again.");
        }
    }

    private static List<MediaOffer> ParseCollection(JsonElement root, JellyfinServerProfile profile, int maxTracks)
    {
        var offers = new List<MediaOffer>();
        if (root.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in items.EnumerateArray())
            {
                if (offers.Count >= maxTracks)
                {
                    break;
                }

                if (TryParseItemOffer(child, profile) is { } offer)
                {
                    offers.Add(offer);
                }
            }
        }

        if (offers.Count == 0)
        {
            throw new InvalidDataException("No playable tracks or videos were found in that Jellyfin link.");
        }

        return offers;
    }

    internal static MediaOffer? TryParseItemOffer(JsonElement item, JellyfinServerProfile profile)
    {
        var itemId = ReadString(item, "Id");
        if (!AudioMetadataReader.IsValidJellyfinId(itemId, 64))
        {
            return null;
        }

        if (!item.TryGetProperty("MediaSources", out var sources) || sources.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? mediaSourceId = null;
        long size = 0;
        string? extension = null;
        string? sourcePath = null;
        string? audioTrackLabels = null;
        string? subtitleTrackLabels = null;

        foreach (var source in sources.EnumerateArray())
        {
            var candidateSize = source.TryGetProperty("Size", out var sizeProp) &&
                sizeProp.ValueKind == JsonValueKind.Number && sizeProp.TryGetInt64(out var s) ? s : 0;
            if (candidateSize <= 0 || candidateSize > 1L << 40)
            {
                continue;
            }

            var path = ReadString(source, "Path");
            var container = ReadString(source, "Container");
            var candidateExt = ResolveExtension(path, container);
            if (candidateExt is null)
            {
                continue;
            }

            var candidateId = ReadString(source, "Id");
            mediaSourceId = AudioMetadataReader.IsValidJellyfinId(candidateId, 128) ? candidateId : null;
            size = candidateSize;
            extension = candidateExt;
            sourcePath = path;
            (audioTrackLabels, subtitleTrackLabels) = ExtractEmbeddedTrackLabels(source);
            break;
        }

        if (extension is null || size <= 0)
        {
            return null;
        }

        var title = CleanText(ReadString(item, "Name"), 240);
        if (title.Length == 0)
        {
            title = "Jellyfin item";
        }

        string? artist = null;
        if (item.TryGetProperty("Artists", out var artistsProp) && artistsProp.ValueKind == JsonValueKind.Array)
        {
            var names = artistsProp.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => CleanText(e.GetString(), 120))
                .Where(s => s.Length > 0)
                .ToArray();
            if (names.Length > 0)
            {
                artist = CleanText(string.Join(", ", names), 240);
            }
        }

        if (string.IsNullOrEmpty(artist))
        {
            var fallbackArtist = CleanText(ReadString(item, "AlbumArtist"), 240);
            if (fallbackArtist.Length == 0)
            {
                fallbackArtist = CleanText(ReadString(item, "SeriesName"), 240);
            }

            if (fallbackArtist.Length > 0)
            {
                artist = fallbackArtist;
            }
        }

        var album = CleanText(ReadString(item, "Album"), 240);
        if (album.Length == 0)
        {
            album = CleanText(ReadString(item, "SeasonName"), 240);
        }

        var duration = TimeSpan.Zero;
        if (item.TryGetProperty("RunTimeTicks", out var ticksProp) &&
            ticksProp.ValueKind == JsonValueKind.Number &&
            ticksProp.TryGetInt64(out var ticks) && ticks > 0)
        {
            duration = TimeSpan.FromTicks(ticks);
        }

        var rawFileName = !string.IsNullOrEmpty(sourcePath) ? Path.GetFileName(sourcePath) : $"{title}{extension}";
        var fileName = SanitizeFileName(rawFileName, extension);
        var metadata = new TrackMetadata(title, artist, album.Length > 0 ? album : null, duration, fileName);
        var jellyfinRef = new JellyfinRef(profile.ServerId, itemId, mediaSourceId, audioTrackLabels, subtitleTrackLabels);
        var offer = new MediaOffer(Guid.NewGuid(), size, extension, metadata, Jellyfin: jellyfinRef);
        return AudioMetadataReader.IsValidOffer(offer) ? offer : null;
    }

    internal static IReadOnlyList<string>? SplitTrackLabels(string? packed) =>
        string.IsNullOrEmpty(packed)
            ? null
            : packed.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    // extracts human-readable labels for embedded audio and subtitle streams in container order
    internal static (string? AudioLabels, string? SubtitleLabels) ExtractEmbeddedTrackLabels(JsonElement mediaSource)
    {
        if (!mediaSource.TryGetProperty("MediaStreams", out var streams) || streams.ValueKind != JsonValueKind.Array)
        {
            return (null, null);
        }

        var audio = new List<(int Index, string Label)>();
        var subtitles = new List<(int Index, string Label)>();
        var fallbackOrder = 0;

        foreach (var stream in streams.EnumerateArray())
        {
            if (stream.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            // external sidecar subtitle files are not embedded in the static media stream
            if (stream.TryGetProperty("IsExternal", out var extProp) && extProp.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            var type = ReadString(stream, "Type");
            var isAudio = type.Equals("Audio", StringComparison.OrdinalIgnoreCase);
            var isSubtitle = type.Equals("Subtitle", StringComparison.OrdinalIgnoreCase);
            if (!isAudio && !isSubtitle)
            {
                continue;
            }

            var index = stream.TryGetProperty("Index", out var idxProp) &&
                idxProp.ValueKind == JsonValueKind.Number && idxProp.TryGetInt32(out var parsedIdx)
                ? parsedIdx
                : fallbackOrder;
            fallbackOrder++;

            var label = BuildStreamLabel(stream, isAudio ? $"Audio {audio.Count + 1}" : $"Subtitle {subtitles.Count + 1}");
            if (isAudio)
            {
                audio.Add((index, label));
            }
            else
            {
                subtitles.Add((index, label));
            }
        }

        return (PackTrackLabels(audio, maxCount: 32), PackTrackLabels(subtitles, maxCount: 64));
    }

    private static string BuildStreamLabel(JsonElement stream, string fallback)
    {
        var display = CleanText(ReadString(stream, "DisplayTitle"), 100);
        if (display.Length > 0)
        {
            return display;
        }

        var parts = new List<string>(4);
        var title = CleanText(ReadString(stream, "Title"), 60);
        var lang = CleanText(ReadString(stream, "Language"), 24);
        var codec = CleanText(ReadString(stream, "Codec"), 24).ToUpperInvariant();
        if (title.Length > 0) parts.Add(title);
        if (lang.Length > 0 && !title.Contains(lang, StringComparison.OrdinalIgnoreCase)) parts.Add(lang);
        if (codec.Length > 0) parts.Add(codec);
        if (stream.TryGetProperty("IsForced", out var forcedProp) && forcedProp.ValueKind == JsonValueKind.True)
        {
            parts.Add("Forced");
        }
        else if (stream.TryGetProperty("IsDefault", out var defProp) && defProp.ValueKind == JsonValueKind.True)
        {
            parts.Add("Default");
        }

        return parts.Count > 0 ? CleanText(string.Join(" · ", parts), 100) : fallback;
    }

    private static string? PackTrackLabels(List<(int Index, string Label)> items, int maxCount)
    {
        if (items.Count == 0)
        {
            return null;
        }

        items.Sort(static (a, b) => a.Index.CompareTo(b.Index));
        var sb = new StringBuilder();
        var count = 0;
        foreach (var (_, label) in items)
        {
            if (count >= maxCount)
            {
                break;
            }

            var clean = label.Replace('\n', ' ').Trim();
            if (clean.Length == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                if (sb.Length + 1 + clean.Length > 4096)
                {
                    break;
                }

                sb.Append('\n');
            }
            else if (clean.Length > 4096)
            {
                break;
            }

            sb.Append(clean);
            count++;
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    internal static string? ResolveExtension(string? filePath, string? container)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (ext.Length > 1 && AudioMetadataReader.IsSupportedAudioFile("item" + ext))
            {
                return ext;
            }
        }

        if (!string.IsNullOrWhiteSpace(container))
        {
            foreach (var part in container.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var mapped = part.ToLowerInvariant() switch
                {
                    "matroska" or "mkv" => ".mkv",
                    "mp4" or "m4v" => ".mp4",
                    "m4a" => ".m4a",
                    "mov" => ".mov",
                    "webm" => ".webm",
                    "weba" => ".weba",
                    "mp3" => ".mp3",
                    "flac" => ".flac",
                    "ogg" or "oga" => ".ogg",
                    "opus" => ".opus",
                    "wav" => ".wav",
                    "aac" => ".aac",
                    "alac" => ".alac",
                    "wma" => ".wma",
                    "aiff" or "aif" => ".aiff",
                    "avi" => ".avi",
                    "mka" => ".mka",
                    "mp2" => ".mp2",
                    "wv" => ".wv",
                    "ape" => ".ape",
                    "mpc" => ".mpc",
                    _ => null,
                };
                if (mapped is not null && AudioMetadataReader.IsSupportedAudioFile("item" + mapped))
                {
                    return mapped;
                }
            }
        }

        return null;
    }

    private static string DescribeHttpStatus(HttpStatusCode status, string fallback) => (int)status switch
    {
        >= 300 and < 400 => "Server redirected the request. Use the final http:// or https:// address directly.",
        401 or 403 => "Authentication failed. Check your Jellyfin credentials.",
        404 => "Endpoint not found. Check the Jellyfin server URL and any base path.",
        _ => $"{fallback} (HTTP {(int)status})",
    };

    private static string ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? ""
            : "";

    private static string CleanText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        var collapsed = Regex.Replace(value, @"[\s\p{C}]+", " ").Trim();
        return collapsed.Length <= maxLength ? collapsed : collapsed[..maxLength];
    }

    private static string SanitizeFileName(string? name, string extension)
    {
        var clean = CleanText(name, 240).Replace('/', '_').Replace('\\', '_').Replace('\0', '_');
        if (clean.Length == 0 || clean == extension)
        {
            clean = "jellyfin" + extension;
        }
        else if (!clean.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            var maxBase = Math.Max(1, 240 - extension.Length);
            clean = (clean.Length > maxBase ? clean[..maxBase] : clean) + extension;
        }

        return clean;
    }

    private static string SanitizeHeaderValue(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var sb = new StringBuilder(Math.Min(value.Length, 128));
        foreach (var ch in value)
        {
            if (sb.Length >= 128)
            {
                break;
            }

            if (ch is >= ' ' and <= '~' && ch is not ('"' or '\\' or ','))
            {
                sb.Append(ch);
            }
        }

        return sb.Length > 0 ? sb.ToString() : fallback;
    }
}
