using System;
using playroom.Models;

namespace playroom.Services;

/// <summary>
/// No-op media player used by the Avalonia designer or when native playback is not wired up.
/// </summary>
public sealed class NullMediaPlayer : IMediaPlayer
{
    public bool IsAvailable => false;

    public string? UnavailableReason => "Audio playback is unavailable.";

    public bool IsPlaying => false;

    public TimeSpan Position => TimeSpan.Zero;

    public TimeSpan Duration => TimeSpan.Zero;

    public event Action<TimeSpan>? PositionChanged
    {
        add { }
        remove { }
    }

    public event Action<TimeSpan>? DurationChanged
    {
        add { }
        remove { }
    }

    public event Action<bool>? PlaybackStateChanged
    {
        add { }
        remove { }
    }

    public event Action<bool>? BufferingChanged
    {
        add { }
        remove { }
    }

    public event Action? MediaEnded
    {
        add { }
        remove { }
    }

    public event Action<string>? PlaybackError
    {
        add { }
        remove { }
    }

    public event Action<int, bool>? ExternalAudioChanged
    {
        add { }
        remove { }
    }

    public event Action<MediaQualityInfo?>? MediaQualityChanged
    {
        add { }
        remove { }
    }

    public bool Play(MediaSource source, TimeSpan? startPosition = null) => false;

    public void Pause()
    {
    }

    public void Resume()
    {
    }

    public void Stop()
    {
    }

    public void Seek(TimeSpan position)
    {
    }

    public void SetVolume(int volume)
    {
    }

    public void SetMute(bool isMuted)
    {
    }

    public void Dispose()
    {
    }
}
