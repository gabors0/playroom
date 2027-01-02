using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>One selectable audio or caption row shown in video track menus.</summary>
public sealed class MediaTrackChoiceViewModel : ViewModelBase
{
    private bool _isSelected;

    public MediaTrackChoiceViewModel(int id, string label, bool isSelected, bool isOff, ICommand selectCommand)
    {
        Id = id;
        Label = label;
        _isSelected = isSelected;
        IsOff = isOff;
        SelectCommand = selectCommand;
    }

    public int Id { get; }
    public string Label { get; }
    public bool IsOff { get; }
    public ICommand SelectCommand { get; }

    public bool IsSelected
    {
        get => _isSelected;
        internal set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>
/// Controls local audio playback over the room queue via IMediaPlayer (LibVLCSharp at runtime).
/// </summary>
public sealed class PlayerViewModel : ViewModelBase, IDisposable
{
    // going back within this many seconds jumps to the previous track instead of restarting
    private const double RestartThresholdSeconds = 3;
    private const double DefaultVolume = 50;

    // ignores stale LibVLC TimeChanged callbacks right after a user seek
    private const long SeekGuardMilliseconds = 350;

    private readonly ObservableCollection<QueueTrackViewModel> _queue;
    private readonly IMediaPlayer _mediaPlayer;
    private readonly Action<Action> _dispatchToUi;

    private bool _isSeeking;
    private bool _isUpdatingPositionFromPlayer;
    private bool _isUpdatingVolumeFromPlayer;
    private bool _hasLoadedCurrentTrack;
    private long _seekGuardUntilMs;
    private bool _disposed;
    private volatile int _loadVersion;
    private long _soloStateVersion;

    private RoomSession? _session;
    private Playback? _roomPlayback;
    private CancellationTokenSource? _pendingStart;
    private long _nextCorrectionMs;
    private int _syncCorrectionCount;
    private SyncCorrectionInfo? _lastSyncCorrection;
    private readonly long[] _recentAutoCorrectionTicks = new long[8];
    private int _recentAutoCorrectionCursor;
    private int _recentAutoCorrectionFilled;
    private int _consecutiveDriftCorrections;
    private long _lastAutoCorrectionDriftMs;
    private long _videoKeyframeDriftFloorMs;

    // debounce and watchdog timings for real stall detection (configurable in headless tests)
    internal int PreparingDebounceMs { get; set; } = 450;
    internal int EngineBufferingDebounceMs { get; set; } = 400;
    internal int PositionStallMs { get; set; } = 1200;
    internal int BufferDisplayIntervalMs { get; set; } = 250;
    internal int ManualSeekStallGraceMs { get; set; } = 1500;

    private readonly DispatcherTimer _bufferingTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private bool _isBuffering;
    private string _roomWaitingText = string.Empty;
    private double _bufferedPosition;
    private long _lastBufferUpdateMs;
    private long _lastBufferingClearedMs;
    private long _preparingSinceMs;
    private bool _engineBuffering;
    private long _engineBufferingSinceMs;
    private long _lastProgressTickMs;
    private int _lastObservedVideoFrames;
    private int _engineBufferingStartFrames;
    private TimeSpan _lastObservedEnginePosition;
    private bool _hasObservedEnginePosition;
    // longest gap between position reports that still counts as normal playback
    private const long PositionReportMs = 1000;
    private PositionReport? _positionReport;
    private long _manualSeekSuppressUntilMs;
    private int _stallCount;
    private long _totalStalledMs;
    private long _activeStallStartTickMs;
    private StallEventInfo? _lastStall;
    private MediaQualityInfo? _fileQuality;
    private MediaQualityInfo? _engineQuality;
    private int _qualityVersion;
    private string _mediaQualityText = string.Empty;
    private int _activeAudioTrackId = -1;
    private int _activeSubtitleTrackId = -1;
    private int _lastSelectedSubtitleTrackId = -1;
    private bool _hasExplicitSubtitleChoice;
    private SubtitleRestorePreference? _pendingSubtitleRestore;
    private bool _textSubtitlesUnavailable;

    private sealed record SubtitleRestorePreference(int? TrackOrdinal, string? Label, bool ExplicitOff);

    // solo playback never reaches a room, so it reports the local member's own actions here
    internal event Action<PlaybackActivityKind, long>? SoloActivity;

    private void ReportSoloActivity(PlaybackActivityKind kind, long positionMs) =>
        SoloActivity?.Invoke(kind, Math.Max(0, positionMs));

    internal RoomSession? Session
    {
        get => _session;
        set
        {
            CancelStart();
            _roomPlayback = null;
            _syncCorrectionCount = 0;
            _lastSyncCorrection = null;
            ClearRecentAutoCorrections();
            _consecutiveDriftCorrections = 0;
            _lastAutoCorrectionDriftMs = 0;
            _videoKeyframeDriftFloorMs = 0;
            ResetBufferingState();
            ResetStallHistory();
            _session = value;
            RefreshBufferedPosition(force: true);
        }
    }

    private readonly RelayCommand _playPauseCommand;
    private readonly RelayCommand _nextCommand;
    private readonly RelayCommand _previousCommand;

    public PlayerViewModel(
        ObservableCollection<QueueTrackViewModel> queue,
        IMediaPlayer mediaPlayer,
        Action<Action>? dispatchToUi = null)
    {
        _queue = queue;
        _mediaPlayer = mediaPlayer;
        _dispatchToUi = dispatchToUi ?? (action => Dispatcher.UIThread.Post(action));
        _queue.CollectionChanged += OnQueueCollectionChanged;

        _mediaPlayer.PositionChanged += OnMediaPositionChanged;
        _mediaPlayer.DurationChanged += OnMediaDurationChanged;
        _mediaPlayer.PlaybackStateChanged += OnMediaPlaybackStateChanged;
        _mediaPlayer.BufferingChanged += OnMediaBufferingChanged;
        _mediaPlayer.MediaEnded += OnMediaEnded;
        _mediaPlayer.PlaybackError += OnMediaPlaybackError;
        _mediaPlayer.ExternalAudioChanged += OnMediaExternalAudioChanged;
        _mediaPlayer.MediaQualityChanged += OnMediaQualityChanged;
        _mediaPlayer.TracksChanged += OnMediaTracksChanged;

        _bufferingTimer.Tick += (_, _) => EvaluateBuffering();

        _mediaPlayer.SetVolume((int)Math.Round(_volume));
        _mediaPlayer.SetMute(IsVolumeOff);

        _playPauseCommand = new RelayCommand(PlayPause, CanUseTransport);
        _nextCommand = new RelayCommand(Next, CanUseTransport);
        _previousCommand = new RelayCommand(Previous, CanUseTransport);
        PlayPauseCommand = _playPauseCommand;
        NextCommand = _nextCommand;
        PreviousCommand = _previousCommand;
        ToggleMuteCommand = new RelayCommand(ToggleMute);
        ToggleSubtitlesCommand = new RelayCommand(ToggleSubtitles);
    }

    public event Action<string>? ErrorOccurred;

    // raised whenever playback jumps to a new position (user seek, OS seek, or room sync correction)
    public event Action<TimeSpan>? Seeked;

    public ICommand PlayPauseCommand { get; }

    public ICommand NextCommand { get; }

    public ICommand PreviousCommand { get; }

    public ICommand ToggleMuteCommand { get; }

    public ICommand ToggleSubtitlesCommand { get; }

    public ObservableCollection<MediaTrackChoiceViewModel> AudioTracks { get; } = new();

    public ObservableCollection<MediaTrackChoiceViewModel> SubtitleTracks { get; } = new();

    public bool HasMultipleAudioTracks => AudioTracks.Count > 1;

    public bool HasSubtitleTracks => SubtitleTracks.Count > 1;

    public bool AreSubtitlesActive => _activeSubtitleTrackId >= 0;

    public bool TextSubtitlesUnavailable => _textSubtitlesUnavailable;

    public string AudioTrackTooltip
    {
        get
        {
            var active = AudioTracks.FirstOrDefault(t => t.IsSelected);
            return active is not null ? $"Audio track · {active.Label}" : "Audio track";
        }
    }

    public string SubtitleTrackTooltip
    {
        get
        {
            var active = SubtitleTracks.FirstOrDefault(t => t.IsSelected);
            return active is not null ? $"Captions (C) · {active.Label}" : "Captions (C)";
        }
    }

    public bool IsEngineAvailable => _mediaPlayer.IsAvailable;
    public string EngineWarning => _mediaPlayer.UnavailableReason ?? "Media playback is unavailable.";

    // the track loaded in the player
    private QueueTrackViewModel? _currentTrack;

    public QueueTrackViewModel? CurrentTrack
    {
        get => _currentTrack;
        private set
        {
            var previous = _currentTrack;

            if (!SetProperty(ref _currentTrack, value))
            {
                return;
            }

            if (previous is not null)
            {
                previous.IsCurrent = false;
            }

            if (value is not null)
            {
                value.IsCurrent = true;
            }

            var wasUpdating = _isUpdatingPositionFromPlayer;
            _isUpdatingPositionFromPlayer = true;
            try
            {
                _position = 0;
                _hasLoadedCurrentTrack = false;
                _syncCorrectionCount = 0;
                _lastSyncCorrection = null;
                OnPropertyChanged(nameof(HasCurrentTrack));
                OnPropertyChanged(nameof(HasVideo));
                // reset the thumb before a shorter range can write a clamped position back
                OnPropertyChanged(nameof(Position));
                OnPropertyChanged(nameof(SeekPosition));
                OnPropertyChanged(nameof(DurationSeconds));
                OnPropertyChanged(nameof(SeekMaximum));
                OnPropertyChanged(nameof(TimeText));
                OnPropertyChanged(nameof(NowPlayingText));
                OnPropertyChanged(nameof(PlaybackStateText));
            }
            finally
            {
                _isUpdatingPositionFromPlayer = wasUpdating;
            }

            ResetBufferingState();
            ResetStallHistory();
            RefreshBufferedPosition(force: true);
            RefreshTrackQuality(value);
            ClearTracks();
            NotifyTransportCommandsChanged();
        }
    }

    private bool CanUseTransport() => _queue.Count > 0 || CurrentTrack is not null;

    private void OnQueueCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        NotifyTransportCommandsChanged();

    private void NotifyTransportCommandsChanged()
    {
        _playPauseCommand.NotifyCanExecuteChanged();
        _nextCommand.NotifyCanExecuteChanged();
        _previousCommand.NotifyCanExecuteChanged();
    }

    public bool HasCurrentTrack => CurrentTrack is not null;
    public bool HasVideo => CurrentTrack?.Source.IsVideo == true;
    internal bool HasNextReadyTrack => CurrentTrack is not null && FindReadyTrack(CurrentIndex + 1, 1) is not null;
    internal bool HasAnyReadyTrack => FindReadyTrack(0, 1) is not null;

    private bool _isPlaying;

    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (SetProperty(ref _isPlaying, value))
            {
                if (!value)
                {
                    ResetBufferingState();
                }
                else
                {
                    UpdateBufferingTimer();
                }
            }
        }
    }

