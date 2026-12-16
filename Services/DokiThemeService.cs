using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform;
using playroom.Models;

namespace playroom.Services;

/// <summary>
/// Loads the embedded Doki Theme catalog, validates local background images,
/// and manages opt-in on-demand artwork downloads in the local cache.
/// </summary>
internal static class DokiThemeService
{
    private const long MaxImageBytes = 8 * 1024 * 1024;
    private const long MaxLocalImageBytes = 20 * 1024 * 1024;
    private const string RawBaseUrl = "https://raw.githubusercontent.com/doki-theme/doki-theme-assets/master/";
    private static readonly Uri CatalogUri = new("avares://playroom/Assets/doki-themes.json");

    private static readonly JsonSerializerOptions CatalogJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = MaxImageBytes
    };

    private static readonly Lazy<IReadOnlyList<DokiTheme>> Catalog = new(ReadCatalog);

    public static readonly string[] SupportedImageExtensions = [".png", ".jpg", ".jpeg", ".webp"];

    // standard 8-byte PNG file signature
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static IReadOnlyList<DokiTheme> LoadCatalog() => Catalog.Value;

    public static string? ArtworkCacheDirectory =>
        AppPaths.Data is { } data ? Path.Combine(data, "themes", "doki") : null;

    public static string? GetCachedArtworkPath(DokiTheme theme, string? cacheDir = null)
    {
        if (theme is null || !Guid.TryParse(theme.Id, out var guid))
        {
            return null;
        }

        var dir = cacheDir ?? ArtworkCacheDirectory;
        return string.IsNullOrWhiteSpace(dir) ? null : Path.Combine(dir, $"{guid:D}-bg.png");
    }

    public static bool IsArtworkCached(DokiTheme theme, string? cacheDir = null)
    {
        var path = GetCachedArtworkPath(theme, cacheDir);
        if (path is null)
        {
            return false;
        }

        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool IsValidLocalImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            return false;
        }

        var extension = Path.GetExtension(path);
        if (!SupportedImageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length is > 0 and <= MaxLocalImageBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public static bool IsPngBytes(ReadOnlySpan<byte> data) =>
        data.Length >= PngSignature.Length && data[..PngSignature.Length].SequenceEqual(PngSignature);

    public static async Task<string> DownloadArtworkAsync(DokiTheme theme, CancellationToken cancellation, string? cacheDir = null)
    {
        ArgumentNullException.ThrowIfNull(theme);

        var target = GetCachedArtworkPath(theme, cacheDir)
            ?? throw new IOException("No cache directory is available for Doki artwork.");

        var assetPath = theme.PreferredAssetPath;
        if (!IsSafeAssetPath(assetPath))
        {
            throw new InvalidDataException("Theme artwork path is invalid.");
        }

        var escapedPath = string.Join('/', assetPath.Split('/').Select(Uri.EscapeDataString));
        using var response = await Http.GetAsync(RawBaseUrl + escapedPath, HttpCompletionOption.ResponseContentRead, cancellation)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false);
        if (bytes.Length == 0 || bytes.Length > MaxImageBytes || !IsPngBytes(bytes))
        {
            throw new InvalidDataException("Downloaded artwork is not a valid PNG image.");
        }

        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".doki-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellation).ConfigureAwait(false);
            File.Move(temp, target, overwrite: true);
            return target;
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // ignore cleanup failure for temporary download file
            }
        }
    }

    public static void DeleteArtwork(DokiTheme theme, string? cacheDir = null)
    {
        var path = GetCachedArtworkPath(theme, cacheDir);
        if (path is null)
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            // also remove any earlier cached artwork files for this theme
            foreach (var suffix in new[] { "-sticker.png", ".png" })
            {
                var legacy = path.Replace("-bg.png", suffix, StringComparison.Ordinal);
                if (legacy != path && File.Exists(legacy))
                {
                    File.Delete(legacy);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // ignore delete failure if the file is locked or already removed
        }
    }

    private static IReadOnlyList<DokiTheme> ReadCatalog()
    {
        try
        {
            using var stream = AssetLoader.Open(CatalogUri);
            var themes = JsonSerializer.Deserialize<List<DokiTheme>>(stream, CatalogJsonOptions);
            return themes is { Count: > 0 } ? themes : [];
        }
        catch (Exception ex) when (ex is IOException or FileNotFoundException or InvalidOperationException or JsonException)
        {
            // return empty safely in designer or when embedded resources are unavailable
            return [];
        }
    }

    private static bool IsSafeAssetPath(string? assetPath)
    {
        if (string.IsNullOrWhiteSpace(assetPath) || assetPath.Contains('\\') || assetPath.Any(char.IsControl))
        {
            return false;
        }

        if (!assetPath.StartsWith("backgrounds/", StringComparison.Ordinal) &&
            !assetPath.StartsWith("stickers/", StringComparison.Ordinal))
        {
            return false;
        }

        if (!assetPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = assetPath.Split('/');
        return segments.All(segment => segment.Length > 0 && segment != "." && segment != "..");
    }
}
