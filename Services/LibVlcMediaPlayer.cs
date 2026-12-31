using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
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

    private readonly object _stateLock = new();
    private readonly Lock _logLock = new();
    private readonly LibVLC? _libVlc;
    private readonly MediaPlayer? _mediaPlayer;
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
    private int _subtitleScale = AppSettings.DefaultSubtitleScale;
    private int? _desiredSubtitleTrackId;
    private long _localSubtitleWriteUntilMs;
    private int _subtitleRestoreRetries;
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

    public LibVlcMediaPlayer()
    {
        try
        {
            EnsureCoreInitialized();
            _libVlc = new LibVLC("--no-metadata-network-access", "--quiet");
            if (OperatingSystem.IsLinux())
            {
                _libVlc.Log += OnLibVlcLog;
            }
            var version = typeof(LibVlcMediaPlayer).Assembly.GetName().Version!.ToString(3);
            _libVlc.SetAppId("playroom", version, "playroom");
            _libVlc.SetUserAgent("playroom", $"playroom/{version}");
            _mediaPlayer = new MediaPlayer(_libVlc);
            Frames.Attach(_mediaPlayer);

            _mediaPlayer.TimeChanged += OnTimeChanged;
            _mediaPlayer.LengthChanged += OnLengthChanged;
            _mediaPlayer.Playing += OnPlaying;
            _mediaPlayer.Buffering += OnBuffering;
            _mediaPlayer.Paused += OnPaused;
            _mediaPlayer.Stopped += OnStopped;
            _mediaPlayer.EndReached += OnEndReached;
            _mediaPlayer.EncounteredError += OnEncounteredError;
            _mediaPlayer.VolumeChanged += OnVolumeChanged;
            _mediaPlayer.Muted += OnMuted;
            _mediaPlayer.Unmuted += OnUnmuted;
            _mediaPlayer.ESAdded += OnElementaryStreamChanged;
            _mediaPlayer.ESDeleted += OnElementaryStreamChanged;
            _mediaPlayer.ESSelected += OnElementaryStreamChanged;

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

        if (!IsAvailable || _libVlc is null || _mediaPlayer is null)
        {
            DispatchError(UnavailableReason ?? "Audio engine is unavailable.");
            return false;
        }

        if (source.Kind == MediaSourceKind.LocalFile && !File.Exists(source.Location))
        {
            DispatchError($"File not found: {Path.GetFileName(source.Location)}");
            return false;
        }

        Media newMedia;
        try
        {
            newMedia = source.Kind == MediaSourceKind.LocalFile
                ? new Media(_libVlc, source.Location, FromType.FromPath)
                : new Media(_libVlc, source.Location, FromType.FromLocation);

            if (!source.IsVideo) newMedia.AddOption(":no-video");
            else
            {
                var subtitleScale = Volatile.Read(ref _subtitleScale);
                if (subtitleScale != AppSettings.DefaultSubtitleScale)
                {
                    newMedia.AddOption($":sub-text-scale={subtitleScale}");
                }
            }
            if (source.Kind == MediaSourceKind.Uri && new Uri(source.Location).IsLoopback)
            {
                // video needs a deeper loopback demux buffer to absorb chunk transit jitter without stalling
                newMedia.AddOption(source.IsVideo ? ":network-caching=1500" : ":network-caching=500");
            }
        }
        catch (Exception ex)
        {
            DispatchError($"Could not open media: {ex.Message}");
            return false;
        }

        Media? previousMedia;
        long generation;
        bool started;
        bool clearTracks;

        lock (_stateLock)
        {
            if (_disposed)
            {
                newMedia.Dispose();
                return false;
            }

            generation = Interlocked.Increment(ref _playbackId);
            _wantPlaying = true;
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
            _desiredSubtitleTrackId = null;
            _localSubtitleWriteUntilMs = 0;
            _subtitleRestoreRetries = 0;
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
                started = _mediaPlayer.Play(newMedia);
            }
            finally
            {
                _suppressStopped = false;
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
        if (_disposed || _mediaPlayer is null)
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
            if (_mediaPlayer.State is VLCState.Playing or VLCState.Buffering or VLCState.Opening)
            {
                _mediaPlayer.SetPause(true);
            }
        }
    }

    public void Resume()
    {
        if (_disposed || _mediaPlayer is null)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_disposed || _currentMedia is null)
            {
                return;
            }

            _wantPlaying = true;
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
        if (_disposed || _mediaPlayer is null)
        {
            return;
        }

        Media? previousMedia;
        bool clearTracks;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            Interlocked.Increment(ref _playbackId);
            _wantPlaying = false;
            _appliedBufferingSeq = Interlocked.Increment(ref _bufferingSeq);
            _pendingSeekMs = null;
            _startupSeekTargetMs = null;
            _startupSeekGuardUntilMs = 0;
            _isBuffering = false;
            _position = TimeSpan.Zero;
            _duration = TimeSpan.Zero;
            Volatile.Write(ref _isPlaying, false);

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

            previousMedia = _currentMedia;
            _currentMedia = null;
            _currentSource = null;
            _lastQuality = null;
            _lastQualityProbeTickMs = 0;
            clearTracks = !_lastTracks.ContentEquals(MediaTracksSnapshot.Empty);
            _lastTracks = MediaTracksSnapshot.Empty;
            _lastTracksProbeTickMs = 0;
            _desiredSubtitleTrackId = null;
            _localSubtitleWriteUntilMs = 0;
            _subtitleRestoreRetries = 0;
            Frames.Reset();
        }

        previousMedia?.Dispose();
        if (clearTracks)
        {
            DispatchTracks(MediaTracksSnapshot.Empty);
        }
    }

    public void Seek(TimeSpan position)
    {
        if (_disposed || _mediaPlayer is null)
        {
            return;
        }

        var targetMs = Math.Max(0L, (long)Math.Round(position.TotalMilliseconds));

        lock (_stateLock)
        {
            if (_disposed || _currentMedia is null || _mediaPlayer is null)
            {
                return;
            }

            _position = TimeSpan.FromMilliseconds(targetMs);
            _startupSeekTargetMs = null;
            _startupSeekGuardUntilMs = 0;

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
        var clamped = Math.Clamp(scalePercent, AppSettings.MinSubtitleScale, AppSettings.MaxSubtitleScale);
        Volatile.Write(ref _subtitleScale, clamped);
    }

    public bool SetAudioTrack(int trackId)
    {
        if (_disposed || _mediaPlayer is null || trackId < 0)
        {
            return false;
        }

        bool applied;
        long gen;
        MediaTracksSnapshot? tracksUpdate = null;
        MediaQualityInfo? qualityUpdate = null;

        lock (_stateLock)
        {
            if (_disposed || _currentMedia is null)
            {
                return false;
            }

            gen = Volatile.Read(ref _playbackId);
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
        if (_disposed || _mediaPlayer is null || trackId < -1)
        {
            return false;
        }

        bool applied;
        long gen;
        MediaTracksSnapshot? tracksUpdate = null;

        lock (_stateLock)
        {
            if (_disposed || _currentMedia is null)
            {
                return false;
            }

            gen = Volatile.Read(ref _playbackId);
            applied = _mediaPlayer.SetSpu(trackId);
            if (applied)
            {
                _desiredSubtitleTrackId = trackId;
                _localSubtitleWriteUntilMs = Environment.TickCount64 + 1000;
                _subtitleRestoreRetries = 3;
                tracksUpdate = TryExtractTracksLocked(subtitleOverride: trackId);
            }
        }

        if (tracksUpdate is not null)
        {
            DispatchTracks(tracksUpdate, gen);
        }

        return applied;
    }

    public void Dispose()
    {
        Media? mediaToDispose;
        MediaPlayer? playerToDispose;
        LibVLC? libVlcToDispose;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Interlocked.Increment(ref _playbackId);
            Volatile.Write(ref _isPlaying, false);

            mediaToDispose = _currentMedia;
            _currentMedia = null;
            playerToDispose = _mediaPlayer;
            libVlcToDispose = _libVlc;
        }

        if (playerToDispose is not null)
        {
            playerToDispose.TimeChanged -= OnTimeChanged;
            playerToDispose.LengthChanged -= OnLengthChanged;
            playerToDispose.Playing -= OnPlaying;
            playerToDispose.Buffering -= OnBuffering;
            playerToDispose.Paused -= OnPaused;
            playerToDispose.Stopped -= OnStopped;
            playerToDispose.EndReached -= OnEndReached;
            playerToDispose.EncounteredError -= OnEncounteredError;
            playerToDispose.VolumeChanged -= OnVolumeChanged;
            playerToDispose.Muted -= OnMuted;
            playerToDispose.Unmuted -= OnUnmuted;
            playerToDispose.ESAdded -= OnElementaryStreamChanged;
            playerToDispose.ESDeleted -= OnElementaryStreamChanged;
            playerToDispose.ESSelected -= OnElementaryStreamChanged;

            try
            {
                if (playerToDispose.State != VLCState.Stopped)
                {
                    playerToDispose.Stop();
                }
            }
            catch
            {
                // ignore errors during shutdown
            }

            playerToDispose.Dispose();
        }

        mediaToDispose?.Dispose();
        Frames.Reset();
        if (libVlcToDispose is not null)
        {
            Interlocked.Exchange(ref _textRendererProbed, 1);
            lock (_logLock)
            {
                libVlcToDispose.Log -= OnLibVlcLog;
                libVlcToDispose.Dispose();
            }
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
                    if (_mediaPlayer?.State is VLCState.Playing or VLCState.Buffering)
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

            lock (_stateLock)
            {
                if (_disposed || gen != Volatile.Read(ref _playbackId) || _mediaPlayer is null)
                {
                    return;
                }

                shouldPause = !_wantPlaying;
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
                if (shouldPause)
                {
                    _mediaPlayer.SetPause(true);
                }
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

                if (!buffering && !_wantPlaying && _mediaPlayer?.State is VLCState.Playing or VLCState.Buffering)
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

        if (_isMuted)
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

        if (_lastTracks.AudioTracks.Count > 0 || _lastTracks.SubtitleTracks.Count > 0)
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
