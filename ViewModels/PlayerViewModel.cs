using System;
using System.Collections.ObjectModel;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;

namespace playroom.ViewModels;

/// <summary>
/// Simulated playback over the room queue. Phase 2 swaps the timer for real audio.
/// </summary>
public sealed class PlayerViewModel : ViewModelBase
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(250);

    // going back within this many seconds jumps to the previous track instead of restarting
    private const double RestartThresholdSeconds = 3;
    private const double DefaultVolume = 50;

    private readonly ObservableCollection<QueueTrackViewModel> _queue;
    private readonly DispatcherTimer _timer;
    private bool _isSeeking;

    public PlayerViewModel(ObservableCollection<QueueTrackViewModel> queue)
    {
        _queue = queue;
        _timer = new DispatcherTimer { Interval = TickInterval };
        _timer.Tick += OnTick;

        PlayPauseCommand = new RelayCommand(PlayPause);
        NextCommand = new RelayCommand(() => SkipTo(FindReadyTrack(CurrentIndex + 1, 1)));
        PreviousCommand = new RelayCommand(Previous);
        ToggleMuteCommand = new RelayCommand(ToggleMute);
    }

    public ICommand PlayPauseCommand { get; }

    public ICommand NextCommand { get; }

    public ICommand PreviousCommand { get; }

    public ICommand ToggleMuteCommand { get; }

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

            _position = 0;
            OnPropertyChanged(nameof(HasCurrentTrack));
            OnPropertyChanged(nameof(DurationSeconds));
            OnPropertyChanged(nameof(SeekMaximum));
            OnPropertyChanged(nameof(Position));
            OnPropertyChanged(nameof(TimeText));
            OnPropertyChanged(nameof(NowPlayingText));
        }
    }

    public bool HasCurrentTrack => CurrentTrack is not null;

    private bool _isPlaying;

    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (SetProperty(ref _isPlaying, value))
            {
                if (value)
                {
                    _timer.Start();
                }
                else
                {
                    _timer.Stop();
                }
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
            var clamped = Math.Clamp(value, 0, DurationSeconds);

            if (SetProperty(ref _position, clamped))
            {
                OnPropertyChanged(nameof(TimeText));
            }
        }
    }

    public double DurationSeconds => CurrentTrack?.Duration.TotalSeconds ?? 0;

    // seek bar range; never 0 so the empty bar keeps its thumb on the left
    public double SeekMaximum => Math.Max(DurationSeconds, 1);

    public string TimeText =>
        $"{QueueTrackViewModel.FormatTime(TimeSpan.FromSeconds(Math.Floor(Position)))} / " +
        $"{QueueTrackViewModel.FormatTime(CurrentTrack?.Duration ?? TimeSpan.Zero)}";

    public string NowPlayingText => CurrentTrack?.Title ?? string.Empty;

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
                    NotifyVolumeDerivedProperties();
                }

                return;
            }

            _volumeBeforeMute = clamped;
            var volumeChanged = SetProperty(ref _volume, clamped);
            var unmuteChanged = SetProperty(ref _isMuted, false, nameof(IsMuted));

            if (volumeChanged || unmuteChanged)
            {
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
        if (CurrentTrack is null)
        {
            return;
        }

        Position = Math.Clamp(Position + deltaSeconds, 0, DurationSeconds);
    }

    // pauses timer writes to Position while the user is dragging the seek thumb
    public void BeginSeek() => _isSeeking = true;

    public void EndSeek() => _isSeeking = false;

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

        CurrentTrack = track;
        IsPlaying = true;
        return true;
    }

    // unloads the current track, used when leaving a room
    public void Stop()
    {
        _isSeeking = false;
        IsPlaying = false;
        CurrentTrack = null;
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
        if (IsPlaying)
        {
            IsPlaying = false;
            return;
        }

        if (CurrentTrack is null)
        {
            CurrentTrack = FindReadyTrack(0, 1);
        }

        IsPlaying = CurrentTrack is not null;
    }

    private void Previous()
    {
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

        CurrentTrack = track;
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

    private void OnTick(object? sender, EventArgs e)
    {
        if (CurrentTrack is null)
        {
            IsPlaying = false;
            return;
        }

        if (_isSeeking)
        {
            return;
        }

        var next = Position + TickInterval.TotalSeconds;

        if (next >= DurationSeconds)
        {
            var nextTrack = FindReadyTrack(CurrentIndex + 1, 1);

            if (nextTrack is null)
            {
                Stop();
            }
            else
            {
                CurrentTrack = nextTrack;
            }

            return;
        }

        Position = next;
    }
}
