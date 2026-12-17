using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Checks clock estimation, host deadlines and drift recovery with real playback.</summary>
internal static class SyncChecks
{
    public static async Task CheckTimingAsync()
    {
        var clock = new RoomClock();
        Check(clock.LastRoundTripMs is null && clock.BestRoundTripMs is null && clock.SampleCount == 0,
            "fresh clock reports no round-trip samples yet");
        Check(clock.Observe(1000, new(9_000_010, 9_000_090), 1100) && clock.OffsetMs == 8_999_000 &&
              clock.LastRoundTripMs == 20 && clock.BestRoundTripMs == 20,
            "clock accounts for different uptimes, transit and host processing");
        Check(clock.Observe(2000, new(9_001_010, 9_001_010), 2820) && clock.OffsetMs == 8_999_000 &&
              clock.LastRoundTripMs == 820 && clock.BestRoundTripMs == 20,
            "slow asymmetric clock reply leaves the good sample intact");
        Check(!clock.Observe(3000, new(20, 10), 3020) && !clock.Observe(3000, new(0, 1000), 3010) &&
              clock.OffsetMs == 8_999_000, "invalid clock samples ignored");
        for (var i = 0; i < 8; i++)
        {
            clock.Observe(4000 + i, new(9_003_050 + i, 9_003_050 + i), 4020 + i);
        }

        Check(clock.SampleCount == 8 && clock.OffsetMs == 8_999_040, "rolling estimate follows host clock changes");
        var slowHost = new RoomClock();
        Check(slowHost.Observe(900_000, new(100, 100), 900_020) && slowHost.OffsetMs == -899_910,
            "client can have a longer uptime than the host");

        var track = Guid.NewGuid();
        var state = new Playback(track, true, 6000, clock.NowMs + 160);
        var duration = TimeSpan.FromSeconds(10);
        Check(state.PositionAt(state.AtMs - 1) == 6000 && state.PositionAt(state.AtMs + 600) == 6600 &&
              (state with { Playing = false }).PositionAt(state.AtMs + 600) == 6000 &&
              PlaybackSync.Position(state, state.AtMs + 6000, duration) == 10_000,
            "future starts, paused positions and track ends stay bounded");
        var sync = new PlaybackSync(clock, (id, position, _) =>
        {
            Check(id == track && position == 6000, "preparation uses item identity and target time");
            return Task.CompletedTask;
        });
        var scheduled = sync.PrepareAsync(state, duration, CancellationToken.None);
        Check(!scheduled.IsCompleted, "ready item waits for its host deadline");
        var started = await scheduled.WaitAsync(TimeSpan.FromSeconds(2));
        Check(clock.NowMs >= state.AtMs && Math.Abs(state.PositionAt(clock.NowMs) - started) < 100,
            "scheduled start follows the estimated host time");

        foreach (var direction in new[] { -1, 1 })
        {
            Check(!PlaybackSync.NeedsCorrection(249 * direction, true) &&
                  !PlaybackSync.NeedsCorrection(250 * direction, false) &&
                  PlaybackSync.NeedsCorrection(250 * direction, true) &&
                  !PlaybackSync.NeedsCorrection(750 * direction, false) &&
                  PlaybackSync.NeedsCorrection(750 * direction, true) &&
                  PlaybackSync.NeedsCorrection(751 * direction, false),
                $"drift thresholds in direction {direction}");
        }

        await CheckDiagnosticsAsync();
    }

