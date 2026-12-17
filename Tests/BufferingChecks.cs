using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using playroom.Views;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Headless checks for video buffering detection and seek bar buffer display.</summary>
internal static class BufferingChecks
{
    public static async Task RunAsync(DirectoryInfo directory)
    {
        await CheckPlayerBufferingStateAsync(directory);
        await CheckBufferedSeekBarAsync(directory);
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

    private static async Task CheckBufferedSeekBarAsync(DirectoryInfo directory)
    {
        // 1. Contiguous cache mapping, gaps, and eviction exclusion
        const int block = MediaOffer.BlockSize;
        var offer = new MediaOffer(Guid.NewGuid(), 100L * block, ".mp4",
            new TrackMetadata("Seek film", null, null, TimeSpan.FromSeconds(100), "seek.mp4"));
        var track = new RoomTrack(Guid.NewGuid(), offer, Guid.NewGuid(), "sender");
        using (var media = new RoomMedia(Guid.NewGuid(), hosting: false,
            cacheCapacity: 32, largeFileThreshold: 20, readAheadChunks: 10))
        {
            var sender = new FakeChunkTransport(offer);
            using var peer = new MediaPeer(sender, media);
            var reader = peer.ReceiveControlAsync();
            media.Apply(new(Queue: [track]), _ => peer);
            // paused at 0: read-ahead fills chunks 0..10 (11 chunks = 11% = 11 s)
            await Until(() => media.IsChunkCached(offer.FileId, 10), "seek bar test filled initial read-ahead");
            var end0 = media.GetBufferedEndSeconds(offer.FileId, 0, 100);
            Check(end0 >= 10.5 && end0 <= 12.0,
                $"contiguous buffered range at 0s maps chunks to approximate seconds (got {end0:F1}s)");

            // uncached region far ahead reports playhead position (no false buffered bar)
            var uncached = media.GetBufferedEndSeconds(offer.FileId, 70, 100);
            Check(Math.Abs(uncached - 70) < 0.01,
                $"uncached seek position reports no false buffered range ahead (got {uncached:F1}s)");

            // advance past cache capacity (32 chunks) so early chunks 2..10 get evicted
            foreach (var pos in new[] { 20, 40, 60 })
            {
                media.SetPositionHint(offer.FileId, TimeSpan.FromSeconds(pos), offer.Metadata.Duration);
                await Until(() => media.IsChunkCached(offer.FileId, pos + 10),
                    $"seek bar eviction test advanced to {pos + 10}");
            }

            Check(!media.IsChunkCached(offer.FileId, 5), "earlier chunk 5 was evicted from bounded cache");
            var evictedCheck = media.GetBufferedEndSeconds(offer.FileId, 5, 100);
            Check(Math.Abs(evictedCheck - 5) < 0.01,
                $"evicted data is not shown as buffered (got {evictedCheck:F1}s at evicted 5s)");
            var activeEnd = media.GetBufferedEndSeconds(offer.FileId, 60, 100);
            Check(activeEnd >= 70.5 && activeEnd <= 72.0,
                $"active read-ahead window still reports buffered range (got {activeEnd:F1}s at 60s)");

            sender.Control();
            await reader.WaitAsync(TimeSpan.FromSeconds(3));
        }

        // 2. Local files count as fully buffered and both sliders render PART_BufferedTrack
        var engine = new FakeBufferingPlayer();
        using var vm = new MainWindowViewModel(() => { }, engine,
            new JsonSettingsService(Path.Combine(directory.FullName, "seekbar-ui.json")));
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            vm.IsLocalMode = true;
            var localPath = Path.Combine(directory.FullName, "local-movie.mp4");
            await File.WriteAllBytesAsync(localPath, new byte[4096]);
            var localTrack = new QueueTrackViewModel(
                MediaSource.FromFile(localPath),
                new TrackMetadata("Local movie", null, null, TimeSpan.FromSeconds(200), "local-movie.mp4"),
                "Owner");
            vm.Queue.Add(localTrack);
            vm.Player.PlayTrack(localTrack);
            Dispatcher.UIThread.RunJobs();

            Check(vm.Player.DurationSeconds > 0 &&
                  Math.Abs(vm.Player.BufferedPosition - vm.Player.DurationSeconds) < 0.01,
                $"local file counts as fully buffered on PlayerViewModel ({vm.Player.BufferedPosition:F1}s / {vm.Player.DurationSeconds:F1}s)");

            var seekSlider = window.FindControl<Slider>("SeekSlider");
            var fsSeekSlider = window.FindControl<Slider>("FullscreenSeekSlider");
            Check(seekSlider is BufferedSlider && fsSeekSlider is BufferedSlider,
                "SeekSlider and FullscreenSeekSlider are BufferedSliders compatible with Slider");

            var bufferedTrack = seekSlider!.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Name == "PART_BufferedTrack");
            Check(bufferedTrack is { IsVisible: true } && bufferedTrack.Width > 50,
                $"SeekSlider renders visible buffered track for local file (width={bufferedTrack?.Width:F1})");

            // verify proportional width when partially buffered on BufferedSlider
            var bufferedSlider = (BufferedSlider)seekSlider!;
            var dur = vm.Player.DurationSeconds;
            bufferedSlider.Value = dur * 0.25;
            bufferedSlider.BufferedValue = dur * 0.625; // half of remaining 75%
            Dispatcher.UIThread.RunJobs();
            var halfWidth = bufferedTrack!.Width;
            bufferedSlider.BufferedValue = dur; // full remaining 75%
            Dispatcher.UIThread.RunJobs();
            var fullWidth = bufferedTrack.Width;
            Check(halfWidth > 10 && Math.Abs(halfWidth / fullWidth - 0.5) < 0.05,
                $"buffered bar width scales accurately with BufferedValue ({halfWidth:F1} / {fullWidth:F1})");

            // verify update frequency throttling on PlayerViewModel.RefreshBufferedPosition
            vm.Player.BufferDisplayIntervalMs = 500;
            var notifications = 0;
            vm.Player.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PlayerViewModel.BufferedPosition)) notifications++;
            };
            vm.Player.RefreshBufferedPosition(force: true);
            notifications = 0;
            for (var i = 0; i < 10; i++)
            {
                vm.Player.RefreshBufferedPosition(force: false);
            }

            Check(notifications == 0, "RefreshBufferedPosition throttles rapid updates within interval");

            // verify spinner and buffered seek bar across in-window (T) and fullscreen (F) video modes
            var fsOverlay = window.FindControl<Border>("FullscreenBufferingOverlay");
            var inlineOverlay = window.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Name == "InlineBufferingOverlay");
            vm.Player.EngineBufferingDebounceMs = 50;
            engine.EmitBuffering(true);
            await Until(() => vm.Player.IsBuffering, "buffering activated for video mode check");
            Dispatcher.UIThread.RunJobs();
            Check(inlineOverlay is { IsVisible: true }, "buffering spinner visible in inline video mode");

            vm.MaximizeVideoCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var fsBufferedTrack = fsSeekSlider!.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Name == "PART_BufferedTrack");
            Check(vm.VideoViewMode == VideoViewMode.Window &&
                  fsOverlay is { IsVisible: true } &&
                  fsBufferedTrack is { IsVisible: true } && fsBufferedTrack.Width > 20,
                "buffering spinner and buffered seek bar work in in-window (T) video mode");

            vm.TheaterCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Check(vm.VideoViewMode == VideoViewMode.Fullscreen &&
                  fsOverlay is { IsVisible: true } &&
                  fsBufferedTrack is { IsVisible: true } && fsBufferedTrack.Width > 20,
                "buffering spinner and buffered seek bar work in fullscreen (F) video mode");

            vm.VideoViewMode = VideoViewMode.Inline;
            engine.EmitBuffering(false);
            Dispatcher.UIThread.RunJobs();
            var syncBtn = window.FindControl<Button>("SyncDetailsButton");
            Check(syncBtn is not null, "SyncDetailsButton is present in inline player bar");

            // sync details opens from the large video controls and Esc closes it before leaving the video
            vm.IsLocalMode = false;
            vm.CreateRoomCommand.Execute(null);
            await vm.AddLocalFilesAsync([localPath]);
            Check(vm.Queue.Count == 1, $"video added to the hosted room ({vm.StatusError})");
            vm.PlayTrackCommand.Execute(vm.Queue[0]);
            await Until(() => vm.Player.HasVideo, "hosted video selected");
            var panel = window.FindControl<Border>("SyncDetailsPanel")!;
            var videoLayer = window.FindControl<Panel>("FullscreenVideoOverlay")!;
            var overlayButton = window.FindControl<Button>("OverlaySyncDetailsButton")!;
            foreach (var mode in new[] { VideoViewMode.Window, VideoViewMode.Fullscreen })
            {
                vm.VideoViewMode = mode;
                Dispatcher.UIThread.RunJobs();
                Check(overlayButton.IsEffectivelyVisible, $"sync details button is available in {mode} video");
                overlayButton.Command!.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Check(panel.IsEffectivelyVisible && panel.ZIndex > videoLayer.ZIndex && panel.Margin.Top > 60,
                    $"sync details opens above the {mode} video without covering its buttons");
                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Check(!vm.SyncDetails.IsOpen && vm.VideoViewMode == mode, $"first Esc closes sync details in {mode} video");
                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Check(vm.VideoViewMode == VideoViewMode.Inline, $"second Esc leaves {mode} video");
            }

            vm.LeaveRoomCommand.Execute(null);
            Check(!vm.SyncDetails.IsRecordingHistory && vm.SyncDetails.History.Samples.Count == 0,
                "leaving the room stops and clears the chart history");
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class FakeChunkTransport(MediaOffer offer) : IRoomTransport
    {
        private readonly System.Threading.Channels.Channel<RoomPacket> _replies =
            System.Threading.Channels.Channel.CreateUnbounded<RoomPacket>();

        public Task SendAsync<T>(T message)
        {
            var req = ((RoomPacket)(object)message!).Request!;
            var bytes = new byte[offer.LengthOf(req.Index)];
            _replies.Writer.TryWrite(new(Data: new ChunkData(req.RequestId, bytes)));
            return Task.CompletedTask;
        }

        public void Control() => _replies.Writer.TryWrite(new(Update: new RoomUpdate()));

        public async Task<T> ReceiveAsync<T>(CancellationToken cancellation = default) where T : class =>
            (T)(object)await _replies.Reader.ReadAsync(cancellation);

        public void Dispose() => _replies.Writer.TryComplete();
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
