using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LibVLCSharp.Shared;
using playroom.Models;

namespace playroom.Services;

/// <summary>
/// Cross-platform audio/media playback powered by LibVLCSharp.
/// All LibVLC callbacks are dispatched onto the thread pool so subscribers can safely
/// invoke player methods without risking LibVLC event-thread deadlocks.
/// </summary>
public sealed class LibVlcMediaPlayer : IMediaPlayer
{
    private static readonly object CoreInitLock = new();
    private static bool _coreInitialized;
    private static bool _linuxResolverRegistered;

    private readonly object _engineLifecycleLock = new();
    private readonly object _stateLock = new();
    private readonly Lock _logLock = new();
    private LibVLC? _libVlc;
    private MediaPlayer? _mediaPlayer;
    internal VideoFrames Frames { get; } = new();

    private Media? _currentMedia;
    private MediaSource? _currentSource;
    private MediaQualityInfo? _lastQuality;
    private long _lastQualityProbeTickMs;
    private MediaTracksSnapshot _lastTracks = MediaTracksSnapshot.Empty;
    private long _lastTracksProbeTickMs;
    private int _textRendererProbed;
    private volatile bool _textSubtitlesUnavailable;
    private long _playbackId;
    private volatile bool _suppressStopped;
    private volatile bool _disposed;

    private bool _isPlaying;
    private bool _wantPlaying;
    private bool _isBuffering;
    private TimeSpan _position;
    private TimeSpan _duration;
    private int _volume = 50;
    private bool _isMuted;
    private SubtitleStyle _subtitleStyle = SubtitleStyle.Default;
    private SubtitleStyle _appliedSubtitleStyle = SubtitleStyle.Default;
    private bool _libVlcOptionsDirty;
    private bool _reloadingSubtitleStyle;
    private bool _pauseAfterReloadFrame;
    private int _reloadStartFrameCount;
    private int? _restoreAudioTrackId;
    private int? _restoreAudioTrackOrdinal;
    private int? _restoreSubtitleTrackId;
    private int? _restoreSubtitleTrackOrdinal;
    private int? _desiredSubtitleTrackId;
    private long _localSubtitleWriteUntilMs;
    private int _subtitleRestoreRetries;
    private Timer? _subtitleReloadTimer;
    private long _subtitleReloadSeq;
    private int _subtitleReloadCount;
    private long? _pendingSeekMs;
    private long? _startupSeekTargetMs;
    private long _startupSeekGuardUntilMs;
    private long _audioSyncUntilMs;
    private int _audioSyncRetries;
    private long _localAudioWriteUntilMs;
    private long _volumeEventSeq;
    private long _muteEventSeq;
    private long _bufferingSeq;
    private long _appliedBufferingSeq;

    // debounce window for live subtitle reloads so dragging sliders does not restart LibVLC on every tick
    internal int SubtitleReloadDebounceMs { get; set; } = 200;

    internal SubtitleStyle AppliedSubtitleStyle
    {
        get
        {
            lock (_stateLock)
            {
                return _appliedSubtitleStyle;
            }
        }
    }

    internal int SubtitleReloadCount => Volatile.Read(ref _subtitleReloadCount);

    public LibVlcMediaPlayer()
    {
        try
        {
            EnsureCoreInitialized();
            var style = SubtitleStyle.Default;
            (_libVlc, _mediaPlayer) = CreateEngine(style);
            _appliedSubtitleStyle = style;
            IsAvailable = true;
        }
        catch (Exception ex) when (ex is VLCException
                                       or DllNotFoundException
                                       or BadImageFormatException
                                       or EntryPointNotFoundException
                                       or TypeInitializationException)
        {
            IsAvailable = false;
            UnavailableReason = OperatingSystem.IsLinux()
                ? "Playback unavailable. Install VLC 3 with libvlc and its playback plugins, then restart playroom."
                : "Playback unavailable. Check the LibVLC installation and restart playroom.";

            _mediaPlayer?.Dispose();
            _libVlc?.Dispose();
            _mediaPlayer = null;
            _libVlc = null;
        }
    }

    // builds the LibVLC startup flags for the given subtitle styling
    internal static string[] BuildLibVlcOptions(SubtitleStyle style, bool includeFreetypeOptions = true)
    {
        var normalized = style.Normalize();
        var options = new List<string>(6)
        {
            "--no-metadata-network-access",
            "--quiet",
        };

        if (normalized.Scale != AppSettings.DefaultSubtitleScale)
        {
            options.Add($"--sub-text-scale={normalized.Scale}");
        }

        if (includeFreetypeOptions)
        {
            if (!string.IsNullOrEmpty(normalized.Font))
            {
                options.Add($"--freetype-font={normalized.Font}");
            }

            if (normalized.BackgroundOpacityByte > 0)
            {
                options.Add($"--freetype-background-opacity={normalized.BackgroundOpacityByte}");
                options.Add($"--freetype-background-color={normalized.BackgroundColorRgb}");
            }
        }

        return [.. options];
    }

    private LibVLC CreateLibVlc(SubtitleStyle style)
    {
        var includeFreetype = !_textSubtitlesUnavailable;
        LibVLC libVlc;
        try
        {
            libVlc = new LibVLC(BuildLibVlcOptions(style, includeFreetype));
        }
        catch (VLCException) when (includeFreetype &&
                                   (!string.IsNullOrEmpty(style.Font) || style.BackgroundOpacityByte > 0))
        {
            // Linux builds without VLC's freetype plugin reject --freetype-* flags; fall back cleanly
            _textSubtitlesUnavailable = true;
            libVlc = new LibVLC(BuildLibVlcOptions(style, includeFreetypeOptions: false));
        }

        if (OperatingSystem.IsLinux() && Volatile.Read(ref _textRendererProbed) == 0)
        {
            libVlc.Log += OnLibVlcLog;
        }

        var version = typeof(LibVlcMediaPlayer).Assembly.GetName().Version!.ToString(3);
        libVlc.SetAppId("playroom", version, "playroom");
        libVlc.SetUserAgent("playroom", $"playroom/{version}");
        return libVlc;
    }

    private MediaPlayer AttachMediaPlayer(LibVLC libVlc)
    {
        var player = new MediaPlayer(libVlc);
        Frames.Attach(player);
        SubscribePlayerEvents(player);
        return player;
    }

    private (LibVLC LibVlc, MediaPlayer Player) CreateEngine(SubtitleStyle style)
    {
        var libVlc = CreateLibVlc(style);
        try
        {
            var player = AttachMediaPlayer(libVlc);
            return (libVlc, player);
        }
        catch
        {
            DisposeLibVlc(libVlc);
            throw;
        }
    }

    private void SubscribePlayerEvents(MediaPlayer player)
    {
        player.TimeChanged += OnTimeChanged;
        player.LengthChanged += OnLengthChanged;
        player.Playing += OnPlaying;
        player.Buffering += OnBuffering;
        player.Paused += OnPaused;
        player.Stopped += OnStopped;
        player.EndReached += OnEndReached;
        player.EncounteredError += OnEncounteredError;
        player.VolumeChanged += OnVolumeChanged;
        player.Muted += OnMuted;
        player.Unmuted += OnUnmuted;
        player.ESAdded += OnElementaryStreamChanged;
        player.ESDeleted += OnElementaryStreamChanged;
        player.ESSelected += OnElementaryStreamChanged;
    }

    private void UnsubscribePlayerEvents(MediaPlayer player)
    {
        player.TimeChanged -= OnTimeChanged;
        player.LengthChanged -= OnLengthChanged;
        player.Playing -= OnPlaying;
        player.Buffering -= OnBuffering;
        player.Paused -= OnPaused;
        player.Stopped -= OnStopped;
        player.EndReached -= OnEndReached;
        player.EncounteredError -= OnEncounteredError;
        player.VolumeChanged -= OnVolumeChanged;
        player.Muted -= OnMuted;
        player.Unmuted -= OnUnmuted;
        player.ESAdded -= OnElementaryStreamChanged;
        player.ESDeleted -= OnElementaryStreamChanged;
        player.ESSelected -= OnElementaryStreamChanged;
    }

    private void DisposeEngine(Media? media, MediaPlayer? player, LibVLC? libVlc, bool resetFrames)
    {
        if (player is not null)
        {
            UnsubscribePlayerEvents(player);
            try
            {
                if (player.State != VLCState.Stopped)
                {
                    player.Stop();
                }
            }
            catch
            {
                // ignore errors while tearing down a superseded engine
            }

            player.Dispose();
        }

        media?.Dispose();
        if (resetFrames)
        {
            Frames.Reset();
        }

        if (libVlc is not null)
        {
            DisposeLibVlc(libVlc);
        }
    }

    private void DisposeLibVlc(LibVLC libVlc)
    {
        lock (_logLock)
        {
            libVlc.Log -= OnLibVlcLog;
            libVlc.Dispose();
        }
    }

