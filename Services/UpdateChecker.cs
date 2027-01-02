using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace playroom.Services;

/// <summary>Describes a GitHub release newer than the running build.</summary>
public sealed record UpdateInfo(string TagName, string ReleaseUrl, bool IsPrerelease, IReadOnlyList<UpdateAsset> Assets);

/// <summary>A release file with the size and SHA-256 that GitHub published for it.</summary>
public sealed record UpdateAsset(string Name, string Url, long Size, string Sha256);

/// <summary>Parsed semantic version supporting 2- or 3-part tags and optional prerelease labels.</summary>
internal readonly record struct ReleaseVersion(int Major, int Minor, int Patch, string? Prerelease)
    : IComparable<ReleaseVersion>
{
    public static bool TryParse(string? raw, out ReleaseVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var text = raw.Trim();
        if (text.StartsWith('v') || text.StartsWith('V'))
        {
            text = text[1..];
        }

        var plusIndex = text.IndexOf('+');
        if (plusIndex >= 0)
        {
            text = text[..plusIndex];
        }

        string? prerelease = null;
        var dashIndex = text.IndexOf('-');
        if (dashIndex >= 0)
        {
            prerelease = text[(dashIndex + 1)..];
            text = text[..dashIndex];
            if (string.IsNullOrWhiteSpace(prerelease)) return false;
        }

        var parts = text.Split('.');
        if (parts.Length is < 2 or > 3) return false;
        if (!int.TryParse(parts[0], out var major) || major < 0) return false;
        if (!int.TryParse(parts[1], out var minor) || minor < 0) return false;
        var patch = 0;
        if (parts.Length == 3 && (!int.TryParse(parts[2], out patch) || patch < 0)) return false;

        version = new ReleaseVersion(major, minor, patch, prerelease);
        return true;
    }

    public int CompareTo(ReleaseVersion other)
    {
        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;
        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0) return cmp;
        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0) return cmp;

        // stable release sorts ahead of a prerelease with the same numeric version
        if (Prerelease is null && other.Prerelease is null) return 0;
        if (Prerelease is null) return 1;
        if (other.Prerelease is null) return -1;

        var left = Prerelease.Split('.');
        var right = other.Prerelease.Split('.');
        var count = Math.Min(left.Length, right.Length);
        for (var i = 0; i < count; i++)
        {
            var leftNum = int.TryParse(left[i], out var l);
            var rightNum = int.TryParse(right[i], out var r);
            if (leftNum && rightNum)
            {
                cmp = l.CompareTo(r);
            }
            else if (leftNum != rightNum)
            {
                cmp = leftNum ? -1 : 1;
            }
            else
            {
                cmp = string.CompareOrdinal(left[i], right[i]);
            }

            if (cmp != 0) return cmp;
        }

        return left.Length.CompareTo(right.Length);
    }
}

/// <summary>Checks GitHub Releases (including prereleases) for a version newer than the current build.</summary>
internal static class UpdateChecker
{
    private const string Repository = "type-3-fun-studio/playroom";
    internal const string ReleasesPageUrl = $"https://github.com/{Repository}/releases";
    private const string ReleasesApiUrl = $"https://api.github.com/repos/{Repository}/releases?per_page=10";
    private const long MaxAssetSize = 1024L * 1024 * 1024;

    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 1024 * 1024
    };

    public static async Task<UpdateInfo?> CheckAsync(string currentVersion, CancellationToken token)
    {
        if (!ReleaseVersion.TryParse(currentVersion, out _))
        {
            return null;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesApiUrl);
        request.Headers.TryAddWithoutValidation("User-Agent", "playroom");
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

        using var response = await Client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(token);
        return FindNewerRelease(json, currentVersion);
    }

    // inspects a GitHub releases JSON array and returns the highest non-draft release newer than currentVersion
    internal static UpdateInfo? FindNewerRelease(string json, string currentVersion)
    {
        if (!ReleaseVersion.TryParse(currentVersion, out var current))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        UpdateInfo? best = null;
        ReleaseVersion bestVersion = current;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (item.TryGetProperty("draft", out var draftProp) &&
                draftProp.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            if (!item.TryGetProperty("tag_name", out var tagProp) ||
                tagProp.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var tag = tagProp.GetString()?.Trim();
            if (string.IsNullOrEmpty(tag) || !ReleaseVersion.TryParse(tag, out var candidate))
            {
                continue;
            }

            if (!MatchesChannel(current, candidate) || candidate.CompareTo(bestVersion) <= 0)
            {
                continue;
            }

            var isPrerelease = candidate.Prerelease is not null ||
                (item.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True);
            var url = SanitizeReleaseUrl(Text(item, "html_url"));

            bestVersion = candidate;
            best = new UpdateInfo(tag, url, isPrerelease, ReadAssets(item));
        }

        return best;
    }

    // mainline builds (v0.4, v0.4.1) skip suffixed branch previews (v0.5-jellyfin.1);
    // suffixed builds follow their own channel prefix or a full release
    internal static bool MatchesChannel(ReleaseVersion current, ReleaseVersion candidate)
    {
        if (candidate.Prerelease is null) return true;
        if (current.Prerelease is null) return false;
        return string.Equals(ChannelName(current.Prerelease), ChannelName(candidate.Prerelease),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string ChannelName(string prerelease)
    {
        var dot = prerelease.IndexOf('.');
        return dot >= 0 ? prerelease[..dot] : prerelease;
    }

    // keeps the files that can be verified after downloading
    private static UpdateAsset[] ReadAssets(JsonElement release)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return [];
        return assets.EnumerateArray().Select(ReadAsset).OfType<UpdateAsset>().ToArray();
    }

    private static UpdateAsset? ReadAsset(JsonElement asset)
    {
        const string digestPrefix = "sha256:";
        if (asset.ValueKind != JsonValueKind.Object ||
            Text(asset, "name") is not { Length: > 0 } name ||
            OwnUrl(Text(asset, "browser_download_url"), "download/") is not { } url ||
            Text(asset, "digest") is not { } digest || !digest.StartsWith(digestPrefix, StringComparison.Ordinal) ||
            digest[digestPrefix.Length..] is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit) ||
            !asset.TryGetProperty("size", out var sizeProp) || sizeProp.ValueKind != JsonValueKind.Number ||
            !sizeProp.TryGetInt64(out var size) || size is <= 0 or > MaxAssetSize)
        {
            return null;
        }

        return new UpdateAsset(name, url, size, hash);
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static string SanitizeReleaseUrl(string? url) => OwnUrl(url) ?? ReleasesPageUrl;

    // accepts only links below this repository's releases
    private static string? OwnUrl(string? url, string folder = "") =>
        !string.IsNullOrWhiteSpace(url) &&
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith($"/{Repository}/releases/{folder}", StringComparison.OrdinalIgnoreCase)
            ? uri.AbsoluteUri
            : null;
}