    private static async Task CheckDiagnosticsAsync()
    {
        var stats = new TransferStats();
        var empty = stats.Snapshot(10_000);
        Check(empty.RecentBytesPerSecond == 0 && empty.RecentLatencyMs is null &&
              empty.Failures == 0 && empty.Timeouts == 0,
            "fresh transfer stats start empty");

        // 4 chunks of 128 KiB across 2 seconds = 256 KiB/s
        stats.RecordSuccess(MediaOffer.BlockSize, 40, 10_000);
        stats.RecordSuccess(MediaOffer.BlockSize, 60, 10_500);
        stats.RecordSuccess(MediaOffer.BlockSize, 80, 11_000);
        stats.RecordSuccess(MediaOffer.BlockSize, 100, 11_500);
        var active = stats.Snapshot(12_000);
        Check(Math.Abs(active.RecentBytesPerSecond - 256d * 1024) < 1024 &&
              active.RecentLatencyMs == 70 && active.LastLatencyMs == 100,
            "transfer stats compute sliding download speed and average/last latency");

        stats.RecordFailure(12_000);
        stats.RecordTimeout(12_500);
        var withRecentErrors = stats.Snapshot(30_000);
        Check(withRecentErrors.Failures == 1 && withRecentErrors.Timeouts == 1 &&
              withRecentErrors.RecentFailures == 1 && withRecentErrors.RecentTimeouts == 1,
            "recent error counters include failures and timeouts within 30 s");

        var aged = stats.Snapshot(45_000);
        Check(aged.RecentBytesPerSecond == 0 && aged.Failures == 1 && aged.Timeouts == 1 &&
              aged.RecentFailures == 0 && aged.RecentTimeouts == 0 &&
              aged.RecentLatencyMs == 70,
            "transfer speed and recent errors decay after their windows while retaining lifetime totals");

        var needed = SyncDiagnostics.AverageBytesPerSecondNeeded(60L * 1024 * 1024, TimeSpan.FromSeconds(120));
        Check(needed is > 0 && Math.Abs(needed.Value - 512d * 1024) < 1 &&
              SyncDiagnostics.AverageBytesPerSecondNeeded(60L * 1024 * 1024, TimeSpan.Zero) is null &&
              SyncDiagnostics.AverageBytesPerSecondNeeded(null, TimeSpan.FromSeconds(10)) is null,
            "average bitrate calculation handles valid and unknown inputs");

        var basePlayback = new PlaybackSyncSnapshot(
            IsCurrentTrack: true,
            HasTimeline: true,
            IsPlaying: true,
            IsPreparing: false,
            HasLoadedEngine: true,
            ExpectedPositionMs: 65_000,
            LocalPositionMs: 64_920,
            DriftMs: -80,
            CorrectionCount: 1,
            LastCorrection: new SyncCorrectionInfo(-920, 90_000, Manual: false));

        var slowVideoSnapshot = new SyncDetailsSnapshot(
            ConnectionKind: RoomConnectionKind.JoinedOverWebRtc,
            IsHost: false,
            Role: RoomRole.Guest,
            HasItem: true,
            IsCurrentItem: true,
            IsVideo: true,
            Duration: TimeSpan.FromMinutes(10),
            FileSizeBytes: 300L * 1024 * 1024,
            Playback: basePlayback,
            ClockSampleCount: 8,
            ClockLastRoundTripMs: 44,
            ClockBestRoundTripMs: 38,
            ClockOffsetMs: 12_345,
            Transfer: new TransferItemSnapshot(
                Source: TransferSourceKind.RelayedThroughHost,
                FileSizeBytes: 300L * 1024 * 1024,
                CachedBytes: 40L * 1024 * 1024,
                CachedPercent: 13,
                RecentBytesPerSecond: 200d * 1024,
                PendingFetches: 2,
                TotalPendingFetches: 2,
                RecentLatencyMs: 180,
                LastLatencyMs: 195,
                Failures: 0,
                Timeouts: 0,
                BufferedAheadSeconds: 4.5,
                BufferedAheadBytes: 2L * 1024 * 1024),
            SampledAtTickMs: 100_000);

        var slowHint = SyncDiagnostics.EvaluateHint(slowVideoSnapshot);
        Check(slowHint.IsWarning && slowHint.Text.Contains("Download is slower than this video needs") &&
              slowHint.Text.Contains("relayed through the host"),
            "slow relayed video with low buffer and pending fetches produces bitrate hint");

        // healthy non-shrinking buffer does not blame download speed even when rate is below average bitrate
        var plentyNotShrinking = SyncDiagnostics.EvaluateHint(slowVideoSnapshot with
        {
            Transfer = slowVideoSnapshot.Transfer! with
            {
                BufferedAheadSeconds = 35,
                BufferedAheadBytes = 20L * 1024 * 1024,
                IsBufferShrinking = false,
            },
        });
        Check(!plentyNotShrinking.IsWarning && !plentyNotShrinking.Text.Contains("slower"),
            "non-shrinking healthy buffer does not blame download speed");

        // shrinking buffer with pending fetches does blame download speed
        var shrinkingHint = SyncDiagnostics.EvaluateHint(slowVideoSnapshot with
        {
            Transfer = slowVideoSnapshot.Transfer! with
            {
                BufferedAheadSeconds = 35,
                BufferedAheadBytes = 20L * 1024 * 1024,
                IsBufferShrinking = true,
            },
        });
        Check(shrinkingHint.IsWarning && shrinkingHint.Text.Contains("Download is slower than this video needs"),
            "shrinking buffer with pending fetches warns about download speed");

        // full read-ahead window (playing or paused) never blames speed or says not downloading, and marks speed as buffer-limited
        var fullWindowTransfer = slowVideoSnapshot.Transfer! with
        {
            BufferedAheadSeconds = 128,
            BufferedAheadBytes = 64L * 1024 * 1024,
            IsReadAheadWindowFull = true,
            PendingFetches = 0,
            RecentBytesPerSecond = 200d * 1024,
        };
        var fullPlayingHint = SyncDiagnostics.EvaluateHint(slowVideoSnapshot with { Transfer = fullWindowTransfer });
        Check(!fullPlayingHint.IsWarning &&
              fullPlayingHint.Text.Contains("Read-ahead window is full") &&
              !fullPlayingHint.Text.Contains("slower") &&
              !fullPlayingHint.Text.Contains("Not downloading") &&
              SyncDiagnostics.FormatRecentSpeed(fullWindowTransfer).Contains("limited by full buffer"),
            "full read-ahead window while playing explains buffer cap and marks speed as limited by full buffer");

        var fullPausedHint = SyncDiagnostics.EvaluateHint(slowVideoSnapshot with
        {
            Playback = basePlayback with { IsPlaying = false },
            Transfer = fullWindowTransfer with { RecentBytesPerSecond = 0 },
        });
        Check(!fullPausedHint.IsWarning &&
              fullPausedHint.Text.Contains("Read-ahead window is full") &&
              !fullPausedHint.Text.Contains("Not downloading"),
            "full read-ahead window while paused does not say not downloading");

        // recent timeouts trigger warning; old (>30s) lifetime timeouts keep totals visible without permanent warning
        var recentTimeoutHint = SyncDiagnostics.EvaluateHint(slowVideoSnapshot with
        {
            Transfer = fullWindowTransfer with { Timeouts = 2, RecentTimeouts = 1 },
        });
        Check(recentTimeoutHint.IsWarning && recentTimeoutHint.Text.Contains("timing out"),
            "recent timeouts take priority in diagnostic hint");

        var oldTimeoutTransfer = fullWindowTransfer with { Timeouts = 2, RecentTimeouts = 0 };
        var oldTimeoutHint = SyncDiagnostics.EvaluateHint(slowVideoSnapshot with { Transfer = oldTimeoutTransfer });
        Check(!oldTimeoutHint.IsWarning &&
              oldTimeoutHint.Text.Contains("Read-ahead window is full") &&
              SyncDiagnostics.FormatErrors(oldTimeoutTransfer).Contains("2 timeouts"),
            "old lifetime timeout stays visible in totals without masking healthy hint");

        var recentFailureHint = SyncDiagnostics.EvaluateHint(slowVideoSnapshot with
        {
            Transfer = fullWindowTransfer with { Failures = 1, RecentFailures = 1 },
        });
        Check(recentFailureHint.IsWarning && recentFailureHint.Text.Contains("failed to download"),
            "recent failures trigger warning hint");

        // active and recent stalls with plenty buffered ahead point to decoding or player, not download
        var plentyStall = new StallEventInfo(
            AtTickMs: 95_000,
            PlaybackPositionMs: 64_000,
            DurationMs: 2_300,
            IsActive: true,
            IsLocal: false,
            BufferedAheadSeconds: 120,
            BufferedAheadBytes: 60L * 1024 * 1024,
            IsReadAheadWindowFull: true,
            ReachedEnd: false,
            RecentBytesPerSecond: 300d * 1024,
            FetchLatencyMs: 35,
            RecentFailures: 0,
            RecentTimeouts: 0);
        var activeDecoderStallHint = SyncDiagnostics.EvaluateHint(slowVideoSnapshot with
        {
            Playback = basePlayback with { Stalls = new StallSummary(1, 0, true, plentyStall) },
            Transfer = fullWindowTransfer,
        });
        Check(activeDecoderStallHint.IsWarning &&
              activeDecoderStallHint.Text.Contains("Download is not the cause") &&
              activeDecoderStallHint.Text.Contains("decoding"),
            "active stall with plenty buffered ahead points to decoding/player");

        var recentDecoderStallHint = SyncDiagnostics.EvaluateHint(slowVideoSnapshot with
        {
            Playback = basePlayback with { Stalls = new StallSummary(1, 2_300, false, plentyStall with { IsActive = false }) },
            Transfer = fullWindowTransfer,
        });
        Check(recentDecoderStallHint.IsWarning &&
              recentDecoderStallHint.Text.Contains("Download was not the cause") &&
              recentDecoderStallHint.Text.Contains("decoding"),
            "recent stall with plenty buffered ahead points to decoding/player after recovery");

        // stall with tiny buffer does NOT claim download is not the cause
        var lowBufferStall = plentyStall with
        {
            IsActive = false,
            IsReadAheadWindowFull = false,
            BufferedAheadSeconds = 0.5,
            BufferedAheadBytes = 256 * 1024,
        };
        var lowBufferStallHint = SyncDiagnostics.EvaluateHint(slowVideoSnapshot with
        {
            Playback = basePlayback with { Stalls = new StallSummary(1, 2_300, false, lowBufferStall) },
        });
        Check(lowBufferStallHint.Text.Contains("Download is slower"),
            "stall with low buffer still blames slow download instead of decoder");

        var driftHint = SyncDiagnostics.EvaluateHint(slowVideoSnapshot with
        {
            Playback = basePlayback with { DriftMs = -1500 },
            Transfer = slowVideoSnapshot.Transfer! with { CachedPercent = 100, CachedBytes = 300L * 1024 * 1024 },
        });
        Check(driftHint.IsWarning && driftHint.Text.Contains("out of sync") && driftHint.Text.Contains("Sync now"),
            "large drift recommends Sync now");

        var healthyHint = SyncDiagnostics.EvaluateHint(slowVideoSnapshot with
        {
            Transfer = slowVideoSnapshot.Transfer! with { CachedPercent = 100, CachedBytes = 300L * 1024 * 1024 },
        });
        Check(!healthyHint.IsWarning && healthyHint.Text.Contains("Fully cached and in sync"),
            "healthy cached playback reports in-sync hint");

        CheckStatusLevels(slowVideoSnapshot, basePlayback, fullWindowTransfer, lowBufferStall);
        CheckHistory();

        var report = SyncDiagnostics.FormatReport(slowVideoSnapshot with
        {
            Playback = basePlayback with { Stalls = new StallSummary(1, 2_300, false, plentyStall with { IsActive = false }) },
            Transfer = fullWindowTransfer,
        });
        Check(report.Contains("Playroom Sync Details") &&
              report.Contains("Connection: Internet (WebRTC direct)") &&
              report.Contains("Expected host position: 1:05.0") &&
              report.Contains("Local position: 1:04.9") &&
              report.Contains("Drift: -80 ms (behind)") &&
              report.Contains("Corrections: 1 (last: -920 ms (auto, 10s ago))") &&
              report.Contains("Stalls: 1 (2.3 s total)") &&
              report.Contains("Last stall: 1:04.0 (5s ago), 2.3 s") &&
              report.Contains("buf 2m 00s") &&
              report.Contains("lat 35 ms") &&
              report.Contains("Round trip: 44 ms (best 38 ms)") &&
              report.Contains("Host offset: +12345 ms (8 samples)") &&
              report.Contains("Source: Through host (from another member)") &&
              report.Contains("Cached: 40.0 MiB / 300.0 MiB (13%)") &&
              report.Contains("Buffered ahead: 2m 08s (64.0 MiB, window full)") &&
              report.Contains("Recent speed: 200.0 KiB/s (1.64 Mbps) (limited by full buffer)") &&
              report.Contains("Average bitrate needed: 4.19 Mbps (512.0 KiB/s)"),
            "sync details report formats buffered ahead, full-buffer speed, stalls and all sections accurately");

        await CheckBufferAheadAndStallRecordingAsync();

        // verify source attribution on RoomMedia without protocol changes
        var hostId = Guid.NewGuid();
        var uploaderId = Guid.NewGuid();
        var viewerId = Guid.NewGuid();
        var fileFromHost = new MediaOffer(Guid.NewGuid(), 1024, ".wav",
            new TrackMetadata("Host track", null, null, TimeSpan.FromSeconds(5), "host.wav"));
        var fileFromMember = new MediaOffer(Guid.NewGuid(), 2048, ".mp4",
            new TrackMetadata("Member video", null, null, TimeSpan.FromSeconds(5), "member.mp4"));
        using var media = new RoomMedia(viewerId, hosting: false);
        using var dummyPeer = new MediaPeer(new NullTransport(), media);
        media.Apply(new RoomUpdate(
            Members: [new(hostId, "Alice", RoomRole.Owner), new(uploaderId, "Bob", RoomRole.Member), new(viewerId, "Carol", RoomRole.Guest)],
            Queue: [new(Guid.NewGuid(), fileFromHost, hostId, "Alice"), new(Guid.NewGuid(), fileFromMember, uploaderId, "Bob")]),
            _ => dummyPeer);
        Check(media.GetTransferSnapshot(fileFromHost.FileId)?.Source == TransferSourceKind.FromHost,
            "host-uploaded file identified as FromHost");
        Check(media.GetTransferSnapshot(fileFromMember.FileId)?.Source == TransferSourceKind.RelayedThroughHost,
            "member-uploaded file identified as RelayedThroughHost while uploader is present");
        media.Apply(new RoomUpdate(
            Members: [new(hostId, "Alice", RoomRole.Owner), new(viewerId, "Carol", RoomRole.Guest)]),
            _ => dummyPeer);
        Check(media.GetTransferSnapshot(fileFromMember.FileId)?.Source == TransferSourceKind.FromHost,
            "retained upload after uploader exit identified as FromHost");
    }

