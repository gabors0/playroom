using System;
using System.IO;

namespace playroom.Models;

/// <summary>
/// Where a queued media item is loaded from.
/// The uploader plays its original file. Receivers use their local HTTP Range proxy.
/// </summary>
public enum MediaSourceKind
{
    LocalFile,
    Uri,
}

/// <summary>
/// Backing media reference for a queue item.
/// </summary>
public sealed record MediaSource(MediaSourceKind Kind, string Location, bool IsVideo = false)
{
    public static bool VideoExtension(string extension) => extension.ToLowerInvariant() is
        ".mp4" or ".m4v" or ".webm" or ".mov" or ".mkv" or ".avi";

    public bool IsLocalFile => Kind == MediaSourceKind.LocalFile;

    public static MediaSource FromFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        return new MediaSource(MediaSourceKind.LocalFile, Path.GetFullPath(filePath), VideoExtension(Path.GetExtension(filePath)));
    }

    public static MediaSource FromUri(Uri uri, bool isVideo = false)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return new MediaSource(MediaSourceKind.Uri, uri.AbsoluteUri, isVideo);
    }
}

/// <summary>
/// Basic track metadata extracted from a local audio file.
/// </summary>
public sealed record TrackMetadata(
    string Title,
    string? Artist,
    string? Album,
    TimeSpan Duration,
    string FileName)
{
    public string DisplayTitle =>
        string.IsNullOrWhiteSpace(Artist) ? Title : $"{Artist} - {Title}";
}