    // true when playback should be running but is stalled waiting for data or a slow start
    public bool IsBuffering
    {
        get => _isBuffering;
        private set
        {
            if (SetProperty(ref _isBuffering, value))
            {
                var now = Environment.TickCount64;
                if (value)
                {
                    TryBeginStallRecord(now);
                }
                else
                {
                    _lastBufferingClearedMs = now;
                    EndStallRecord(now);
                }

                OnPropertyChanged(nameof(NowPlayingText));
                OnPropertyChanged(nameof(PlaybackStateText));
            }
        }
    }

    // playback position in seconds, two-way bound to the seek bar
    private double _position;

    public double Position
    {
        get => _position;
        set
        {
            if (CurrentTrack == null) return;
            var max = DurationSeconds > 0 ? DurationSeconds : Math.Max(value, 0);
            var clamped = Math.Clamp(value, 0, max);

            if (!SetProperty(ref _position, clamped))
            {
                return;
            }

            OnPropertyChanged(nameof(SeekPosition));
            OnPropertyChanged(nameof(TimeText));

            if (!_isUpdatingPositionFromPlayer && !_isSeeking && CanCommitSeek)
            {
                CommitSeek(clamped);
            }
        }
    }

    // slider-bound position; stays at 0 when track duration is unknown so RangeBase cannot coerce Position back to 1s
    public double SeekPosition
    {
        get => DurationSeconds > 0 ? Position : 0;
        set
        {
            if (DurationSeconds > 0)
            {
                Position = value;
            }
        }
    }

    public double DurationSeconds => CurrentTrack?.Duration.TotalSeconds ?? 0;

    // seek bar range; never 0 so the empty bar keeps its thumb on the left
    public double SeekMaximum => Math.Max(DurationSeconds, 1);

    // approximate end of the contiguous buffered range from the playhead, in seconds
    public double BufferedPosition
    {
        get => _bufferedPosition;
        private set => SetProperty(ref _bufferedPosition, value);
    }

    internal void RefreshBufferedPosition(bool force = false)
    {
        if (CurrentTrack is null || DurationSeconds <= 0)
        {
            _lastBufferUpdateMs = 0;
            BufferedPosition = 0;
            return;
        }

        var now = Environment.TickCount64;
        if (!force && BufferDisplayIntervalMs > 0 && now - _lastBufferUpdateMs < BufferDisplayIntervalMs)
        {
            return;
        }

        double next;
        if (!CurrentTrack.IsRemote)
        {
            next = DurationSeconds;
        }
        else if (Session is { } session)
        {
            next = session.Media.GetBufferedEndSeconds(CurrentTrack.FileId, _position, DurationSeconds);
        }
        else
        {
            next = 0;
        }

        _lastBufferUpdateMs = now;
        var clamped = Math.Clamp(next, 0, SeekMaximum);
        if (force || Math.Abs(clamped - _bufferedPosition) >= 0.1 || clamped >= DurationSeconds || clamped <= _position)
        {
            BufferedPosition = clamped;
        }
    }

    public string TimeText =>
        $"{QueueTrackViewModel.FormatTime(TimeSpan.FromSeconds(Math.Floor(Position)))} / " +
        $"{(CurrentTrack is null ? "0:00" : CurrentTrack.DurationText)}";

    // room-wide auto-pause banner set by the host when waiting for buffering members
    internal string RoomWaitingText
    {
        get => _roomWaitingText;
        set
        {
            if (SetProperty(ref _roomWaitingText, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(NowPlayingText));
                OnPropertyChanged(nameof(PlaybackStateText));
            }
        }
    }

    // what playback is waiting for, if anything; the song title is shown elsewhere
    public string PlaybackStateText => CurrentTrack is null ? string.Empty
        : !string.IsNullOrEmpty(_roomWaitingText) ? _roomWaitingText
        : IsBuffering ? "Buffering"
        : _pendingStart is not null ? "Preparing"
        : string.Empty;

    public string NowPlayingText => PlaybackStateText is { Length: > 0 } state
        ? $"{state} · {CurrentTrack!.DisplayTitle}"
        : CurrentTrack?.DisplayTitle ?? string.Empty;

    public string MediaQualityText
    {
        get => _mediaQualityText;
        private set => SetProperty(ref _mediaQualityText, value);
    }

    // local volume, 0 to 100; not synced to the room
    private double _volume = DefaultVolume;
    private double _volumeBeforeMute = DefaultVolume;
    private bool _isMuted;

    public double Volume
    {
        get => _volume;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 100);

            if (clamped <= 0)
            {
                if (_volume > 0)
                {
                    _volumeBeforeMute = _volume;
                }

                var changed = SetProperty(ref _volume, 0);
                var muteChanged = SetProperty(ref _isMuted, true, nameof(IsMuted));

                if (changed || muteChanged)
                {
                    if (!_isUpdatingVolumeFromPlayer)
                    {
                        ApplyVolumeToEngine();
                    }

                    NotifyVolumeDerivedProperties();
                }

                return;
            }

            _volumeBeforeMute = clamped;
            var volumeChanged = SetProperty(ref _volume, clamped);
            var unmuteChanged = SetProperty(ref _isMuted, false, nameof(IsMuted));