    private static async Task CheckBufferAheadAndStallRecordingAsync()
    {
        // 1. RoomMedia.GetBufferAhead and GetTransferSnapshot calculate contiguous buffered ahead and window-full state
        const int block = MediaOffer.BlockSize;
        var largeOffer = new MediaOffer(Guid.NewGuid(), 100L * block, ".mp4",
            new TrackMetadata("Movie", null, null, TimeSpan.FromSeconds(100), "movie.mp4"));
        var largeTrack = new RoomTrack(Guid.NewGuid(), largeOffer, Guid.NewGuid(), "sender");
        using (var media = new RoomMedia(Guid.NewGuid(), hosting: false,
            cacheCapacity: 64, largeFileThreshold: 32, readAheadChunks: 16))
        {
            var sender = new InstantChunkTransport(largeOffer);
            using var peer = new MediaPeer(sender, media);
            var reader = peer.ReceiveControlAsync();
            media.Apply(new(Queue: [largeTrack]), _ => peer);
            await Until(() => media.IsChunkCached(largeOffer.FileId, 16),
                "large read-ahead filled 16 chunks for buffer-ahead check");

            var atStart = media.GetTransferSnapshot(largeOffer.FileId, positionSeconds: 0, durationSeconds: 100)!;
            Check(atStart.BufferedAheadSeconds is >= 16.5 and <= 17.5 &&
                  atStart.BufferedAheadBytes == 17L * block &&
                  atStart.IsReadAheadWindowFull && !atStart.ReachedEnd,
                $"full read-ahead window reports exact buffered ahead ({atStart.BufferedAheadSeconds:F1}s, {atStart.BufferedAheadBytes} B)");

            var uncached = media.GetTransferSnapshot(largeOffer.FileId, positionSeconds: 60, durationSeconds: 100)!;
            Check(uncached.BufferedAheadSeconds == 0 && uncached.BufferedAheadBytes == 0 && !uncached.IsReadAheadWindowFull,
                "uncached position reports 0 buffered ahead and non-full window");

            sender.Control();
            await reader.WaitAsync(TimeSpan.FromSeconds(3));
        }

        // 2. PlayerViewModel records stalls while SyncDetails is closed, excludes start prep / seek / pause, and resets on track change or leave
        var queue = new System.Collections.ObjectModel.ObservableCollection<QueueTrackViewModel>();
        var engine = new FakeSyncPlayer();
        using var player = new PlayerViewModel(queue, engine, action => action());
        player.PreparingDebounceMs = 40;
        player.EngineBufferingDebounceMs = 40;
        player.PositionStallMs = 5000;
        player.ManualSeekStallGraceMs = 400;

        var track1 = new QueueTrackViewModel(
            MediaSource.FromFile("/tmp/sample-1.mp4"),
            new TrackMetadata("Film 1", null, null, TimeSpan.FromMinutes(10), "sample-1.mp4"),
            "Owner");
        var track2 = new QueueTrackViewModel(
            MediaSource.FromFile("/tmp/sample-2.mp4"),
            new TrackMetadata("Film 2", null, null, TimeSpan.FromMinutes(10), "sample-2.mp4"),
            "Owner");
        queue.Add(track1);
        queue.Add(track2);

        player.PlayTrack(track1);
        engine.EmitPosition(TimeSpan.FromSeconds(30));

        // manual seek suppresses false stall recording during seek rebuffer
        player.Position = 60;
        engine.EmitBuffering(true);
        await Task.Delay(70);
        player.EvaluateBuffering();
        engine.EmitBuffering(false);
        Check(player.GetSyncSnapshot(track1).EffectiveStalls.Count == 0,
            "manual seek buffering is excluded from stall history");

        // wait past manual seek grace, then pause -> paused never records a stall
        await Task.Delay(420);
        player.PlayPauseCommand.Execute(null);
        engine.EmitBuffering(true);
        await Task.Delay(70);
        player.EvaluateBuffering();
        Check(player.GetSyncSnapshot(track1).EffectiveStalls.Count == 0,
            "paused state is excluded from stall history");

        // resume and trigger a genuine mid-playback stall (SyncDetails is not open at all)
        player.PlayPauseCommand.Execute(null);
        engine.EmitPosition(TimeSpan.FromSeconds(65));
        engine.EmitBuffering(true);
        await Task.Delay(70);
        player.EvaluateBuffering();
        var during = player.GetSyncSnapshot(track1).EffectiveStalls;
        Check(player.IsBuffering && during.Count == 1 && during.IsCurrentlyStalled &&
              during.LastStall is { IsActive: true, PlaybackPositionMs: 65_000, BufferedAheadSeconds: > 500 },
            "mid-playback stall recorded automatically while SyncDetails is closed");

        await Task.Delay(60);
        engine.EmitBuffering(false);
        var after = player.GetSyncSnapshot(track1).EffectiveStalls;
        Check(!player.IsBuffering && after.Count == 1 && !after.IsCurrentlyStalled &&
              after.TotalStalledMs >= 40 && after.LastStall is { IsActive: false, DurationMs: >= 40 },
            $"stall end updates count, duration and total stalled time ({after.TotalStalledMs} ms)");

        // changing track resets stall history
        player.PlayTrack(track2);
        Check(player.GetSyncSnapshot(track2).EffectiveStalls.Count == 0 &&
              player.GetSyncSnapshot(track2).EffectiveStalls.LastStall is null,
            "changing item resets stall history");

        // leaving room (clearing Session) resets stall history
        engine.EmitPosition(TimeSpan.FromSeconds(10));
        engine.EmitBuffering(true);
        await Task.Delay(70);
        player.EvaluateBuffering();
        engine.EmitBuffering(false);
        Check(player.GetSyncSnapshot(track2).EffectiveStalls.Count == 1, "second track recorded its own stall");
        player.Session = null;
        Check(player.GetSyncSnapshot(track2).EffectiveStalls.Count == 0,
            "leaving room resets stall history");

        // ordinary start preparation (waiting for scheduled host deadline) is excluded from stall history
        using var prepHost = RoomSession.Create("Owner", "Prep room", "", port: 0);
        prepHost.Start();
        var prepTrack = new QueueTrackViewModel(
            MediaSource.FromFile("/tmp/sample-1.mp4"),
            new TrackMetadata("Prep film", null, null, TimeSpan.FromMinutes(10), "sample-1.mp4"),
            "Owner");
        queue.Clear();
        queue.Add(prepTrack);
        player.Session = prepHost;
        player.PreparingDebounceMs = 30;
        player.ApplyPlayback(new Playback(prepTrack.Id, true, 0, prepHost.Sync.NowMs + 350));
        await Task.Delay(80);
        player.EvaluateBuffering();
        Check(player.IsBuffering && player.GetSyncSnapshot(prepTrack).EffectiveStalls.Count == 0,
            "ordinary start preparation buffering is excluded from stall history");

        // LibVLC reports its position only every 250 to 500 ms, which must not show up as drift between reports
        await Until(() => engine.IsPlaying && player.GetSyncSnapshot(prepTrack).DriftMs is not null, "prepared film started");
        engine.EmitPosition(TimeSpan.FromMilliseconds(player.GetSyncSnapshot(prepTrack).ExpectedPositionMs!.Value - 100));
        await Task.Delay(300);
        var betweenReports = player.GetSyncSnapshot(prepTrack).DriftMs;
        Check(betweenReports is > -140 and < -60,
            $"drift stays steady between engine position reports ({betweenReports} ms)");
        await Task.Delay(900);
        var silent = player.GetSyncSnapshot(prepTrack).DriftMs;
        Check(silent < -1000, $"an engine that stopped reporting still shows as behind ({silent} ms)");
        player.Session = null;
    }

