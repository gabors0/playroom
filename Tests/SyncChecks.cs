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
        Check(clock.Observe(1000, new(9_000_010, 9_000_090), 1100) && clock.OffsetMs == 8_999_000,
            "clock accounts for different uptimes, transit and host processing");
        Check(clock.Observe(2000, new(9_001_010, 9_001_010), 2820) && clock.OffsetMs == 8_999_000,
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
