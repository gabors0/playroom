using System;
using System.Collections.Generic;
using System.IO;
using playroom.Models;

namespace playroom.Services;

/// <summary>
/// Reads basic metadata and duration from local audio files using TagLibSharp,
/// falling back to the filename if tags are absent or unreadable.
/// </summary>
public static class AudioMetadataReader
{
    public static readonly IReadOnlyList<string> SupportedExtensions =
    [
        ".mp3",
        ".flac",
        ".ogg",
        ".opus",
        ".wav",
        ".m4a",
        ".aac",
        ".wma",
        ".aiff",
        ".aif",
        ".alac",
        ".webm",
        ".mka",
        ".mp2",
        ".wv",
        ".ape",
        ".mpc",
        ".mp4",
        ".m4v",
        ".mov",
        ".mkv",
        ".avi",
        ".weba",
    ];

    private static readonly HashSet<string> SupportedExtensionSet =
        new(SupportedExtensions, StringComparer.OrdinalIgnoreCase);

    public static bool IsSupportedAudioFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var extension = Path.GetExtension(filePath);
        return extension.Length > 0 && SupportedExtensionSet.Contains(extension);
    }

    // only files explicitly selected on this device can become upload sources
    internal static bool IsRoomFilePath(string path) =>
        path.Length is > 1 and <= 1024 && Path.IsPathFullyQualified(path) &&
        !path.Contains('\0') && !path.StartsWith(@"\\") && !path.StartsWith("//") &&
        (!OperatingSystem.IsWindows() || (path[1] == ':' && !path.AsSpan(2).Contains(':'))) &&
        IsSupportedAudioFile(path);

    internal static bool IsValidOffer(MediaOffer? track) =>
        track is { Metadata.Title.Length: <= 256, Metadata.FileName.Length: <= 256 } &&
        track.FileId != Guid.Empty && track.ChunkSize == MediaOffer.BlockSize &&
        track.Size is > 0 and <= 1L << 40 && SupportedExtensionSet.Contains(track.Extension) &&
        track.Metadata.FileName.IndexOfAny(['/', '\\', '\0']) < 0 &&
        track.Metadata.Artist?.Length is not > 256 &&
        track.Metadata.Album?.Length is not > 256 && track.Metadata.Duration >= TimeSpan.Zero;

    public static TrackMetadata Read(string filePath)
    {
        var fullPath = Path.GetFullPath(filePath);
        var fileName = Path.GetFileName(fullPath);
        var fallbackTitle = Path.GetFileNameWithoutExtension(fullPath);

        if (string.IsNullOrWhiteSpace(fallbackTitle))
        {
            fallbackTitle = fileName;
        }

        try
        {
            using var file = TagLib.File.Create(fullPath);
            var tag = file.Tag;

            var title = NormalizeTagValue(tag?.Title) ?? fallbackTitle;
            var artist = NormalizeTagValue(tag?.FirstPerformer) ?? NormalizeTagValue(tag?.FirstAlbumArtist);
            var album = NormalizeTagValue(tag?.Album);
            var duration = file.Properties?.Duration ?? TimeSpan.Zero;

            if (duration < TimeSpan.Zero)
            {
                duration = TimeSpan.Zero;
            }

            return new TrackMetadata(title, artist, album, duration, fileName);
        }
        catch (Exception ex) when (ex is TagLib.CorruptFileException
                                       or TagLib.UnsupportedFormatException
                                       or IOException
                                       or UnauthorizedAccessException
                                       or ArgumentException)
        {
            return new TrackMetadata(fallbackTitle, Artist: null, Album: null, TimeSpan.Zero, fileName);
        }
    }

    private static string? NormalizeTagValue(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