    private sealed class InstantChunkTransport(MediaOffer offer) : IRoomTransport
    {
        private readonly System.Threading.Channels.Channel<RoomPacket> _replies =
            System.Threading.Channels.Channel.CreateUnbounded<RoomPacket>();

        public Task SendAsync<T>(T message)
        {
            if (message is RoomPacket { Request: { } req })
            {
                var bytes = new byte[offer.LengthOf(req.Index)];
                _replies.Writer.TryWrite(new(Data: new ChunkData(req.RequestId, bytes)));
            }

            return Task.CompletedTask;
        }

        public void Control() => _replies.Writer.TryWrite(new(Update: new RoomUpdate()));

        public async Task<T> ReceiveAsync<T>(CancellationToken cancellation = default) where T : class =>
            (T)(object)await _replies.Reader.ReadAsync(cancellation);

        public void Dispose() => _replies.Writer.TryComplete();
    }

    private sealed class FakeSyncPlayer : IMediaPlayer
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

    private sealed class NullTransport : IRoomTransport
    {
        public Task SendAsync<T>(T message) => Task.CompletedTask;
        public Task<T> ReceiveAsync<T>(CancellationToken cancellation = default) where T : class =>
            new TaskCompletionSource<T>().Task.WaitAsync(cancellation);
        public void Dispose() { }
    }

