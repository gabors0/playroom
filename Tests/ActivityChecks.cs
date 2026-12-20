using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Checks which playback commands the host announces to the room, and under whose name.</summary>
internal static class ActivityChecks
{
    public static void Run()
    {
        var now = 10_000L;
        var room = new HostedRoom("Owner", "Movie night", "", clock: () => now);
        var owner = room.OwnerId;
        var admin = Guid.NewGuid();
        var guest = Guid.NewGuid();
        room.Join(admin, new("Alice", "", null, RoomSession.Protocol));
        room.Apply(owner, new(RoomAction.SetRole, admin, Role: RoomRole.Admin), _ => false);
        room.Join(guest, new("Guest", "", null, RoomSession.Protocol));

        RoomUpdate Act(RoomAction action, Guid target = default, long position = 0) =>
            room.Apply(admin, new(action, target, PositionMs: position), _ => false);
        bool Announced(RoomUpdate update, PlaybackActivityKind kind, long position) =>
            update.Activity == new PlaybackActivity(admin, "Alice", kind, position);

        Check(Act(RoomAction.Resume).Activity is null && Act(RoomAction.Next).Activity is null,
            "resume and next on an empty queue are not announced");

        var offers = new[] { "One", "Two" }.Select(title => new MediaOffer(Guid.NewGuid(), 1024, ".mp3",
            new TrackMetadata(title, null, null, TimeSpan.FromMinutes(3), title + ".mp3"))).ToArray();
        var queue = room.Apply(owner, new(RoomAction.Add, Tracks: offers), _ => false).Queue!;

        Check(Announced(Act(RoomAction.Resume), PlaybackActivityKind.Play, 0),
            "resume from a stopped queue is announced as play");
        Check(Announced(Act(RoomAction.Play, queue[0].Id), PlaybackActivityKind.Play, 0),
            "play carries the sender's id and name");
        Check(Act(RoomAction.Resume).Activity is null, "resume while playing is not announced");
        now += PlaybackSync.StartLeadMs + 5000;
        Check(Announced(Act(RoomAction.Pause), PlaybackActivityKind.Pause, 5000), "pause announces its position");
        Check(Act(RoomAction.Pause).Activity is null, "pausing while paused is not announced");
        Check(Announced(Act(RoomAction.Resume), PlaybackActivityKind.Resume, 5000), "resume is announced");

        Check(Announced(Act(RoomAction.Seek, queue[0].Id, 60_000), PlaybackActivityKind.SeekForward, 60_000),
            "seek forward is announced");
        Check(Announced(Act(RoomAction.Seek, queue[0].Id, 1000), PlaybackActivityKind.SeekBackward, 1000),
            "seek back is announced");
        Check(Announced(Act(RoomAction.Seek, queue[0].Id, 999_999), PlaybackActivityKind.SeekForward, 180_000),
            "seek announces the clamped position");
        Check(Act(RoomAction.Seek, queue[1].Id, 1000).Activity is null, "stale seek is not announced");

        Check(Announced(Act(RoomAction.Next), PlaybackActivityKind.Next, 0), "next is announced");
        Check(Announced(Act(RoomAction.Previous), PlaybackActivityKind.Previous, 0), "previous is announced");
        Act(RoomAction.Pause);
        Act(RoomAction.Seek, queue[0].Id, 0);
        Check(Act(RoomAction.Previous).Activity is null, "previous at the paused start of the queue is not announced");

        var denied = room.Apply(guest, new(RoomAction.Play, queue[0].Id), _ => false);
        Check(denied is { Error: not null, Activity: null }, "denied guest announces nothing");

        Act(RoomAction.Play, queue[0].Id);
        var ended = room.Apply(owner, new(RoomAction.Ended, queue[0].Id), _ => false);
        Check(ended is { Playback.Playing: true, Activity: null }, "track end is not announced");
        Check(room.Snapshot(guest).Activity is null, "join snapshot has no activity");
    }
}

/// <summary>Checks how long the view model keeps another member's playback label on screen.</summary>
internal static class ActivityLabelChecks
{
    public static async Task RunAsync(DirectoryInfo directory)
    {
        using var vm = new MainWindowViewModel(() => { }, new NullMediaPlayer(),
            new JsonSettingsService(Path.Combine(directory.FullName, "activity-labels.json")));
        var alice = Guid.NewGuid();
        var track = Guid.NewGuid();
        RoomUpdate Update(PlaybackActivityKind kind, bool playing, long position = 0) =>
            new(Playback: new Playback(track, playing, position, 0),
                Activity: new PlaybackActivity(alice, "Alice", kind, position));

        vm.ApplyPlaybackActivity(Update(PlaybackActivityKind.SeekForward, true, 83_000));
        Check(vm.PlaybackActivity is { Name: "Alice", IsSeekForward: true, Anchor: > 0.5 } &&
              vm.PlaybackActivity.Detail.Contains("1:23"), "seek label names the member, time and right side of the video");
        Check(vm.ShowBarActivity && !vm.ShowVideoActivity, "audio tracks show the label above the playback bar");
        await Until(() => vm.PlaybackActivity is null, "seek label fades after a moment");

        vm.ApplyPlaybackActivity(Update(PlaybackActivityKind.Pause, false, 5_000));
        Check(vm.PlaybackActivity is { IsPause: true, Anchor: 0.5 }, "pause label is centred");
        await Task.Delay(2600);
        Check(vm.PlaybackActivity is { IsPause: true }, "pause label stays while paused");

        vm.ApplyPlaybackActivity(Update(PlaybackActivityKind.SeekBackward, false, 1_000));
        Check(vm.PlaybackActivity is { IsSeekBackward: true, Anchor: < 0.5 }, "seek while paused shows on the left");
        await Until(() => vm.PlaybackActivity is { IsPause: true }, "pause label returns after a seek while paused");

        vm.ApplyPlaybackActivity(new RoomUpdate(Playback: new Playback(track, true, 1_000, 0)));
        Check(vm.PlaybackActivity is null, "host-driven resume clears the pause label");

        vm.ApplyPlaybackActivity(Update(PlaybackActivityKind.Pause, false));
        vm.ApplyPlaybackActivity(Update(PlaybackActivityKind.Resume, true));
        Check(vm.PlaybackActivity is { IsPlay: true }, "resume replaces the pause label");
        await Until(() => vm.PlaybackActivity is null, "resume label fades and the pause does not return");

        var revealed = 0;
        vm.PlaybackActivityShown += () => revealed++;
        vm.ApplyPlaybackActivity(Update(PlaybackActivityKind.Next, true));
        Check(revealed == 1, "another member's action reveals the video controls");
        vm.OnSoloActivity(PlaybackActivityKind.SeekBackward, 30_000);
        Check(vm.PlaybackActivity is { Name: "You", IsSeekBackward: true } && revealed == 1,
            "solo actions show as You without revealing the controls");
    }
}
