using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace playroom.Services;

/// <summary>Describes a GitHub release newer than the running build.</summary>
public sealed record UpdateInfo(string TagName, string ReleaseUrl, bool IsPrerelease);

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
    internal const string ReleasesPageUrl = "https://github.com/gabors0/playroom/releases";
    private const string ReleasesApiUrl = "https://api.github.com/repos/gabors0/playroom/releases?per_page=10";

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
            var url = SanitizeReleaseUrl(
                item.TryGetProperty("html_url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String
                    ? urlProp.GetString()
                    : null);

            bestVersion = candidate;
            best = new UpdateInfo(tag, url, isPrerelease);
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

    internal static string SanitizeReleaseUrl(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url) &&
            Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
            uri.AbsolutePath.StartsWith("/gabors0/playroom/releases/", StringComparison.OrdinalIgnoreCase))
        {
            return uri.AbsoluteUri;
        }

        return ReleasesPageUrl;
    }
}
