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
        CheckHostedRoomPauseOnBuffer();
        await CheckPausedBufferRecoveryWithoutDeadlockAsync(directory);
        await CheckCooldownStallRecoveryAsync(directory);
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
            vm.SetLocalMode(true);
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
            vm.SetLocalMode(false);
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

    private static void CheckHostedRoomPauseOnBuffer()
    {
        var now = 10_000L;
        var room = new HostedRoom("Owner", "Movie night", "", clock: () => now);
        var owner = room.OwnerId;
        var admin = Guid.NewGuid();
        var member = Guid.NewGuid();
        var guest = Guid.NewGuid();

        room.Join(admin, new("Admin", "", null, RoomSession.Protocol));
        room.Apply(owner, new(RoomAction.SetRole, admin, Role: RoomRole.Admin), _ => false);
        room.Join(member, new("Member", "", null, RoomSession.Protocol));
        room.Apply(owner, new(RoomAction.SetRole, member, Role: RoomRole.Member), _ => false);
        room.Join(guest, new("Guest", "", null, RoomSession.Protocol));

        // off by default
        var snap = room.Snapshot(guest);
        Check(snap.Buffering is { PauseOnBuffer: false, Waiting: false, WaitingMembers.Length: 0 },
            "pause-on-buffer is off by default in room snapshot");

        // permissions: Guest and Member cannot toggle; Admin and Owner can
        Check(room.Apply(guest, new(RoomAction.SetPauseOnBuffer, Flag: true), _ => false).Error is not null,
            "guest denied SetPauseOnBuffer");
        Check(room.Apply(member, new(RoomAction.SetPauseOnBuffer, Flag: true), _ => false).Error is not null,
            "member denied SetPauseOnBuffer");
        var toggled = room.Apply(admin, new(RoomAction.SetPauseOnBuffer, Flag: true), _ => false);
        Check(toggled.Error is null && toggled.Buffering is { PauseOnBuffer: true, Waiting: false },
            "admin enabled SetPauseOnBuffer");

        // add an audio track and two video tracks
        var audioOffer = new MediaOffer(Guid.NewGuid(), 1024 * 1024, ".mp3",
            new TrackMetadata("Song", null, null, TimeSpan.FromMinutes(3), "song.mp3"));
        var videoOffer1 = new MediaOffer(Guid.NewGuid(), 50L * 1024 * 1024, ".mp4",
            new TrackMetadata("Film 1", null, null, TimeSpan.FromMinutes(10), "film1.mp4"));
        var videoOffer2 = new MediaOffer(Guid.NewGuid(), 50L * 1024 * 1024, ".mkv",
            new TrackMetadata("Film 2", null, null, TimeSpan.FromMinutes(10), "film2.mkv"));
        var added = room.Apply(owner, new(RoomAction.Add, Tracks: [audioOffer, videoOffer1, videoOffer2]), _ => false);
        var audioTrack = added.Queue![0];
        var video1 = added.Queue[1];
        var video2 = added.Queue[2];

        // audio track ignores buffering reports
        room.Apply(owner, new(RoomAction.Play, audioTrack.Id), _ => false);
        var audioBuf = room.Apply(guest, new(RoomAction.SetBuffering, audioTrack.Id, Flag: true), _ => false);
        Check(audioBuf.Playback is null && audioBuf.Buffering is null,
            "audio playback ignores pause-on-buffer reports");

        // start video 1
        room.Apply(owner, new(RoomAction.Play, video1.Id), _ => false);
        now += 1000;

        // wrong/stale track ID is ignored
        var wrongTrack = room.Apply(guest, new(RoomAction.SetBuffering, video2.Id, Flag: true), _ => false);
        Check(wrongTrack.Playback is null && wrongTrack.Buffering is null,
            "buffering report for non-current track is ignored");

        // guest (lowest role) reports buffering -> pauses for everyone
        var autoPause = room.Apply(guest, new(RoomAction.SetBuffering, video1.Id, Flag: true), _ => false);
        Check(autoPause.Playback is { Playing: false } &&
              autoPause.Buffering is { PauseOnBuffer: true, Waiting: true } &&
              autoPause.Buffering.WaitingMembers.SequenceEqual([guest]),
            "guest buffering report auto-pauses video for everyone");

        // second member also buffers -> added to waiting list
        var secondBuf = room.Apply(member, new(RoomAction.SetBuffering, video1.Id, Flag: true), _ => false);
        Check(secondBuf.Playback is null &&
              secondBuf.Buffering is { Waiting: true } &&
              secondBuf.Buffering.WaitingMembers.ToHashSet().SetEquals([guest, member]),
            "additional buffering member joins waiting list");

        // first member clears -> still paused waiting for second member
        var firstClear = room.Apply(guest, new(RoomAction.SetBuffering, video1.Id, Flag: false), _ => false);
        Check(firstClear.Playback is null &&
              firstClear.Buffering is { Waiting: true } &&
              firstClear.Buffering.WaitingMembers.SequenceEqual([member]),
            "clearing one of two buffering members keeps room paused");

        // second member clears -> auto-resumes for everyone
        var allClear = room.Apply(member, new(RoomAction.SetBuffering, video1.Id, Flag: false), _ => false);
        Check(allClear.Playback is { Playing: true } &&
              allClear.Buffering is { PauseOnBuffer: true, Waiting: false, WaitingMembers.Length: 0 },
            "auto-resumes once last buffering member clears");

        // anti-loop cooldown immediately after auto-resume
        var tooSoon = room.Apply(guest, new(RoomAction.SetBuffering, video1.Id, Flag: true), _ => false);
        Check(tooSoon.Playback is null && tooSoon.Buffering is null,
            "rapid buffering report during post-resume cooldown does not re-pause");

        // advance past cooldown -> auto-pause works again
        now += HostedRoom.AutoPauseCooldownMs + 50;
        var pausedAgain = room.Apply(guest, new(RoomAction.SetBuffering, video1.Id, Flag: true), _ => false);
        Check(pausedAgain.Playback is { Playing: false } && pausedAgain.Buffering is { Waiting: true },
            "buffering auto-pauses again after cooldown elapses");

        // manual pause while auto-paused must NOT be undone by auto-resume
        var manualPause = room.Apply(owner, new(RoomAction.Pause), _ => false);
        Check(manualPause.Playback is { Playing: false } &&
              manualPause.Buffering is { Waiting: false, WaitingMembers.Length: 0 },
            "manual pause clears auto-pause waiting state");
        var lateClear = room.Apply(guest, new(RoomAction.SetBuffering, video1.Id, Flag: false), _ => false);
        Check(lateClear.Playback is null && lateClear.Buffering is null,
            "clearing buffering after manual pause does not auto-resume");
        var reportWhilePaused = room.Apply(guest, new(RoomAction.SetBuffering, video1.Id, Flag: true), _ => false);
        Check(reportWhilePaused.Playback is null && reportWhilePaused.Buffering is null,
            "buffering report while manually paused is ignored");

        // manual resume overrides waiting and sets override cooldown
        room.Apply(owner, new(RoomAction.Resume), _ => false);
        now += 1000;
        room.Apply(guest, new(RoomAction.SetBuffering, video1.Id, Flag: true), _ => false);
        var overrideResume = room.Apply(admin, new(RoomAction.Resume), _ => false);
        Check(overrideResume.Playback is { Playing: true } &&
              overrideResume.Buffering is { Waiting: false, WaitingMembers.Length: 0 },
            "manual resume overrides buffering wait");
        var blockedAfterOverride = room.Apply(guest, new(RoomAction.SetBuffering, video1.Id, Flag: true), _ => false);
        Check(blockedAfterOverride.Playback is null && blockedAfterOverride.Buffering is null,
            "manual override suppresses immediate re-pause");

        // leaving / disconnecting / being kicked removes member from waiting list and resumes
        now += HostedRoom.ManualOverrideCooldownMs + 50;
        room.Apply(guest, new(RoomAction.SetBuffering, video1.Id, Flag: true), _ => false);
        var left = room.Leave(guest, _ => false, interrupted: true);
        Check(left.Playback is { Playing: true } &&
              left.Buffering is { Waiting: false, WaitingMembers.Length: 0 },
            "disconnecting buffering member stops counting and resumes room");

        now += HostedRoom.AutoPauseCooldownMs + 50;
        room.Apply(member, new(RoomAction.SetBuffering, video1.Id, Flag: true), _ => false);
        var kicked = room.Apply(owner, new(RoomAction.Kick, member), _ => false);
        Check(kicked.Playback is { Playing: true } &&
              kicked.Buffering is { Waiting: false, WaitingMembers.Length: 0 },
            "kicking buffering member stops counting and resumes room");

        // Next while auto-paused continues playback and clears waiting state
        var guest2 = Guid.NewGuid();
        room.Join(guest2, new("Guest 2", "", null, RoomSession.Protocol));
        now += HostedRoom.AutoPauseCooldownMs + 50;
        room.Apply(guest2, new(RoomAction.SetBuffering, video1.Id, Flag: true), _ => false);
        var skipped = room.Apply(owner, new(RoomAction.Next), _ => false);
        Check(skipped.Playback?.TrackId == video2.Id && skipped.Playback.Playing &&
              skipped.Buffering is { PauseOnBuffer: true, Waiting: false, WaitingMembers.Length: 0 },
            "Next while auto-paused continues playback and clears waiting state");

        // Previous while auto-paused continues playback and clears waiting state
        room.Apply(guest2, new(RoomAction.SetBuffering, video2.Id, Flag: true), _ => false);
        var wentBack = room.Apply(owner, new(RoomAction.Previous), _ => false);
        Check(wentBack.Playback is { Playing: true } && wentBack.Playback.TrackId == video1.Id &&
              wentBack.Buffering is { PauseOnBuffer: true, Waiting: false, WaitingMembers.Length: 0 },
            "Previous while auto-paused continues playback and clears waiting state");

        // Seek while auto-paused continues playback at the new position and clears waiting state
        room.Apply(guest2, new(RoomAction.SetBuffering, video1.Id, Flag: true), _ => false);
        var sought = room.Apply(owner, new(RoomAction.Seek, video1.Id, PositionMs: 120_000), _ => false);
        Check(sought.Playback is { Playing: true, PositionMs: 120_000 } &&
              sought.Buffering is { PauseOnBuffer: true, Waiting: false, WaitingMembers.Length: 0 },
            "Seek while auto-paused continues playback at new position and clears waiting state");

        // stalls at the sought position can be reported immediately
        var stallAfterSeek = room.Apply(guest2, new(RoomAction.SetBuffering, video1.Id, Flag: true), _ => false);
        Check(stallAfterSeek.Playback is { Playing: false } && stallAfterSeek.Buffering is { Waiting: true },
            "stall at new position after seek auto-pauses again");

        // ReplaceVideo while auto-paused continues playback and clears waiting state
        var videoOffer1Hq = new MediaOffer(Guid.NewGuid(), 80L * 1024 * 1024, ".mp4",
            new TrackMetadata("Film 1 HQ", null, null, TimeSpan.FromMinutes(10), "film1-hq.mp4"));
        var replaced = room.Apply(owner, new(RoomAction.ReplaceVideo, video1.Id, Tracks: [videoOffer1Hq]), _ => false);
        var video1Hq = replaced.Queue![1];
        Check(replaced.Playback is { Playing: true } && replaced.Playback.TrackId == video1Hq.Id &&
              replaced.Buffering is { PauseOnBuffer: true, Waiting: false, WaitingMembers.Length: 0 },
            "ReplaceVideo while auto-paused continues playback and clears waiting state");

        // Seek, Previous, Next and ReplaceVideo during a real manual pause must stay paused
        room.Apply(owner, new(RoomAction.Pause), _ => false);
        var manualSeek = room.Apply(owner, new(RoomAction.Seek, video1Hq.Id, PositionMs: 60_000), _ => false);
        Check(manualSeek.Playback is { Playing: false, PositionMs: 60_000 },
            "Seek during manual pause stays paused");
        var manualNext = room.Apply(owner, new(RoomAction.Next), _ => false);
        Check(manualNext.Playback is { Playing: false } && manualNext.Playback.TrackId == video2.Id,
            "Next during manual pause stays paused");
        var manualPrev = room.Apply(owner, new(RoomAction.Previous), _ => false);
        Check(manualPrev.Playback is { Playing: false } && manualPrev.Playback.TrackId == video1Hq.Id,
            "Previous during manual pause stays paused");
        var videoOffer1Sd = new MediaOffer(Guid.NewGuid(), 30L * 1024 * 1024, ".mp4",
            new TrackMetadata("Film 1 SD", null, null, TimeSpan.FromMinutes(10), "film1-sd.mp4"));
        var manualReplace = room.Apply(owner, new(RoomAction.ReplaceVideo, video1Hq.Id, Tracks: [videoOffer1Sd]), _ => false);
        Check(manualReplace.Playback is { Playing: false },
            "ReplaceVideo during manual pause stays paused");

        // turning PauseOnBuffer off while waiting clears waiting and resumes
        room.Apply(owner, new(RoomAction.Play, video2.Id), _ => false);
        room.Apply(guest2, new(RoomAction.SetBuffering, video2.Id, Flag: true), _ => false);
        var disabled = room.Apply(owner, new(RoomAction.SetPauseOnBuffer, Flag: false), _ => false);
        Check(disabled.Playback is { Playing: true } &&
              disabled.Buffering is { PauseOnBuffer: false, Waiting: false, WaitingMembers.Length: 0 },
            "disabling PauseOnBuffer while waiting clears wait and resumes");
    }

    private static async Task CheckPausedBufferRecoveryWithoutDeadlockAsync(DirectoryInfo directory)
    {
        // verify HasBufferedAhead caps required chunks inside read-ahead window and handles EOF cleanly
        const int block = MediaOffer.BlockSize;
        // extreme bitrate: 100 chunks (12.8 MiB) in 5 s -> 5 s would need 100 chunks, far exceeding readAhead=16
        var highBitrate = new MediaOffer(Guid.NewGuid(), 100L * block, ".mp4",
            new TrackMetadata("High bitrate", null, null, TimeSpan.FromSeconds(5), "huge.mp4"));
        var track = new RoomTrack(Guid.NewGuid(), highBitrate, Guid.NewGuid(), "sender");
        using (var media = new RoomMedia(Guid.NewGuid(), hosting: false,
            cacheCapacity: 64, largeFileThreshold: 32, readAheadChunks: 16))
        {
            var sender = new FakeChunkTransport(highBitrate);
            using var peer = new MediaPeer(sender, media);
            var reader = peer.ReceiveControlAsync();
            media.Apply(new(Queue: [track]), _ => peer);
            // even while paused, read-ahead fills up to 16 chunks, which satisfies the capped 5s threshold (<= 8 chunks)
            await Until(() => media.HasBufferedAhead(highBitrate.FileId, TimeSpan.Zero, highBitrate.Metadata.Duration, 5.0),
                "high-bitrate recovery threshold is capped inside read-ahead window so paused recovery cannot deadlock");

            // near EOF (4.9 s -> chunk 98): only chunks 98..99 exist and must satisfy recovery without deadlock
            media.SetPositionHint(highBitrate.FileId, TimeSpan.FromSeconds(4.9), highBitrate.Metadata.Duration);
            await Until(() => media.HasBufferedAhead(highBitrate.FileId, TimeSpan.FromSeconds(4.9), highBitrate.Metadata.Duration, 5.0),
                "recovery near end of file completes at EOF without deadlock");

            sender.Control();
            await reader.WaitAsync(TimeSpan.FromSeconds(3));
        }

        // live host + guest room check: guest stalls on remote video, room auto-pauses with name, recovers while paused
        var hostEngine = new FakeBufferingPlayer { Duration = TimeSpan.FromSeconds(16) };
        var guestEngine = new FakeBufferingPlayer { Duration = TimeSpan.FromSeconds(16) };
        using var hostVm = new MainWindowViewModel(() => { }, hostEngine,
            new JsonSettingsService(Path.Combine(directory.FullName, "pob-host.json")));
        using var guestVm = new MainWindowViewModel(() => { }, guestEngine,
            new JsonSettingsService(Path.Combine(directory.FullName, "pob-guest.json")));
        guestVm.Player.EngineBufferingDebounceMs = 80;
        guestVm.Player.PositionStallMs = 5000;

        hostVm.UserName = "Host";
        guestVm.UserName = "Alice";
        using var hostSession = RoomSession.Create("Host", "Buffer room", "", port: 0);
        hostVm.EnterRoom(hostSession);
        using var guestSession = await RoomSession.JoinAsync("Alice", "", null, hostSession.Port, CancellationToken.None);
        guestVm.EnterRoom(guestSession);
        await Until(() => hostVm.CurrentRoom?.Members.Count == 2 && guestVm.CurrentRoom?.Members.Count == 2,
            "host and guest joined pause-on-buffer room");

        // guest cannot toggle; host enables PauseOnBuffer and guest sees it
        guestVm.PauseOnBuffer = true;
        Check(!guestVm.PauseOnBuffer, "guest cannot toggle PauseOnBuffer");
        hostVm.PauseOnBuffer = true;
        await Until(() => hostVm.PauseOnBuffer && guestVm.PauseOnBuffer,
            "host enabled PauseOnBuffer and guest observed setting");

        // add a synthetic video file (~2 MiB) so guest receives a remote video
        var videoPath = Path.Combine(directory.FullName, "sync-video.mp4");
        await File.WriteAllBytesAsync(videoPath, new byte[2 * 1024 * 1024]);
        var videoOffer = new MediaOffer(Guid.NewGuid(), 2 * 1024 * 1024, ".mp4",
            new TrackMetadata("Sync film", null, null, TimeSpan.FromMinutes(1), "sync-video.mp4"));
        hostSession.AddTracks([new LocalTrack(videoPath, videoOffer, File.GetLastWriteTimeUtc(videoPath))]);
        await Until(() => guestVm.Queue.Count == 1, "guest received remote video in queue");

        hostVm.Player.PlayTrack(hostVm.Queue[0]);
        await Until(() => hostVm.Player.IsPlaying && guestVm.Player.IsPlaying,
            "host and guest playing remote video");

        // verify guest can report buffering directly and recovers automatically once 5s cached while paused
        var sawAutoPause = false;
        var sawWaitingName = false;
        hostVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainWindowViewModel.IsWaitingForBuffer)
                or nameof(MainWindowViewModel.WaitingForBufferText))
            {
                if (hostVm.IsWaitingForBuffer && !hostVm.Player.IsPlaying) sawAutoPause = true;
                if (hostVm.WaitingForBufferText.Contains("Alice")) sawWaitingName = true;
            }
        };

        guestSession.Request(new(RoomAction.SetBuffering, guestVm.Queue[0].Id, Flag: true));
        await Until(() => sawAutoPause && sawWaitingName &&
                          !hostVm.IsWaitingForBuffer && hostVm.Player.IsPlaying && guestVm.Player.IsPlaying,
            "room auto-paused with buffering member name and auto-resumed once cached while paused");

        guestVm.LeaveRoomCommand.Execute(null);
        hostVm.LeaveRoomCommand.Execute(null);
    }

    private static async Task CheckCooldownStallRecoveryAsync(DirectoryInfo directory)
    {
        const int block = MediaOffer.BlockSize;
        var hostEngine = new FakeBufferingPlayer { Duration = TimeSpan.FromSeconds(16) };
        var guestEngine = new FakeBufferingPlayer { Duration = TimeSpan.FromSeconds(16) };
        using var hostVm = new MainWindowViewModel(() => { }, hostEngine,
            new JsonSettingsService(Path.Combine(directory.FullName, "cooldown-host.json")));
        using var guestVm = new MainWindowViewModel(() => { }, guestEngine,
            new JsonSettingsService(Path.Combine(directory.FullName, "cooldown-guest.json")));
        guestVm.Player.EngineBufferingDebounceMs = 80;
        guestVm.Player.PositionStallMs = 60_000;

        hostVm.UserName = "Host";
        guestVm.UserName = "Bob";
        using var hostSession = RoomSession.Create("Host", "Cooldown room", "", port: 0);
        hostVm.EnterRoom(hostSession);
        hostVm.PauseOnBuffer = true;

        // fake uploader peer supplies chunk 0 immediately (so playback starts) and holds chunks >= 1 until released
        var videoOffer = new MediaOffer(Guid.NewGuid(), 16L * block, ".mp4",
            new TrackMetadata("Cooldown film", null, null, TimeSpan.FromSeconds(16), "cooldown-video.mp4"));
        var (uploaderHostSide, uploaderClientSide) = MemoryTransport.CreatePair();
        hostSession.AcceptPeer(uploaderHostSide);

        await uploaderClientSide.SendAsync(new JoinRequest("Uploader", "", null, RoomSession.Protocol));
        var welcome = await uploaderClientSide.ReceiveAsync<RoomUpdate>();
        var uploaderId = welcome.Welcome!.MemberId;
        await Until(() => hostVm.CurrentRoom?.Members.Count == 2, "uploader joined cooldown room");
        hostSession.Request(new(RoomAction.SetRole, uploaderId, Role: RoomRole.Member));

        // drain updates and serve only chunk 0 immediately; hold chunks >= 1 until released
        using var uploaderStop = new CancellationTokenSource();
        var heldChunks = new System.Collections.Concurrent.ConcurrentQueue<ChunkRequest>();
        var releaseChunks = 0;
        var uploaderLoop = Task.Run(async () =>
        {
            try
            {
                while (!uploaderStop.IsCancellationRequested)
                {
                    var packet = await uploaderClientSide.ReceiveAsync<RoomPacket>(uploaderStop.Token);
                    if (packet.Request is { } req)
                    {
                        if (req.Index == 0 || Volatile.Read(ref releaseChunks) != 0)
                        {
                            await uploaderClientSide.SendAsync(new RoomPacket(
                                Data: new ChunkData(req.RequestId, new byte[videoOffer.LengthOf(req.Index)])));
                        }
                        else
                        {
                            heldChunks.Enqueue(req);
                        }
                    }
                }
            }
            catch (Exception)
            {
            }
        });

        try
        {
            await Until(() => hostVm.CurrentRoom!.Members.Any(m => m.Name == "Uploader" && m.Role == RoomRole.Member),
                "uploader promoted to member");
            await uploaderClientSide.SendAsync(new RoomPacket(
                Command: new RoomCommand(RoomAction.Add, Tracks: [videoOffer])));
            await Until(() => hostVm.Queue.Count == 1, "host received uploader video");

            using var guestSession = await RoomSession.JoinAsync("Bob", "", null, hostSession.Port, CancellationToken.None);
            guestVm.EnterRoom(guestSession);
            await Until(() => hostVm.CurrentRoom?.Members.Count == 3 && guestVm.Queue.Count == 1 && guestVm.PauseOnBuffer,
                "guest joined cooldown room with PauseOnBuffer enabled");

            hostVm.Player.PlayTrack(hostVm.Queue[0]);
            await Until(() => hostEngine.IsPlaying && guestEngine.IsPlaying && !guestVm.Player.IsBuffering,
                "both playing before initial stall");

            // 1. Initial stall -> room auto-pauses
            guestEngine.EmitBuffering(true);
            await Until(() => hostVm.IsWaitingForBuffer && !hostVm.Player.IsPlaying && !guestVm.Player.IsPlaying,
                "initial guest stall auto-paused room");

            // 2. Manual override resumes playback and starts both host (5s) and local (3s) cooldowns
            hostVm.Player.Play();
            await Until(() => !hostVm.IsWaitingForBuffer && hostEngine.IsPlaying && guestEngine.IsPlaying,
                "manual override resumed room into cooldown");

            // 3. Stall begins during BOTH cooldowns and persists without toggling IsBuffering again
            guestEngine.EmitBuffering(true);
            await Until(() => guestVm.Player.IsBuffering, "guest entered buffering state during cooldown");
            await Task.Delay(500);
            Check(!hostVm.IsWaitingForBuffer && hostVm.Player.IsPlaying,
                "cooldown prevents immediate re-pause while stall starts");

            // Once both client (3s) and host (5s) cooldowns elapse, the ongoing stall must auto-pause the room
            await Until(() => hostVm.IsWaitingForBuffer && !hostVm.Player.IsPlaying && !guestVm.Player.IsPlaying,
                "ongoing stall that began during cooldown auto-pauses once cooldown ends");

            // 4. Release held chunks -> paused guest warms cache and room auto-resumes
            Volatile.Write(ref releaseChunks, 1);
            while (heldChunks.TryDequeue(out var req))
            {
                await uploaderClientSide.SendAsync(new RoomPacket(
                    Data: new ChunkData(req.RequestId, new byte[videoOffer.LengthOf(req.Index)])));
            }

            await Until(() => !hostVm.IsWaitingForBuffer && hostVm.Player.IsPlaying && guestVm.Player.IsPlaying,
                "releasing media lets paused guest recover and resume room");

            guestVm.LeaveRoomCommand.Execute(null);
            hostVm.LeaveRoomCommand.Execute(null);
        }
        finally
        {
            uploaderStop.Cancel();
            uploaderClientSide.Dispose();
            await uploaderLoop;
        }
    }

    private sealed class MemoryTransport : IRoomTransport
    {
        private readonly System.Threading.Channels.Channel<byte[]> _incoming;
        private readonly System.Threading.Channels.Channel<byte[]> _outgoing;

        private MemoryTransport(
            System.Threading.Channels.Channel<byte[]> incoming,
            System.Threading.Channels.Channel<byte[]> outgoing)
        {
            _incoming = incoming;
            _outgoing = outgoing;
        }

        public static (MemoryTransport A, MemoryTransport B) CreatePair()
        {
            var aToB = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
            var bToA = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
            return (new MemoryTransport(bToA, aToB), new MemoryTransport(aToB, bToA));
        }

        public Task SendAsync<T>(T message)
        {
            if (!_outgoing.Writer.TryWrite(RoomWire.Encode(message)))
            {
                throw new IOException("Memory transport closed.");
            }

            return Task.CompletedTask;
        }

        public async Task<T> ReceiveAsync<T>(CancellationToken cancellation = default) where T : class
        {
            try
            {
                var bytes = await _incoming.Reader.ReadAsync(cancellation);
                return RoomWire.Decode<T>(bytes);
            }
            catch (System.Threading.Channels.ChannelClosedException ex)
            {
                throw new IOException("Memory transport closed.", ex);
            }
        }

        public void Dispose()
        {
            _outgoing.Writer.TryComplete();
            _incoming.Writer.TryComplete();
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
            vm.SetLocalMode(true);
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
            vm.SetLocalMode(false);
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
        public TimeSpan Duration { get; set; } = TimeSpan.FromMinutes(10);

        public event Action<TimeSpan>? PositionChanged;
        public event Action<TimeSpan>? DurationChanged;
        public event Action<bool>? PlaybackStateChanged;
        public event Action<bool>? BufferingChanged;
        public event Action? MediaEnded { add { } remove { } }
        public event Action<string>? PlaybackError { add { } remove { } }
        public event Action<int, bool>? ExternalAudioChanged { add { } remove { } }
        public event Action<MediaQualityInfo?>? MediaQualityChanged { add { } remove { } }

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
