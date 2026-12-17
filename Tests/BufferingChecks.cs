using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using playroom.Views;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Headless checks for video buffering detection, room-wide pause-on-buffer, and seek bar buffer display.</summary>
internal static class BufferingChecks
{
    public static async Task RunAsync(DirectoryInfo directory)
    {
        await CheckPlayerBufferingStateAsync(directory);
    }

    private static async Task CheckPlayerBufferingStateAsync(DirectoryInfo directory)
    {
        var engine = new FakeBufferingPlayer();
        using var vm = new MainWindowViewModel(() => { }, engine,
            new JsonSettingsService(Path.Combine(directory.FullName, "buffering-ui.json")));
        vm.Player.PreparingDebounceMs = 120;
        vm.Player.EngineBufferingDebounceMs = 120;
        vm.Player.PositionStallMs = 260;

        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            vm.IsLocalMode = true;
            var video1 = new QueueTrackViewModel(
                MediaSource.FromUri(new Uri("http://127.0.0.1:1/media/v1"), isVideo: true),
                new TrackMetadata("Movie 1", null, null, TimeSpan.FromMinutes(10), "movie1.mp4"),
                "Owner");
            var video2 = new QueueTrackViewModel(
                MediaSource.FromUri(new Uri("http://127.0.0.1:1/media/v2"), isVideo: true),
                new TrackMetadata("Movie 2", null, null, TimeSpan.FromMinutes(10), "movie2.mp4"),
                "Owner");
            vm.Queue.Add(video1);
            vm.Queue.Add(video2);

            // 1. Brief engine buffering below debounce must not flicker
            vm.Player.PlayTrack(video1);
            engine.EmitPosition(TimeSpan.FromSeconds(1));
            engine.EmitBuffering(true);
            await Task.Delay(50);
            Check(!vm.Player.IsBuffering, "brief buffering below debounce does not flicker");
            engine.EmitBuffering(false);
            await Task.Delay(160);
            Check(!vm.Player.IsBuffering, "cleared buffering before debounce stays false");

            // 2. Sustained engine buffering activates IsBuffering and both overlays
            engine.EmitBuffering(true);
            await Until(() => vm.Player.IsBuffering && vm.ShowVideoBufferingOverlay && !vm.ShowVideoPausedText,
                "sustained engine buffering enables buffering state and hides paused text");
            var inlineOverlay = window.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Name == "InlineBufferingOverlay");
            var fullscreenOverlay = window.FindControl<Border>("FullscreenBufferingOverlay");
            var fullscreenControls = window.FindControl<Panel>("FullscreenControls");
            Check(inlineOverlay is { IsVisible: true } && fullscreenOverlay is { IsVisible: true },
                "inline and fullscreen buffering overlays bind to buffering state");
            // fullscreen buffering overlay must remain visible even when fullscreen controls auto-hide
            vm.ShowVideoLarge = true;
            fullscreenControls!.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            Check(fullscreenOverlay!.IsVisible, "fullscreen buffering overlay stays visible when controls hide");
            vm.ShowVideoLarge = false;

            // 3. Clearing via position advance
            engine.EmitPosition(TimeSpan.FromSeconds(2));
            await Until(() => !vm.Player.IsBuffering, "advancing position clears buffering state");

            // 4. Position-not-advancing watchdog triggers buffering when no position updates arrive
            await Until(() => vm.Player.IsBuffering, "stalled position while playing triggers buffering");

            // 5. Seek clears buffering immediately
            vm.Player.BeginSeek();
            Check(!vm.Player.IsBuffering, "begin seek clears buffering");
            vm.Player.Position = 120;
            vm.Player.EndSeek();
            Check(!vm.Player.IsBuffering, "end seek keeps buffering cleared until real stall");