    private static Media CreateMedia(LibVLC libVlc, MediaSource source, SubtitleStyle style, double? startTimeSeconds = null)
    {
        var media = source.Kind == MediaSourceKind.LocalFile
            ? new Media(libVlc, source.Location, FromType.FromPath)
            : new Media(libVlc, source.Location, FromType.FromLocation);

        if (!source.IsVideo)
        {
            media.AddOption(":no-video");
        }
        else if (style.Scale != AppSettings.DefaultSubtitleScale)
        {
            media.AddOption($":sub-text-scale={style.Scale}");
        }

        if (startTimeSeconds is > 0.25)
        {
            media.AddOption($":start-time={startTimeSeconds.Value.ToString("0.###", CultureInfo.InvariantCulture)}");
        }

        if (source.Kind == MediaSourceKind.Uri && new Uri(source.Location).IsLoopback)
        {
            // video needs a deeper loopback demux buffer to absorb chunk transit jitter without stalling
            media.AddOption(source.IsVideo ? ":network-caching=1500" : ":network-caching=500");
        }

        return media;
    }

    public bool IsAvailable { get; }

    public string? UnavailableReason { get; }

    public bool IsPlaying => Volatile.Read(ref _isPlaying);

    public int VideoFrameCount => Frames.Displayed;

    public MediaTracksSnapshot Tracks
    {
        get
        {
            lock (_stateLock)
            {
                return _lastTracks;
            }
        }
    }

    public TimeSpan Position
    {
        get
        {
            lock (_stateLock)
            {
                return _position;
            }
        }
    }

    public TimeSpan Duration
    {
        get
        {
            lock (_stateLock)
            {
                return _duration;
            }
        }
    }

    public event Action<TimeSpan>? PositionChanged;

    public event Action<TimeSpan>? DurationChanged;

    public event Action<bool>? PlaybackStateChanged;

    public event Action<bool>? BufferingChanged;

    public event Action? MediaEnded;

    public event Action<string>? PlaybackError;

    public event Action<int, bool>? ExternalAudioChanged;

    public event Action<MediaQualityInfo?>? MediaQualityChanged;

    public event Action<MediaTracksSnapshot>? TracksChanged;

    public bool Play(MediaSource source, TimeSpan? startPosition = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (_disposed)
        {
            return false;
        }

        if (!IsAvailable)
        {
            DispatchError(UnavailableReason ?? "Audio engine is unavailable.");
            return false;
        }

        if (source.Kind == MediaSourceKind.LocalFile && !File.Exists(source.Location))
        {
            DispatchError($"File not found: {Path.GetFileName(source.Location)}");
            return false;
        }

        // cancel any pending live subtitle reload before starting a new media item
        CancelPendingSubtitleReload();

        Media? previousMedia;
        long generation;
        bool started;
        bool clearTracks;

        lock (_engineLifecycleLock)
        {
            if (_disposed)
            {
                return false;
            }

            // rebuild LibVLC before starting a video when subtitle styling changed since initialization
            SubtitleStyle style;
            bool needRebuild;
            lock (_stateLock)
            {
                style = _subtitleStyle;
                needRebuild = _libVlc is null || _mediaPlayer is null || (source.IsVideo && _libVlcOptionsDirty);
            }

            if (needRebuild)
            {
                if (!RebuildEngineHoldingLifecycleLock(style))
                {
                    DispatchError(UnavailableReason ?? "Audio engine is unavailable.");
                    return false;
                }
            }

            var libVlc = _libVlc;
            var mediaPlayer = _mediaPlayer;
            if (libVlc is null || mediaPlayer is null)
            {
                DispatchError(UnavailableReason ?? "Audio engine is unavailable.");
                return false;
            }

            Media newMedia;
            try
            {
                newMedia = CreateMedia(libVlc, source, style);
            }
            catch (Exception ex)
            {
                DispatchError($"Could not open media: {ex.Message}");
                return false;
            }

            lock (_stateLock)
            {
                if (_disposed)
                {
                    newMedia.Dispose();
                    return false;
                }

                generation = Interlocked.Increment(ref _playbackId);
                _wantPlaying = true;
                _reloadingSubtitleStyle = false;
                _pauseAfterReloadFrame = false;
                _restoreAudioTrackId = null;
                _restoreAudioTrackOrdinal = null;
                _restoreSubtitleTrackId = null;
                _restoreSubtitleTrackOrdinal = null;
                _desiredSubtitleTrackId = null;
                _localSubtitleWriteUntilMs = 0;
                _subtitleRestoreRetries = 0;
                _appliedBufferingSeq = Interlocked.Increment(ref _bufferingSeq);
                _isBuffering = false;
                Frames.Reset();
                previousMedia = _currentMedia;
                _currentMedia = newMedia;
                _currentSource = source;
                _lastQuality = null;
                _lastQualityProbeTickMs = 0;
                clearTracks = !_lastTracks.ContentEquals(MediaTracksSnapshot.Empty);
                _lastTracks = MediaTracksSnapshot.Empty;
                _lastTracksProbeTickMs = 0;
                _position = startPosition is { TotalMilliseconds: > 0 } start ? start : TimeSpan.Zero;
                _duration = TimeSpan.Zero;
                _pendingSeekMs = startPosition is { TotalMilliseconds: > 0 } s
                    ? (long)s.TotalMilliseconds
                    : null;
                _startupSeekTargetMs = null;
                _startupSeekGuardUntilMs = 0;
                _audioSyncUntilMs = Environment.TickCount64 + 2000;
                _audioSyncRetries = 3;

                _suppressStopped = true;
                try
                {
                    started = mediaPlayer.Play(newMedia);
                }
                finally
                {
                    _suppressStopped = false;
                }
            }
        }

        previousMedia?.Dispose();
        if (clearTracks)
        {
            DispatchTracks(MediaTracksSnapshot.Empty, generation);
        }

        if (!started)
        {
            lock (_stateLock)
            {
                if (Volatile.Read(ref _playbackId) == generation)
                {
                    _wantPlaying = false;
                    Volatile.Write(ref _isPlaying, false);
                }
            }

            if (Volatile.Read(ref _playbackId) == generation)
            {
                DispatchError($"Could not start playback for {Path.GetFileName(source.Location)}.");
            }

            return false;
        }

        return true;
    }

    public void Pause()
    {
        if (_disposed)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _wantPlaying = false;
            if (_mediaPlayer is { State: VLCState.Playing or VLCState.Buffering or VLCState.Opening })
            {
                _mediaPlayer.SetPause(true);
            }
        }
    }

    public void Resume()
    {
        if (_disposed)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_disposed || (_currentMedia is null && !_reloadingSubtitleStyle))
            {
                return;
            }

            _wantPlaying = true;
            if (_pauseAfterReloadFrame)
            {
                _pauseAfterReloadFrame = false;
                ApplyAudioOutputSettingsLocked();
            }

            if (_mediaPlayer is null || _currentMedia is null)
            {
                return;
            }