    private static void CheckStatusLevels(SyncDetailsSnapshot slow, PlaybackSyncSnapshot playback,
        TransferItemSnapshot healthyTransfer, StallEventInfo lowBufferStall)
    {
        var healthy = slow with { Transfer = healthyTransfer };
        CheckStatus(healthy, SyncStatusLevel.Good, "Good", "healthy playback");
        CheckStatus(healthy with { Playback = playback with { DriftMs = -400 } },
            SyncStatusLevel.Warning, "Needs attention", "drift that is not corrected automatically");
        CheckStatus(slow, SyncStatusLevel.Warning, "Needs attention", "slow download");
        CheckStatus(slow with { Transfer = healthyTransfer with { RecentTimeouts = 1 } },
            SyncStatusLevel.Problem, "Problem", "chunk timeouts");
        CheckStatus(slow with
        {
            Playback = playback with { Stalls = new StallSummary(1, 0, true, lowBufferStall with { IsActive = true }) },
        }, SyncStatusLevel.Problem, "Stalled", "active stall during a slow download");
        CheckStatus(healthy with { Playback = playback with { IsPlaying = false } },
            SyncStatusLevel.Neutral, "Paused", "paused playback");
        CheckStatus(healthy with { IsCurrentItem = false, Playback = PlaybackSyncSnapshot.Empty },
            SyncStatusLevel.Neutral, "Not playing", "another selected item");
        CheckStatus(healthy with { HasItem = false, Playback = PlaybackSyncSnapshot.Empty, Transfer = null },
            SyncStatusLevel.Neutral, "Nothing playing", "empty queue");

        var uploading = SyncDiagnostics.FormatReport(healthy with
        {
            UploadBytesPerSecond = 1024 * 1024,
            UploadedBytes = 5L * 1024 * 1024,
        });
        Check(uploading.Contains("Status: Good") && uploading.Contains("1.00 MiB/s (8.39 Mbps), 5.0 MiB sent") &&
              !SyncDiagnostics.FormatReport(healthy).Contains("Upload"),
            "report includes the status and, only for members who sent data, the upload");

        static void CheckStatus(SyncDetailsSnapshot snapshot, SyncStatusLevel level, string label, string name)
        {
            var hint = SyncDiagnostics.EvaluateHint(snapshot);
            Check(hint.Level == level && SyncDiagnostics.FormatStatus(hint.Level, snapshot) == label,
                $"{name} shows {label} (got {hint.Level}: {hint.Text})");
        }
    }

