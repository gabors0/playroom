using System;
using System.Linq;
using Avalonia.Threading;
using playroom.Models;

namespace playroom.ViewModels;

/// <summary>Shows who else in the room played, paused or seeked the current media.</summary>
public partial class MainWindowViewModel
{
    // long enough to read a name and action, short enough not to cover the video for long
    private static readonly TimeSpan PlaybackActivityDuration = TimeSpan.FromSeconds(2);

    private readonly DispatcherTimer _playbackActivityTimer = new() { Interval = PlaybackActivityDuration };
    private PlaybackActivityViewModel? _playbackActivity;
    private PlaybackActivityViewModel? _stickyPauseActivity;
    private bool _playbackActivityTimerHooked;

    /// <summary>Raised when another member's playback action appears, so the view can reveal video controls.</summary>
    public event Action? PlaybackActivityShown;

    public PlaybackActivityViewModel? PlaybackActivity
    {
        get => _playbackActivity;
        private set
        {
            if (SetProperty(ref _playbackActivity, value))
            {
                OnPropertyChanged(nameof(HasPlaybackActivity));
                NotifyPlaybackActivitySurfaces();
            }
        }
    }

    public bool HasPlaybackActivity => _playbackActivity is not null;

    // video tracks show the label across the picture; audio tracks show it above the playback bar
    public bool ShowVideoActivity => _playbackActivity is not null && Player.HasVideo;

    public bool ShowBarActivity => _playbackActivity is not null && !Player.HasVideo;

    private void NotifyPlaybackActivitySurfaces()
    {
        OnPropertyChanged(nameof(ShowVideoActivity));
        OnPropertyChanged(nameof(ShowBarActivity));
    }

    // runs after the update's playback has been applied
    internal void ApplyPlaybackActivity(RoomUpdate update)
    {
        if (update.Activity is { } activity)
        {
            // the local member's own action supersedes whatever someone else did before
            if (_session is { } session && activity.MemberId == session.Welcome.MemberId)
            {
                ClearPlaybackActivity();
                return;
            }

            var item = CreatePlaybackActivity(activity, update.Playback);
            if (activity.Kind == PlaybackActivityKind.Pause)
            {
                // a pause label stays until playback resumes
                _stickyPauseActivity = item;
                ShowPlaybackActivity(item, transient: false);
            }
            else
            {
                if (update.Playback is not { Playing: false })
                {
                    _stickyPauseActivity = null;
                }

                ShowPlaybackActivity(item, transient: true);
            }

            PlaybackActivityShown?.Invoke();
            return;
        }

        // host-driven changes (buffer recovery, track end, removal) can also end a pause
        if (update.Playback is { } playback && (playback.Playing || playback.TrackId == Guid.Empty))
        {
            var showingPause = _playbackActivity is not null && _playbackActivity == _stickyPauseActivity;
            _stickyPauseActivity = null;
            if (showingPause || playback.TrackId == Guid.Empty)
            {
                ClearPlaybackActivity();
            }
        }
    }

    private void ShowPlaybackActivity(PlaybackActivityViewModel item, bool transient)
    {
        if (!_playbackActivityTimerHooked)
        {
            _playbackActivityTimer.Tick += OnPlaybackActivityTimerTick;
            _playbackActivityTimerHooked = true;
        }

        _playbackActivityTimer.Stop();
        PlaybackActivity = item;
        if (transient)
        {
            _playbackActivityTimer.Start();
        }
    }

    private void OnPlaybackActivityTimerTick(object? sender, EventArgs e)
    {
        _playbackActivityTimer.Stop();

        // a seek or skip while someone's pause holds falls back to that pause label
        PlaybackActivity = _stickyPauseActivity;
    }

    private void ClearPlaybackActivity()
    {
        _playbackActivityTimer.Stop();
        _stickyPauseActivity = null;
        PlaybackActivity = null;
    }

    private PlaybackActivityViewModel CreatePlaybackActivity(PlaybackActivity activity, Playback? playback)
    {
        var time = QueueTrackViewModel.FormatTime(TimeSpan.FromMilliseconds(Math.Max(0, activity.PositionMs)));
        var title = playback is { } p ? Queue.FirstOrDefault(t => t.Id == p.TrackId)?.Title : null;
        var detail = activity.Kind switch
        {
            PlaybackActivityKind.Play => string.IsNullOrWhiteSpace(title) ? "started playing" : $"played {title}",
            PlaybackActivityKind.Pause => $"paused at {time}",
            PlaybackActivityKind.Resume => "resumed",
            PlaybackActivityKind.SeekForward => $"skipped ahead to {time}",
            PlaybackActivityKind.SeekBackward => $"rewound to {time}",
            PlaybackActivityKind.Previous => "went back",
            PlaybackActivityKind.Next => "skipped to the next track",
            _ => "changed playback",
        };
        return new PlaybackActivityViewModel(activity.Name, detail, activity.Kind);
    }
}

/// <summary>One on-screen label naming a member and the playback change they made.</summary>
public sealed class PlaybackActivityViewModel : ViewModelBase
{
    internal PlaybackActivityViewModel(string name, string detail, PlaybackActivityKind kind)
    {
        Name = name;
        Detail = detail;
        IsPlay = kind is PlaybackActivityKind.Play or PlaybackActivityKind.Resume;
        IsPause = kind == PlaybackActivityKind.Pause;
        IsSeekForward = kind == PlaybackActivityKind.SeekForward;
        IsSeekBackward = kind == PlaybackActivityKind.SeekBackward;
        IsPrevious = kind == PlaybackActivityKind.Previous;
        IsNext = kind == PlaybackActivityKind.Next;

        // horizontal position along the vertical centre line: back actions left, forward actions right
        Anchor = kind switch
        {
            PlaybackActivityKind.Previous => 0.1,
            PlaybackActivityKind.SeekBackward => 0.28,
            PlaybackActivityKind.SeekForward => 0.72,
            PlaybackActivityKind.Next => 0.9,
            _ => 0.5,
        };
    }

    public string Name { get; }

    public string Detail { get; }

    // 0 is the left edge and 1 the right edge of the surface showing the label
    public double Anchor { get; }

    public bool IsPlay { get; }

    public bool IsPause { get; }

    public bool IsSeekForward { get; }

    public bool IsSeekBackward { get; }

    public bool IsPrevious { get; }

    public bool IsNext { get; }
}
