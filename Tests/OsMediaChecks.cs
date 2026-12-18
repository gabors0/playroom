using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using Tmds.DBus.Protocol;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Verifies OS media transport controls, permissions, sleep inhibition, window title, and Linux MPRIS2 D-Bus.</summary>
internal static class OsMediaChecks
{
    public static async Task RunAsync(DirectoryInfo directory, string audioPath, string secondAudioPath)
    {
        await CheckControllerAndPermissionsAsync(directory, audioPath, secondAudioPath);

        if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(DBusAddress.Session))
        {
            await CheckLinuxMprisAsync(directory, audioPath, secondAudioPath);
            await CheckLinuxMixerSyncAsync(directory, audioPath);
        }
    }

    private static async Task CheckControllerAndPermissionsAsync(
        DirectoryInfo directory,
        string audioPath,
        string secondAudioPath)
    {
        var fakeBackend = new RecordingBackend();
        var fakeInhibitor = new RecordingInhibitor();
        var player = new FakeMediaPlayer();
        var quitCalled = false;
        var raiseCalled = false;

        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "os-media.json"));
        using var vm = new MainWindowViewModel(
            () => quitCalled = true,
            player,
            settings,
            fakeBackend,
            fakeInhibitor);

        vm.AttachOsMediaWindow(IntPtr.Zero, () => raiseCalled = true);
        Check(fakeBackend.Started && vm.IsOsMediaActive, "OS media backend started on window attach");
        Check(vm.WindowTitle == "playroom", "idle window title is playroom");
        Check(fakeInhibitor.Mode == SleepInhibitMode.None, "sleep inhibitor idle before playback");

        vm.IsLocalMode = true;
        await vm.AddLocalFilesAsync([audioPath, secondAudioPath]);
        Check(fakeBackend.LastSnapshot.CanPlay && !fakeBackend.LastSnapshot.CanPause,
            "queued solo tracks enable Play before starting");

        // OS Play starts first track
        fakeBackend.Handler!.OnPlay();
        await Until(() => vm.Player.IsPlaying && vm.Player.CurrentTrack == vm.Queue[0], "OS Play starts playback");
        Check(vm.WindowTitle.Contains(vm.Queue[0].DisplayTitle) && vm.WindowTitle.EndsWith("- playroom"),
            "playing window title shows current track");
        Check(fakeInhibitor.Mode == SleepInhibitMode.Audio, "audio playback inhibits system sleep");
        Check(fakeBackend.LastSnapshot.Status == OsPlaybackStatus.Playing &&
              fakeBackend.LastSnapshot.CanPause &&
              fakeBackend.LastSnapshot.CanGoNext &&
              fakeBackend.LastSnapshot.CanGoPrevious &&
              fakeBackend.LastSnapshot.CanSeek,
            "playing snapshot exposes full solo capabilities");

        // repeated OS Play must NOT toggle to pause
        fakeBackend.Handler.OnPlay();
        await Task.Delay(30);
        Check(vm.Player.IsPlaying, "explicit OS Play is idempotent when already playing");

        // OS Pause pauses, and repeated OS Pause must NOT resume
        fakeBackend.Handler.OnPause();
        await Until(() => !vm.Player.IsPlaying, "OS Pause pauses playback");
        Check(vm.WindowTitle.Contains("(Paused)"), "paused window title indicates paused state");
        Check(fakeInhibitor.Mode == SleepInhibitMode.None, "pausing releases sleep inhibition");
        fakeBackend.Handler.OnPause();
        await Task.Delay(30);
        Check(!vm.Player.IsPlaying, "explicit OS Pause is idempotent when already paused");

        // OS PlayPause resumes
        fakeBackend.Handler.OnPlayPause();
        await Until(() => vm.Player.IsPlaying, "OS PlayPause resumes playback");

        // OS SeekRelative and SeekAbsolute (including wrong trackId rejection)
        fakeBackend.Handler.OnSeekRelative(TimeSpan.FromSeconds(5));
        await Until(() => Math.Abs(vm.Player.Position - 5) < 0.1, "OS relative seek advances position");
        Check(fakeBackend.SeekedPositions.Any(p => Math.Abs(p.TotalSeconds - 5) < 0.1), "OS Seeked signal emitted");

        var activeTrackId = fakeBackend.LastSnapshot.TrackId!;
        fakeBackend.Handler.OnSeekAbsolute(TimeSpan.FromSeconds(12), "wrongtrackid");
        await Task.Delay(30);
        Check(Math.Abs(vm.Player.Position - 5) < 0.1, "OS SetPosition with mismatched trackId is ignored");

        fakeBackend.Handler.OnSeekAbsolute(TimeSpan.FromSeconds(10), activeTrackId);
        await Until(() => Math.Abs(vm.Player.Position - 10) < 0.1, "OS SetPosition with matching trackId seeks");

        // OS Next / Previous
        fakeBackend.Handler.OnNext();
        await Until(() => vm.Player.CurrentTrack == vm.Queue[1], "OS Next advances track");
        Check(!fakeBackend.LastSnapshot.CanGoNext, "last track disables CanGoNext");

        fakeBackend.Handler.OnPrevious();
        await Until(() => vm.Player.CurrentTrack == vm.Queue[0], "OS Previous returns to previous track");

        // OS Volume (MPRIS / OS media control)
        fakeBackend.Handler.OnSetVolume(0.25);
        await Until(() => Math.Abs(vm.Player.Volume - 25) < 0.5, "OS SetVolume updates local player volume");
        Check(Math.Abs(fakeBackend.LastSnapshot.Volume - 0.25) < 0.01, "OS volume reflected back in snapshot");

        // External OS mixer (PipeWire/PulseAudio/WASAPI) volume & mute changes sync back to UI without echo loop
        var writesBefore = player.VolumeWrites;
        player.SimulateExternalAudioChange(68, isMuted: false);
        await Until(() => Math.Abs(vm.Player.Volume - 68) < 0.5 && !vm.Player.IsMuted,
            "external OS mixer volume updates in-app volume");
        Check(player.VolumeWrites == writesBefore && Math.Abs(fakeBackend.LastSnapshot.Volume - 0.68) < 0.01,
            "external OS mixer volume syncs to MPRIS without echoing back to LibVLC");

        player.SimulateExternalAudioChange(68, isMuted: true);
        await Until(() => vm.Player.IsMuted && vm.Player.Volume == 0, "external OS mixer mute updates in-app mute");
        Check(player.VolumeWrites == writesBefore, "external OS mixer mute does not overwrite stream volume");

        player.SimulateExternalAudioChange(68, isMuted: false);
        await Until(() => !vm.Player.IsMuted && Math.Abs(vm.Player.Volume - 68) < 0.5,
            "external OS mixer unmute restores in-app volume");

        // Video sleep inhibition upgrades to Video mode
        var videoTrack = new QueueTrackViewModel(
            new MediaSource(MediaSourceKind.LocalFile, audioPath, IsVideo: true),
            new TrackMetadata("Clip", "Director", null, TimeSpan.FromSeconds(30), "clip.mp4"),
            "Owner");
        vm.Queue.Add(videoTrack);
        vm.Player.PlayTrack(videoTrack);
        await Until(() => vm.Player.CurrentTrack == videoTrack && vm.Player.IsPlaying, "video track playing");
        Check(fakeInhibitor.Mode == SleepInhibitMode.Video, "video playback inhibits display sleep");
        Check(fakeBackend.LastSnapshot.IsVideo, "video snapshot marks IsVideo");

        // OS Stop stops in solo mode
        fakeBackend.Handler.OnStop();
        await Until(() => !vm.Player.HasCurrentTrack && !vm.Player.IsPlaying, "OS Stop stops solo playback");
        Check(vm.WindowTitle == "playroom" && fakeInhibitor.Mode == SleepInhibitMode.None,
            "stop resets window title and sleep inhibition");

        // OS Raise and Quit
        fakeBackend.Handler.OnRaiseWindow();
        fakeBackend.Handler.OnQuitApp();
        await Until(() => raiseCalled && quitCalled, "OS Raise and Quit callbacks dispatched");

        // Permission check: Guest in a networked room cannot control playback via OS, but still gets metadata + local volume
        vm.IsLocalMode = false;
        vm.UserName = "Host";
        vm.EnterRoom(RoomSession.Create("Host", "OS Media Room", "", port: 0, System.Net.IPAddress.Loopback));
        await Until(() => vm.CurrentRoom is { IsHost: true, Members.Count: 1 }, "host room ready");
        await vm.AddLocalFilesAsync([audioPath]);
        await Until(() => vm.Queue.Count == 1, "host queued track in room");
        vm.Player.Play();
        await Until(() => vm.Player.IsPlaying, "host playing in room");

        var guestBackend = new RecordingBackend();
        var guestInhibitor = new RecordingInhibitor();
        var guestPlayer = new FakeMediaPlayer();
        var guestSettings = new JsonSettingsService(Path.Combine(directory.FullName, "os-media-guest.json"));
        using var guestVm = new MainWindowViewModel(() => { }, guestPlayer, guestSettings, guestBackend, guestInhibitor);
        guestVm.AttachOsMediaWindow(IntPtr.Zero, null);
        guestVm.UserName = "GuestUser";
        var hostPort = int.Parse(vm.CurrentRoom!.LanAddress.Split(':')[1]);
        guestVm.EnterRoom(await RoomSession.JoinAsync("GuestUser", "", null,
            new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, hostPort), CancellationToken.None));
        await Until(() => guestVm.Player.HasCurrentTrack && guestVm.Player.IsPlaying, "guest received room playback");

        Check(!guestBackend.LastSnapshot.CanPlay &&
              !guestBackend.LastSnapshot.CanPause &&
              !guestBackend.LastSnapshot.CanGoNext &&
              !guestBackend.LastSnapshot.CanGoPrevious &&
              !guestBackend.LastSnapshot.CanSeek &&
              guestBackend.LastSnapshot.Status == OsPlaybackStatus.Playing &&
              guestBackend.LastSnapshot.Title == vm.Queue[0].Title,
            "guest OS snapshot shows Now Playing metadata with transport controls disabled");

        guestBackend.Handler!.OnPause();
        guestBackend.Handler.OnNext();
        guestBackend.Handler.OnSeekRelative(TimeSpan.FromSeconds(5));
        await Task.Delay(80);
        Check(vm.Player.IsPlaying && guestVm.Player.IsPlaying, "guest OS transport commands are ignored");

        guestBackend.Handler.OnSetVolume(0.7);
        await Until(() => Math.Abs(guestVm.Player.Volume - 70) < 0.5, "guest can still adjust local volume via OS");

        guestVm.LeaveRoomCommand.Execute(null);
        vm.LeaveRoomCommand.Execute(null);
        Console.WriteLine("PASS: OS media controller, permissions, window title, and sleep inhibition");
    }

    private static async Task CheckLinuxMprisAsync(
        DirectoryInfo directory,
        string audioPath,
        string secondAudioPath)
    {
        var busName = $"org.mpris.MediaPlayer2.playroom.test_{Environment.ProcessId}_{Guid.NewGuid():N}"[..48];
        var mpris = new LinuxMprisBackend(busName);
        var player = new FakeMediaPlayer();
        var raised = false;
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "os-media-mpris.json"));
        using var vm = new MainWindowViewModel(() => { }, player, settings, mpris, new NullSleepInhibitor());

        vm.AttachOsMediaWindow(IntPtr.Zero, () => raised = true);
        var ready = await mpris.ReadyTask.WaitAsync(TimeSpan.FromSeconds(5));
        Check(ready && mpris.IsActive && mpris.BusName == busName, "Linux MPRIS2 registered on session D-Bus");

        using var client = new DBusConnection(DBusAddress.Session!);
        await client.ConnectAsync();

        // Introspect
        var xml = await CallStringAsync(client, busName, "/org/mpris/MediaPlayer2",
            "org.freedesktop.DBus.Introspectable", "Introspect");
        Check(xml.Contains("org.mpris.MediaPlayer2") && xml.Contains("org.mpris.MediaPlayer2.Player"),
            "MPRIS2 introspection XML advertises root and player interfaces");

        // Root properties
        var identity = await GetPropertyAsync(client, busName, "org.mpris.MediaPlayer2", "Identity");
        var desktopEntry = await GetPropertyAsync(client, busName, "org.mpris.MediaPlayer2", "DesktopEntry");
        Check(identity.GetString() == "Playroom" && desktopEntry.GetString() == "playroom",
            "MPRIS2 root Identity and DesktopEntry match Playroom");

        // Queue tracks and play via D-Bus
        vm.IsLocalMode = true;
        await vm.AddLocalFilesAsync([audioPath, secondAudioPath]);

        await CallVoidAsync(client, busName, "/org/mpris/MediaPlayer2", "org.mpris.MediaPlayer2.Player", "Play");
        await Until(() => vm.Player.IsPlaying && vm.Player.CurrentTrack == vm.Queue[0], "MPRIS2 Play starts playback");

        var status = (await GetPropertyAsync(client, busName, "org.mpris.MediaPlayer2.Player", "PlaybackStatus")).GetString();
        var metadata = (await GetPropertyAsync(client, busName, "org.mpris.MediaPlayer2.Player", "Metadata"))
            .GetDictionary<string, VariantValue>();
        var hasTrackId = metadata.TryGetValue("mpris:trackid", out var trackIdVal);
        Check(status == "Playing" &&
              metadata.TryGetValue("xesam:title", out var titleVal) && titleVal.GetString() == vm.Queue[0].Title &&
              hasTrackId &&
              metadata.TryGetValue("mpris:length", out var lenVal) && lenVal.GetInt64() > 0,
            "MPRIS2 PlaybackStatus and Metadata reflect active track");

        // Seek + SetPosition over D-Bus
        await CallInt64Async(client, busName, "/org/mpris/MediaPlayer2", "org.mpris.MediaPlayer2.Player", "Seek", 4_000_000);
        await Until(() => Math.Abs(vm.Player.Position - 4) < 0.2, "MPRIS2 Seek advances position");

        await CallSetPositionAsync(client, busName, trackIdVal.GetObjectPath(), 9_000_000);
        await Until(() => Math.Abs(vm.Player.Position - 9) < 0.2, "MPRIS2 SetPosition seeks to target");

        var posUs = (await GetPropertyAsync(client, busName, "org.mpris.MediaPlayer2.Player", "Position")).GetInt64();
        Check(posUs >= 8_500_000, "MPRIS2 Position reports updated playback position");

        // Set Volume over D-Bus
        await SetDoublePropertyAsync(client, busName, "org.mpris.MediaPlayer2.Player", "Volume", 0.35);
        await Until(() => Math.Abs(vm.Player.Volume - 35) < 0.5, "MPRIS2 Volume property updates local volume");

        // Next, Pause, Raise, Stop over D-Bus
        await CallVoidAsync(client, busName, "/org/mpris/MediaPlayer2", "org.mpris.MediaPlayer2.Player", "Next");
        await Until(() => vm.Player.CurrentTrack == vm.Queue[1], "MPRIS2 Next switches to second track");

        await CallVoidAsync(client, busName, "/org/mpris/MediaPlayer2", "org.mpris.MediaPlayer2.Player", "Pause");
        await Until(() => !vm.Player.IsPlaying, "MPRIS2 Pause pauses playback");
        var pausedStatus = (await GetPropertyAsync(client, busName, "org.mpris.MediaPlayer2.Player", "PlaybackStatus")).GetString();
        Check(pausedStatus == "Paused", "MPRIS2 PlaybackStatus updates to Paused");

        await CallVoidAsync(client, busName, "/org/mpris/MediaPlayer2", "org.mpris.MediaPlayer2", "Raise");
        await Until(() => raised, "MPRIS2 Raise activates window callback");

        await CallVoidAsync(client, busName, "/org/mpris/MediaPlayer2", "org.mpris.MediaPlayer2.Player", "Stop");
        await Until(() => !vm.Player.HasCurrentTrack, "MPRIS2 Stop stops solo playback");

        // Artwork file creation and cleanup via mpris:artUrl
        byte[] samplePng =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
            0x89, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x44, 0x41,
            0x54, 0x78, 0x9C, 0x63, 0xF8, 0xCF, 0xC0, 0xF0,
            0x1F, 0x00, 0x05, 0x00, 0x01, 0xFF, 0x89, 0x99,
            0x3D, 0x1D, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45,
            0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82
        ];
        mpris.Update(OsMediaSnapshot.Empty with
        {
            Status = OsPlaybackStatus.Playing,
            TrackId = "0123456789abcdef0123456789abcdef",
            Title = "Art Test",
            Artist = "Tester",
            Album = "Album",
            Duration = TimeSpan.FromSeconds(42),
            ArtworkBytes = samplePng,
            ArtworkMimeType = "image/png",
            ArtworkRevision = 99,
        });
        var artMetadata = (await GetPropertyAsync(client, busName, "org.mpris.MediaPlayer2.Player", "Metadata"))
            .GetDictionary<string, VariantValue>();
        Check(artMetadata.TryGetValue("mpris:artUrl", out var artUrlVal) &&
              Uri.TryCreate(artUrlVal.GetString(), UriKind.Absolute, out var artUri) &&
              artUri.IsFile && File.Exists(artUri.LocalPath),
            "MPRIS2 publishes mpris:artUrl pointing to cached artwork file");
        var artLocalPath = new Uri(artMetadata["mpris:artUrl"].GetString()).LocalPath;
        mpris.Dispose();
        Check(!File.Exists(artLocalPath), "MPRIS2 disposal removes temporary artwork file");

        Console.WriteLine("PASS: live Linux MPRIS2 D-Bus integration");
    }

    private static async Task CheckLinuxMixerSyncAsync(DirectoryInfo directory, string audioPath)
    {
        if (!File.Exists("/usr/bin/pactl") || !TryRunPactl(out _, "info"))
        {
            return;
        }

        var engine = new LibVlcMediaPlayer();
        if (!engine.IsAvailable)
        {
            engine.Dispose();
            return;
        }

        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "os-media-mixer.json"));
        using var vm = new MainWindowViewModel(() => { }, engine, settings);
        vm.IsLocalMode = true;
        await vm.AddLocalFilesAsync([audioPath]);
        vm.Player.Play();
        await Until(() => engine.IsPlaying && engine.Position.TotalMilliseconds > 250, "real LibVLC stream active for mixer test");

        // wait for the PipeWire/PulseAudio sink-input belonging to this process
        string? sinkInputId = null;
        await Until(() => (sinkInputId = FindSinkInputId(Environment.ProcessId)) is not null, "found PipeWire/PulseAudio sink-input");

        // let startup audio sync settle, then adjust stream volume externally just like KDE Audio Volume
        await Task.Delay(500);
        TryRunPactl(out _, "set-sink-input-volume", sinkInputId!, "73%");
        await Until(() => Math.Abs(vm.Player.Volume - 73) <= 2, "live PipeWire volume change updated in-app Volume");

        TryRunPactl(out _, "set-sink-input-mute", sinkInputId!, "1");
        await Until(() => vm.Player.IsMuted && vm.Player.Volume == 0, "live PipeWire mute updated in-app Mute");

        TryRunPactl(out _, "set-sink-input-mute", sinkInputId!, "0");
        await Until(() => !vm.Player.IsMuted && Math.Abs(vm.Player.Volume - 73) <= 2, "live PipeWire unmute restored in-app Volume");

        vm.Player.Stop();
        Console.WriteLine("PASS: live Linux PipeWire/PulseAudio taskbar volume & mute sync");
    }

    private static string? FindSinkInputId(int pid)
    {
        if (!TryRunPactl(out var output, "list", "sink-inputs"))
        {
            return null;
        }

        string? currentId = null;
        var pidToken = $"application.process.id = \"{pid}\"";
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("Sink Input #", StringComparison.Ordinal))
            {
                currentId = line["Sink Input #".Length..].Trim();
            }
            else if (currentId is not null && line.Contains(pidToken, StringComparison.Ordinal))
            {
                return currentId;
            }
        }

        return null;
    }

    private static bool TryRunPactl(out string stdout, params string[] args)
    {
        var info = new System.Diagnostics.ProcessStartInfo("/usr/bin/pactl")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var proc = System.Diagnostics.Process.Start(info)!;
        stdout = proc.StandardOutput.ReadToEnd();
        return proc.WaitForExit(3000) && proc.ExitCode == 0;
    }

    private static Task CallVoidAsync(DBusConnection conn, string bus, string path, string iface, string member)
    {
        MessageBuffer request;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(bus, path, iface, member);
            request = writer.CreateMessage();
        }

        return conn.CallMethodAsync(request);
    }

    private static Task CallInt64Async(DBusConnection conn, string bus, string path, string iface, string member, long arg)
    {
        MessageBuffer request;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(bus, path, iface, member, "x");
            writer.WriteInt64(arg);
            request = writer.CreateMessage();
        }

        return conn.CallMethodAsync(request);
    }

    private static Task CallSetPositionAsync(DBusConnection conn, string bus, ObjectPath trackId, long posUs)
    {
        MessageBuffer request;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(bus, "/org/mpris/MediaPlayer2", "org.mpris.MediaPlayer2.Player", "SetPosition", "ox");
            writer.WriteObjectPath(trackId);
            writer.WriteInt64(posUs);
            request = writer.CreateMessage();
        }

        return conn.CallMethodAsync(request);
    }

    private static Task<string> CallStringAsync(DBusConnection conn, string bus, string path, string iface, string member)
    {
        MessageBuffer request;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(bus, path, iface, member);
            request = writer.CreateMessage();
        }

        return conn.CallMethodAsync(request, static (m, _) => m.GetBodyReader().ReadString(), null);
    }

    private static Task<VariantValue> GetPropertyAsync(DBusConnection conn, string bus, string iface, string property)
    {
        MessageBuffer request;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(bus, "/org/mpris/MediaPlayer2", "org.freedesktop.DBus.Properties", "Get", "ss");
            writer.WriteString(iface);
            writer.WriteString(property);
            request = writer.CreateMessage();
        }

        return conn.CallMethodAsync(request, static (m, _) => m.GetBodyReader().ReadVariantValue(), null);
    }

    private static Task SetDoublePropertyAsync(DBusConnection conn, string bus, string iface, string property, double value)
    {
        MessageBuffer request;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(bus, "/org/mpris/MediaPlayer2", "org.freedesktop.DBus.Properties", "Set", "ssv");
            writer.WriteString(iface);
            writer.WriteString(property);
            writer.WriteVariantDouble(value);
            request = writer.CreateMessage();
        }

        return conn.CallMethodAsync(request);
    }

    private sealed class RecordingBackend : IOsMediaBackend
    {
        public bool IsActive => Started && !Disposed;
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }
        public IOsMediaCommandHandler? Handler { get; private set; }
        public OsMediaSnapshot LastSnapshot { get; private set; } = OsMediaSnapshot.Empty;
        public List<TimeSpan> SeekedPositions { get; } = [];

        public void Start(IOsMediaCommandHandler handler, nint windowHandle)
        {
            Handler = handler;
            Started = true;
        }

        public void Update(OsMediaSnapshot snapshot) => LastSnapshot = snapshot;
        public void NotifySeeked(TimeSpan position) => SeekedPositions.Add(position);
        public void Dispose() => Disposed = true;
    }

    private sealed class RecordingInhibitor : ISleepInhibitor
    {
        public SleepInhibitMode Mode { get; private set; } = SleepInhibitMode.None;
        public void SetMode(SleepInhibitMode mode) => Mode = mode;
        public void Dispose() => Mode = SleepInhibitMode.None;
    }

    private sealed class FakeMediaPlayer : IMediaPlayer
    {
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPlaying { get; private set; }
        public TimeSpan Position { get; private set; }
        public TimeSpan Duration { get; private set; } = TimeSpan.FromSeconds(20);

        public event Action<TimeSpan>? PositionChanged;
        public event Action<TimeSpan>? DurationChanged;
        public event Action<bool>? PlaybackStateChanged;
        public event Action<bool>? BufferingChanged
        {
            add { }
            remove { }
        }
        public event Action? MediaEnded;
        public event Action<string>? PlaybackError;
        public event Action<int, bool>? ExternalAudioChanged;
        public event Action<MediaQualityInfo?>? MediaQualityChanged { add { } remove { } }

        public int VolumeWrites { get; private set; }

        public void SimulateExternalAudioChange(int volume, bool isMuted) =>
            ExternalAudioChanged?.Invoke(volume, isMuted);

        public bool Play(MediaSource source, TimeSpan? startPosition = null)
        {
            Position = startPosition ?? TimeSpan.Zero;
            IsPlaying = true;
            DurationChanged?.Invoke(Duration);
            PlaybackStateChanged?.Invoke(true);
            PositionChanged?.Invoke(Position);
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

        public void Seek(TimeSpan position)
        {
            Position = position;
            PositionChanged?.Invoke(Position);
        }

        public void SetVolume(int volume) => VolumeWrites++;
        public void SetMute(bool isMuted) { }
        public void Dispose() { _ = MediaEnded; _ = PlaybackError; }
    }
}