    private static void CheckHistory()
    {
        var history = new SyncHistory();
        for (var second = 1; second <= 200; second++)
        {
            history.Add(new SyncSample(second * 1000, second, null, null, second == 150 ? null : -second, null, false));
        }

        Check(history.Samples.Count == 121 && history.Samples[0].TickMs == 80_000,
            "history keeps only the last two minutes");

        long? shared = null;
        var chart = new HistoryChartViewModel("Test", s => s.DriftMs, v => $"{v:0}", (_, _) => "range",
            minimumSpan: 250, aroundZero: true, tick => shared = tick);
        chart.Update(history.Samples, reference: null);
        Check(chart.ValueText == "-200" && chart.CaptionText == "range" &&
              chart.Data is { Minimum: < -249, Maximum: > 249, StartTickMs: 80_000, EndTickMs: 200_000 },
            "drift chart shows the latest value on a range centered on zero");
        chart.HoverTick = 150_000;
        Check(chart.ValueText == "\u2014" && chart.CaptionText == "50 s ago" && shared == 150_000,
            "hovering a gap shows its age instead of a made-up value");
        chart.HoverTick = null;
        Check(chart.ValueText == "-200" && shared is null, "leaving the chart restores the latest value");
    }

    public static async Task CheckPlayerAsync(MainWindowViewModel host, MainWindowViewModel client,
        LibVlcMediaPlayer engine)
    {
        var session = client.Player.Session!;
        await Until(() => session.Clock.SampleCount >= 3, "multiple clock samples exchanged during playback");
        Check(Math.Abs(session.Clock.OffsetMs) < 100, "same-machine clock estimate within 100 ms");

        Playback? sent = null;
        Playback? received = null;
        var changes = 0;
        void ObserveHost(RoomUpdate update)
        {
            if (update.Playback is { } state)
            {
                sent = state;
                changes++;
            }
        }

        void ObserveClient(RoomUpdate update) => received = update.Playback ?? received;
        var owner = host.Player.Session!;
        owner.Updated += ObserveHost;
        session.Updated += ObserveClient;
        try
        {
            host.Player.Position = 8;
            Check(sent is { Playing: true, PositionMs: 8000 } && sent.AtMs > owner.Clock.NowMs,
                "playing seek scheduled ahead on the host");
            await Until(() => received == sent, "client received the exact host timeline");
            host.Player.PlayPauseCommand.Execute(null);
            await Until(() => received == sent && !client.Player.IsPlaying && !engine.IsPlaying,
                "pause supersedes a scheduled seek");
            await Task.Delay(PlaybackSync.StartLeadMs + 100);
            Check(!engine.IsPlaying && client.Player.Position == 8 && host.Player.Position == 8,
                "cancelled deadline never starts audio");

            host.Player.PlayPauseCommand.Execute(null);
            await Until(() => received == sent && engine.IsPlaying && engine.Position.TotalSeconds > 8.3,
                "scheduled resume starts both engines");
            var playing = sent!;
            var beforeDrift = changes;
            await CheckDriftAsync(engine, playing, owner.Clock, -4000);
            await CheckDriftAsync(engine, playing, owner.Clock, 4000);
            Check(changes == beforeDrift && host.Player.IsPlaying && host.Player.Position > 8,
                "drift corrections stay local and leave the host playing");

            // manual sync realigns even below the automatic drift threshold, for any role, without room commands
            var previousRole = host.CurrentRoom!.Members[1].Role;
            host.CurrentRoom.Members[1].SelectedRole = RoomRole.Guest;
            await Until(() => !client.CanControlPlayback && !client.CanEditQueue, "client demoted to guest for manual sync");
            Check(client.CanSyncTrack(client.Player.CurrentTrack),
                "guest can run Sync now on the current item");
            Check(host.CanSyncTrack(host.Player.CurrentTrack),
                "host can run Sync now on the current local item");
            var beforeManual = changes;
            await CheckManualSyncAsync(client, engine, playing, owner.Clock, -500);
            Check(changes == beforeManual && host.Player.IsPlaying,
                "manual sync stays local and sends no room commands");

            // verify live sync details panel, timer subscription lifecycle, and privacy-safe copied text
            Check(!client.SyncDetails.IsOpen && !client.SyncDetails.IsTimerRunning &&
                  !client.SyncDetails.HasActiveSubscriptions,
                "sync details starts closed with no active timer or subscriptions");
            Check(client.SyncDetails.IsRecordingHistory && client.SyncDetails.History.Samples.Count >= 3 &&
                  host.SyncDetails.IsRecordingHistory,
                "chart history is recorded while sync details is closed");
            client.OpenSyncDetails(client.Player.CurrentTrack);
            Check(client.SyncDetails.Charts.Select(c => c.Title).SequenceEqual(
                      ["Download", "Buffered ahead", "Drift", "Round trip"]) && client.SyncDetails.HasCharts &&
                  client.SyncDetails.Charts.All(c => c.Data is { Points.Count: >= 3 }),
                $"guest sees download, buffer, drift and round trip charts " +
                $"(got {string.Join(", ", client.SyncDetails.Charts.Select(c => c.Title))})");
            host.OpenSyncDetails(null);
            Check(host.SyncDetails.Charts.Select(c => c.Title).SequenceEqual(["Upload", "Drift"]) &&
                  host.SyncDetails.ShowUpload && owner.Media.UploadedBytes > 0,
                "host sees upload and drift charts and counts sent chunks");
            host.SyncDetails.Close();
            Check(client.SyncDetails.IsOpen && client.SyncDetails.IsTimerRunning &&
                  client.SyncDetails.HasActiveSubscriptions,
                "opening sync details starts 1s refresh timer and subscriptions");
            Check(int.TryParse(client.SyncDetails.CorrectionsText, out var correctionCount) && correctionCount >= 3 &&
                  client.SyncDetails.LastCorrectionText.Contains("manual") &&
                  client.SyncDetails.TransferSourceText == "From host" &&
                  !client.SyncDetails.RoundTripText.Contains("Measuring"),
                "sync details reflects live corrections, source, and clock RTT");
            var copiedReport = client.SyncDetails.BuildReportText();
            Check(copiedReport.Contains("Playroom Sync Details") &&
                  copiedReport.Contains("Corrections:") &&
                  copiedReport.Contains("Round trip:") &&
                  copiedReport.Contains("Average bitrate needed:"),
                "copied sync details includes playback, clock, transfer and media metrics");
            Check(!copiedReport.Contains(host.UserName, StringComparison.OrdinalIgnoreCase) &&
                  !copiedReport.Contains(host.CurrentRoom.Name, StringComparison.OrdinalIgnoreCase) &&
                  (string.IsNullOrEmpty(host.CurrentRoom.JoinCode) || !copiedReport.Contains(host.CurrentRoom.JoinCode)) &&
                  (string.IsNullOrEmpty(host.CurrentRoom.LanAddress) || !copiedReport.Contains(host.CurrentRoom.LanAddress)) &&
                  !copiedReport.Contains(host.Queue[0].Source.Location, StringComparison.OrdinalIgnoreCase) &&
                  !copiedReport.Contains("127.0.0.1") &&
                  !copiedReport.Contains("playroom-tests-") &&
                  !copiedReport.Contains("Silent test.wav", StringComparison.OrdinalIgnoreCase),
                "copied sync details omits file paths, room code, password, IP addresses and member names");
            client.SyncDetails.Close();
            Check(!client.SyncDetails.IsOpen && !client.SyncDetails.IsTimerRunning &&
                  !client.SyncDetails.HasActiveSubscriptions,
                "closing sync details stops refresh timer and unsubscribes");

            host.CurrentRoom.Members[1].SelectedRole = previousRole;
            await Until(() => client.CurrentRoom?.LocalMember?.Role == previousRole, "client role restored");

            // a late playing command on an already-loaded track must not stay paused after pause-seek-resume
            var late = playing with { PositionMs = 10_000, AtMs = session.Sync.NowMs - 200 };
            client.Player.ApplyPlayback(late);
            await Task.Delay(350);
            var afterResume = engine.Position;
            await Until(() => engine.IsPlaying && engine.Position > afterResume + TimeSpan.FromMilliseconds(250),
                "late playing command keeps playback running");
        }
        finally
        {
            owner.Updated -= ObserveHost;
            session.Updated -= ObserveClient;
        }
    }

