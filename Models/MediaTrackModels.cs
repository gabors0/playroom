using System;
using System.Collections.Generic;
using System.Linq;

namespace playroom.Models;

/// <summary>One selectable audio or subtitle stream reported by the playback engine.</summary>
public sealed record MediaTrackOption(
    int Id,
    string Label,
    string? Language = null,
    string? Codec = null,
    bool IsOff = false);

/// <summary>Audio and subtitle streams available on the active media item.</summary>
public sealed record MediaTracksSnapshot(
    IReadOnlyList<MediaTrackOption> AudioTracks,
    int ActiveAudioTrackId,
    IReadOnlyList<MediaTrackOption> SubtitleTracks,
    int ActiveSubtitleTrackId,
    bool TextSubtitlesUnavailable = false)
{
    public static MediaTracksSnapshot Empty { get; } = new([], -1, [], -1);

    public bool ContentEquals(MediaTracksSnapshot? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null ||
            ActiveAudioTrackId != other.ActiveAudioTrackId ||
            ActiveSubtitleTrackId != other.ActiveSubtitleTrackId ||
            TextSubtitlesUnavailable != other.TextSubtitlesUnavailable ||
            AudioTracks.Count != other.AudioTracks.Count ||
            SubtitleTracks.Count != other.SubtitleTracks.Count)
        {
            return false;
        }

        for (var i = 0; i < AudioTracks.Count; i++)
        {
            if (AudioTracks[i] != other.AudioTracks[i])
            {
                return false;
            }
        }

        for (var i = 0; i < SubtitleTracks.Count; i++)
        {
            if (SubtitleTracks[i] != other.SubtitleTracks[i])
            {
                return false;
            }
        }

        return true;
    }

    // formats channel counts into familiar labels like Stereo, 5.1, 7.1
    public static string? FormatChannels(int channels) => channels switch
    {
        1 => "Mono",
        2 => "Stereo",
        6 => "5.1",
        8 => "7.1",
        > 2 => $"{channels}ch",
        _ => null,
    };

    // decodes common subtitle FourCC codes into short human-readable names
    public static string? ParseSubtitleFourCc(uint fourCc, uint originalFourCc = 0)
    {
        var codec = MapSubtitleFourCc(MediaQualityInfo.DecodeFourCc(fourCc));
        if (codec is not null)
        {
            return codec;
        }

        if (originalFourCc != 0 && originalFourCc != fourCc)
        {
            return MapSubtitleFourCc(MediaQualityInfo.DecodeFourCc(originalFourCc));
        }

        return null;
    }

    private static string? MapSubtitleFourCc(string code) =>
        code.ToLowerInvariant() switch
        {
            "subt" or "srt " or "utf8" => "SRT",
            "ssa " or "ass " => "ASS",
            "wvtt" or "vtt " => "WebVTT",
            "tx3g" => "Timed Text",
            "pgss" or "bdpg" => "PGS",
            "spu " or "dvds" => "VobSub",
            "dvbs" => "DVB",
            "ttml" => "TTML",
            _ => null,
        };
}
