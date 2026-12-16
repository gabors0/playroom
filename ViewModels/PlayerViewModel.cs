using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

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
    private bool _hasLoadedCurrentTrack;
    private long _seekGuardUntilMs;
    private bool _disposed;
    private volatile int _loadVersion;

    internal RoomSession? Session { get; set; }

    public PlayerViewModel(
        ObservableCollection<QueueTrackViewModel> queue,
        IMediaPlayer mediaPlayer,
        Action<Action>? dispatchToUi = null)
    {
        _queue = queue;
        _mediaPlayer = mediaPlayer;
        _dispatchToUi = dispatchToUi ?? (action => Dispatcher.UIThread.Post(action));

        _mediaPlayer.PositionChanged += OnMediaPositionChanged;
        _mediaPlayer.DurationChanged += OnMediaDurationChanged;
        _mediaPlayer.PlaybackStateChanged += OnMediaPlaybackStateChanged;
        _mediaPlayer.MediaEnded += OnMediaEnded;
        _mediaPlayer.PlaybackError += OnMediaPlaybackError;

        _mediaPlayer.SetVolume((int)Math.Round(_volume));
        _mediaPlayer.SetMute(IsVolumeOff);

        PlayPauseCommand = new RelayCommand(PlayPause);
        NextCommand = new RelayCommand(Next);
        PreviousCommand = new RelayCommand(Previous);
        ToggleMuteCommand = new RelayCommand(ToggleMute);
    }

    public event Action<string>? ErrorOccurred;

    public ICommand PlayPauseCommand { get; }

    public ICommand NextCommand { get; }

    public ICommand PreviousCommand { get; }

    public ICommand ToggleMuteCommand { get; }

    public bool IsEngineAvailable => _mediaPlayer.IsAvailable;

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
                OnPropertyChanged(nameof(HasCurrentTrack));
                OnPropertyChanged(nameof(Position));
                OnPropertyChanged(nameof(DurationSeconds));
                OnPropertyChanged(nameof(SeekMaximum));
                OnPropertyChanged(nameof(TimeText));
                OnPropertyChanged(nameof(NowPlayingText));
            }
            finally
            {
                _isUpdatingPositionFromPlayer = wasUpdating;
            }
        }
    }

    public bool HasCurrentTrack => CurrentTrack is not null;

    private bool _isPlaying;

    public bool IsPlaying
    {
        get => _isPlaying;
        private set => SetProperty(ref _isPlaying, value);
    }

    // playback position in seconds, two-way bound to the seek bar
    private double _position;

    public double Position
    {
        get => _position;
        set
        {
            var max = DurationSeconds > 0 ? DurationSeconds : Math.Max(value, 0);
            var clamped = Math.Clamp(value, 0, max);

            if (!SetProperty(ref _position, clamped))
            {
                return;
            }

            OnPropertyChanged(nameof(TimeText));

            if (!_isUpdatingPositionFromPlayer && !_isSeeking && CanCommitSeek)
            {
                CommitSeek(clamped);
            }
        }
    }

    public double DurationSeconds => CurrentTrack?.Duration.TotalSeconds ?? 0;

    // seek bar range; never 0 so the empty bar keeps its thumb on the left
    public double SeekMaximum => Math.Max(DurationSeconds, 1);

    public string TimeText =>
        $"{QueueTrackViewModel.FormatTime(TimeSpan.FromSeconds(Math.Floor(Position)))} / " +
        $"{(CurrentTrack is null ? "0:00" : CurrentTrack.DurationText)}";

    public string NowPlayingText => CurrentTrack?.DisplayTitle ?? string.Empty;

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
                    ApplyVolumeToEngine();
                    NotifyVolumeDerivedProperties();
                }

                return;
            }

            _volumeBeforeMute = clamped;
            var volumeChanged = SetProperty(ref _volume, clamped);
            var unmuteChanged = SetProperty(ref _isMuted, false, nameof(IsMuted));

            if (volumeChanged || unmuteChanged)
            {
                ApplyVolumeToEngine();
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
    public void BeginSeek() => _isSeeking = true;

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

        LoadAndPlayTrack(track);
        return true;
    }

    // apply host decisions without sending them back through the UI commands
    internal void ApplyPlayback(Playback state)
    {
        var track = _queue.FirstOrDefault(item => item.Id == state.TrackId);
        if (track is null)
        {
            Stop();
            return;
        }

        _isSeeking = false;
        var position = TimeSpan.FromMilliseconds(state.PositionNow());
        if (track.Duration > TimeSpan.Zero && position > track.Duration)
        {
            position = track.Duration;
        }

        if (!state.Playing)
        {
            // a late join or skip while paused must never start sound
            if (_hasLoadedCurrentTrack && CurrentTrack == track && _mediaPlayer.IsPlaying)
            {
                _mediaPlayer.Pause();
            }
            else if (_hasLoadedCurrentTrack && (CurrentTrack != track || IsPlaying))
            {
                _loadVersion++;
                _mediaPlayer.Stop();
                _hasLoadedCurrentTrack = false;
            }

            CurrentTrack = track;
            IsPlaying = false;
            SetPositionFromPlayer(position.TotalSeconds);
            return;
        }

        if (CurrentTrack != track || !_hasLoadedCurrentTrack)
        {
            if (!LoadAndPlayTrack(track, position) && Session?.Kind == RoomConnectionKind.Hosting)
            {
                Session.Request(new(RoomAction.Failed, track.Id));
            }
        }
        else
        {
            SeekEngine(position.TotalSeconds);
            SetPositionFromPlayer(position.TotalSeconds);
            if (!IsPlaying)
            {
                _mediaPlayer.Resume();
                IsPlaying = true;
            }
        }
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
        _loadVersion++;
        _isSeeking = false;
        _hasLoadedCurrentTrack = false;
        _mediaPlayer.Stop();
        IsPlaying = false;
        CurrentTrack = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _mediaPlayer.PositionChanged -= OnMediaPositionChanged;
        _mediaPlayer.DurationChanged -= OnMediaDurationChanged;
        _mediaPlayer.PlaybackStateChanged -= OnMediaPlaybackStateChanged;
        _mediaPlayer.MediaEnded -= OnMediaEnded;
        _mediaPlayer.PlaybackError -= OnMediaPlaybackError;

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
        if (Session is not null)
        {
            Session.Request(new(RoomAction.Seek, CurrentTrack!.Id, PositionMs: (long)(targetSeconds * 1000)));
            return;
        }

        SeekEngine(targetSeconds);
    }

    private void SeekEngine(double targetSeconds)
    {
        _seekGuardUntilMs = Environment.TickCount64 + SeekGuardMilliseconds;
        _mediaPlayer.Seek(TimeSpan.FromSeconds(Math.Max(0, targetSeconds)));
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

    private void PlayPause()
    {
        if (Session is not null)
        {
            Session.Request(new(IsPlaying ? RoomAction.Pause : RoomAction.Resume));
            return;
        }

        if (IsPlaying)
        {
            _mediaPlayer.Pause();
            IsPlaying = false;
            return;
        }

        if (CurrentTrack is null)
        {
            var firstReady = FindReadyTrack(0, 1);

            if (firstReady is not null)
            {
                LoadAndPlayTrack(firstReady);
            }

            return;
        }

        if (_hasLoadedCurrentTrack)
        {
            _mediaPlayer.Resume();
            IsPlaying = true;
        }
        else
        {
            var startPosition = _position > 0 ? TimeSpan.FromSeconds(_position) : (TimeSpan?)null;
            LoadAndPlayTrack(CurrentTrack, startPosition);
        }
    }

    private void Next()
    {
        if (Session is not null)
        {
            Session.Request(new(RoomAction.Next));
            return;
        }

        SkipTo(FindReadyTrack(CurrentIndex + 1, 1));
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
            return;
        }

        SkipTo(previousTrack);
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
        _seekGuardUntilMs = 0;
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
            IsPlaying = false;
            return false;
        }

        _hasLoadedCurrentTrack = true;
        IsPlaying = true;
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
        _dispatchToUi(() =>
        {
            if (_disposed || version != _loadVersion || !_hasLoadedCurrentTrack || CurrentTrack is null ||
                _isSeeking || (Session is not null && !IsPlaying))
            {
                return;
            }

            if (Environment.TickCount64 < _seekGuardUntilMs)
            {
                return;
            }

            SetPositionFromPlayer(position.TotalSeconds);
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
                    OnPropertyChanged(nameof(TimeText));
                }
                finally
                {
                    _isUpdatingPositionFromPlayer = wasUpdating;
                }
            }
        });
    }

    private void OnMediaPlaybackStateChanged(bool isPlaying)
    {
        var version = _loadVersion;
        _dispatchToUi(() =>
        {
            if (_disposed || version != _loadVersion || Session is not null || CurrentTrack is null)
            {
                return;
            }

            IsPlaying = isPlaying;
        });
    }

    private void OnMediaEnded()
    {
        var version = _loadVersion;
        _dispatchToUi(() =>
        {
            if (_disposed || version != _loadVersion || CurrentTrack is null || !_hasLoadedCurrentTrack)
            {
                return;
            }

            if (Session is not null)
            {
                _hasLoadedCurrentTrack = false;
                if (Session.Kind == RoomConnectionKind.Hosting)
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
            IsPlaying = false;
            ErrorOccurred?.Invoke(message);
            if (Session?.Kind == RoomConnectionKind.Hosting && CurrentTrack is not null)
            {
                Session.Request(new(RoomAction.Failed, CurrentTrack.Id));
            }
        });
    }
}
