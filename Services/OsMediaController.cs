using System;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using playroom.ViewModels;

namespace playroom.Services;

/// <summary>
/// Connects MainWindowViewModel and PlayerViewModel to the OS media backend and sleep inhibitor,
/// enforcing room playback permissions on incoming OS commands.
/// </summary>
internal sealed class OsMediaController : IOsMediaCommandHandler, IDisposable
{
    private const long PositionSyncIntervalMs = 1000;

    private readonly MainWindowViewModel _viewModel;
    private readonly IOsMediaBackend _backend;
    private readonly ISleepInhibitor _inhibitor;
    private readonly Action<Action> _dispatchToUi;

    private Action? _raiseWindow;
    private SleepInhibitMode _inhibitMode = SleepInhibitMode.None;
    private long _lastPositionPushMs;
    private bool _started;
    private bool _disposed;

    public OsMediaController(
        MainWindowViewModel viewModel,
        IOsMediaBackend backend,
        ISleepInhibitor inhibitor,
        Action<Action>? dispatchToUi = null)
    {
        _viewModel = viewModel;
        _backend = backend;
        _inhibitor = inhibitor;
        _dispatchToUi = dispatchToUi ?? (action => Dispatcher.UIThread.Post(action));

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.CoverChanged += OnCoverChanged;
        _viewModel.Queue.CollectionChanged += OnQueueChanged;
        _viewModel.Player.PropertyChanged += OnPlayerPropertyChanged;
        _viewModel.Player.Seeked += OnPlayerSeeked;
    }

    public bool IsActive => !_disposed && _started && _backend.IsActive;

    // attaches the native window handle and starts publishing state to the OS
    public void AttachWindow(nint windowHandle, Action? raiseWindow)
    {
        if (_disposed)
        {
            return;
        }

        _raiseWindow = raiseWindow;
        if (!_started)
        {
            _started = true;
            _backend.Start(this, windowHandle);
        }

        PublishSnapshot(force: true);
    }

    public void OnPlay() => Dispatch(() =>
    {
        if (_viewModel.CanControlPlayback)
        {
            _viewModel.Player.Play();
        }
    });

    public void OnPause() => Dispatch(() =>
    {
        if (_viewModel.CanControlPlayback)
        {
            _viewModel.Player.Pause();
        }
    });

    public void OnPlayPause() => Dispatch(() =>
    {
        if (_viewModel.CanControlPlayback)
        {
            _viewModel.Player.PlayPauseCommand.Execute(null);
        }
    });

    public void OnStop() => Dispatch(() =>
    {
        if (!_viewModel.CanControlPlayback)
        {
            return;
        }

        if (_viewModel.Player.Session is not null)
        {
            _viewModel.Player.Pause();
        }
        else
        {
            _viewModel.Player.Stop();
        }
    });

    public void OnNext() => Dispatch(() =>
    {
        if (_viewModel.CanControlPlayback)
        {
            _viewModel.Player.NextCommand.Execute(null);
        }
    });

    public void OnPrevious() => Dispatch(() =>
    {
        if (_viewModel.CanControlPlayback)
        {
            _viewModel.Player.PreviousCommand.Execute(null);
        }
    });

    public void OnSeekRelative(TimeSpan offset) => Dispatch(() =>
    {
        if (_viewModel.CanSeek)
        {
            _viewModel.SeekBy(offset.TotalSeconds);
        }
    });

    public void OnSeekAbsolute(TimeSpan position, string? trackId) => Dispatch(() =>
    {
        if (!_viewModel.CanSeek || _viewModel.Player.CurrentTrack is not { } current)
        {
            return;
        }

        if (trackId is not null && !string.Equals(trackId, current.MediaTrackId.ToString("N"), StringComparison.Ordinal))
        {
            return;
        }

        var duration = _viewModel.Player.DurationSeconds;
        var target = duration > 0 ? Math.Clamp(position.TotalSeconds, 0, duration) : Math.Max(0, position.TotalSeconds);
        _viewModel.Player.Position = target;
    });

    public void OnSetVolume(double volume) => Dispatch(() =>
    {
        if (double.IsNaN(volume) || double.IsInfinity(volume))
        {
            return;
        }

        _viewModel.Player.Volume = Math.Clamp(volume, 0d, 1d) * 100d;
    });

    public void OnRaiseWindow() => Dispatch(() => _raiseWindow?.Invoke());

    public void OnQuitApp() => Dispatch(() => _viewModel.ExitCommand.Execute(null));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.CoverChanged -= OnCoverChanged;
        _viewModel.Queue.CollectionChanged -= OnQueueChanged;
        _viewModel.Player.PropertyChanged -= OnPlayerPropertyChanged;
        _viewModel.Player.Seeked -= OnPlayerSeeked;