    private static async Task CheckDriftAsync(LibVlcMediaPlayer engine, Playback state, RoomClock clock, int offset)
    {
        var observed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Measure(TimeSpan sample)
        {
            var now = clock.NowMs;
            var error = (long)sample.TotalMilliseconds - state.PositionAt(now);
            if (Math.Abs(error - offset) < 500)
            {
                observed.TrySetResult(now);
            }

            // wait for advancing audio beyond the immediate seek notification
            if (observed.Task.IsCompletedSuccessfully && now - observed.Task.Result > 300 && Math.Abs(error) < 250)
            {
                recovered.TrySetResult(error);
            }
        }

        engine.PositionChanged += Measure;
        try
        {
            engine.Seek(TimeSpan.FromMilliseconds(state.PositionAt(clock.NowMs) + offset));
            await observed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var error = await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(Math.Abs(error) < 250, $"corrected {offset} ms drift to {error} ms during playback");
        }
        finally
        {
            engine.PositionChanged -= Measure;
        }
    }

    private static async Task CheckManualSyncAsync(MainWindowViewModel client, LibVlcMediaPlayer engine,
        Playback state, RoomClock clock, int offset)
    {
        var observed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        long syncedAt = 0;
        void Measure(TimeSpan sample)
        {
            var now = clock.NowMs;
            var error = (long)sample.TotalMilliseconds - state.PositionAt(now);
            var start = Volatile.Read(ref syncedAt);
            if (start == 0 && Math.Abs(error - offset) < 200)
            {
                observed.TrySetResult(now);
            }

            if (start != 0 && now - start > 100 && Math.Abs(error) < 250)
            {
                recovered.TrySetResult(error);
            }
        }

        engine.PositionChanged += Measure;
        try
        {
            engine.Seek(TimeSpan.FromMilliseconds(state.PositionAt(clock.NowMs) + offset));
            await observed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Volatile.Write(ref syncedAt, clock.NowMs);
            client.SyncTrackNow(client.Queue[0]);
            var error = await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(Math.Abs(error) < 250, $"manual sync corrected {offset} ms sub-threshold drift to {error} ms");
        }
        finally
        {
            engine.PositionChanged -= Measure;
        }
    }
}
