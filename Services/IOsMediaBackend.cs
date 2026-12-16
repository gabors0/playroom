using System;

namespace playroom.Services;

/// <summary>Playback state reported to the operating system media controls.</summary>
public enum OsPlaybackStatus
{
    Stopped,
    Playing,
    Paused,
}

/// <summary>Level of OS idle/sleep inhibition while media is playing.</summary>
public enum SleepInhibitMode
{
    None,
    Audio,
    Video,
}

/// <summary>Immutable playback state snapshot published to platform media backends.</summary>
public sealed record OsMediaSnapshot(
    OsPlaybackStatus Status,
    string? TrackId,
    string Title,
    string? Artist,
    string? Album,
    TimeSpan Duration,
    TimeSpan Position,
    long PositionSampledAtMs,
    bool IsVideo,
    string? LocalFileUri,
    byte[]? ArtworkBytes,
    string? ArtworkMimeType,
    int ArtworkRevision,
    double Volume,
    bool CanControl,
    bool CanPlay,
    bool CanPause,
    bool CanStop,
    bool CanGoNext,
    bool CanGoPrevious,
    bool CanSeek)
{
    public static OsMediaSnapshot Empty { get; } = new(
        OsPlaybackStatus.Stopped,
        TrackId: null,
        Title: string.Empty,
        Artist: null,
        Album: null,
        Duration: TimeSpan.Zero,
        Position: TimeSpan.Zero,
        PositionSampledAtMs: 0,
        IsVideo: false,
        LocalFileUri: null,
        ArtworkBytes: null,
        ArtworkMimeType: null,
        ArtworkRevision: 0,
        Volume: 0.5,
        CanControl: true,
        CanPlay: false,
        CanPause: false,
        CanStop: false,
        CanGoNext: false,
        CanGoPrevious: false,
        CanSeek: false);

    // estimates live playback position between periodic engine updates
    public TimeSpan CurrentPosition(long nowMs)
    {
        if (Status != OsPlaybackStatus.Playing || PositionSampledAtMs <= 0)
        {
            return Position < TimeSpan.Zero ? TimeSpan.Zero : Position;
        }

        var elapsedMs = Math.Max(0L, nowMs - PositionSampledAtMs);
        var estimated = Position + TimeSpan.FromMilliseconds(elapsedMs);
        if (Duration > TimeSpan.Zero && estimated > Duration)
        {
            return Duration;
        }

        return estimated < TimeSpan.Zero ? TimeSpan.Zero : estimated;
    }
}

/// <summary>Handles transport and app commands triggered from the OS media shell.</summary>
public interface IOsMediaCommandHandler
{
    void OnPlay();
    void OnPause();
    void OnPlayPause();
    void OnStop();
    void OnNext();
    void OnPrevious();
    void OnSeekRelative(TimeSpan offset);
    void OnSeekAbsolute(TimeSpan position, string? trackId);
    void OnSetVolume(double volume);
    void OnRaiseWindow();
    void OnQuitApp();
}

/// <summary>Platform-specific bridge to OS media transport controls (MPRIS2, SMTC, Now Playing).</summary>
public interface IOsMediaBackend : IDisposable
{
    bool IsActive { get; }
    void Start(IOsMediaCommandHandler handler, nint windowHandle);
    void Update(OsMediaSnapshot snapshot);
    void NotifySeeked(TimeSpan position);
}

/// <summary>Prevents OS sleep or display idle while audio or video is actively playing.</summary>
public interface ISleepInhibitor : IDisposable
{
    void SetMode(SleepInhibitMode mode);
}

/// <summary>No-op media backend for the designer, tests, or unsupported platforms.</summary>
internal sealed class NullOsMediaBackend : IOsMediaBackend
{
    public bool IsActive => false;
    public void Start(IOsMediaCommandHandler handler, nint windowHandle) { }
    public void Update(OsMediaSnapshot snapshot) { }
    public void NotifySeeked(TimeSpan position) { }
    public void Dispose() { }
}

/// <summary>No-op sleep inhibitor for the designer, tests, or unsupported platforms.</summary>
internal sealed class NullSleepInhibitor : ISleepInhibitor
{
    public void SetMode(SleepInhibitMode mode) { }
    public void Dispose() { }
}

/// <summary>Selects the native media controls and sleep inhibitor for the current OS.</summary>
internal static class OsMediaFactory
{
    public static IOsMediaBackend CreateBackend()
    {
        if (OperatingSystem.IsLinux()) return new LinuxMprisBackend();
        if (OperatingSystem.IsWindows()) return new WindowsSmtcBackend();
        if (OperatingSystem.IsMacOS()) return new MacOsMediaBackend();
        return new NullOsMediaBackend();
    }

    public static ISleepInhibitor CreateInhibitor()
    {
        if (OperatingSystem.IsLinux()) return new LinuxSleepInhibitor();
        if (OperatingSystem.IsWindows()) return new WindowsSleepInhibitor();
        if (OperatingSystem.IsMacOS()) return new MacOsSleepInhibitor();
        return new NullSleepInhibitor();
    }
}
