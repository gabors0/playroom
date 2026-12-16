using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;

namespace playroom.Services;

/// <summary>Disk usage breakdown across active room chunks, stale chunk files and downloads.</summary>
internal sealed record CacheUsage(long ActiveChunkBytes, long DownloadsBytes, long StaleCacheBytes, int DownloadItemCount)
{
    public long TotalBytes => ActiveChunkBytes + DownloadsBytes + StaleCacheBytes;
}

/// <summary>Summary of files and directories removed during cache cleanup.</summary>
internal sealed record ClearResult(long BytesFreed, int ItemsRemoved, int SkippedLocked);

/// <summary>Inspects, opens and cleans playroom's local cache and downloads folders.</summary>
internal static class CacheStorage
{
    private const string DownloadPrefix = "playroom-link-";

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    public static CacheUsage GetUsage(
        string? cacheDir = null,
        string? downloadsDir = null,
        long activeChunkBytes = 0,
        string? activeChunkPath = null)
    {
        var active = Math.Max(0L, activeChunkBytes);
        var resolvedCache = cacheDir ?? TryGetDefaultPath(() => AppPaths.Cache);
        var resolvedDownloads = downloadsDir ?? TryGetDefaultPath(() => AppPaths.Downloads);
        var normalizedActiveChunk = NormalizePath(activeChunkPath);

        long staleCacheBytes = 0;
        if (!string.IsNullOrEmpty(resolvedCache) && Directory.Exists(resolvedCache))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(resolvedCache, "*.chunks"))
                {
                    if (normalizedActiveChunk != null &&
                        string.Equals(NormalizePath(file), normalizedActiveChunk, PathComparison))
                    {
                        continue;
                    }
                    staleCacheBytes += TryGetFileLength(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        long downloadsBytes = 0;
        var downloadItemCount = 0;
        if (!string.IsNullOrEmpty(resolvedDownloads) && Directory.Exists(resolvedDownloads))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(resolvedDownloads))
                {
                    downloadItemCount++;
                    downloadsBytes += MeasureDirectoryBytes(dir);
                }
                foreach (var file in Directory.EnumerateFiles(resolvedDownloads))
                {
                    downloadItemCount++;
                    downloadsBytes += TryGetFileLength(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        return new CacheUsage(active, downloadsBytes, staleCacheBytes, downloadItemCount);
    }

    public static ClearResult ClearUnused(
        string? cacheDir = null,
        string? downloadsDir = null,
        IReadOnlySet<string>? protectedPaths = null,
        string? legacyTempDir = null)
    {
        var resolvedCache = cacheDir ?? TryGetDefaultPath(() => AppPaths.Cache);
        var resolvedDownloads = downloadsDir ?? TryGetDefaultPath(() => AppPaths.Downloads);
        var resolvedLegacy = legacyTempDir ?? TryGetDefaultPath(Path.GetTempPath);

        var normalizedProtected = new HashSet<string>(PathComparer);
        if (protectedPaths != null)
        {
            foreach (var raw in protectedPaths)
            {
                if (NormalizePath(raw) is { } normalized) normalizedProtected.Add(normalized);
            }
        }

        long bytesFreed = 0;
        var itemsRemoved = 0;
        var skippedLocked = 0;

        // remove orphaned .chunks files outside the protected set
        if (!string.IsNullOrEmpty(resolvedCache) && Directory.Exists(resolvedCache))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(resolvedCache, "*.chunks"))
                {
                    if (IsProtected(file, normalizedProtected)) continue;
                    var size = TryGetFileLength(file);
                    try
                    {
                        File.Delete(file);
                        bytesFreed += size;
                        itemsRemoved++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        skippedLocked++;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        // remove unused playroom-link-* folders and stray files in the dedicated downloads folder
        if (!string.IsNullOrEmpty(resolvedDownloads) && Directory.Exists(resolvedDownloads))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(resolvedDownloads))
                {
                    var name = Path.GetFileName(dir);
                    if (!name.StartsWith(DownloadPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    if (IsProtected(dir, normalizedProtected)) continue;
                    var size = MeasureDirectoryBytes(dir);
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                        bytesFreed += size;
                        itemsRemoved++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        skippedLocked++;
                    }
                }

                foreach (var file in Directory.EnumerateFiles(resolvedDownloads))
                {
                    if (IsProtected(file, normalizedProtected)) continue;
                    var size = TryGetFileLength(file);
                    try
                    {
                        File.Delete(file);
                        bytesFreed += size;
                        itemsRemoved++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        skippedLocked++;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        // also clean up stale playroom-link-* folders left in OS temp by earlier versions
        var normalizedDownloads = NormalizePath(resolvedDownloads);
        var normalizedLegacy = NormalizePath(resolvedLegacy);
        if (!string.IsNullOrEmpty(resolvedLegacy) && Directory.Exists(resolvedLegacy) &&
            !string.Equals(normalizedLegacy, normalizedDownloads, PathComparison))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(resolvedLegacy, DownloadPrefix + "*"))
                {
                    if (IsProtected(dir, normalizedProtected)) continue;
                    var size = MeasureDirectoryBytes(dir);
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                        bytesFreed += size;
                        itemsRemoved++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        skippedLocked++;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        return new ClearResult(bytesFreed, itemsRemoved, skippedLocked);
    }

    public static bool TryOpenFolder(string folderPath, out string? error)
    {
        error = null;
        try
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                error = "No folder path is available.";
                return false;
            }

            var fullPath = Path.GetFullPath(folderPath);
            Directory.CreateDirectory(fullPath);

            var program = OperatingSystem.IsWindows() ? "explorer.exe"
                : OperatingSystem.IsMacOS() ? "open"
                : "xdg-open";

            var start = new ProcessStartInfo(program)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            start.ArgumentList.Add(fullPath);

            using var process = Process.Start(start);
            if (process is null)
            {
                error = "Could not open the folder in your file manager.";
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or
            InvalidOperationException or ArgumentException or NotSupportedException)
        {
            error = "Could not open the folder in your file manager.";
            return false;
        }
    }

    private static string? TryGetDefaultPath(Func<string> resolver)
    {
        try { return resolver(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { return null; }
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    // matches exact protected paths, ancestor folders of protected files and children of protected roots
    private static bool IsProtected(string candidatePath, HashSet<string> normalizedProtected)
    {
        if (normalizedProtected.Count == 0) return false;
        var candidate = NormalizePath(candidatePath);
        if (candidate is null) return false;
        if (normalizedProtected.Contains(candidate)) return true;

        var candidatePrefix = candidate + Path.DirectorySeparatorChar;
        foreach (var protectedPath in normalizedProtected)
        {
            if (protectedPath.StartsWith(candidatePrefix, PathComparison)) return true;
            if (candidate.StartsWith(protectedPath + Path.DirectorySeparatorChar, PathComparison)) return true;
        }
        return false;
    }

    private static long TryGetFileLength(string filePath)
    {
        try { return new FileInfo(filePath).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static long MeasureDirectoryBytes(string directoryPath)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directoryPath))
                total += TryGetFileLength(file);
            foreach (var sub in Directory.EnumerateDirectories(directoryPath))
                total += MeasureDirectoryBytes(sub);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return total;
    }
}
