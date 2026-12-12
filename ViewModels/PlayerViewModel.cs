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

    private readonly ObservableCollection<QueueTrackViewModel> _queue;
    private readonly DispatcherTimer _timer;

    public PlayerViewModel(ObservableCollection<QueueTrackViewModel> queue)
    {
        _queue = queue;
        _timer = new DispatcherTimer { Interval = TickInterval };
        _timer.Tick += OnTick;

        PlayPauseCommand = new RelayCommand(PlayPause);
        NextCommand = new RelayCommand(() => SkipTo(FindReadyTrack(CurrentIndex + 1, 1)));
        PreviousCommand = new RelayCommand(Previous);
    }

    public ICommand PlayPauseCommand { get; }

    public ICommand NextCommand { get; }

    public ICommand PreviousCommand { get; }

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
            OnPropertyChanged(nameof(DurationSeconds));
            OnPropertyChanged(nameof(SeekMaximum));
            OnPropertyChanged(nameof(Position));
            OnPropertyChanged(nameof(TimeText));
            OnPropertyChanged(nameof(NowPlayingText));
        }
    }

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
        $"{QueueTrackViewModel.FormatTime(TimeSpan.FromSeconds(Math.Floor(Position)))}/" +
        $"{QueueTrackViewModel.FormatTime(CurrentTrack?.Duration ?? TimeSpan.Zero)}";

    public string NowPlayingText => CurrentTrack?.Title ?? string.Empty;

    // local volume, 0 to 100; not synced to the room
    private double _volume = 50;

    public double Volume
    {
        get => _volume;
        set
        {
            if (SetProperty(ref _volume, Math.Clamp(Math.Round(value), 0, 100)))
            {
                OnPropertyChanged(nameof(VolumeText));
            }
        }
    }

    public string VolumeText => $"{Volume:0}%";

    // unloads the current track, used when leaving a room
    public void Stop()
    {
        IsPlaying = false;
        CurrentTrack = null;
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