            if (volumeChanged || unmuteChanged)
            {
                if (!_isUpdatingVolumeFromPlayer)
                {
                    ApplyVolumeToEngine();
                }

                NotifyVolumeDerivedProperties();
            }
        }
    }

    public bool IsMuted => _isMuted;

    public bool IsVolumeOff => _isMuted || _volume <= 0;

    public bool IsVolumeLow => !IsVolumeOff && _volume < 50;

    public bool IsVolumeHigh => !IsVolumeOff && _volume >= 50;

    public string VolumeText => $"{Volume:0}%";

    public string MuteTooltip => IsVolumeOff ? "Unmute (M)" : "Mute (M)";

    public void ToggleMute()
    {
        if (IsVolumeOff)
        {
            var restored = _volumeBeforeMute >= 5 ? _volumeBeforeMute : DefaultVolume;
            _volume = restored;
            _isMuted = false;
        }
        else
        {
            _volumeBeforeMute = _volume;
            _volume = 0;
            _isMuted = true;
        }

        ApplyVolumeToEngine();
        OnPropertyChanged(nameof(Volume));
        OnPropertyChanged(nameof(IsMuted));
        NotifyVolumeDerivedProperties();
    }

    public void AdjustVolume(double delta)
    {
        Volume = Math.Clamp(Volume + delta, 0, 100);
    }

    public void SeekBy(double deltaSeconds)
    {
        if (CurrentTrack is null || DurationSeconds <= 0)
        {
            return;
        }

        Position = Math.Clamp(Position + deltaSeconds, 0, DurationSeconds);
    }

    // pauses player writes to Position while the user is dragging the seek thumb
    public void BeginSeek()
    {
        _isSeeking = true;
        ResetBufferingState();
    }

    public void EndSeek()
    {
        if (!_isSeeking)
        {
            return;
        }

        _isSeeking = false;

        if (CanCommitSeek)
        {
            CommitSeek(_position);
        }

        UpdateBufferingTimer();
    }

    // starts a specific ready track from the queue, or toggles pause if it is already loaded
    public bool PlayTrack(QueueTrackViewModel track)
    {
        if (!track.IsReady)
        {
            return false;
        }

        if (ReferenceEquals(CurrentTrack, track))
        {
            PlayPause();
            return true;
        }

        if (Session is not null)
        {
            Session.Request(new(RoomAction.Play, track.Id));
            return true;
        }

        if (LoadAndPlayTrack(track))
        {
            ReportSoloActivity(PlaybackActivityKind.Play, 0);
        }

        return true;
    }

    // apply host decisions without sending them back through the UI commands
    internal void ApplyPlayback(Playback state)
    {
        var track = _queue.FirstOrDefault(item => item.Id == state.TrackId);
        if (track is null || Session is not { } session)
        {
            Stop();
            return;
        }

        var hadPendingStart = _pendingStart is not null;
        CancelStart();
        _loadVersion++;
        _isSeeking = false;
        _nextCorrectionMs = 0;
        _consecutiveDriftCorrections = 0;
        _lastAutoCorrectionDriftMs = 0;
        _videoKeyframeDriftFloorMs = 0;
        var sameTrack = ReferenceEquals(CurrentTrack, track);
        var sameVideoSource = sameTrack ||
            (CurrentTrack is { Source.IsVideo: true } current &&
             track.Source.IsVideo &&
             state.PositionMs > 0 &&
             string.Equals(current.Title, track.Title, StringComparison.Ordinal) &&
             string.Equals(current.Artist, track.Artist, StringComparison.Ordinal));
        var wasPaused = _roomPlayback is { Playing: false } previous && previous.TrackId == state.TrackId;
        var enginePositionMs = EstimateEnginePositionMs();
        var resume = wasPaused && _roomPlayback?.PositionMs == state.PositionMs;
        _roomPlayback = state;
        if (!sameVideoSource)
        {
            _pendingSubtitleRestore = null;
        }

        if (_hasLoadedCurrentTrack)
        {
            if (!sameTrack || (IsPlaying && !_mediaPlayer.IsPlaying && !hadPendingStart))
            {
                if (sameVideoSource)
                {
                    _pendingSubtitleRestore = CaptureSubtitlePreference();
                }

                _mediaPlayer.Stop();
                _hasLoadedCurrentTrack = false;
            }
            else if (_mediaPlayer.IsPlaying || hadPendingStart)
            {
                _mediaPlayer.Pause();
                _positionReport = null;
            }
        }

        CurrentTrack = track;
        IsPlaying = state.Playing;
        ResetBufferingState();
        SetPositionFromPlayer(PlaybackSync.Position(state, session.Sync.NowMs, track.Duration) / 1000d);
        RefreshBufferedPosition(force: true);
        if (!state.Playing)
        {
            // seeking a paused track updates its engine without starting playback
            var drift = (long)_mediaPlayer.Position.TotalMilliseconds - state.PositionMs;
            var pausedSeek = wasPaused && !resume;
            if (_hasLoadedCurrentTrack && (pausedSeek || PlaybackSync.NeedsCorrection(drift, true)))
            {
                SeekEngine(Position);
                // a small pause-time alignment (e.g. ~250 ms between VLC position ticks) is normal, not a drift fault
                if (!pausedSeek && PlaybackSync.NeedsCorrection(enginePositionMs - state.PositionMs, onCommand: false))
                {
                    RecordSyncCorrection(enginePositionMs - state.PositionMs, manual: false, countAsAutoDrift: false);
                }
            }
            else if (!_hasLoadedCurrentTrack)
            {
                Seeked?.Invoke(TimeSpan.FromSeconds(Position));
            }

            if (!track.IsRemote || state.PositionMs == 0)
            {
                return;
            }
        }

        _pendingStart = new CancellationTokenSource();
        _preparingSinceMs = state.Playing ? Environment.TickCount64 : 0;
        UpdateBufferingTimer();
        OnPropertyChanged(nameof(NowPlayingText));
        OnPropertyChanged(nameof(PlaybackStateText));
        _ = PreparePlaybackAsync(session, state, track, resume, _pendingStart);
    }

    private async Task PreparePlaybackAsync(RoomSession session, Playback state, QueueTrackViewModel track,
        bool resume, CancellationTokenSource pending)
    {
        try
        {
            var target = await session.Sync.PrepareAsync(state, track.Duration, pending.Token);
            if (pending.IsCancellationRequested)
            {
                return;
            }

            _pendingStart = null;
            _preparingSinceMs = 0;
            OnPropertyChanged(nameof(NowPlayingText));
            OnPropertyChanged(nameof(PlaybackStateText));
            if (!state.Playing)
            {
                // a paused seek can warm its range without starting the decoder
                ResetBufferingState();
                return;
            }

            if (!_hasLoadedCurrentTrack)
            {
                if (!LoadAndPlayTrack(track, TimeSpan.FromMilliseconds(target)))
                {
                    IsPlaying = false;
                    if (session.IsHost)
                    {
                        session.Request(new(RoomAction.Failed, track.Id));
                    }
                }

                return;
            }

            var drift = (long)_mediaPlayer.Position.TotalMilliseconds - target;
            if (!resume || PlaybackSync.NeedsCorrection(drift, onCommand: true))
            {
                SeekEngine(target / 1000d);
                if (resume && PlaybackSync.NeedsCorrection(drift, onCommand: false))
                {
                    RecordSyncCorrection(drift, manual: false, countAsAutoDrift: false);
                }
            }

            SetPositionFromPlayer(target / 1000d);
            ResetBufferingState();
            _mediaPlayer.Resume();
            UpdateBufferingTimer();
        }
        catch (Exception ex) when (RoomMedia.IsTransferError(ex))
        {
            if (!pending.IsCancellationRequested)
            {
                _pendingStart = null;
                _preparingSinceMs = 0;
                ResetBufferingState();
                OnPropertyChanged(nameof(NowPlayingText));
                OnPropertyChanged(nameof(PlaybackStateText));
                if (!state.Playing)
                {
                    // retry the optional prefetch on resume
                    return;
                }

                IsPlaying = false;
                ErrorOccurred?.Invoke("Could not buffer this track. Check the original file and uploader.");
                if (session.IsHost)
                {
                    session.Request(new(RoomAction.Failed, track.Id));
                }
            }
        }
        finally
        {
            pending.Dispose();
        }
    }

    private void CancelStart()
    {
        var pending = _pendingStart;
        _pendingStart = null;
        _preparingSinceMs = 0;
        pending?.Cancel();
        if (pending is not null)
        {
            if (!_hasLoadedCurrentTrack)
            {
                IsBuffering = false;
            }

            UpdateBufferingTimer();
            OnPropertyChanged(nameof(NowPlayingText));
            OnPropertyChanged(nameof(PlaybackStateText));
        }
    }

    // locally realigns playback with the host timeline regardless of drift thresholds
    internal bool SyncNow()
    {
        if (Session is not { } session || _roomPlayback is not { } state || CurrentTrack is null ||
            state.TrackId != CurrentTrack.Id)
        {
            return false;
        }

        if (_pendingStart is not null)
        {
            return true;
        }

        var expectedMs = PlaybackSync.Position(state, session.Sync.NowMs, CurrentTrack.Duration);
        var targetSeconds = expectedMs / 1000d;
        _consecutiveDriftCorrections = 0;
        _lastAutoCorrectionDriftMs = 0;
        _videoKeyframeDriftFloorMs = 0;
        var currentLocalMs = _hasLoadedCurrentTrack
            ? (state.Playing ? EstimateEnginePositionMs() : (long)_mediaPlayer.Position.TotalMilliseconds)
            : (long)Math.Round(Position * 1000);
        if (CurrentTrack.IsRemote && (!_hasLoadedCurrentTrack || Math.Abs(currentLocalMs - expectedMs) > 5000))
        {
            session.Media.SetPositionHint(CurrentTrack.FileId, TimeSpan.FromMilliseconds(expectedMs),
                CurrentTrack.Duration);
        }

        if (!state.Playing)
        {
            if (_hasLoadedCurrentTrack)
            {
                if (_mediaPlayer.IsPlaying)
                {
                    _mediaPlayer.Pause();
                }

                SeekEngine(targetSeconds);
            }

            IsPlaying = false;
            SetPositionFromPlayer(targetSeconds);
            RefreshBufferedPosition(force: true);
            RecordSyncCorrection(currentLocalMs - expectedMs, manual: true);
            return true;
        }

        if (!_hasLoadedCurrentTrack)
        {
            ApplyPlayback(state);
            return true;
        }

        _nextCorrectionMs = Environment.TickCount64 + 2000;
        SeekEngine(targetSeconds);
        SetPositionFromPlayer(targetSeconds);
        if (!_mediaPlayer.IsPlaying)
        {
            _mediaPlayer.Resume();
        }

        IsPlaying = true;
        RecordSyncCorrection(currentLocalMs - expectedMs, manual: true);
        return true;
    }

    // reads live playback alignment counters for the sync details panel
    internal PlaybackSyncSnapshot GetSyncSnapshot(QueueTrackViewModel? track)
    {
        if (track is null || !ReferenceEquals(track, CurrentTrack))
        {
            return PlaybackSyncSnapshot.Empty;
        }

        var stalls = new StallSummary(_stallCount, _totalStalledMs, _activeStallStartTickMs > 0, _lastStall);
        if (Session is not { } session || _roomPlayback is not { } state || state.TrackId != track.Id)
        {
            return new PlaybackSyncSnapshot(
                IsCurrentTrack: true,
                HasTimeline: false,
                IsPlaying: IsPlaying,
                IsPreparing: _pendingStart is not null,
                HasLoadedEngine: _hasLoadedCurrentTrack,
                ExpectedPositionMs: null,
                LocalPositionMs: (long)Math.Round(Position * 1000),
                DriftMs: null,
                CorrectionCount: _syncCorrectionCount,
                LastCorrection: _lastSyncCorrection,
                Stalls: stalls,
                RecentAutoCorrectionCount: CountRecentAutoCorrections(Environment.TickCount64));
        }

        var expectedMs = PlaybackSync.Position(state, session.Sync.NowMs, track.Duration);
        var localMs = _hasLoadedCurrentTrack
            ? EstimateEnginePositionMs()
            : (long)Math.Round(Position * 1000);
        long? driftMs = _hasLoadedCurrentTrack && _pendingStart is null ? localMs - expectedMs : null;
        return new PlaybackSyncSnapshot(
            IsCurrentTrack: true,
            HasTimeline: true,
            IsPlaying: state.Playing,
            IsPreparing: _pendingStart is not null,
            HasLoadedEngine: _hasLoadedCurrentTrack,
            ExpectedPositionMs: expectedMs,
            LocalPositionMs: localMs,
            DriftMs: driftMs,
            CorrectionCount: _syncCorrectionCount,
            LastCorrection: _lastSyncCorrection,
            Stalls: stalls,
            RecentAutoCorrectionCount: CountRecentAutoCorrections(Environment.TickCount64));
    }

    private void RecordSyncCorrection(long driftMs, bool manual, bool countAsAutoDrift = true)
    {
        var now = Environment.TickCount64;
        _syncCorrectionCount++;
        _lastSyncCorrection = new SyncCorrectionInfo(driftMs, now, manual);
        if (!manual && countAsAutoDrift)
        {
            _recentAutoCorrectionTicks[_recentAutoCorrectionCursor] = now;
            _recentAutoCorrectionCursor = (_recentAutoCorrectionCursor + 1) % _recentAutoCorrectionTicks.Length;
            if (_recentAutoCorrectionFilled < _recentAutoCorrectionTicks.Length)
            {
                _recentAutoCorrectionFilled++;
            }
        }
    }

    private int CountRecentAutoCorrections(long nowMs)
    {
        var count = 0;
        for (var i = 0; i < _recentAutoCorrectionFilled; i++)
        {
            var tick = _recentAutoCorrectionTicks[i];
            if (tick > 0 && nowMs >= tick && nowMs - tick <= 60_000)
            {
                count++;
            }
        }

        return count;
    }

    private void ClearRecentAutoCorrections()
    {
        Array.Clear(_recentAutoCorrectionTicks);
        _recentAutoCorrectionCursor = 0;
        _recentAutoCorrectionFilled = 0;
    }

    // records real playback stalls even while Sync details is closed, excluding start prep, manual seeks and pauses
    private void TryBeginStallRecord(long now)
    {
        if (CurrentTrack is not { } track || !IsPlaying || _isSeeking || _pendingStart is not null ||
            !_hasLoadedCurrentTrack || now < _manualSeekSuppressUntilMs || _activeStallStartTickMs > 0)
        {
            return;
        }

        var enginePosMs = (long)Math.Max(0, _mediaPlayer.Position.TotalMilliseconds);
        var posMs = enginePosMs > 0
            ? enginePosMs
            : (long)Math.Max(0, Math.Round(Position * 1000));
        var posSec = posMs / 1000d;
        var durSec = DurationSeconds;
        var transfer = Session is { } session
            ? session.Media.GetTransferSnapshot(track.FileId, now, posSec, durSec)
            : null;
        var isLocal = !track.IsRemote || transfer?.Source == TransferSourceKind.Local;
        var bufferedSec = isLocal
            ? Math.Max(0, durSec - posSec)
            : transfer?.BufferedAheadSeconds ?? 0;
        var bufferedBytes = transfer?.BufferedAheadBytes ?? 0;

        _stallCount++;
        _activeStallStartTickMs = now;
        _lastStall = new StallEventInfo(
            AtTickMs: now,
            PlaybackPositionMs: posMs,
            DurationMs: 0,
            IsActive: true,
            IsLocal: isLocal,
            BufferedAheadSeconds: bufferedSec,
            BufferedAheadBytes: bufferedBytes,
            IsReadAheadWindowFull: isLocal || transfer?.IsReadAheadWindowFull == true,
            ReachedEnd: isLocal || transfer?.ReachedEnd == true,
            RecentBytesPerSecond: transfer?.RecentBytesPerSecond ?? 0,
            FetchLatencyMs: transfer?.RecentLatencyMs ?? transfer?.LastLatencyMs,
            RecentFailures: transfer?.RecentFailures ?? 0,
            RecentTimeouts: transfer?.RecentTimeouts ?? 0);
    }

    private void EndStallRecord(long now)
    {
        if (_activeStallStartTickMs <= 0)
        {
            return;
        }

        var durationMs = Math.Max(0, now - _activeStallStartTickMs);
        _totalStalledMs += durationMs;
        if (_lastStall is { } active)
        {
            _lastStall = active with { DurationMs = durationMs, IsActive = false };
        }

        _activeStallStartTickMs = 0;
    }

    private void ResetStallHistory()
    {
        _stallCount = 0;
        _totalStalledMs = 0;
        _activeStallStartTickMs = 0;
        _lastStall = null;
        _manualSeekSuppressUntilMs = 0;
    }

    internal void ReplaceLocalVideo(QueueTrackViewModel replacement)
    {
        var position = Position;
        var playing = IsPlaying;
        _pendingSubtitleRestore = CaptureSubtitlePreference();
        _mediaPlayer.Stop();
        CurrentTrack = replacement;
        SetPositionFromPlayer(position);
        if (playing) LoadAndPlayTrack(replacement, TimeSpan.FromSeconds(position));
    }

    // called when a track is removed from the queue
    public void OnTrackRemoved(QueueTrackViewModel track)
    {
        if (ReferenceEquals(CurrentTrack, track))
        {
            Stop();
        }
    }

    // unloads the current track, used when leaving a room or reaching the end of the queue
    public void Stop()
    {
        CancelStart();
        _roomPlayback = null;
        _syncCorrectionCount = 0;
        _lastSyncCorrection = null;
        ClearRecentAutoCorrections();
        _loadVersion++;
        Interlocked.Increment(ref _soloStateVersion);
        _isSeeking = false;
        _hasLoadedCurrentTrack = false;
        _pendingSubtitleRestore = null;
        _positionReport = null;
        _nextCorrectionMs = 0;
        _consecutiveDriftCorrections = 0;
        _lastAutoCorrectionDriftMs = 0;
        _videoKeyframeDriftFloorMs = 0;
        ResetBufferingState();
        ResetStallHistory();
        _mediaPlayer.Stop();
        IsPlaying = false;
        CurrentTrack = null;
        ClearTracks();
    }

    public bool SelectAudioTrack(int trackId)
    {
        if (_disposed || CurrentTrack is null || trackId < 0)
        {
            return false;
        }

        if (!_mediaPlayer.SetAudioTrack(trackId))
        {
            return false;
        }

        // give the decoder a brief settle window so switching audio tracks does not trigger a drift seek
        _nextCorrectionMs = Math.Max(_nextCorrectionMs, Environment.TickCount64 + 1500);
        _activeAudioTrackId = trackId;
        foreach (var item in AudioTracks)
        {
            item.IsSelected = item.Id == trackId;
        }

        OnPropertyChanged(nameof(AudioTrackTooltip));
        return true;
    }

    public bool SelectSubtitleTrack(int trackId)
    {
        if (_disposed || CurrentTrack is null || trackId < -1)
        {
            return false;
        }

        if (!_mediaPlayer.SetSubtitleTrack(trackId))
        {
            return false;
        }

        _activeSubtitleTrackId = trackId;
        _hasExplicitSubtitleChoice = true;
        _pendingSubtitleRestore = null;
        if (trackId >= 0)
        {
            _lastSelectedSubtitleTrackId = trackId;
        }

        foreach (var item in SubtitleTracks)
        {
            item.IsSelected = item.Id == trackId;
        }

        OnPropertyChanged(nameof(AreSubtitlesActive));
        OnPropertyChanged(nameof(SubtitleTrackTooltip));
        return true;
    }

    public void SetSubtitleScale(int scalePercent)
    {
        var clamped = Math.Clamp(scalePercent, AppSettings.MinSubtitleScale, AppSettings.MaxSubtitleScale);
        _mediaPlayer.SetSubtitleScale(clamped);
    }

    public void SetSubtitleStyle(SubtitleStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        _mediaPlayer.SetSubtitleStyle(style.Normalize());
    }

    public void ToggleSubtitles()
    {
        if (!HasSubtitleTracks)
        {
            return;
        }

        if (AreSubtitlesActive)
        {
            SelectSubtitleTrack(-1);
            return;
        }

        var preferred = _lastSelectedSubtitleTrackId >= 0
            ? SubtitleTracks.FirstOrDefault(t => !t.IsOff && t.Id == _lastSelectedSubtitleTrackId)
            : null;
        var next = preferred ?? SubtitleTracks.FirstOrDefault(t => !t.IsOff);
        if (next is not null)
        {
            SelectSubtitleTrack(next.Id);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _bufferingTimer.Stop();
        CancelStart();
        _queue.CollectionChanged -= OnQueueCollectionChanged;

        _mediaPlayer.PositionChanged -= OnMediaPositionChanged;
        _mediaPlayer.DurationChanged -= OnMediaDurationChanged;
        _mediaPlayer.PlaybackStateChanged -= OnMediaPlaybackStateChanged;
        _mediaPlayer.BufferingChanged -= OnMediaBufferingChanged;
        _mediaPlayer.MediaEnded -= OnMediaEnded;
        _mediaPlayer.PlaybackError -= OnMediaPlaybackError;
        _mediaPlayer.ExternalAudioChanged -= OnMediaExternalAudioChanged;
        _mediaPlayer.MediaQualityChanged -= OnMediaQualityChanged;
        _mediaPlayer.TracksChanged -= OnMediaTracksChanged;

        _mediaPlayer.Dispose();
    }

    private void ApplyVolumeToEngine()
    {
        _mediaPlayer.SetVolume((int)Math.Round(_volume));
        _mediaPlayer.SetMute(IsVolumeOff);
    }

    private bool CanCommitSeek => CurrentTrack is not null && (_hasLoadedCurrentTrack || Session is not null);

    private void CommitSeek(double targetSeconds)
    {
        _manualSeekSuppressUntilMs = Environment.TickCount64 + ManualSeekStallGraceMs;
        ResetBufferingState();
        if (Session is not null)
        {
            Session.Request(new(RoomAction.Seek, CurrentTrack!.Id, PositionMs: (long)(targetSeconds * 1000)));
            return;
        }

        var fromMs = EstimateEnginePositionMs();
        var toMs = (long)(targetSeconds * 1000);
        SeekEngine(targetSeconds);
        ReportSoloActivity(toMs >= fromMs ? PlaybackActivityKind.SeekForward : PlaybackActivityKind.SeekBackward, toMs);
    }

    // LibVLC reports its position only every 250 to 500 ms, so add the time played since the last report
    private long EstimateEnginePositionMs()
    {
        var position = _mediaPlayer.Position;
        var positionMs = (long)position.TotalMilliseconds;
        if (!_mediaPlayer.IsPlaying || _positionReport is not { } report || report.Position != position)
        {
            // paused, or moved by a seek that has not been reported yet
            return positionMs;
        }

        // an engine that went quiet is stalled and must show up as falling behind
        var age = Environment.TickCount64 - report.AtTickMs;
        return age is >= 0 and <= PositionReportMs ? positionMs + age : positionMs;
    }

    /// <summary>Engine position together with the moment it was reported.</summary>
    private sealed record PositionReport(TimeSpan Position, long AtTickMs);

    private void SeekEngine(double targetSeconds)
    {
        var clamped = Math.Max(0, targetSeconds);
        _seekGuardUntilMs = Environment.TickCount64 + SeekGuardMilliseconds;
        _positionReport = null;
        ResetBufferingState();
        var position = TimeSpan.FromSeconds(clamped);
        _mediaPlayer.Seek(position);
        Seeked?.Invoke(position);
        RefreshBufferedPosition(force: true);
        UpdateBufferingTimer();
    }

    private void NotifyVolumeDerivedProperties()
    {
        OnPropertyChanged(nameof(VolumeText));
        OnPropertyChanged(nameof(IsVolumeOff));
        OnPropertyChanged(nameof(IsVolumeLow));
        OnPropertyChanged(nameof(IsVolumeHigh));
        OnPropertyChanged(nameof(MuteTooltip));
    }

    private int CurrentIndex => CurrentTrack is null ? -1 : _queue.IndexOf(CurrentTrack);

    // explicit start/resume without toggling pause when already playing
    public void Play()
    {
        if (IsPlaying)
        {
            return;
        }

        PlayPause();
    }

    // explicit pause without starting playback when already paused or stopped
    public void Pause()
    {
        if (!IsPlaying)
        {
            // convert an auto-pause into a manual pause so auto-resume will not undo it
            if (Session is not null && !string.IsNullOrEmpty(_roomWaitingText))
            {
                Session.Request(new(RoomAction.Pause));
            }

            return;
        }

        PlayPause();
    }

    private void PlayPause()
    {
        if (Session is not null)
        {
            Session.Request(new(IsPlaying ? RoomAction.Pause : RoomAction.Resume));
            return;
        }

        if (IsPlaying)
        {
            Interlocked.Increment(ref _soloStateVersion);
            _mediaPlayer.Pause();
            IsPlaying = false;
            ReportSoloActivity(PlaybackActivityKind.Pause, (long)(_position * 1000));
            return;
        }

        if (CurrentTrack is null)
        {
            var firstReady = FindReadyTrack(0, 1);

            if (firstReady is not null && LoadAndPlayTrack(firstReady))
            {
                ReportSoloActivity(PlaybackActivityKind.Play, 0);
            }

            return;
        }

        if (_hasLoadedCurrentTrack)
        {
            Interlocked.Increment(ref _soloStateVersion);
            ResetBufferingState();
            _mediaPlayer.Resume();
            IsPlaying = true;
            UpdateBufferingTimer();
            ReportSoloActivity(PlaybackActivityKind.Resume, (long)(_position * 1000));
        }
        else
        {
            var startPosition = _position > 0 ? TimeSpan.FromSeconds(_position) : (TimeSpan?)null;
            if (LoadAndPlayTrack(CurrentTrack, startPosition))
            {
                ReportSoloActivity(PlaybackActivityKind.Resume, (long)(_position * 1000));
            }
        }
    }

    private void Next()
    {
        if (Session is not null)
        {
            Session.Request(new(RoomAction.Next));
            return;
        }

        var nextTrack = FindReadyTrack(CurrentIndex + 1, 1);
        SkipTo(nextTrack);
        if (nextTrack is not null)
        {
            ReportSoloActivity(PlaybackActivityKind.Next, 0);
        }
    }

    private void Previous()
    {
        if (Session is not null)
        {
            Session.Request(new(RoomAction.Previous));
            return;
        }

        if (CurrentTrack is null)
        {
            return;
        }

        var previousTrack = FindReadyTrack(CurrentIndex - 1, -1);

        if (Position > RestartThresholdSeconds || previousTrack is null)
        {
            Position = 0;
            ReportSoloActivity(PlaybackActivityKind.Previous, 0);
            return;
        }

        SkipTo(previousTrack);
        ReportSoloActivity(PlaybackActivityKind.Previous, 0);
    }

    // loads a track, keeping the play/pause state; stops at the end of the queue
    private void SkipTo(QueueTrackViewModel? track)
    {
        if (track is null)
        {
            Stop();
            return;
        }

        if (IsPlaying)
        {
            LoadAndPlayTrack(track);
        }
        else
        {
            _mediaPlayer.Stop();
            CurrentTrack = track;
        }
    }

    private bool LoadAndPlayTrack(QueueTrackViewModel track, TimeSpan? startPosition = null)
    {
        if (!_mediaPlayer.IsAvailable)
        {
            ErrorOccurred?.Invoke(_mediaPlayer.UnavailableReason ?? "Audio engine is unavailable.");
            return false;
        }

        _loadVersion++;
        Interlocked.Increment(ref _soloStateVersion);
        _seekGuardUntilMs = startPosition is { TotalMilliseconds: > 0 }
            ? Environment.TickCount64 + SeekGuardMilliseconds
            : 0;
        _positionReport = null;
        CurrentTrack = track;
        ApplyVolumeToEngine();

        if (startPosition is { } start)
        {
            SetPositionFromPlayer(start.TotalSeconds);
        }

        var started = _mediaPlayer.Play(track.Source, startPosition);

        if (!started)
        {
            _hasLoadedCurrentTrack = false;
            ResetBufferingState();
            IsPlaying = false;
            return false;
        }

        _hasLoadedCurrentTrack = true;
        ResetBufferingState();
        IsPlaying = true;
        UpdateBufferingTimer();
        if (startPosition is { TotalMilliseconds: > 0 } startedAt)
        {
            Seeked?.Invoke(startedAt);
        }

        return true;
    }

    private void SetPositionFromPlayer(double seconds)
    {
        var wasUpdating = _isUpdatingPositionFromPlayer;
        _isUpdatingPositionFromPlayer = true;
        try
        {
            Position = seconds;
        }
        finally
        {
            _isUpdatingPositionFromPlayer = wasUpdating;
        }
    }

    // walks the queue from start in the given direction, skipping tracks still downloading
    private QueueTrackViewModel? FindReadyTrack(int start, int direction)
    {
        for (var index = start; index >= 0 && index < _queue.Count; index += direction)
        {
            if (_queue[index].IsReady)
            {
                return _queue[index];
            }
        }

        return null;
    }

    private void OnMediaPositionChanged(TimeSpan position)
    {
        var version = _loadVersion;
        var measured = Environment.TickCount64;
        _positionReport = new(position, measured);
        _dispatchToUi(() =>
        {
            if (_disposed || version != _loadVersion || !_hasLoadedCurrentTrack || CurrentTrack is null ||
                _isSeeking || _pendingStart is not null || (Session is not null && !IsPlaying))
            {
                return;
            }

            if (measured < _seekGuardUntilMs)
            {
                return;
            }

            if (!_hasObservedEnginePosition)
            {
                _lastObservedEnginePosition = position;
                _hasObservedEnginePosition = true;
                // receiving the first post-seek/start timestamp means the engine is alive; clear stale buffering flags
                _lastProgressTickMs = measured;
                if (_engineBuffering)
                {
                    _engineBuffering = false;
                    _engineBufferingSinceMs = 0;
                }

                if (IsBuffering)
                {
                    IsBuffering = false;
                }
            }
            else if (Math.Abs((position - _lastObservedEnginePosition).TotalMilliseconds) >= 25)
            {
                _lastObservedEnginePosition = position;
                _lastProgressTickMs = measured;
                if (_engineBuffering)
                {
                    _engineBuffering = false;
                    _engineBufferingSinceMs = 0;
                }

                if (IsBuffering)
                {
                    IsBuffering = false;
                }
            }

            // compare the engine at callback time, before any UI dispatcher delay
            if (Session is { } session && _roomPlayback is { Playing: true } state && measured >= _nextCorrectionMs)
            {
                var expected = PlaybackSync.Position(state, measured + session.Clock.OffsetMs, CurrentTrack.Duration);
                var drift = (long)position.TotalMilliseconds - expected;
                var absDrift = Math.Abs(drift);
                if (absDrift < 250)
                {
                    _consecutiveDriftCorrections = 0;
                    _lastAutoCorrectionDriftMs = 0;
                    _videoKeyframeDriftFloorMs = 0;
                }
                else if (PlaybackSync.NeedsCorrection(drift, onCommand: false))
                {
                    // movies with multi-second keyframe intervals cannot seek within 750 ms; stop thrashing once keyframe granularity is hit
                    if (CurrentTrack.Source.IsVideo)
                    {
                        if (_videoKeyframeDriftFloorMs > 0)
                        {
                            var retriggerMs = Math.Max(5000L, _videoKeyframeDriftFloorMs + 1500L);
                            if (absDrift <= retriggerMs)
                            {
                                SetPositionFromPlayer(position.TotalSeconds);
                                return;
                            }

                            _videoKeyframeDriftFloorMs = 0;
                            _consecutiveDriftCorrections = 0;
                        }
                        else if (_consecutiveDriftCorrections > 0 && absDrift <= 10_500 &&
                            (_consecutiveDriftCorrections >= 2 || absDrift >= _lastAutoCorrectionDriftMs / 2))
                        {
                            _videoKeyframeDriftFloorMs = absDrift;
                            SetPositionFromPlayer(position.TotalSeconds);
                            return;
                        }
                    }

                    // avoid flushing the decoder while buffering or right after a stall clears
                    if (IsBuffering || measured - _lastBufferingClearedMs < 2000)
                    {
                        SetPositionFromPlayer(position.TotalSeconds);
                        return;
                    }

                    var targetMs = PlaybackSync.Position(state, session.Sync.NowMs, CurrentTrack.Duration);
                    // skip seeking into uncached remote data, which would flush the decoder and cause another stall
                    if (CurrentTrack.IsRemote && !session.Media.HasBufferedAhead(CurrentTrack.FileId,
                            TimeSpan.FromMilliseconds(targetMs), CurrentTrack.Duration, requiredSeconds: 1.5,
                            currentPosition: position))
                    {
                        SetPositionFromPlayer(position.TotalSeconds);
                        return;
                    }

                    // a local correction never issues a seek to the other members; back off if repeated seeks don't settle
                    var cooldownMs = _consecutiveDriftCorrections switch
                    {
                        0 => 2000L,
                        1 => 4000L,
                        2 => 8000L,
                        _ => 15000L,
                    };
                    _consecutiveDriftCorrections++;
                    _lastAutoCorrectionDriftMs = absDrift;
                    _nextCorrectionMs = Environment.TickCount64 + cooldownMs;
                    var target = targetMs / 1000d;
                    SeekEngine(target);
                    SetPositionFromPlayer(target);
                    RecordSyncCorrection(drift, manual: false);
                    return;
                }
            }

            SetPositionFromPlayer(position.TotalSeconds);
            RefreshBufferedPosition(force: false);
        });
    }

    private void OnMediaDurationChanged(TimeSpan duration)
    {
        var version = _loadVersion;
        _dispatchToUi(() =>
        {
            if (_disposed || version != _loadVersion || CurrentTrack is null || duration <= TimeSpan.Zero)
            {
                return;
            }

            if (CurrentTrack.Duration <= TimeSpan.Zero ||
                Math.Abs((CurrentTrack.Duration - duration).TotalMilliseconds) >= 250)
            {
                var wasUpdating = _isUpdatingPositionFromPlayer;
                _isUpdatingPositionFromPlayer = true;
                try
                {
                    CurrentTrack.Duration = duration;
                    OnPropertyChanged(nameof(DurationSeconds));
                    OnPropertyChanged(nameof(SeekMaximum));
                    OnPropertyChanged(nameof(SeekPosition));
                    OnPropertyChanged(nameof(TimeText));
                }
                finally
                {
                    _isUpdatingPositionFromPlayer = wasUpdating;
                }

                RefreshBufferedPosition(force: true);
            }
        });
    }

    private void OnMediaPlaybackStateChanged(bool isPlaying)
    {
        var version = _loadVersion;
        var stateVersion = Volatile.Read(ref _soloStateVersion);
        _dispatchToUi(() =>
        {
            if (_disposed || version != _loadVersion || stateVersion != Volatile.Read(ref _soloStateVersion) ||
                Session is not null || CurrentTrack is null)
            {
                return;
            }

            IsPlaying = isPlaying;
        });
    }

    private void OnMediaBufferingChanged(bool buffering)
    {
        var version = _loadVersion;
        _dispatchToUi(() =>
        {
            if (_disposed || version != _loadVersion || CurrentTrack is null || !IsPlaying || _isSeeking)
            {
                return;
            }

            if (buffering)
            {
                if (!_engineBuffering)
                {
                    _engineBuffering = true;
                    _engineBufferingSinceMs = Environment.TickCount64;
                    _engineBufferingStartFrames = _mediaPlayer.VideoFrameCount;
                }

                UpdateBufferingTimer();
            }
            else
            {
                _engineBuffering = false;
                _engineBufferingSinceMs = 0;
                _lastProgressTickMs = Environment.TickCount64;
                EvaluateBuffering();
            }
        });
    }

    internal void EvaluateBuffering()
    {
        if (_disposed || CurrentTrack is null || !IsPlaying || _isSeeking)
        {
            IsBuffering = false;
            UpdateBufferingTimer();
            return;
        }

        var now = Environment.TickCount64;
        if (_pendingStart is not null)
        {
            IsBuffering = _preparingSinceMs > 0 && now - _preparingSinceMs >= PreparingDebounceMs;
            return;
        }

        // if video frames are actively rendering, the decoder is playing smoothly even if LibVLC delays TimeChanged or Buffering(100%)
        if (CurrentTrack.Source.IsVideo)
        {
            var frames = _mediaPlayer.VideoFrameCount;
            if (frames > _lastObservedVideoFrames)
            {
                _lastObservedVideoFrames = frames;
                _lastProgressTickMs = now;
                if (_engineBuffering && frames - _engineBufferingStartFrames >= 2)
                {
                    _engineBuffering = false;
                    _engineBufferingSinceMs = 0;
                }
            }
        }

        var engineStalled = _engineBuffering && _engineBufferingSinceMs > 0 &&
            now - _engineBufferingSinceMs >= EngineBufferingDebounceMs;
        var positionStalled = _hasLoadedCurrentTrack && _lastProgressTickMs > 0 &&
            now - _lastProgressTickMs >= PositionStallMs;
        IsBuffering = engineStalled || positionStalled;
    }

    private void ResetBufferingState()
    {
        _engineBuffering = false;
        _engineBufferingSinceMs = 0;
        _hasObservedEnginePosition = false;
        _lastObservedEnginePosition = TimeSpan.Zero;
        _lastProgressTickMs = Environment.TickCount64;
        _lastObservedVideoFrames = _mediaPlayer.VideoFrameCount;
        _engineBufferingStartFrames = _lastObservedVideoFrames;
        IsBuffering = false;
        UpdateBufferingTimer();
    }

    private void UpdateBufferingTimer()
    {
        var active = !_disposed && CurrentTrack is not null && IsPlaying && !_isSeeking &&
            (_pendingStart is not null || _hasLoadedCurrentTrack);
        if (active && !_bufferingTimer.IsEnabled)
        {
            _bufferingTimer.Start();
        }
        else if (!active && _bufferingTimer.IsEnabled)
        {
            _bufferingTimer.Stop();
        }
    }

    private void OnMediaEnded()
    {
        var version = _loadVersion;
        _dispatchToUi(() =>
        {
            if (_disposed || version != _loadVersion || CurrentTrack is null || !_hasLoadedCurrentTrack ||
                _pendingStart is not null || Session is not null && !IsPlaying)
            {
                return;
            }

            ResetBufferingState();
            if (Session is not null)
            {
                _hasLoadedCurrentTrack = false;
                if (Session.IsHost)
                {
                    Session.Request(new(RoomAction.Ended, CurrentTrack.Id));
                }

                return;
            }

            var nextTrack = FindReadyTrack(CurrentIndex + 1, 1);

            if (nextTrack is null)
            {
                Stop();
            }
            else
            {
                LoadAndPlayTrack(nextTrack);
            }
        });
    }

    private void OnMediaExternalAudioChanged(int volume, bool isMuted)
    {
        _dispatchToUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            var clamped = Math.Clamp(volume, 0, 100);
            var needsEngineRestore = false;

            var wasUpdating = _isUpdatingVolumeFromPlayer;
            _isUpdatingVolumeFromPlayer = true;
            try
            {
                if (isMuted)
                {
                    if (clamped > 0)
                    {
                        _volumeBeforeMute = clamped;
                    }
                    else if (_volume > 0)
                    {
                        _volumeBeforeMute = _volume;
                    }

                    var volChanged = SetProperty(ref _volume, 0, nameof(Volume));
                    var muteChanged = SetProperty(ref _isMuted, true, nameof(IsMuted));
                    if (volChanged || muteChanged)
                    {
                        NotifyVolumeDerivedProperties();
                    }
                }
                else if (clamped <= 0)
                {
                    if (_isMuted)
                    {
                        // unmuted from OS mixer after an in-app mute zeroed LibVLC volume
                        var restored = _volumeBeforeMute >= 5 ? _volumeBeforeMute : DefaultVolume;
                        _volume = restored;
                        _isMuted = false;
                        needsEngineRestore = true;
                        OnPropertyChanged(nameof(Volume));
                        OnPropertyChanged(nameof(IsMuted));
                        NotifyVolumeDerivedProperties();
                    }
                    else
                    {
                        if (_volume > 0)
                        {
                            _volumeBeforeMute = _volume;
                        }

                        var volChanged = SetProperty(ref _volume, 0, nameof(Volume));
                        var muteChanged = SetProperty(ref _isMuted, true, nameof(IsMuted));
                        if (volChanged || muteChanged)
                        {
                            NotifyVolumeDerivedProperties();
                        }
                    }
                }
                else
                {
                    _volumeBeforeMute = clamped;
                    var volChanged = SetProperty(ref _volume, clamped, nameof(Volume));
                    var muteChanged = SetProperty(ref _isMuted, false, nameof(IsMuted));
                    if (volChanged || muteChanged)
                    {
                        NotifyVolumeDerivedProperties();
                    }
                }
            }
            finally
            {
                _isUpdatingVolumeFromPlayer = wasUpdating;
            }

            if (needsEngineRestore)
            {
                ApplyVolumeToEngine();
            }
        });
    }

    private void RefreshTrackQuality(QueueTrackViewModel? track)
    {
        var version = Interlocked.Increment(ref _qualityVersion);
        _fileQuality = null;
        _engineQuality = null;
        UpdateMediaQualityText();

        if (track is null || !track.Source.IsLocalFile)
        {
            return;
        }

        var path = track.Source.Location;
        _ = Task.Run(() =>
        {
            var info = AudioMetadataReader.ReadQuality(path);
            if (info is null || _disposed || version != Volatile.Read(ref _qualityVersion))
            {
                return;
            }

            _dispatchToUi(() =>
            {
                if (_disposed || version != Volatile.Read(ref _qualityVersion))
                {
                    return;
                }

                _fileQuality = info;
                UpdateMediaQualityText();
            });
        });
    }

    private void OnMediaQualityChanged(MediaQualityInfo? quality)
    {
        var version = _loadVersion;
        _dispatchToUi(() =>
        {
            if (_disposed || version != _loadVersion || CurrentTrack is null)
            {
                return;
            }

            _engineQuality = quality;
            UpdateMediaQualityText();
        });
    }

    private void OnMediaTracksChanged(MediaTracksSnapshot snapshot)
    {
        var version = _loadVersion;
        _dispatchToUi(() =>
        {
            if (_disposed || version != _loadVersion || CurrentTrack is null)
            {
                return;
            }

            ApplyTracksSnapshot(snapshot);
        });
    }

    private void ClearTracks()
    {
        var hadAudio = AudioTracks.Count > 0;
        var hadSubtitles = SubtitleTracks.Count > 0;
        var wasSubActive = _activeSubtitleTrackId >= 0;
        var wasUnavailable = _textSubtitlesUnavailable;

        AudioTracks.Clear();
        SubtitleTracks.Clear();
        _activeAudioTrackId = -1;
        _activeSubtitleTrackId = -1;
        _lastSelectedSubtitleTrackId = -1;
        _hasExplicitSubtitleChoice = false;
        _textSubtitlesUnavailable = false;

        if (hadAudio)
        {
            OnPropertyChanged(nameof(HasMultipleAudioTracks));
            OnPropertyChanged(nameof(AudioTrackTooltip));
        }

        if (hadSubtitles || wasSubActive)
        {
            OnPropertyChanged(nameof(HasSubtitleTracks));
            OnPropertyChanged(nameof(AreSubtitlesActive));
            OnPropertyChanged(nameof(SubtitleTrackTooltip));
        }

        if (wasUnavailable)
        {
            OnPropertyChanged(nameof(TextSubtitlesUnavailable));
        }
    }

    private void ApplyTracksSnapshot(MediaTracksSnapshot snapshot)
    {
        var audioHints = CurrentTrack?.AudioTrackHints;
        var useAudioHints = audioHints is not null && audioHints.Count == snapshot.AudioTracks.Count;

        AudioTracks.Clear();
        for (var i = 0; i < snapshot.AudioTracks.Count; i++)
        {
            var option = snapshot.AudioTracks[i];
            var label = useAudioHints ? audioHints![i] : option.Label;
            var id = option.Id;
            AudioTracks.Add(new MediaTrackChoiceViewModel(
                id,
                label,
                isSelected: id == snapshot.ActiveAudioTrackId,
                isOff: false,
                selectCommand: new RelayCommand(() => SelectAudioTrack(id))));
        }

        var subtitleHints = CurrentTrack?.SubtitleTrackHints;
        var realSubtitleCount = snapshot.SubtitleTracks.Count(t => !t.IsOff);
        var useSubtitleHints = subtitleHints is not null && subtitleHints.Count == realSubtitleCount;

        SubtitleTracks.Clear();
        var realIndex = 0;
        foreach (var option in snapshot.SubtitleTracks)
        {
            var label = !option.IsOff && useSubtitleHints ? subtitleHints![realIndex++] : option.Label;
            var id = option.Id;
            SubtitleTracks.Add(new MediaTrackChoiceViewModel(
                id,
                label,
                isSelected: id == snapshot.ActiveSubtitleTrackId,
                isOff: option.IsOff,
                selectCommand: new RelayCommand(() => SelectSubtitleTrack(id))));
        }

        _activeAudioTrackId = snapshot.ActiveAudioTrackId;
        _activeSubtitleTrackId = snapshot.ActiveSubtitleTrackId;
        if (_activeSubtitleTrackId >= 0)
        {
            _lastSelectedSubtitleTrackId = _activeSubtitleTrackId;
        }

        _textSubtitlesUnavailable = snapshot.TextSubtitlesUnavailable;

        OnPropertyChanged(nameof(HasMultipleAudioTracks));
        OnPropertyChanged(nameof(HasSubtitleTracks));
        OnPropertyChanged(nameof(AreSubtitlesActive));
        OnPropertyChanged(nameof(TextSubtitlesUnavailable));
        OnPropertyChanged(nameof(AudioTrackTooltip));
        OnPropertyChanged(nameof(SubtitleTrackTooltip));

        if (_pendingSubtitleRestore is { } restore && SubtitleTracks.Count > 1)
        {
            _pendingSubtitleRestore = null;
            if (restore.ExplicitOff)
            {
                if (_activeSubtitleTrackId >= 0)
                {
                    SelectSubtitleTrack(-1);
                }
            }
            else
            {
                var realTracks = SubtitleTracks.Where(t => !t.IsOff).ToList();
                var target = (!string.IsNullOrEmpty(restore.Label)
                                 ? realTracks.FirstOrDefault(t => string.Equals(t.Label, restore.Label, StringComparison.OrdinalIgnoreCase))
                                 : null)
                             ?? (restore.TrackOrdinal is >= 0 and var ordinal && ordinal < realTracks.Count
                                 ? realTracks[ordinal]
                                 : realTracks.FirstOrDefault());
                if (target is not null && target.Id != _activeSubtitleTrackId)
                {
                    SelectSubtitleTrack(target.Id);
                }
            }
        }
    }

    private SubtitleRestorePreference? CaptureSubtitlePreference()
    {
        if (_activeSubtitleTrackId >= 0)
        {
            var realTracks = SubtitleTracks.Where(t => !t.IsOff).ToList();
            var ordinal = realTracks.FindIndex(t => t.Id == _activeSubtitleTrackId);
            var label = ordinal >= 0 ? realTracks[ordinal].Label : null;
            return new SubtitleRestorePreference(ordinal >= 0 ? ordinal : null, label, ExplicitOff: false);
        }

        return _hasExplicitSubtitleChoice
            ? new SubtitleRestorePreference(null, null, ExplicitOff: true)
            : null;
    }

    private void UpdateMediaQualityText()
    {
        var combined = _engineQuality is not null
            ? _engineQuality.Merge(_fileQuality)
            : _fileQuality;
        MediaQualityText = combined?.FormatSummary() ?? string.Empty;
    }

    private void OnMediaPlaybackError(string message)
    {
        var version = _loadVersion;
        _dispatchToUi(() =>
        {
            if (_disposed || version != _loadVersion)
            {
                return;
            }

            _hasLoadedCurrentTrack = false;
            ResetBufferingState();
            IsPlaying = false;
            ErrorOccurred?.Invoke(message);
            if (Session?.IsHost == true && CurrentTrack is not null)
            {
                Session.Request(new(RoomAction.Failed, CurrentTrack.Id));
            }
        });
    }
}
