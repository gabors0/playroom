using System;
using System.Collections.Generic;
using System.Globalization;

namespace playroom.Models;

/// <summary>
/// Concise technical quality metadata for the currently playing audio or video item.
/// </summary>
public sealed record MediaQualityInfo(
    bool IsVideo,
    string? VideoCodec = null,
    int VideoWidth = 0,
    int VideoHeight = 0,
    double FrameRate = 0,
    string? AudioCodec = null,
    bool? IsLossless = null,
    int SampleRateHz = 0,
    int BitsPerSample = 0,
    int AudioBitrateKbps = 0)
{
    // merges missing fields from a secondary source (e.g. TagLibSharp bit depth into LibVLC track data)
    public MediaQualityInfo Merge(MediaQualityInfo? fallback)
    {
        if (fallback is null)
        {
            return this;
        }

        var isVideo = IsVideo || fallback.IsVideo;
        var audioCodec = !string.IsNullOrWhiteSpace(AudioCodec) ? AudioCodec : fallback.AudioCodec;
        var isLossless = IsLossless ?? fallback.IsLossless ?? InferLossless(audioCodec);

        return new MediaQualityInfo(
            IsVideo: isVideo,
            VideoCodec: !string.IsNullOrWhiteSpace(VideoCodec) ? VideoCodec : fallback.VideoCodec,
            VideoWidth: VideoWidth > 0 ? VideoWidth : fallback.VideoWidth,
            VideoHeight: VideoHeight > 0 ? VideoHeight : fallback.VideoHeight,
            FrameRate: FrameRate > 0 ? FrameRate : fallback.FrameRate,
            AudioCodec: audioCodec,
            IsLossless: isLossless,
            SampleRateHz: SampleRateHz > 0 ? SampleRateHz : fallback.SampleRateHz,
            BitsPerSample: BitsPerSample > 0 ? BitsPerSample : fallback.BitsPerSample,
            AudioBitrateKbps: AudioBitrateKbps > 0 ? AudioBitrateKbps : fallback.AudioBitrateKbps);
    }

    public string FormatSummary()
    {
        var parts = new List<string>(5);

        if (IsVideo || (VideoWidth > 0 && VideoHeight > 0))
        {
            var resolution = FormatResolution(VideoWidth, VideoHeight);
            if (!string.IsNullOrEmpty(resolution))
            {
                parts.Add(resolution);
            }

            if (FrameRate is >= 1 and <= 240)
            {
                parts.Add(FormatFrameRate(FrameRate));
            }

            if (!string.IsNullOrWhiteSpace(VideoCodec))
            {
                parts.Add(VideoCodec);
            }

            var audioBrief = FormatVideoAudioBrief();
            if (!string.IsNullOrEmpty(audioBrief))
            {
                parts.Add(audioBrief);
            }

            return string.Join(" · ", parts);
        }

        var lossless = IsLossless ?? InferLossless(AudioCodec);
        if (!string.IsNullOrWhiteSpace(AudioCodec))
        {
            parts.Add(lossless is { } isLossless
                ? $"{AudioCodec} {(isLossless ? "Lossless" : "Lossy")}"
                : AudioCodec);
        }
        else if (lossless is { } onlyLossless)
        {
            parts.Add(onlyLossless ? "Lossless" : "Lossy");
        }

        if (lossless == true)
        {
            if (BitsPerSample > 0)
            {
                parts.Add($"{BitsPerSample}-bit");
            }
            else if (AudioBitrateKbps > 0)
            {
                parts.Add($"{AudioBitrateKbps} kbps");
            }
        }
        else if (AudioBitrateKbps > 0)
        {
            parts.Add($"{AudioBitrateKbps} kbps");
        }

        if (SampleRateHz > 0)
        {
            parts.Add(FormatSampleRate(SampleRateHz));
        }

        return string.Join(" · ", parts);
    }

    private string FormatVideoAudioBrief()
    {
        if (string.IsNullOrWhiteSpace(AudioCodec))
        {
            return AudioBitrateKbps > 0 ? $"{AudioBitrateKbps} kbps" : string.Empty;
        }

        if (AudioBitrateKbps > 0)
        {
            return $"{AudioCodec} {AudioBitrateKbps} kbps";
        }

        if (SampleRateHz > 0)
        {
            return $"{AudioCodec} {FormatSampleRate(SampleRateHz)}";
        }

        return AudioCodec;
    }

    public static bool? InferLossless(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec))
        {
            return null;
        }

        return codec.Trim().ToUpperInvariant() switch
        {
            "FLAC" or "ALAC" or "WAV" or "PCM" or "AIFF" or "WAVPACK" or "APE" or "WMA LOSSLESS" => true,
            "MP3" or "AAC" or "OPUS" or "VORBIS" or "WMA" or "MP2" or "AC-3" or "E-AC-3" or "DTS" or "MUSEPACK" => false,
            _ => null,
        };
    }

    public static string FormatResolution(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return string.Empty;
        }

        if (width >= 3840 || height >= 2160) return "4K";
        if (height == 1440 || (width == 2560 && height <= 1440)) return "1440p";
        if (height == 1080 || (width == 1920 && height <= 1080)) return "1080p";
        if (height == 720 || (width == 1280 && height <= 720)) return "720p";
        if (height == 480 || (width == 854 && height <= 480)) return "480p";
        if (height == 360 || (width == 640 && height <= 360)) return "360p";
        return $"{width}x{height}";
    }

    public static string FormatFrameRate(double fps)
    {
        if (Math.Abs(fps - Math.Round(fps)) < 0.05)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{Math.Round(fps):0} fps");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{fps:0.##} fps");
    }

    public static string FormatSampleRate(int sampleRateHz)
    {
        var khz = sampleRateHz / 1000.0;
        if (Math.Abs(khz - Math.Round(khz)) < 0.01)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{Math.Round(khz):0} kHz");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{khz:0.#} kHz");
    }

    // decodes a little-endian LibVLC FourCC integer to an ASCII string
    public static string DecodeFourCc(uint fourCc)
    {
        if (fourCc == 0)
        {
            return string.Empty;
        }

        Span<char> chars = stackalloc char[4];
        var count = 0;
        for (var i = 0; i < 4; i++)
        {
            var b = (byte)((fourCc >> (i * 8)) & 0xFF);
            if (b is >= 32 and <= 126)
            {
                chars[count++] = (char)b;
            }
        }

        return new string(chars[..count]).Trim();
    }

    public static (string? Codec, bool? IsLossless, int BitsPerSample) ParseAudioFourCc(uint fourCc, uint originalFourCc = 0)
    {
        var result = ParseAudioFourCcCode(DecodeFourCc(fourCc));
        if (result.Codec is not null)
        {
            return result;
        }

        if (originalFourCc != 0 && originalFourCc != fourCc)
        {
            var original = ParseAudioFourCcCode(DecodeFourCc(originalFourCc));
            if (original.Codec is not null)
            {
                return original;
            }
        }

        var raw = DecodeFourCc(fourCc);
        return string.IsNullOrEmpty(raw) ? (null, null, 0) : (raw.ToUpperInvariant(), null, 0);
    }

    public static string? ParseVideoFourCc(uint fourCc, uint originalFourCc = 0)
    {
        var codec = ParseVideoFourCcCode(DecodeFourCc(fourCc));
        if (codec is not null)
        {
            return codec;
        }

        if (originalFourCc != 0 && originalFourCc != fourCc)
        {
            codec = ParseVideoFourCcCode(DecodeFourCc(originalFourCc));
            if (codec is not null)
            {
                return codec;
            }
        }

        var raw = DecodeFourCc(fourCc);
        return string.IsNullOrEmpty(raw) ? null : raw.ToUpperInvariant();
    }

    private static (string? Codec, bool? IsLossless, int BitsPerSample) ParseAudioFourCcCode(string code) =>
        code.ToLowerInvariant() switch
        {
            "flac" => ("FLAC", true, 0),
            "alac" => ("ALAC", true, 0),
            "s8" or "u8" => ("PCM", true, 8),
            "s16l" or "s16b" or "u16l" or "u16b" or "s16i" => ("PCM", true, 16),
            "s24l" or "s24b" or "u24l" or "u24b" or "s24i" => ("PCM", true, 24),
            "s32l" or "s32b" or "u32l" or "u32b" or "f32l" or "f32b" => ("PCM", true, 32),
            "f64l" or "f64b" => ("PCM", true, 64),
            "twos" or "sowt" or "araw" or "lpcm" or "pcm" => ("PCM", true, 0),
            "wvpk" or "wv" => ("WavPack", true, 0),
            "ape" => ("APE", true, 0),
            "wmal" => ("WMA Lossless", true, 0),
            "mp4a" or "aac" or "mp4" => ("AAC", false, 0),
            "mpga" or "mp3" or ".mp3" => ("MP3", false, 0),
            "mp2" => ("MP2", false, 0),
            "opus" => ("Opus", false, 0),
            "vorb" => ("Vorbis", false, 0),
            "wma1" or "wma2" or "wmap" or "wma" => ("WMA", false, 0),
            "ac3" or "a52" => ("AC-3", false, 0),
            "eac3" => ("E-AC-3", false, 0),
            "dts" => ("DTS", false, 0),
            "mpc" or "mpc7" or "mpc8" => ("Musepack", false, 0),
            _ => (null, null, 0),
        };

    private static string? ParseVideoFourCcCode(string code) =>
        code.ToLowerInvariant() switch
        {
            "h264" or "avc1" or "avc3" or "x264" => "H.264",
            "hevc" or "hvc1" or "hev1" or "h265" => "H.265",
            "vp09" or "vp90" or "vp9" => "VP9",
            "vp80" or "vp8" => "VP8",
            "av01" or "av1" => "AV1",
            "mp4v" or "xvid" or "divx" or "dx50" => "MPEG-4",
            "mpgv" or "mp2v" or "mpeg" => "MPEG-2",
            "theo" => "Theora",
            "mjpg" => "MJPEG",
            "apch" or "apcn" or "apcs" or "apco" or "ap4h" => "ProRes",
            _ => null,
        };
}