            // 6. Pause clears buffering immediately
            engine.EmitBuffering(true);
            await Until(() => vm.Player.IsBuffering, "buffering re-activates after seek stall");
            vm.Player.Pause();
            Check(!vm.Player.IsBuffering && vm.ShowVideoPausedText, "pause clears buffering and restores paused text");

            // 7. Track change clears buffering immediately
            vm.Player.Play();
            engine.EmitBuffering(true);
            await Until(() => vm.Player.IsBuffering, "buffering active before track change");
            vm.Player.PlayTrack(video2);
            Check(!vm.Player.IsBuffering && vm.Player.CurrentTrack == video2, "track change clears buffering");

            // 8. Stop clears buffering immediately
            engine.EmitBuffering(true);
            await Until(() => vm.Player.IsBuffering, "buffering active before stop");
            vm.Player.Stop();
            Check(!vm.Player.IsBuffering, "stop clears buffering");

            // 9. Preparing a delayed room start activates IsBuffering after debounce and clears on pause
            vm.IsLocalMode = false;
            using var session = RoomSession.Create("Owner", "Prep room", "", port: 0);
            vm.EnterRoom(session);
            var prepPath = Path.Combine(directory.FullName, "prep.mp4");
            await File.WriteAllBytesAsync(prepPath, new byte[4096]);
            var prepOffer = new MediaOffer(Guid.NewGuid(), 4096, ".mp4",
                new TrackMetadata("Prep movie", null, null, TimeSpan.FromMinutes(5), "prep.mp4"));
            session.AddTracks([new LocalTrack(prepPath, prepOffer, File.GetLastWriteTimeUtc(prepPath))]);
            await Until(() => vm.Queue.Count == 1, "prep track queued in room");
            var queued = vm.Queue[0];
            vm.Player.ApplyPlayback(new Playback(queued.Id, true, 0, session.Sync.NowMs + 600));
            Check(!vm.Player.IsBuffering, "preparing start does not flicker immediately");
            await Until(() => vm.Player.IsBuffering, "delayed start preparation sets buffering state");
            vm.Player.ApplyPlayback(new Playback(queued.Id, false, 0, session.Sync.NowMs));
            Check(!vm.Player.IsBuffering, "pause clears preparing buffering state");
            vm.LeaveRoomCommand.Execute(null);
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class FakeBufferingPlayer : IMediaPlayer
    {
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPlaying { get; private set; }
        public TimeSpan Position { get; private set; }
        public TimeSpan Duration { get; private set; } = TimeSpan.FromMinutes(10);

        public event Action<TimeSpan>? PositionChanged;
        public event Action<TimeSpan>? DurationChanged;
        public event Action<bool>? PlaybackStateChanged;
        public event Action<bool>? BufferingChanged;
        public event Action? MediaEnded { add { } remove { } }
        public event Action<string>? PlaybackError { add { } remove { } }
        public event Action<int, bool>? ExternalAudioChanged { add { } remove { } }

        public void EmitPosition(TimeSpan pos)
        {
            Position = pos;
            PositionChanged?.Invoke(pos);
        }

        public void EmitBuffering(bool buffering) => BufferingChanged?.Invoke(buffering);

        public bool Play(MediaSource source, TimeSpan? startPosition = null)
        {
            Position = startPosition ?? TimeSpan.Zero;
            IsPlaying = true;
            DurationChanged?.Invoke(Duration);
            PlaybackStateChanged?.Invoke(true);
            return true;
        }

        public void Pause()
        {
            IsPlaying = false;
            PlaybackStateChanged?.Invoke(false);
        }

        public void Resume()
        {
            IsPlaying = true;
            PlaybackStateChanged?.Invoke(true);
        }

        public void Stop()
        {
            IsPlaying = false;
            Position = TimeSpan.Zero;
            PlaybackStateChanged?.Invoke(false);
        }

        public void Seek(TimeSpan position) => Position = position;
        public void SetVolume(int volume) { }
        public void SetMute(bool isMuted) { }
        public void Dispose() { }
    }
}
