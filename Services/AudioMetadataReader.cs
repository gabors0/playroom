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

    // upper bound shared with HostedRoom seek clamping so no offer can trigger guest validation disconnects
    internal static readonly TimeSpan MaxTrackDuration = TimeSpan.FromDays(7);

    internal static bool IsValidOffer(MediaOffer? track) =>
        track is { Metadata.Title.Length: <= 256, Metadata.FileName.Length: <= 256 } &&
        track.FileId != Guid.Empty && track.ChunkSize == MediaOffer.BlockSize &&
        track.Size is > 0 and <= 1L << 40 && SupportedExtensionSet.Contains(track.Extension) &&
        track.Metadata.FileName.IndexOfAny(['/', '\\', '\0']) < 0 &&
        track.Metadata.Artist?.Length is not > 256 &&
        track.Metadata.Album?.Length is not > 256 &&
        track.Metadata.Duration >= TimeSpan.Zero && track.Metadata.Duration <= MaxTrackDuration &&
        (track.Jellyfin is null || IsValidJellyfinRef(track.Jellyfin));

    internal static bool IsValidJellyfinRef(JellyfinRef item) =>
        IsValidJellyfinId(item.ServerId, 64) &&
        IsValidJellyfinId(item.ItemId, 64) &&
        (item.MediaSourceId is null || IsValidJellyfinId(item.MediaSourceId, 128)) &&
        IsValidPackedTrackLabels(item.AudioTrackLabels) &&
        IsValidPackedTrackLabels(item.SubtitleTrackLabels);

    private static bool IsValidPackedTrackLabels(string? value)
    {
        if (value is null)
        {
            return true;
        }

        if (value.Length > 4096)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (char.IsControl(ch) && ch != '\n')
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsValidJellyfinId(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length > maxLength)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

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

    // reads technical audio/video quality details for a local file via TagLibSharp
    public static MediaQualityInfo? ReadQuality(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        var fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            return null;
        }

        var extension = Path.GetExtension(fullPath).ToLowerInvariant();
        var isVideoByExt = MediaSource.VideoExtension(extension);

        try
        {
            using var file = TagLib.File.Create(fullPath);
            var props = file.Properties;
            if (props is null)
            {
                return null;
            }

            string? videoCodec = null;
            string? audioCodec = null;
            bool? isLossless = null;

            foreach (var codec in props.Codecs)
            {
                if (codec is null)
                {
                    continue;
                }

                var desc = codec.Description ?? string.Empty;
                if (codec.MediaTypes.HasFlag(TagLib.MediaTypes.Video) && videoCodec is null)
                {
                    videoCodec = MapTagLibVideoCodec(desc);
                }

                if (codec.MediaTypes.HasFlag(TagLib.MediaTypes.Audio) && audioCodec is null)
                {
                    (audioCodec, isLossless) = MapTagLibAudioCodec(desc, extension);
                }
            }

            if (audioCodec is null)
            {
                (audioCodec, isLossless) = MapAudioCodecFromExtension(extension);
            }

            var isVideo = isVideoByExt || props.VideoWidth > 0 || props.VideoHeight > 0 || videoCodec is not null;
            var bitsPerSample = props.BitsPerSample > 0 ? props.BitsPerSample : 0;
            var sampleRate = props.AudioSampleRate > 0 ? props.AudioSampleRate : 0;
            var bitrate = props.AudioBitrate > 0 ? props.AudioBitrate : 0;

            if (!isVideo && audioCodec is null && sampleRate == 0 && bitrate == 0 && bitsPerSample == 0)
            {
                return null;
            }

            return new MediaQualityInfo(
                IsVideo: isVideo,
                VideoCodec: videoCodec,
                VideoWidth: Math.Max(0, props.VideoWidth),
                VideoHeight: Math.Max(0, props.VideoHeight),
                FrameRate: 0,
                AudioCodec: audioCodec,
                IsLossless: isLossless ?? MediaQualityInfo.InferLossless(audioCodec),
                SampleRateHz: sampleRate,
                BitsPerSample: bitsPerSample,
                AudioBitrateKbps: bitrate);
        }
        catch (Exception ex) when (ex is TagLib.CorruptFileException
                                       or TagLib.UnsupportedFormatException
                                       or IOException
                                       or UnauthorizedAccessException
                                       or ArgumentException)
        {
            var (codec, lossless) = MapAudioCodecFromExtension(extension);
            return codec is null && !isVideoByExt
                ? null
                : new MediaQualityInfo(IsVideo: isVideoByExt, AudioCodec: codec, IsLossless: lossless);
        }
    }

    private static string? MapTagLibVideoCodec(string description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        if (description.Contains("avc", StringComparison.OrdinalIgnoreCase) ||
            description.Contains("h.264", StringComparison.OrdinalIgnoreCase) ||
            description.Contains("h264", StringComparison.OrdinalIgnoreCase))
            return "H.264";
        if (description.Contains("hevc", StringComparison.OrdinalIgnoreCase) ||
            description.Contains("hvc", StringComparison.OrdinalIgnoreCase) ||
            description.Contains("h.265", StringComparison.OrdinalIgnoreCase) ||
            description.Contains("h265", StringComparison.OrdinalIgnoreCase))
            return "H.265";
        if (description.Contains("vp9", StringComparison.OrdinalIgnoreCase) ||
            description.Contains("vp09", StringComparison.OrdinalIgnoreCase))
            return "VP9";
        if (description.Contains("vp8", StringComparison.OrdinalIgnoreCase))
            return "VP8";
        if (description.Contains("av01", StringComparison.OrdinalIgnoreCase) ||
            description.Contains("av1", StringComparison.OrdinalIgnoreCase))
            return "AV1";
        if (description.Contains("mpeg-4", StringComparison.OrdinalIgnoreCase) ||
            description.Contains("mp4v", StringComparison.OrdinalIgnoreCase))
            return "MPEG-4";
        if (description.Contains("theora", StringComparison.OrdinalIgnoreCase))
            return "Theora";

        return null;
    }

    private static (string? Codec, bool? IsLossless) MapTagLibAudioCodec(string description, string extension)
    {
        if (!string.IsNullOrWhiteSpace(description))
        {
            if (description.Contains("flac", StringComparison.OrdinalIgnoreCase)) return ("FLAC", true);
            if (description.Contains("alac", StringComparison.OrdinalIgnoreCase)) return ("ALAC", true);
            if (description.Contains("opus", StringComparison.OrdinalIgnoreCase)) return ("Opus", false);
            if (description.Contains("vorbis", StringComparison.OrdinalIgnoreCase)) return ("Vorbis", false);
            if (description.Contains("layer 3", StringComparison.OrdinalIgnoreCase) ||
                description.Contains("mp3", StringComparison.OrdinalIgnoreCase)) return ("MP3", false);
            if (description.Contains("layer 2", StringComparison.OrdinalIgnoreCase)) return ("MP2", false);
            if (description.Contains("aac", StringComparison.OrdinalIgnoreCase) ||
                description.Contains("mp4a", StringComparison.OrdinalIgnoreCase)) return ("AAC", false);
            if (description.Contains("wma lossless", StringComparison.OrdinalIgnoreCase)) return ("WMA Lossless", true);
            if (description.Contains("windows media audio", StringComparison.OrdinalIgnoreCase) ||
                description.Contains("wma", StringComparison.OrdinalIgnoreCase)) return ("WMA", false);
            if (description.Contains("wavpack", StringComparison.OrdinalIgnoreCase)) return ("WavPack", true);
            if (description.Contains("monkey", StringComparison.OrdinalIgnoreCase) ||
                description.Contains("ape", StringComparison.OrdinalIgnoreCase)) return ("APE", true);
            if (description.Contains("musepack", StringComparison.OrdinalIgnoreCase)) return ("Musepack", false);
            if (description.Contains("pcm", StringComparison.OrdinalIgnoreCase))
            {
                return extension switch
                {
                    ".wav" => ("WAV", true),
                    ".aiff" or ".aif" => ("AIFF", true),
                    _ => ("PCM", true),
                };
            }
        }

        return MapAudioCodecFromExtension(extension);
    }

    private static (string? Codec, bool? IsLossless) MapAudioCodecFromExtension(string extension) =>
        extension switch
        {
            ".flac" => ("FLAC", true),
            ".alac" => ("ALAC", true),
            ".wav" => ("WAV", true),
            ".aiff" or ".aif" => ("AIFF", true),
            ".wv" => ("WavPack", true),
            ".ape" => ("APE", true),
            ".mp3" => ("MP3", false),
            ".aac" => ("AAC", false),
            ".opus" => ("Opus", false),
            ".ogg" => ("Vorbis", false),
            ".wma" => ("WMA", false),
            ".mp2" => ("MP2", false),
            ".mpc" => ("Musepack", false),
            _ => (null, null),
        };

    private static string? NormalizeTagValue(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
