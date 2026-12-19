using System;
using playroom.Models;

namespace playroom.Services;

/// <summary>
/// Abstraction over the local audio/media engine so ViewModels stay independent of LibVLCSharp
/// and work safely in the Avalonia designer and tests.
/// </summary>
public interface IMediaPlayer : IDisposable
{
    bool IsAvailable { get; }

    string? UnavailableReason { get; }

    bool IsPlaying { get; }

    TimeSpan Position { get; }

    TimeSpan Duration { get; }

    // monotonic count of decoded video frames actually displayed; used to avoid false buffering when frames are flowing
    int VideoFrameCount => 0;

    event Action<TimeSpan>? PositionChanged;

    event Action<TimeSpan>? DurationChanged;

    event Action<bool>? PlaybackStateChanged;

    event Action<bool>? BufferingChanged;

    event Action? MediaEnded;

    event Action<string>? PlaybackError;

    // raised when the OS audio mixer (PipeWire/PulseAudio/WASAPI) changes stream volume or mute externally
    event Action<int, bool>? ExternalAudioChanged;

    // raised when the media engine parses or updates stream codec/quality metadata
    event Action<MediaQualityInfo?>? MediaQualityChanged;

    bool Play(MediaSource source, TimeSpan? startPosition = null);

    void Pause();

    void Resume();

    void Stop();

    void Seek(TimeSpan position);

    void SetVolume(int volume);

    void SetMute(bool isMuted);
}
