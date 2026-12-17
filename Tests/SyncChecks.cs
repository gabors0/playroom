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

        CheckDiagnostics();
    }

    private static void CheckDiagnostics()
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

        stats.RecordFailure();
        stats.RecordTimeout();
        var aged = stats.Snapshot(18_000);
        Check(aged.RecentBytesPerSecond == 0 && aged.Failures == 1 && aged.Timeouts == 1 &&
              aged.RecentLatencyMs == 70,
            "transfer speed decays after the sliding window while retaining error counters");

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
                Timeouts: 0),
            SampledAtTickMs: 100_000);

        var slowHint = SyncDiagnostics.EvaluateHint(slowVideoSnapshot);
        Check(slowHint.IsWarning && slowHint.Text.Contains("Download is slower than this video needs") &&
              slowHint.Text.Contains("relayed through the host"),
            "slow relayed video produces plain-language bitrate hint");

        var timeoutHint = SyncDiagnostics.EvaluateHint(slowVideoSnapshot with
        {
            Transfer = slowVideoSnapshot.Transfer! with { Timeouts = 2 },
        });
        Check(timeoutHint.IsWarning && timeoutHint.Text.Contains("timing out"),
            "timeouts take priority in diagnostic hint");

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

        var report = SyncDiagnostics.FormatReport(slowVideoSnapshot);
        Check(report.Contains("Playroom Sync Details") &&
              report.Contains("Connection: Internet (WebRTC direct)") &&
              report.Contains("Expected host position: 1:05.0") &&
              report.Contains("Local position: 1:04.9") &&
              report.Contains("Drift: -80 ms (behind)") &&
              report.Contains("Corrections: 1 (last: -920 ms (auto, 10s ago))") &&
              report.Contains("Round trip: 44 ms (best 38 ms)") &&
              report.Contains("Host offset: +12345 ms (8 samples)") &&
              report.Contains("Source: Through host (from another member)") &&
              report.Contains("Cached: 40.0 MiB / 300.0 MiB (13%)") &&
              report.Contains("Average bitrate needed: 4.19 Mbps (512.0 KiB/s)") &&
              report.Contains("Hint: Download is slower than this video needs"),
            "sync details report formats all sections and metrics accurately");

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

    private sealed class NullTransport : IRoomTransport
    {
        public Task SendAsync<T>(T message) => Task.CompletedTask;
        public Task<T> ReceiveAsync<T>(CancellationToken cancellation = default) where T : class =>
            new TaskCompletionSource<T>().Task.WaitAsync(cancellation);
        public void Dispose() { }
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
            client.OpenSyncDetails(client.Player.CurrentTrack);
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