            // unpause even if a preceding Pause() or Seek() has not transitioned LibVLC to Paused yet
            if (_mediaPlayer.State is VLCState.Paused or VLCState.Playing or VLCState.Buffering or VLCState.Opening)
            {
                _mediaPlayer.SetPause(false);
            }
            else if (_mediaPlayer.State is VLCState.Stopped or VLCState.Ended)
            {
                _mediaPlayer.Play(_currentMedia);
            }
        }
    }

    public void Stop()
    {
        if (_disposed)
        {
            return;
        }

        CancelPendingSubtitleReload();

        Media? previousMedia;
        bool clearTracks;

        lock (_engineLifecycleLock)
        {
            lock (_stateLock)
            {
                if (_disposed)
                {
                    return;
                }

                Interlocked.Increment(ref _playbackId);
                _wantPlaying = false;
                _reloadingSubtitleStyle = false;
                _pauseAfterReloadFrame = false;
                _restoreAudioTrackId = null;
                _restoreAudioTrackOrdinal = null;
                _restoreSubtitleTrackId = null;
                _restoreSubtitleTrackOrdinal = null;
                _desiredSubtitleTrackId = null;
                _localSubtitleWriteUntilMs = 0;
                _subtitleRestoreRetries = 0;
                _appliedBufferingSeq = Interlocked.Increment(ref _bufferingSeq);
                _pendingSeekMs = null;
                _startupSeekTargetMs = null;
                _startupSeekGuardUntilMs = 0;
                _isBuffering = false;
                _position = TimeSpan.Zero;
                _duration = TimeSpan.Zero;
                Volatile.Write(ref _isPlaying, false);

                if (_mediaPlayer is not null)
                {
                    _suppressStopped = true;
                    try
                    {
                        if (_mediaPlayer.State != VLCState.Stopped)
                        {
                            _mediaPlayer.Stop();
                        }
                    }
                    finally
                    {
                        _suppressStopped = false;
                    }
                }

                previousMedia = _currentMedia;
                _currentMedia = null;
                _currentSource = null;
                _lastQuality = null;
                _lastQualityProbeTickMs = 0;
                clearTracks = !_lastTracks.ContentEquals(MediaTracksSnapshot.Empty);
                _lastTracks = MediaTracksSnapshot.Empty;
                _lastTracksProbeTickMs = 0;
                Frames.Reset();
            }
        }

        previousMedia?.Dispose();
        if (clearTracks)
        {
            DispatchTracks(MediaTracksSnapshot.Empty);
        }
    }

    public void Seek(TimeSpan position)
    {
        if (_disposed)
        {
            return;
        }

        var targetMs = Math.Max(0L, (long)Math.Round(position.TotalMilliseconds));

        lock (_stateLock)
        {
            if (_disposed || (_currentMedia is null && !_reloadingSubtitleStyle))
            {
                return;
            }

            _position = TimeSpan.FromMilliseconds(targetMs);
            _startupSeekTargetMs = null;
            _startupSeekGuardUntilMs = 0;

            if (_mediaPlayer is null || _currentMedia is null)
            {
                _pendingSeekMs = targetMs;
                return;
            }

            var state = _mediaPlayer.State;
            if (state is VLCState.Playing or VLCState.Paused or VLCState.Buffering)
            {
                _pendingSeekMs = null;
                _mediaPlayer.Time = targetMs;
            }
            else if (state is VLCState.Opening or VLCState.Stopped or VLCState.Ended or VLCState.NothingSpecial)
            {
                _pendingSeekMs = targetMs;
            }
        }
    }

    public void SetVolume(int volume)
    {
        var clamped = Math.Clamp(volume, 0, 100);

        lock (_stateLock)
        {
            _volume = clamped;
            ApplyAudioOutputSettingsLocked();
        }
    }

    public void SetMute(bool isMuted)
    {
        lock (_stateLock)
        {
            _isMuted = isMuted;
            ApplyAudioOutputSettingsLocked();
        }
    }

    public void SetSubtitleScale(int scalePercent)
    {
        SubtitleStyle next;
        lock (_stateLock)
        {
            next = _subtitleStyle with { Scale = scalePercent };
        }

        SetSubtitleStyle(next);
    }

    public void SetSubtitleStyle(SubtitleStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        var normalized = style.Normalize();
        var shouldReload = false;

        lock (_stateLock)
        {
            if (_disposed || _subtitleStyle == normalized)
            {
                return;
            }

            _subtitleStyle = normalized;
            _libVlcOptionsDirty = !_appliedSubtitleStyle.MatchesLibVlcOptions(normalized);
            shouldReload = IsAvailable &&
                           _libVlcOptionsDirty &&
                           _currentSource is { IsVideo: true } &&
                           (_currentMedia is not null || _reloadingSubtitleStyle) &&
                           HasActiveSubtitlesLocked();
        }

        if (shouldReload)
        {
            ScheduleSubtitleReload(SubtitleReloadDebounceMs);
        }
    }

    private bool HasActiveSubtitlesLocked()
    {
        if (_lastTracks.ActiveSubtitleTrackId >= 0 || _restoreSubtitleTrackId is >= 0 || _desiredSubtitleTrackId is >= 0)
        {
            return true;
        }

        if (_mediaPlayer is not null)
        {
            try
            {
                return _mediaPlayer.Spu >= 0;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    private void ScheduleSubtitleReload(int delayMs)
    {
        var seq = Interlocked.Increment(ref _subtitleReloadSeq);
        var clampedDelay = Math.Max(0, delayMs);

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            if (_subtitleReloadTimer is null)
            {
                _subtitleReloadTimer = new Timer(
                    static state => ((LibVlcMediaPlayer)state!).OnSubtitleReloadTimer(),
                    this,
                    clampedDelay,
                    Timeout.Infinite);
            }
            else
            {
                _subtitleReloadTimer.Change(clampedDelay, Timeout.Infinite);
            }
        }

        _ = seq;
    }

    private void CancelPendingSubtitleReload()
    {
        Interlocked.Increment(ref _subtitleReloadSeq);
        lock (_stateLock)
        {
            _subtitleReloadTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void OnSubtitleReloadTimer()
    {
        var seq = Volatile.Read(ref _subtitleReloadSeq);
        ReloadForSubtitleStyle(seq);
    }

    // recreates LibVLC + MediaPlayer while idle/starting a video so new subtitle options take effect
    private bool RebuildEngineHoldingLifecycleLock(SubtitleStyle style)
    {
        Media? oldMedia;
        MediaPlayer? oldPlayer;
        LibVLC? oldLibVlc;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            oldMedia = _currentMedia;
            oldPlayer = _mediaPlayer;
            oldLibVlc = _libVlc;
            _currentMedia = null;
            _mediaPlayer = null;
            _libVlc = null;
        }

        DisposeEngine(oldMedia, oldPlayer, oldLibVlc, resetFrames: true);

        try
        {
            var (newLibVlc, newPlayer) = CreateEngine(style);
            var aborted = false;
            lock (_stateLock)
            {
                if (_disposed)
                {
                    aborted = true;
                }
                else
                {
                    _libVlc = newLibVlc;
                    _mediaPlayer = newPlayer;
                    _appliedSubtitleStyle = style;
                    _libVlcOptionsDirty = !style.MatchesLibVlcOptions(_subtitleStyle);
                }
            }

            if (aborted)
            {
                DisposeEngine(null, newPlayer, newLibVlc, resetFrames: true);
                return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    // seamlessly restarts the active video on a fresh LibVLC instance so font/size/background update immediately
    private void ReloadForSubtitleStyle(long expectedSeq)
    {
        MediaSource? source;
        SubtitleStyle targetStyle;
        long expectedPlaybackId;

        lock (_stateLock)
        {
            if (_disposed ||
                !IsAvailable ||
                expectedSeq != Volatile.Read(ref _subtitleReloadSeq) ||
                !_libVlcOptionsDirty ||
                _currentSource is not { IsVideo: true } currentSource ||
                (_currentMedia is null && !_reloadingSubtitleStyle) ||
                !HasActiveSubtitlesLocked())
            {
                return;
            }

            source = currentSource;
            targetStyle = _subtitleStyle;
            expectedPlaybackId = Volatile.Read(ref _playbackId);
        }

        // build the new LibVLC instance before acquiring lifecycle lock so playback stays uninterrupted during init
        LibVLC newLibVlc;
        try
        {
            newLibVlc = CreateLibVlc(targetStyle);
        }
        catch
        {
            return;
        }

        var needFollowUpReload = false;

        lock (_engineLifecycleLock)
        {
            Media? oldMedia;
            MediaPlayer? oldPlayer;
            LibVLC? oldLibVlc;
            long capturedPosMs;
            long swapStartTickMs;
            bool wasWantPlaying;
            int? audioTrackId;
            int? subtitleTrackId;
            long newGen;

            lock (_stateLock)
            {
                if (_disposed ||
                    expectedSeq != Volatile.Read(ref _subtitleReloadSeq) ||
                    expectedPlaybackId != Volatile.Read(ref _playbackId) ||
                    !ReferenceEquals(_currentSource, source) ||
                    _subtitleStyle != targetStyle ||
                    !HasActiveSubtitlesLocked())
                {
                    oldLibVlc = newLibVlc;
                    oldPlayer = null;
                    oldMedia = null;
                    capturedPosMs = -1;
                    swapStartTickMs = 0;
                    wasWantPlaying = false;
                    audioTrackId = null;
                    subtitleTrackId = null;
                    newGen = 0;
                }
                else
                {
                    capturedPosMs = (long)_position.TotalMilliseconds;
                    if (_mediaPlayer is not null)
                    {
                        try
                        {
                            var liveTime = _mediaPlayer.Time;
                            if (liveTime > 0)
                            {
                                capturedPosMs = liveTime;
                            }
                        }
                        catch
                        {
                            // fall back to last tracked position
                        }
                    }

                    if (_pendingSeekMs is { } pendingSeek)
                    {
                        capturedPosMs = pendingSeek;
                    }

                    wasWantPlaying = _wantPlaying;
                    audioTrackId = _restoreAudioTrackId ?? (_lastTracks.ActiveAudioTrackId >= 0 ? _lastTracks.ActiveAudioTrackId : null);
                    var audioTrackOrdinal = _restoreAudioTrackOrdinal ?? FindTrackOrdinal(_lastTracks.AudioTracks, audioTrackId);
                    subtitleTrackId = _restoreSubtitleTrackId ?? (_lastTracks.ActiveSubtitleTrackId >= 0 ? _lastTracks.ActiveSubtitleTrackId : null);
                    if (subtitleTrackId is null && _mediaPlayer is not null)
                    {
                        try
                        {
                            var spu = _mediaPlayer.Spu;
                            if (spu >= 0) subtitleTrackId = spu;
                        }
                        catch
                        {
                            // ignore probe failure
                        }
                    }

                    var subtitleTrackOrdinal = _restoreSubtitleTrackOrdinal ?? FindTrackOrdinal(_lastTracks.SubtitleTracks, subtitleTrackId);

                    swapStartTickMs = Environment.TickCount64;
                    newGen = Interlocked.Increment(ref _playbackId);
                    _reloadingSubtitleStyle = true;
                    _pauseAfterReloadFrame = !wasWantPlaying;
                    _restoreAudioTrackId = audioTrackId;
                    _restoreAudioTrackOrdinal = audioTrackOrdinal;
                    _restoreSubtitleTrackId = subtitleTrackId;
                    _restoreSubtitleTrackOrdinal = subtitleTrackOrdinal;
                    _desiredSubtitleTrackId = null;
                    _localSubtitleWriteUntilMs = 0;
                    _subtitleRestoreRetries = 0;
                    _pendingSeekMs = null;

                    oldMedia = _currentMedia;
                    oldPlayer = _mediaPlayer;
                    oldLibVlc = _libVlc;
                    _currentMedia = null;
                    _mediaPlayer = null;
                    _libVlc = null;
                }
            }

            if (capturedPosMs < 0)
            {
                DisposeLibVlc(newLibVlc);
                return;
            }

            // tear down old player first so VideoFrames is detached before attaching the new player
            DisposeEngine(oldMedia, oldPlayer, oldLibVlc, resetFrames: false);

            MediaPlayer? newPlayer = null;
            Media? newMedia = null;
            try
            {
                newPlayer = AttachMediaPlayer(newLibVlc);

                long startMs;
                lock (_stateLock)
                {
                    var elapsedMs = _wantPlaying ? Math.Max(0L, Environment.TickCount64 - swapStartTickMs) : 0L;
                    startMs = _pendingSeekMs ?? (capturedPosMs + elapsedMs);
                    if (_duration > TimeSpan.Zero)
                    {
                        startMs = Math.Min(startMs, Math.Max(0L, (long)_duration.TotalMilliseconds - 250));
                    }
                }

                newMedia = CreateMedia(newLibVlc, source, targetStyle, startMs > 250 ? startMs / 1000.0 : null);

                bool started = false;
                bool aborted = false;
                lock (_stateLock)
                {
                    if (_disposed || Volatile.Read(ref _playbackId) != newGen)
                    {
                        aborted = true;
                    }
                    else
                    {
                        _libVlc = newLibVlc;
                        _mediaPlayer = newPlayer;
                        _currentMedia = newMedia;
                        _appliedSubtitleStyle = targetStyle;
                        _libVlcOptionsDirty = !targetStyle.MatchesLibVlcOptions(_subtitleStyle);
                        _reloadingSubtitleStyle = false;
                        _pauseAfterReloadFrame = !_wantPlaying;
                        _reloadStartFrameCount = Frames.Displayed;
                        _position = TimeSpan.FromMilliseconds(Math.Max(0L, startMs));
                        _pendingSeekMs = null;
                        _startupSeekTargetMs = startMs > 2000 ? startMs : null;
                        _startupSeekGuardUntilMs = startMs > 2000 ? Environment.TickCount64 + 5000 : 0;
                        _audioSyncUntilMs = Environment.TickCount64 + 2000;
                        _audioSyncRetries = 3;
                        ApplyAudioOutputSettingsLocked();

                        _suppressStopped = true;
                        try
                        {
                            started = newPlayer.Play(newMedia);
                        }
                        finally
                        {
                            _suppressStopped = false;
                        }

                        if (started)
                        {
                            Interlocked.Increment(ref _subtitleReloadCount);
                            needFollowUpReload = _libVlcOptionsDirty && HasActiveSubtitlesLocked();
                        }
                    }
                }

                if (aborted)
                {
                    DisposeEngine(newMedia, newPlayer, newLibVlc, resetFrames: true);
                    return;
                }

                if (!started)
                {
                    lock (_stateLock)
                    {
                        if (Volatile.Read(ref _playbackId) == newGen)
                        {
                            _wantPlaying = false;
                            _pauseAfterReloadFrame = false;
                            Volatile.Write(ref _isPlaying, false);
                        }
                    }
                }
            }
            catch
            {
                DisposeEngine(newMedia, newPlayer, newLibVlc, resetFrames: true);
                lock (_stateLock)
                {
                    _reloadingSubtitleStyle = false;
                    _pauseAfterReloadFrame = false;
                }
            }
        }

        if (needFollowUpReload)
        {
            ScheduleSubtitleReload(SubtitleReloadDebounceMs);
        }
    }

    // waits briefly for the reloaded paused frame and restored subtitle track before pausing again
    private void WaitForReloadedPausedFrame(long expectedGen)
    {
        _ = Task.Run(async () =>
        {
            var deadline = Environment.TickCount64 + 700;
            while (Environment.TickCount64 < deadline)
            {
                if (_disposed || Volatile.Read(ref _playbackId) != expectedGen)
                {
                    return;
                }

                MediaTracksSnapshot? tracksUpdate = null;
                bool ready;
                lock (_stateLock)
                {
                    if (_disposed || Volatile.Read(ref _playbackId) != expectedGen || !_pauseAfterReloadFrame)
                    {
                        return;
                    }

                    if (_restoreAudioTrackId is not null || _restoreSubtitleTrackId is not null)
                    {
                        tracksUpdate = TryExtractTracksLocked();
                    }

                    ready = Frames.Displayed > _reloadStartFrameCount &&
                            _restoreSubtitleTrackId is null &&
                            _restoreAudioTrackId is null;
                }

                if (tracksUpdate is not null)
                {
                    DispatchTracks(tracksUpdate, expectedGen);
                }

                if (ready)
                {
                    break;
                }

                await Task.Delay(25).ConfigureAwait(false);
            }

            lock (_stateLock)
            {
                if (_disposed || Volatile.Read(ref _playbackId) != expectedGen || !_pauseAfterReloadFrame)
                {
                    return;
                }

                _pauseAfterReloadFrame = false;
                if (!_wantPlaying && _mediaPlayer is not null)
                {
                    _mediaPlayer.SetPause(true);
                }

                ApplyAudioOutputSettingsLocked();
            }
        });
    }

    public bool SetAudioTrack(int trackId)
    {
        if (_disposed || trackId < 0)
        {
            return false;
        }

        bool applied;
        long gen;
        MediaTracksSnapshot? tracksUpdate = null;
        MediaQualityInfo? qualityUpdate = null;

        lock (_stateLock)
        {
            if (_disposed || (_currentMedia is null && !_reloadingSubtitleStyle))
            {
                return false;
            }

            gen = Volatile.Read(ref _playbackId);
            if (_mediaPlayer is null || _currentMedia is null)
            {
                _restoreAudioTrackId = trackId;
                _restoreAudioTrackOrdinal = FindTrackOrdinal(_lastTracks.AudioTracks, trackId);
                return true;
            }

            _restoreAudioTrackId = null;
            _restoreAudioTrackOrdinal = null;
            applied = _mediaPlayer.SetAudioTrack(trackId);
            if (applied)
            {
                _lastQuality = null;
                tracksUpdate = TryExtractTracksLocked(audioOverride: trackId);
                qualityUpdate = TryExtractMediaQualityLocked(audioTrackIdOverride: trackId);
            }
        }

        if (tracksUpdate is not null)
        {
            DispatchTracks(tracksUpdate, gen);
        }

        if (qualityUpdate is not null)
        {
            var quality = qualityUpdate;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (!_disposed && gen == Volatile.Read(ref _playbackId))
                {
                    MediaQualityChanged?.Invoke(quality);
                }
            });
        }

        return applied;
    }

    public bool SetSubtitleTrack(int trackId)
    {
        if (_disposed || trackId < -1)
        {
            return false;
        }

        bool applied;
        bool triggerReload = false;
        long gen;
        MediaTracksSnapshot? tracksUpdate = null;

        lock (_stateLock)
        {
            if (_disposed || (_currentMedia is null && !_reloadingSubtitleStyle))
            {
                return false;
            }

            gen = Volatile.Read(ref _playbackId);

            // when subtitle style changed while captions were off, reload immediately as captions turn on
            if (trackId >= 0 && _libVlcOptionsDirty && _currentSource is { IsVideo: true })
            {
                _restoreSubtitleTrackId = trackId;
                _restoreSubtitleTrackOrdinal = FindTrackOrdinal(_lastTracks.SubtitleTracks, trackId);
                _desiredSubtitleTrackId = trackId;
                _localSubtitleWriteUntilMs = Environment.TickCount64 + 1000;
                _subtitleRestoreRetries = 3;
                triggerReload = true;
                applied = true;
                if (_lastTracks.SubtitleTracks.Count > 0 && _lastTracks.ActiveSubtitleTrackId != trackId)
                {
                    var optimistic = _lastTracks with { ActiveSubtitleTrackId = trackId };
                    _lastTracks = optimistic;
                    tracksUpdate = optimistic;
                }
            }
            else if (_mediaPlayer is null || _currentMedia is null)
            {
                _restoreSubtitleTrackId = trackId;
                _restoreSubtitleTrackOrdinal = trackId >= 0 ? FindTrackOrdinal(_lastTracks.SubtitleTracks, trackId) : null;
                _desiredSubtitleTrackId = trackId;
                _localSubtitleWriteUntilMs = Environment.TickCount64 + 1000;
                _subtitleRestoreRetries = 3;
                applied = true;
            }
            else
            {
                _restoreSubtitleTrackId = null;
                _restoreSubtitleTrackOrdinal = null;
                applied = _mediaPlayer.SetSpu(trackId);
                if (applied)
                {
                    _desiredSubtitleTrackId = trackId;
                    _localSubtitleWriteUntilMs = Environment.TickCount64 + 1000;
                    _subtitleRestoreRetries = 3;
                    tracksUpdate = TryExtractTracksLocked(subtitleOverride: trackId);
                }
            }
        }

        if (tracksUpdate is not null)
        {
            DispatchTracks(tracksUpdate, gen);
        }

        if (triggerReload)
        {
            ScheduleSubtitleReload(0);
        }

        return applied;
    }

    public void Dispose()
    {
        Timer? timerToDispose;
        Media? mediaToDispose;
        MediaPlayer? playerToDispose;
        LibVLC? libVlcToDispose;

        Interlocked.Increment(ref _subtitleReloadSeq);

        lock (_engineLifecycleLock)
        {
            lock (_stateLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                Interlocked.Increment(ref _playbackId);
                Volatile.Write(ref _isPlaying, false);

                timerToDispose = _subtitleReloadTimer;
                _subtitleReloadTimer = null;
                mediaToDispose = _currentMedia;
                _currentMedia = null;
                playerToDispose = _mediaPlayer;
                _mediaPlayer = null;
                libVlcToDispose = _libVlc;
                _libVlc = null;
            }

            timerToDispose?.Dispose();
            Interlocked.Exchange(ref _textRendererProbed, 1);
            DisposeEngine(mediaToDispose, playerToDispose, libVlcToDispose, resetFrames: true);
        }
    }

    private static void EnsureCoreInitialized()
    {
        if (_coreInitialized)
        {
            return;
        }

        lock (CoreInitLock)
        {
            if (_coreInitialized)
            {
                return;
            }

            if (OperatingSystem.IsLinux() && !_linuxResolverRegistered)
            {
                RegisterLinuxLibraryResolver();
                _linuxResolverRegistered = true;
            }

            Core.Initialize();
            _coreInitialized = true;
        }
    }

    // Linux distros ship versioned libvlc.so.5 without the unversioned libvlc.so dev symlink.
    private static void RegisterLinuxLibraryResolver()
    {
        NativeLibrary.SetDllImportResolver(typeof(Core).Assembly, static (libraryName, assembly, searchPath) =>
        {
            string[]? candidates = libraryName switch
            {
                "libvlc" or "libvlc.so" => ["libvlc.so.5", "libvlc.so"],
                "libvlccore" or "libvlccore.so" => ["libvlccore.so.9", "libvlccore.so"],
                _ => null,
            };

            if (candidates is null)
            {
                return IntPtr.Zero;
            }

            foreach (var candidate in candidates)
            {
                if (NativeLibrary.TryLoad(candidate, assembly, searchPath, out var handle))
                {
                    return handle;
                }
            }

            return IntPtr.Zero;
        });
    }

    private void OnTimeChanged(object? sender, MediaPlayerTimeChangedEventArgs e)
    {
        var gen = Volatile.Read(ref _playbackId);
        var pos = TimeSpan.FromMilliseconds(Math.Max(0L, e.Time));

        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (_disposed || gen != Volatile.Read(ref _playbackId))
            {
                return;
            }

            MediaQualityInfo? qualityUpdate;
            MediaTracksSnapshot? tracksUpdate;
            lock (_stateLock)
            {
                if (_disposed || gen != Volatile.Read(ref _playbackId))
                {
                    return;
                }

                // re-assert pause if LibVLC dropped SetPause(true) while buffering or seeking
                if (!_wantPlaying)
                {
                    if (!_pauseAfterReloadFrame && _mediaPlayer?.State is VLCState.Playing or VLCState.Buffering)
                    {
                        _mediaPlayer.SetPause(true);
                    }

                    return;
                }

                // ignore initial 0:00 callbacks emitted while opening before a start-position seek lands
                if (_pendingSeekMs is not null)
                {
                    return;
                }

                if (_startupSeekTargetMs is not null)
                {
                    if (Environment.TickCount64 <= _startupSeekGuardUntilMs && pos.TotalMilliseconds < 2000)
                    {
                        return;
                    }

                    _startupSeekTargetMs = null;
                    _startupSeekGuardUntilMs = 0;
                }

                _position = pos;
                qualityUpdate = ShouldProbeQualityLocked() ? TryExtractMediaQualityLocked() : null;
                tracksUpdate = ShouldProbeTracksLocked() ? TryExtractTracksLocked() : null;
            }

            if (qualityUpdate is not null)
            {
                MediaQualityChanged?.Invoke(qualityUpdate);
            }

            if (tracksUpdate is not null)
            {
                TracksChanged?.Invoke(tracksUpdate);
            }

            PositionChanged?.Invoke(pos);
        });
    }

    private void OnLengthChanged(object? sender, MediaPlayerLengthChangedEventArgs e)
    {
        if (e.Length <= 0)
        {
            return;
        }

        var gen = Volatile.Read(ref _playbackId);
        var dur = TimeSpan.FromMilliseconds(e.Length);

        ThreadPool.QueueUserWorkItem(_ => ApplyLengthChanged(gen, dur));
    }

    internal void ApplyLengthChanged(long gen, TimeSpan dur)
    {
        if (_disposed || gen != Volatile.Read(ref _playbackId))
        {
            return;
        }

        MediaQualityInfo? qualityUpdate;
        MediaTracksSnapshot? tracksUpdate;
        lock (_stateLock)
        {
            if (_disposed || gen != Volatile.Read(ref _playbackId))
            {
                return;
            }

            _duration = dur;
            qualityUpdate = TryExtractMediaQualityLocked();
            tracksUpdate = TryExtractTracksLocked();
        }

        if (qualityUpdate is not null)
        {
            MediaQualityChanged?.Invoke(qualityUpdate);
        }

        if (tracksUpdate is not null)
        {
            TracksChanged?.Invoke(tracksUpdate);
        }

        DurationChanged?.Invoke(dur);
    }

    private void OnPlaying(object? sender, EventArgs e)
    {
        var gen = Volatile.Read(ref _playbackId);

        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (_disposed || gen != Volatile.Read(ref _playbackId))
            {
                return;
            }

            long? pendingSeek;
            long lengthMs = 0;
            MediaQualityInfo? qualityUpdate;
            MediaTracksSnapshot? tracksUpdate;
            bool shouldPause;
            bool deferPauseForReloadFrame;

            lock (_stateLock)
            {
                if (_disposed || gen != Volatile.Read(ref _playbackId) || _mediaPlayer is null)
                {
                    return;
                }

                shouldPause = !_wantPlaying;
                deferPauseForReloadFrame = shouldPause && _pauseAfterReloadFrame;
                if (!shouldPause)
                {
                    Volatile.Write(ref _isPlaying, true);
                }

                pendingSeek = _pendingSeekMs;
                _pendingSeekMs = null;

                // re-apply audio output settings once playback starts, as some backends
                // ignore volume/mute changes made while stopped
                ApplyAudioOutputSettingsLocked();

                if (pendingSeek is { } seekMs)
                {
                    _position = TimeSpan.FromMilliseconds(seekMs);
                    if (seekMs > 2000)
                    {
                        _startupSeekTargetMs = seekMs;
                        _startupSeekGuardUntilMs = Environment.TickCount64 + 5000;
                    }

                    _mediaPlayer.Time = seekMs;
                }

                if (_duration <= TimeSpan.Zero && _mediaPlayer.Length > 0)
                {
                    lengthMs = _mediaPlayer.Length;
                    _duration = TimeSpan.FromMilliseconds(lengthMs);
                }

                qualityUpdate = TryExtractMediaQualityLocked();
                tracksUpdate = TryExtractTracksLocked();
                if (shouldPause && !deferPauseForReloadFrame)
                {
                    _mediaPlayer.SetPause(true);
                }
            }

            if (deferPauseForReloadFrame)
            {
                WaitForReloadedPausedFrame(gen);
            }

            if (lengthMs > 0)
            {
                DurationChanged?.Invoke(TimeSpan.FromMilliseconds(lengthMs));
            }

            if (qualityUpdate is not null)
            {
                MediaQualityChanged?.Invoke(qualityUpdate);
            }

            if (tracksUpdate is not null)
            {
                TracksChanged?.Invoke(tracksUpdate);
            }

            if (!shouldPause)
            {
                PlaybackStateChanged?.Invoke(true);
            }
        });
    }

    private void OnBuffering(object? sender, MediaPlayerBufferingEventArgs e)
    {
        var gen = Volatile.Read(ref _playbackId);
        // LibVLC fires rapid buffering bursts; sequence numbers prevent an earlier <100% callback from overwriting 100%
        var seq = Interlocked.Increment(ref _bufferingSeq);
        var buffering = e.Cache < 100f;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (_disposed || gen != Volatile.Read(ref _playbackId))
            {
                return;
            }

            bool changed;
            lock (_stateLock)
            {
                if (_disposed || gen != Volatile.Read(ref _playbackId) || seq < _appliedBufferingSeq)
                {
                    return;
                }

                _appliedBufferingSeq = seq;
                changed = _isBuffering != buffering;
                _isBuffering = buffering;

                if (!buffering && !_wantPlaying && !_pauseAfterReloadFrame && _mediaPlayer?.State is VLCState.Playing or VLCState.Buffering)
                {
                    _mediaPlayer.SetPause(true);
                }
            }

            if (changed)
            {
                BufferingChanged?.Invoke(buffering);
            }
        });
    }

    private void OnPaused(object? sender, EventArgs e)
    {
        var gen = Volatile.Read(ref _playbackId);

        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (_stateLock)
            {
                if (_disposed || gen != Volatile.Read(ref _playbackId))
                {
                    return;
                }

                // LibVLC ignores SetPause(false) if an earlier SetPause(true) has not entered Paused yet;
                // once that delayed Paused event arrives, re-issue SetPause(false) to honor Resume().
                if (_wantPlaying && _currentMedia is not null && _mediaPlayer is not null)
                {
                    _mediaPlayer.SetPause(false);
                    return;
                }
            }

            ClearBuffering(gen);
            Volatile.Write(ref _isPlaying, false);
            PlaybackStateChanged?.Invoke(false);
        });
    }

    private void OnStopped(object? sender, EventArgs e)
    {
        if (_suppressStopped)
        {
            return;
        }

        var gen = Volatile.Read(ref _playbackId);

        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (_stateLock)
            {
                if (_disposed || gen != Volatile.Read(ref _playbackId))
                {
                    return;
                }

                _wantPlaying = false;
            }

            ClearBuffering(gen);
            Volatile.Write(ref _isPlaying, false);
            PlaybackStateChanged?.Invoke(false);
        });
    }

    private void OnEndReached(object? sender, EventArgs e)
    {
        var gen = Volatile.Read(ref _playbackId);

        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (_stateLock)
            {
                if (_disposed || gen != Volatile.Read(ref _playbackId))
                {
                    return;
                }

                _wantPlaying = false;
            }

            ClearBuffering(gen);
            Volatile.Write(ref _isPlaying, false);
            PlaybackStateChanged?.Invoke(false);
            MediaEnded?.Invoke();
        });
    }

    private void OnEncounteredError(object? sender, EventArgs e)
    {
        var gen = Volatile.Read(ref _playbackId);

        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (_stateLock)
            {
                if (_disposed || gen != Volatile.Read(ref _playbackId))
                {
                    return;
                }

                _wantPlaying = false;
            }

            ClearBuffering(gen);
            Volatile.Write(ref _isPlaying, false);
            PlaybackStateChanged?.Invoke(false);
            PlaybackError?.Invoke("Could not play this item. Check that the source is available.");
        });
    }

    private void ClearBuffering(long gen)
    {
        bool changed;
        lock (_stateLock)
        {
            if (_disposed || gen != Volatile.Read(ref _playbackId))
            {
                return;
            }

            _appliedBufferingSeq = Interlocked.Increment(ref _bufferingSeq);
            changed = _isBuffering;
            _isBuffering = false;
        }

        if (changed)
        {
            BufferingChanged?.Invoke(false);
        }
    }

    private void OnVolumeChanged(object? sender, MediaPlayerVolumeChangedEventArgs e)
    {
        if (e.Volume < 0f)
        {
            return;
        }

        var gen = Volatile.Read(ref _playbackId);
        var seq = Interlocked.Increment(ref _volumeEventSeq);
        var reportedPercent = e.Volume * 100f;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (_disposed || gen != Volatile.Read(ref _playbackId) || seq < Volatile.Read(ref _volumeEventSeq))
            {
                return;
            }

            int notifyVolume = -1;
            bool notifyMuted = false;

            lock (_stateLock)
            {
                if (_disposed || gen != Volatile.Read(ref _playbackId) || _mediaPlayer is null ||
                    seq < Volatile.Read(ref _volumeEventSeq))
                {
                    return;
                }

                var now = Environment.TickCount64;
                var expectedVolume = _isMuted ? 0 : _volume;

                // os mixers (pipewire/pulseaudio/wasapi) can restore a stale stream volume
                // shortly after the audio output attaches; re-assert the app's volume once
                if (now <= _audioSyncUntilMs)
                {
                    if (Math.Abs(reportedPercent - expectedVolume) <= 2f)
                    {
                        _audioSyncUntilMs = 0;
                        _audioSyncRetries = 0;
                        return;
                    }

                    if (_audioSyncRetries > 0)
                    {
                        _audioSyncRetries--;
                        ApplyAudioOutputSettingsLocked();
                        return;
                    }

                    _audioSyncUntilMs = 0;
                }

                // ignore async echo callbacks from our own SetVolume/SetMute writes
                if (now <= _localAudioWriteUntilMs)
                {
                    return;
                }

                var clamped = Math.Clamp((int)Math.Round(reportedPercent), 0, 100);
                if (_isMuted)
                {
                    if (clamped > 0 && clamped != _volume)
                    {
                        _volume = clamped;
                    }

                    return;
                }

                if (clamped == _volume)
                {
                    return;
                }

                _volume = clamped;
                notifyVolume = _volume;
                notifyMuted = _isMuted;
            }

            if (notifyVolume >= 0)
            {
                ExternalAudioChanged?.Invoke(notifyVolume, notifyMuted);
            }
        });
    }

    private void OnMuted(object? sender, EventArgs e) => HandleMuteReported(reportedMuted: true);

    private void OnUnmuted(object? sender, EventArgs e) => HandleMuteReported(reportedMuted: false);

    private void HandleMuteReported(bool reportedMuted)
    {
        var gen = Volatile.Read(ref _playbackId);
        var seq = Interlocked.Increment(ref _muteEventSeq);

        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (_disposed || gen != Volatile.Read(ref _playbackId) || seq < Volatile.Read(ref _muteEventSeq))
            {
                return;
            }

            int notifyVolume = -1;
            bool notifyMuted = false;

            lock (_stateLock)
            {
                if (_disposed || gen != Volatile.Read(ref _playbackId) || _mediaPlayer is null ||
                    seq < Volatile.Read(ref _muteEventSeq))
                {
                    return;
                }

                var now = Environment.TickCount64;
                if (now <= _audioSyncUntilMs)
                {
                    if (_isMuted == reportedMuted)
                    {
                        return;
                    }

                    if (_audioSyncRetries > 0)
                    {
                        _audioSyncRetries--;
                        ApplyAudioOutputSettingsLocked();
                        return;
                    }

                    _audioSyncUntilMs = 0;
                }

                if (now <= _localAudioWriteUntilMs || _isMuted == reportedMuted)
                {
                    return;
                }

                _isMuted = reportedMuted;
                if (!reportedMuted)
                {
                    var actual = _mediaPlayer.Volume;
                    if (actual > 0)
                    {
                        _volume = Math.Clamp(actual, 0, 100);
                    }
                }

                notifyVolume = _volume;
                notifyMuted = _isMuted;
            }

            if (notifyVolume >= 0)
            {
                ExternalAudioChanged?.Invoke(notifyVolume, notifyMuted);
            }
        });
    }

    private void ApplyAudioOutputSettingsLocked()
    {
        if (_disposed || _mediaPlayer is null)
        {
            return;
        }

        _localAudioWriteUntilMs = Environment.TickCount64 + 350;

        if (_isMuted || _pauseAfterReloadFrame)
        {
            _mediaPlayer.Mute = true;
            _mediaPlayer.Volume = 0;
        }
        else
        {
            _mediaPlayer.Mute = false;
            _mediaPlayer.Volume = _volume;
        }
    }

    private void OnLibVlcLog(object? sender, LogEventArgs e) =>
        HandleTextRendererLog(e.Module, e.Message);

    internal void HandleTextRendererLog(string? module, string message)
    {
        if (_disposed ||
            module != "main" ||
            !message.StartsWith("using text renderer module \"", StringComparison.Ordinal))
        {
            return;
        }

        var isDummy = string.Equals(message, "using text renderer module \"tdummy\"", StringComparison.Ordinal);
        if (Interlocked.Exchange(ref _textRendererProbed, 1) == 0)
        {
            lock (_logLock)
            {
                if (!_disposed && _libVlc is { } libVlc)
                {
                    libVlc.Log -= OnLibVlcLog;
                }
            }
        }

        if (!isDummy || _disposed)
        {
            return;
        }

        _textSubtitlesUnavailable = true;
        var gen = Volatile.Read(ref _playbackId);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            MediaTracksSnapshot? tracksUpdate;
            lock (_stateLock)
            {
                if (_disposed || gen != Volatile.Read(ref _playbackId))
                {
                    return;
                }

                tracksUpdate = TryExtractTracksLocked();
            }

            if (tracksUpdate is not null)
            {
                TracksChanged?.Invoke(tracksUpdate);
            }
        });
    }

    private void OnElementaryStreamChanged(object? sender, EventArgs e)
    {
        var gen = Volatile.Read(ref _playbackId);

        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (_disposed || gen != Volatile.Read(ref _playbackId))
            {
                return;
            }

            MediaQualityInfo? qualityUpdate;
            MediaTracksSnapshot? tracksUpdate;
            lock (_stateLock)
            {
                if (_disposed || gen != Volatile.Read(ref _playbackId))
                {
                    return;
                }

                qualityUpdate = TryExtractMediaQualityLocked();
                tracksUpdate = TryExtractTracksLocked();
            }

            if (qualityUpdate is not null)
            {
                MediaQualityChanged?.Invoke(qualityUpdate);
            }

            if (tracksUpdate is not null)
            {
                TracksChanged?.Invoke(tracksUpdate);
            }
        });
    }

    private bool ShouldProbeTracksLocked()
    {
        if (_currentMedia is null || _mediaPlayer is null)
        {
            return false;
        }

        if (_restoreAudioTrackId is null && _restoreSubtitleTrackId is null &&
            (_lastTracks.AudioTracks.Count > 0 || _lastTracks.SubtitleTracks.Count > 0))
        {
            if (_desiredSubtitleTrackId is not { } desired)
            {
                return false;
            }

            var nowSpu = Environment.TickCount64;
            if (nowSpu - _lastTracksProbeTickMs < 1000)
            {
                return false;
            }

            _lastTracksProbeTickMs = nowSpu;
            try
            {
                return _mediaPlayer.Spu != desired;
            }
            catch
            {
                return false;
            }
        }

        var now = Environment.TickCount64;
        if (now - _lastTracksProbeTickMs < 1000)
        {
            return false;
        }

        _lastTracksProbeTickMs = now;
        return true;
    }

    private MediaTracksSnapshot? TryExtractTracksLocked(int? audioOverride = null, int? subtitleOverride = null)
    {
        if (_currentMedia is null || _mediaPlayer is null)
        {
            return null;
        }

        LibVLCSharp.Shared.Structures.TrackDescription[]? audioDescs;
        LibVLCSharp.Shared.Structures.TrackDescription[]? spuDescs;
        MediaTrack[]? mediaTracks;
        int activeAudio;
        int activeSpu;
        try
        {
            audioDescs = _mediaPlayer.AudioTrackDescription;
            spuDescs = _mediaPlayer.SpuDescription;
            mediaTracks = _currentMedia.Tracks;
            activeAudio = _mediaPlayer.AudioTrack;
            activeSpu = _mediaPlayer.Spu;
        }
        catch
        {
            return null;
        }

        var trackMap = new Dictionary<int, MediaTrack>();
        if (mediaTracks is not null)
        {
            foreach (var track in mediaTracks)
            {
                trackMap[track.Id] = track;
            }
        }

        var audioTracks = new List<MediaTrackOption>();
        if (audioDescs is not null)
        {
            foreach (var desc in audioDescs)
            {
                if (desc.Id < 0)
                {
                    continue;
                }

                trackMap.TryGetValue(desc.Id, out var detail);
                audioTracks.Add(BuildAudioTrackOption(desc.Id, desc.Name, detail, audioTracks.Count + 1));
            }
        }

        var subtitleTracks = new List<MediaTrackOption>();
        if (spuDescs is not null)
        {
            foreach (var desc in spuDescs)
            {
                if (desc.Id < 0)
                {
                    continue;
                }

                trackMap.TryGetValue(desc.Id, out var detail);
                subtitleTracks.Add(BuildSubtitleTrackOption(desc.Id, desc.Name, detail, subtitleTracks.Count + 1));
            }
        }

        if (subtitleTracks.Count > 0)
        {
            subtitleTracks.Insert(0, new MediaTrackOption(-1, "Off", IsOff: true));
        }

        // restore previously selected tracks after a live subtitle-style reload (by ID, or by ordinal if LibVLC renumbered streams)
        if (audioOverride is null && _restoreAudioTrackId is { } restoreAudio && audioTracks.Count > 0)
        {
            var matchedAudio = ResolveRestoredTrackId(audioTracks, restoreAudio, _restoreAudioTrackOrdinal);
            if (matchedAudio is { } targetAudio)
            {
                if (activeAudio != targetAudio && _mediaPlayer.SetAudioTrack(targetAudio))
                {
                    activeAudio = targetAudio;
                }

                _restoreAudioTrackId = null;
                _restoreAudioTrackOrdinal = null;
            }
        }

        if (subtitleOverride is null && _restoreSubtitleTrackId is { } restoreSubtitle)
        {
            if (restoreSubtitle < 0)
            {
                if (activeSpu >= 0 && _mediaPlayer.SetSpu(-1))
                {
                    activeSpu = -1;
                }

                _desiredSubtitleTrackId = -1;
                _localSubtitleWriteUntilMs = Environment.TickCount64 + 1000;
                _subtitleRestoreRetries = 3;
                _restoreSubtitleTrackId = null;
                _restoreSubtitleTrackOrdinal = null;
            }
            else if (subtitleTracks.Count > 1)
            {
                var matchedSub = ResolveRestoredTrackId(subtitleTracks, restoreSubtitle, _restoreSubtitleTrackOrdinal);
                if (matchedSub is { } targetSub)
                {
                    if (activeSpu != targetSub && _mediaPlayer.SetSpu(targetSub))
                    {
                        activeSpu = targetSub;
                    }

                    _desiredSubtitleTrackId = targetSub;
                    _localSubtitleWriteUntilMs = Environment.TickCount64 + 1000;
                    _subtitleRestoreRetries = 3;
                    _restoreSubtitleTrackId = null;
                    _restoreSubtitleTrackOrdinal = null;
                }
            }
        }

        // avoid briefly clearing track controls while a reloaded engine is still discovering streams
        if ((_restoreAudioTrackId is not null || _restoreSubtitleTrackId is not null) &&
            audioTracks.Count == 0 && subtitleTracks.Count == 0)
        {
            return null;
        }

        var resolvedAudio = audioOverride ?? activeAudio;
        if (resolvedAudio < 0 && audioTracks.Count > 0 && activeAudio >= 0)
        {
            resolvedAudio = activeAudio;
        }

        var resolvedSpu = subtitleOverride ?? activeSpu;
        if (resolvedSpu < 0 || !subtitleTracks.Exists(t => t.Id == resolvedSpu))
        {
            resolvedSpu = -1;
        }

        // keep active or user-chosen subtitles from silently turning off after async SetSpu races, seeks, or ES flushes
        if (subtitleOverride is null)
        {
            if (_desiredSubtitleTrackId is null)
            {
                if (resolvedSpu >= 0)
                {
                    _desiredSubtitleTrackId = resolvedSpu;
                    _subtitleRestoreRetries = 3;
                }
            }
            else if (_desiredSubtitleTrackId.Value is var desired &&
                     (desired == -1 || subtitleTracks.Exists(t => t.Id == desired)))
            {
                if (resolvedSpu == desired)
                {
                    _localSubtitleWriteUntilMs = 0;
                    _subtitleRestoreRetries = 3;
                }
                else
                {
                    var now = Environment.TickCount64;
                    if (now <= _localSubtitleWriteUntilMs)
                    {
                        resolvedSpu = desired;
                    }
                    else if (_subtitleRestoreRetries > 0)
                    {
                        _subtitleRestoreRetries--;
                        _localSubtitleWriteUntilMs = now + 1000;
                        try
                        {
                            _mediaPlayer.SetSpu(desired);
                        }
                        catch
                        {
                            // ignore transient LibVLC errors while re-asserting subtitle selection
                        }

                        resolvedSpu = desired;
                    }
                }
            }
        }

        var snapshot = new MediaTracksSnapshot(
            audioTracks,
            resolvedAudio,
            subtitleTracks,
            resolvedSpu,
            _textSubtitlesUnavailable);

        if (_lastTracks.ContentEquals(snapshot))
        {
            return null;
        }

        _lastTracks = snapshot;
        return snapshot;
    }

    private static int? FindTrackOrdinal(IReadOnlyList<MediaTrackOption> tracks, int? trackId)
    {
        if (trackId is not { } id || id < 0)
        {
            return null;
        }

        var ordinal = 0;
        for (var i = 0; i < tracks.Count; i++)
        {
            if (tracks[i].IsOff)
            {
                continue;
            }

            if (tracks[i].Id == id)
            {
                return ordinal;
            }

            ordinal++;
        }

        return null;
    }

    private static int? ResolveRestoredTrackId(List<MediaTrackOption> tracks, int targetId, int? targetOrdinal)
    {
        for (var i = 0; i < tracks.Count; i++)
        {
            if (!tracks[i].IsOff && tracks[i].Id == targetId)
            {
                return tracks[i].Id;
            }
        }

        if (targetOrdinal is { } wanted and >= 0)
        {
            var ordinal = 0;
            for (var i = 0; i < tracks.Count; i++)
            {
                if (tracks[i].IsOff)
                {
                    continue;
                }

                if (ordinal == wanted)
                {
                    return tracks[i].Id;
                }

                ordinal++;
            }
        }

        return null;
    }

    private static MediaTrackOption BuildAudioTrackOption(int id, string? rawName, MediaTrack detail, int ordinal)
    {
        var label = NormalizeTrackLabel(rawName, detail.Description, detail.Language, $"Audio {ordinal}");
        string? codec = null;
        string? channels = null;
        if (detail.TrackType == TrackType.Audio)
        {
            (codec, _, _) = MediaQualityInfo.ParseAudioFourCc(detail.Codec, detail.OriginalFourcc);
            channels = MediaTracksSnapshot.FormatChannels((int)detail.Data.Audio.Channels);
        }

        var suffixParts = new List<string>(2);
        if (!string.IsNullOrEmpty(codec) && !label.Contains(codec, StringComparison.OrdinalIgnoreCase))
        {
            suffixParts.Add(codec);
        }

        if (!string.IsNullOrEmpty(channels) && !label.Contains(channels, StringComparison.OrdinalIgnoreCase))
        {
            suffixParts.Add(channels);
        }

        if (suffixParts.Count > 0)
        {
            label = $"{label} · {string.Join(' ', suffixParts)}";
        }

        return new MediaTrackOption(id, label, NormalizeTrackMeta(detail.Language), codec);
    }

    private static MediaTrackOption BuildSubtitleTrackOption(int id, string? rawName, MediaTrack detail, int ordinal)
    {
        var label = NormalizeTrackLabel(rawName, detail.Description, detail.Language, $"Subtitle {ordinal}");
        string? codec = null;
        if (detail.TrackType == TrackType.Text)
        {
            codec = MediaTracksSnapshot.ParseSubtitleFourCc(detail.Codec, detail.OriginalFourcc);
        }

        if (!string.IsNullOrEmpty(codec) && !label.Contains(codec, StringComparison.OrdinalIgnoreCase))
        {
            label = $"{label} · {codec}";
        }

        return new MediaTrackOption(id, label, NormalizeTrackMeta(detail.Language), codec);
    }

    private static string NormalizeTrackLabel(string? rawName, string? description, string? language, string fallback)
    {
        var cleanName = NormalizeTrackMeta(rawName);
        var cleanDesc = NormalizeTrackMeta(description);
        var cleanLang = NormalizeTrackMeta(language);

        if (!string.IsNullOrEmpty(cleanName))
        {
            return cleanName;
        }

        if (!string.IsNullOrEmpty(cleanDesc) && !string.IsNullOrEmpty(cleanLang))
        {
            return $"{cleanDesc} [{cleanLang}]";
        }

        if (!string.IsNullOrEmpty(cleanDesc))
        {
            return cleanDesc;
        }

        if (!string.IsNullOrEmpty(cleanLang))
        {
            return $"{fallback} [{cleanLang}]";
        }

        return fallback;
    }

    private static string? NormalizeTrackMeta(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length > 120 ? trimmed[..120] : trimmed;
    }

    private void DispatchTracks(MediaTracksSnapshot snapshot, long? expectedGen = null)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (!_disposed && (expectedGen is null || expectedGen.Value == Volatile.Read(ref _playbackId)))
            {
                TracksChanged?.Invoke(snapshot);
            }
        });
    }

    private bool ShouldProbeQualityLocked()
    {
        if (_currentMedia is null)
        {
            return false;
        }

        // once we have complete quality info, avoid re-querying native track descriptors
        var complete = _lastQuality is not null &&
                       (_currentSource?.IsVideo != true || _lastQuality.VideoWidth > 0) &&
                       (!string.IsNullOrEmpty(_lastQuality.AudioCodec) || _lastQuality.IsVideo);
        if (complete)
        {
            return false;
        }

        var now = Environment.TickCount64;
        if (now - _lastQualityProbeTickMs < 1000)
        {
            return false;
        }

        _lastQualityProbeTickMs = now;
        return true;
    }

    private MediaQualityInfo? TryExtractMediaQualityLocked(int? audioTrackIdOverride = null)
    {
        if (_currentMedia is null)
        {
            return null;
        }

        MediaTrack[]? tracks;
        try
        {
            tracks = _currentMedia.Tracks;
        }
        catch
        {
            return null;
        }

        if (tracks is null || tracks.Length == 0)
        {
            return null;
        }

        var activeAudioId = audioTrackIdOverride ?? (_mediaPlayer?.AudioTrack ?? -1);
        string? videoCodec = null;
        var videoWidth = 0;
        var videoHeight = 0;
        var frameRate = 0d;
        var hasVideoTrack = false;

        string? audioCodec = null;
        bool? isLossless = null;
        var sampleRate = 0;
        var bitsPerSample = 0;
        var audioBitrateKbps = 0;
        var hasAudioTrack = false;
        var matchedActiveAudio = false;

        foreach (var track in tracks)
        {
            if (track.TrackType == TrackType.Video && !hasVideoTrack)
            {
                hasVideoTrack = true;
                videoCodec = MediaQualityInfo.ParseVideoFourCc(track.Codec, track.OriginalFourcc);
                videoWidth = (int)track.Data.Video.Width;
                videoHeight = (int)track.Data.Video.Height;
                if (track.Data.Video.FrameRateDen > 0 && track.Data.Video.FrameRateNum > 0)
                {
                    frameRate = (double)track.Data.Video.FrameRateNum / track.Data.Video.FrameRateDen;
                }
            }
            else if (track.TrackType == TrackType.Audio && (!hasAudioTrack || (activeAudioId >= 0 && track.Id == activeAudioId && !matchedActiveAudio)))
            {
                hasAudioTrack = true;
                matchedActiveAudio = activeAudioId >= 0 && track.Id == activeAudioId;
                (audioCodec, isLossless, bitsPerSample) =
                    MediaQualityInfo.ParseAudioFourCc(track.Codec, track.OriginalFourcc);
                if (audioCodec == "PCM" && _currentSource?.IsLocalFile == true)
                {
                    var ext = Path.GetExtension(_currentSource.Location).ToLowerInvariant();
                    if (ext == ".wav") audioCodec = "WAV";
                    else if (ext is ".aiff" or ".aif") audioCodec = "AIFF";
                }

                sampleRate = (int)track.Data.Audio.Rate;
                audioBitrateKbps = track.Bitrate > 0 ? (int)Math.Round(track.Bitrate / 1000.0) : 0;
            }
        }

        if (!hasVideoTrack && !hasAudioTrack)
        {
            return null;
        }

        var isVideo = _currentSource?.IsVideo == true || (hasVideoTrack && (videoWidth > 0 || videoHeight > 0));
        var extracted = new MediaQualityInfo(
            IsVideo: isVideo,
            VideoCodec: videoCodec,
            VideoWidth: videoWidth,
            VideoHeight: videoHeight,
            FrameRate: frameRate,
            AudioCodec: audioCodec,
            IsLossless: isLossless ?? MediaQualityInfo.InferLossless(audioCodec),
            SampleRateHz: sampleRate,
            BitsPerSample: bitsPerSample,
            AudioBitrateKbps: audioBitrateKbps);

        if (Equals(extracted, _lastQuality))
        {
            return null;
        }

        _lastQuality = extracted;
        return extracted;
    }

    private void DispatchError(string message)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (!_disposed)
            {
                PlaybackError?.Invoke(message);
            }
        });
    }
}