        UpdateInhibitor(SleepInhibitMode.None);
        _inhibitor.Dispose();
        _backend.Dispose();
    }

    internal OsMediaSnapshot BuildSnapshot()
    {
        var player = _viewModel.Player;
        var track = player.CurrentTrack;
        var status = track is null
            ? OsPlaybackStatus.Stopped
            : player.IsPlaying
                ? OsPlaybackStatus.Playing
                : OsPlaybackStatus.Paused;

        var canControlPlayback = _viewModel.CanControlPlayback;
        var canPlay = canControlPlayback && (track is not null || player.HasAnyReadyTrack);
        var canPause = canControlPlayback && track is not null;
        var canStop = canControlPlayback && track is not null;
        var canGoNext = canControlPlayback && player.HasNextReadyTrack;
        var canGoPrevious = canControlPlayback && track is not null;
        var canSeek = _viewModel.CanSeek;

        string? localUri = null;
        if (track?.Source.IsLocalFile == true)
        {
            try
            {
                localUri = new Uri(track.Source.Location).AbsoluteUri;
            }
            catch (UriFormatException)
            {
                localUri = null;
            }
        }

        var volume = player.IsVolumeOff ? 0d : Math.Clamp(player.Volume / 100d, 0d, 1d);
        var position = TimeSpan.FromSeconds(Math.Max(0d, player.Position));
        var duration = track?.Duration > TimeSpan.Zero ? track.Duration : TimeSpan.Zero;

        return new OsMediaSnapshot(
            Status: status,
            TrackId: track?.MediaTrackId.ToString("N"),
            Title: track?.Title ?? string.Empty,
            Artist: track?.Artist,
            Album: track?.Album,
            Duration: duration,
            Position: position,
            PositionSampledAtMs: Environment.TickCount64,
            IsVideo: track?.Source.IsVideo == true,
            LocalFileUri: localUri,
            ArtworkBytes: _viewModel.CoverBytes,
            ArtworkMimeType: _viewModel.CoverMimeType,
            ArtworkRevision: _viewModel.CoverRevision,
            Volume: volume,
            CanControl: true,
            CanPlay: canPlay,
            CanPause: canPause,
            CanStop: canStop,
            CanGoNext: canGoNext,
            CanGoPrevious: canGoPrevious,
            CanSeek: canSeek);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.CanControlPlayback)
            or nameof(MainWindowViewModel.CanSeek)
            or nameof(MainWindowViewModel.CurrentRoom))
        {
            PublishSnapshot(force: true);
        }
    }

    private void OnCoverChanged() => PublishSnapshot(force: true);

    private void OnQueueChanged(object? sender, NotifyCollectionChangedEventArgs e) => PublishSnapshot(force: true);

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.CurrentTrack)
            or nameof(PlayerViewModel.IsPlaying)
            or nameof(PlayerViewModel.DurationSeconds)
            or nameof(PlayerViewModel.Volume)
            or nameof(PlayerViewModel.IsMuted))
        {
            PublishSnapshot(force: true);
            return;
        }

        if (e.PropertyName == nameof(PlayerViewModel.Position))
        {
            var now = Environment.TickCount64;
            if (now - _lastPositionPushMs >= PositionSyncIntervalMs)
            {
                PublishSnapshot(force: false);
            }
        }
    }

    private void OnPlayerSeeked(TimeSpan position)
    {
        if (_disposed)
        {
            return;
        }

        PublishSnapshot(force: true);
        if (_started)
        {
            _backend.NotifySeeked(position);
        }
    }

    private void PublishSnapshot(bool force)
    {
        if (_disposed)
        {
            return;
        }

        var player = _viewModel.Player;
        var mode = !player.IsPlaying
            ? SleepInhibitMode.None
            : player.HasVideo
                ? SleepInhibitMode.Video
                : SleepInhibitMode.Audio;
        UpdateInhibitor(mode);

        if (!_started)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (!force && now - _lastPositionPushMs < PositionSyncIntervalMs)
        {
            return;
        }

        _lastPositionPushMs = now;
        _backend.Update(BuildSnapshot());
    }

    private void UpdateInhibitor(SleepInhibitMode mode)
    {
        if (_inhibitMode == mode)
        {
            return;
        }

        _inhibitMode = mode;
        _inhibitor.SetMode(mode);
    }

    private void Dispatch(Action action)
    {
        if (_disposed)
        {
            return;
        }

        _dispatchToUi(() =>
        {
            if (!_disposed)
            {
                action();
            }
        });
    }
}
