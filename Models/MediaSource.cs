using System;
using System.IO;

namespace playroom.Models;

/// <summary>
/// Where a queued media item is loaded from.
/// Local files are used in Phase 2; HTTP Range proxy URLs and direct URLs plug in later.
/// </summary>
public enum MediaSourceKind
{
    LocalFile,
    Uri,
}

/// <summary>
/// Backing media reference for a queue item.
/// </summary>
public sealed record MediaSource(MediaSourceKind Kind, string Location)
{
    public bool IsLocalFile => Kind == MediaSourceKind.LocalFile;

    public static MediaSource FromFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        return new MediaSource(MediaSourceKind.LocalFile, Path.GetFullPath(filePath));
    }

    public static MediaSource FromUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return new MediaSource(MediaSourceKind.Uri, uri.AbsoluteUri);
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
        string.IsNullOrWhiteSpace(Artist) ? Title : $"{Artist} — {Title}";
}
