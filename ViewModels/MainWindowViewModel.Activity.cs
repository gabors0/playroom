using System;
using System.Linq;
using Avalonia.Threading;
using playroom.Models;

namespace playroom.ViewModels;

/// <summary>Shows who played, paused or seeked the current media, including the local member as "You".</summary>
public partial class MainWindowViewModel
{
    // long enough to read a name and action, short enough not to cover the video for long
    private static readonly TimeSpan PlaybackActivityDuration = TimeSpan.FromSeconds(2);

    private readonly DispatcherTimer _playbackActivityTimer = new() { Interval = PlaybackActivityDuration };
    private PlaybackActivityViewModel? _playbackActivity;
    private PlaybackActivityViewModel? _stickyPauseActivity;
    private Guid _stickyPauseTrackId;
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
            var own = _session is { } session && activity.MemberId == session.Welcome.MemberId;
            var trackId = update.Playback?.TrackId ?? Guid.Empty;
            var title = update.Playback is { } p ? Queue.FirstOrDefault(t => t.Id == p.TrackId)?.Title : null;
            ShowPlaybackActivity(own ? "You" : activity.Name, activity.Kind, activity.PositionMs, title,
                paused: update.Playback is { Playing: false }, own, trackId,
                _members.TryGetValue(activity.MemberId, out var member) ? member.Color : NameColor.Auto);
            return;
        }

        // host-driven changes (buffer recovery, track end, removal, or track switch) can also end a pause
        if (update.Playback is { } playback &&
            (playback.Playing || playback.TrackId == Guid.Empty ||
             (_stickyPauseActivity is not null && playback.TrackId != _stickyPauseTrackId)))
        {
            EndStickyPause(clearAll: playback.TrackId == Guid.Empty);
        }
    }

    // solo playback has no room, so the player reports the local member's actions directly
    internal void OnSoloActivity(PlaybackActivityKind kind, long positionMs) =>
        ShowPlaybackActivity("You", kind, positionMs, Player.CurrentTrack?.Title, paused: !Player.IsPlaying,
            own: true, trackId: Player.CurrentTrack?.Id ?? Guid.Empty, NameColor);

    // keeps labels in step with the player when playback resumes, switches tracks, or stops without an announced action
    private void SyncPlaybackActivityWithPlayer()
    {
        if (Player.CurrentTrack is null)
        {
            ClearPlaybackActivity();
        }
        else if (Player.IsPlaying ||
                 (_stickyPauseActivity is not null && _stickyPauseTrackId != Guid.Empty &&
                  Player.CurrentTrack.Id != _stickyPauseTrackId))
        {
            EndStickyPause(clearAll: false);
        }
    }

    private void EndStickyPause(bool clearAll)
    {
        var showingPause = _playbackActivity is not null && _playbackActivity == _stickyPauseActivity;
        _stickyPauseActivity = null;
        _stickyPauseTrackId = Guid.Empty;
        if (showingPause || clearAll)
        {
            ClearPlaybackActivity();
        }
    }

    private void ShowPlaybackActivity(string name, PlaybackActivityKind kind, long positionMs, string? title,
        bool paused, bool own, Guid trackId, NameColor color)
    {
        var item = CreatePlaybackActivity(name, kind, positionMs, title, color);
        if (kind == PlaybackActivityKind.Pause)
        {
            // a pause label stays until playback resumes or moves to another track
            _stickyPauseActivity = item;
            _stickyPauseTrackId = trackId;
            ShowPlaybackActivity(item, transient: false);
        }
        else
        {
            if (!paused)
            {
                _stickyPauseActivity = null;
                _stickyPauseTrackId = Guid.Empty;
            }
            else if (_stickyPauseActivity is not null)
            {
                if (trackId != _stickyPauseTrackId)
                {
                    // skipped to a different track while paused; do not revert to the old track's pause timestamp
                    _stickyPauseActivity = null;
                    _stickyPauseTrackId = Guid.Empty;
                }
                else if (kind is PlaybackActivityKind.SeekForward or PlaybackActivityKind.SeekBackward or PlaybackActivityKind.Previous)
                {
                    // keep the returning pause pill's timestamp in sync with the new paused position
                    _stickyPauseActivity = CreatePlaybackActivity(
                        _stickyPauseActivity.Name, PlaybackActivityKind.Pause, positionMs, title,
                        _stickyPauseActivity.Color);
                }
            }

            ShowPlaybackActivity(item, transient: true);
        }

        // only someone else's action needs the controls revealed; the local member just used them
        if (!own)
        {
            PlaybackActivityShown?.Invoke();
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
        _stickyPauseTrackId = Guid.Empty;
        PlaybackActivity = null;
    }

    private static PlaybackActivityViewModel CreatePlaybackActivity(string name, PlaybackActivityKind kind,
        long positionMs, string? title, NameColor color)
    {
        var time = QueueTrackViewModel.FormatTime(TimeSpan.FromMilliseconds(Math.Max(0, positionMs)));
        var detail = kind switch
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
        return new PlaybackActivityViewModel(name, detail, kind, color);
    }
}

/// <summary>One on-screen label naming a member and the playback change they made.</summary>
public sealed class PlaybackActivityViewModel : ViewModelBase
{
    internal PlaybackActivityViewModel(string name, string detail, PlaybackActivityKind kind,
        NameColor color = NameColor.Auto)
    {
        Name = name;
        Detail = detail;
        Color = color;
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

    public NameColor Color { get; }

    // 0 is the left edge and 1 the right edge of the surface showing the label
    public double Anchor { get; }

    public bool IsPlay { get; }

    public bool IsPause { get; }

    public bool IsSeekForward { get; }

    public bool IsSeekBackward { get; }

    public bool IsPrevious { get; }

    public bool IsNext { get; }
}
