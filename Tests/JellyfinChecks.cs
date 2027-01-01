using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using playroom.Views;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Verifies Jellyfin link parsing, password sign-in, hybrid direct/fallback streaming and privacy.</summary>
internal static class JellyfinChecks
{
    private const string ServerId = "a1b2c3d4e5f60718293a4b5c6d7e8f90";

    internal static async Task RunAsync(DirectoryInfo directory)
    {
        CheckParsingAndValidation(directory);

        // create two synthetic WAV payloads spanning multiple 128 KiB chunks
        var track1Bytes = File.ReadAllBytes(CreateSilence(directory, name: "jf-track-1.wav", seconds: 4));
        var track2Bytes = File.ReadAllBytes(CreateSilence(directory, name: "jf-track-2.wav", seconds: 3));
        Check(track1Bytes.Length > MediaOffer.BlockSize * 2, "test payload spans multiple chunks");

        using var server = new MockJellyfinServer(ServerId, "Home Jellyfin", new Dictionary<string, MockItem>
        {
            ["itemTrack1"] = new("itemTrack1", "Audio", "Opening Track", "Test Artist", "Test Album",
                TimeSpan.FromSeconds(4), "/music/01 Opening Track.wav", "wav", track1Bytes),
            ["itemTrack2"] = new("itemTrack2", "Audio", "Second Track", "Test Artist", "Test Album",
                TimeSpan.FromSeconds(3), "/music/02 Second Track.wav", "wav", track2Bytes),
        });
        // second origin for the same ServerId simulates LAN IP vs public domain
        using var alternateOrigin = new MockJellyfinServer(ServerId, "Home Jellyfin", new Dictionary<string, MockItem>
        {
            ["itemTrack1"] = new("itemTrack1", "Audio", "Opening Track", "Test Artist", "Test Album",
                TimeSpan.FromSeconds(4), "/music/01 Opening Track.wav", "wav", track1Bytes),
            ["itemTrack2"] = new("itemTrack2", "Audio", "Second Track", "Test Artist", "Test Album",
                TimeSpan.FromSeconds(3), "/music/02 Second Track.wav", "wav", track2Bytes),
        });

        await CheckSettingsSignInAndSoloAsync(directory, server);
        await CheckHybridDirectAndFallbackAsync(server, alternateOrigin, track1Bytes);
        await CheckGuestUploadAndHostRetainAsync(server, track1Bytes, track2Bytes);
        await CheckVideoKeyframeDriftFloorAsync(directory);
        await CheckEmbeddedTracksAndSwitchingAsync(directory);
    }

    private static void CheckParsingAndValidation(DirectoryInfo directory)
    {
        Check(JellyfinClient.NormalizeBaseUrl("http://192.168.1.50:8096/web/index.html#!/home") == "http://192.168.1.50:8096",
            "normalize strips /web route and preserves non-default port");
        Check(JellyfinClient.NormalizeBaseUrl("https://media.example.com/jellyfin/") == "https://media.example.com/jellyfin",
            "normalize preserves reverse-proxy subpath without trailing slash");

        var saved = new[]
        {
            new JellyfinServerProfile(ServerId, "Home", "http://192.168.1.50:8096/jellyfin", "user1", "alice", "tok-1")
        };

        Check(JellyfinLink.TryParse($"https://public.example.com/web/index.html#!/details?id=abc123&serverId={ServerId}", saved, out var byServerId) &&
              byServerId is { ItemId: "abc123", ServerId: ServerId } &&
              JellyfinLink.MatchProfile(saved, byServerId.BaseUrl, byServerId.ServerId)?.ServerId == ServerId,
            "link matches saved profile by serverId even across different base URLs");

        Check(JellyfinLink.TryParse("http://192.168.1.50:8096/jellyfin/web/#/item?id=xyz789", saved, out var byBaseUrl) &&
              byBaseUrl is { ItemId: "xyz789", BaseUrl: "http://192.168.1.50:8096/jellyfin" } &&
              JellyfinLink.MatchProfile(saved, byBaseUrl.BaseUrl, byBaseUrl.ServerId)?.ServerId == ServerId,
            "link matches saved profile by base URL when serverId is absent");

        Check(JellyfinLink.TryParse("http://192.168.1.50:8096/jellyfin/Items/direct99", saved, out var direct) &&
              direct is { ItemId: "direct99" },
            "direct /Items/{id} link matches saved profile");

        Check(JellyfinLink.TryParse("https://unknown.example.com/web/index.html#!/details?id=item1&serverId=other99", null, out var unsaved) &&
              unsaved is { ItemId: "item1", ServerId: "other99" },
            "unconfigured Jellyfin web link is recognized so the app can prompt sign-in");

        Check(!JellyfinLink.TryParse("https://www.youtube.com/watch?v=dQw4w9WgXcQ", saved, out _),
            "YouTube links are not treated as Jellyfin links");

        Check(JellyfinClient.ResolveExtension("/media/Track.FLAC", "flac") == ".flac" &&
              JellyfinClient.ResolveExtension("/media/Movie.mkv", "matroska,webm") == ".mkv" &&
              JellyfinClient.ResolveExtension("", "mov,mp4,m4a,3gp") == ".mov",
            "container and file extension resolution maps Jellyfin media sources");

        var validOffer = new MediaOffer(Guid.NewGuid(), 1024, ".flac",
            new TrackMetadata("Song", "Artist", "Album", TimeSpan.FromSeconds(10), "Song.flac"),
            Jellyfin: new JellyfinRef(ServerId, "item1", "ms_1"));
        Check(AudioMetadataReader.IsValidOffer(validOffer), "valid Jellyfin MediaOffer passes validation");

        var badOffer = validOffer with { Jellyfin = new JellyfinRef("../bad", "item1") };
        Check(!AudioMetadataReader.IsValidOffer(badOffer), "malformed Jellyfin serverId is rejected");

        // embedded MediaStreams parsing skips external sidecar subtitles, orders by Index, and round-trips value-equally
        var profile = saved[0];
        using var itemDoc = JsonDocument.Parse("""
        {
            "Id": "movie42",
            "Name": "Spirited Film",
            "RunTimeTicks": 1200000000,
            "MediaSources": [
                {
                    "Id": "ms_movie42",
                    "Size": 2048000,
                    "Path": "/movies/Spirited.mkv",
                    "Container": "mkv",
                    "MediaStreams": [
                        { "Index": 0, "Type": "Video", "Codec": "h264", "IsExternal": false },
                        { "Index": 2, "Type": "Audio", "DisplayTitle": "Japanese - AAC Stereo", "IsExternal": false },
                        { "Index": 1, "Type": "Audio", "DisplayTitle": "English - DTS 5.1 (Default)", "IsExternal": false },
                        { "Index": 4, "Type": "Subtitle", "DisplayTitle": "Hungarian - ASS", "IsExternal": false },
                        { "Index": 3, "Type": "Subtitle", "DisplayTitle": "English - Forced - SubRip", "IsExternal": false },
                        { "Index": 5, "Type": "Subtitle", "DisplayTitle": "External Spanish SRT", "IsExternal": true }
                    ]
                }
            ]
        }
        """);
        var movieOffer = JellyfinClient.TryParseItemOffer(itemDoc.RootElement, profile);
        Check(movieOffer is not null && movieOffer.Jellyfin is not null, "parsed Jellyfin video offer with embedded streams");
        var audioHints = JellyfinClient.SplitTrackLabels(movieOffer!.Jellyfin!.AudioTrackLabels);
        var subHints = JellyfinClient.SplitTrackLabels(movieOffer.Jellyfin.SubtitleTrackLabels);
        Check(audioHints is ["English - DTS 5.1 (Default)", "Japanese - AAC Stereo"],
            "embedded Jellyfin audio stream labels preserve container Index order");
        Check(subHints is ["English - Forced - SubRip", "Hungarian - ASS"],
            "embedded Jellyfin subtitle labels preserve Index order and skip external sidecar streams");
        var roundTripped = JsonSerializer.Deserialize<MediaOffer>(JsonSerializer.Serialize(movieOffer));
        Check(roundTripped == movieOffer, "Jellyfin MediaOffer with embedded track labels keeps record value equality across JSON");
        var badLabelsOffer = movieOffer with { Jellyfin = movieOffer.Jellyfin with { AudioTrackLabels = "bad\0label" } };
        Check(!AudioMetadataReader.IsValidOffer(badLabelsOffer), "control characters in Jellyfin track labels are rejected");

        // settings persistence + normalization + Unix 0600 permissions
        var settingsPath = Path.Combine(directory.FullName, "jellyfin-settings.json");
        var service = new JsonSettingsService(settingsPath);
        service.Save(new AppSettings("Alice", JellyfinServers: saved, JellyfinDeviceId: "dev123"));
        var reloaded = service.Load();
        Check(reloaded.JellyfinDeviceId == "dev123" &&
              reloaded.JellyfinServers is [{ ServerId: ServerId, AccessToken: "tok-1", BaseUrl: "http://192.168.1.50:8096/jellyfin" }],
            "Jellyfin server profile persists and reloads cleanly");
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(settingsPath);
            Check((mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite)) == 0,
                "settings file restricts read/write permissions to the local user");
        }
    }

    private static async Task CheckSettingsSignInAndSoloAsync(DirectoryInfo directory, MockJellyfinServer server)
    {
        var settingsPath = Path.Combine(directory.FullName, "jellyfin-vm-settings.json");
        var service = new JsonSettingsService(settingsPath);
        using var vm = new MainWindowViewModel(() => { }, null, service);

        // wrong password fails cleanly without saving
        vm.JellyfinUrlDraft = server.BaseUrl + "/web/index.html#!/home";
        vm.JellyfinUsernameDraft = "alice";
        vm.JellyfinPasswordDraft = "wrong-pass";
        await ((IAsyncRelayCommand)vm.SignInJellyfinCommand).ExecuteAsync(null);
        Check(!vm.HasJellyfinServers && vm.JellyfinFeedback.Contains("Invalid Jellyfin username or password"),
            "invalid Jellyfin password shows error and saves nothing");

        // valid username + password signs in and never writes the password to disk
        vm.JellyfinPasswordDraft = "secret-pass";
        await ((IAsyncRelayCommand)vm.SignInJellyfinCommand).ExecuteAsync(null);
        Check(vm.HasJellyfinServers && vm.JellyfinServers.Count == 1 &&
              vm.JellyfinServers[0].ServerName == "Home Jellyfin" &&
              vm.JellyfinPasswordDraft.Length == 0,
            "valid Jellyfin password sign-in saves profile and clears password draft");

        var rawSettings = File.ReadAllText(settingsPath);
        Check(!rawSettings.Contains("secret-pass", StringComparison.Ordinal) &&
              rawSettings.Contains("tok-alice", StringComparison.Ordinal),
            "settings file stores only the Jellyfin access token, never the password");

        // solo mode rejects Jellyfin links cleanly (and hides format picker / yt-dlp prompt)
        vm.IsLocalMode = true;
        vm.ConfirmLocalModeCommand.Execute(null);
        var link = $"{server.BaseUrl}/web/index.html#!/details?id=itemTrack1&serverId={ServerId}";
        vm.LinkDraft = link;
        Check(!vm.ShowImportFormat && vm.ImportLabel == "Add link",
            "pasted Jellyfin link hides format picker and skips yt-dlp setup prompt");

        await ((IAsyncRelayCommand)vm.ImportCommand).ExecuteAsync(null);
        Check(vm.Queue.Count == 0 && vm.StatusError.Contains("only supported in rooms"),
            "solo mode rejects Jellyfin links with a clear explanation");
        vm.IsLocalMode = false;
        vm.ConfirmLocalModeCommand.Execute(null);

        // removing server clears persisted profiles
        vm.JellyfinServers[0].RemoveCommand.Execute(null);
        Check(!vm.HasJellyfinServers && service.Load().JellyfinServers is null,
            "removing a Jellyfin server clears persisted profiles");
    }

    private static async Task CheckHybridDirectAndFallbackAsync(
        MockJellyfinServer server,
        MockJellyfinServer alternateOrigin,
        byte[] expectedBytes)
    {
        var hostProfile = await JellyfinClient.AuthenticateAsync(server.BaseUrl, "alice", "secret-pass", "dev-host", CancellationToken.None);
        // direct guest connects via a different base URL for the same ServerId
        var directProfile = await JellyfinClient.AuthenticateAsync(alternateOrigin.BaseUrl, "bob", "bob-pass", "dev-direct", CancellationToken.None);
        // restricted guest matches ServerId but gets 403 on the media stream
        var restrictedProfile = await JellyfinClient.AuthenticateAsync(server.BaseUrl, "restricted", "res-pass", "dev-res", CancellationToken.None);

        Check(JellyfinLink.TryParse($"{server.BaseUrl}/web/index.html#!/details?id=itemTrack1&serverId={ServerId}", [hostProfile], out var parsed) && parsed is not null,
            "parsed single Jellyfin item link");
        var offers = await JellyfinClient.ResolveLinkAsync(hostProfile, parsed!, "dev-host", 250, CancellationToken.None);
        Check(offers.Count == 1 && offers[0].Size == expectedBytes.Length &&
              offers[0].Metadata.Title == "Opening Track" &&
              offers[0].Metadata.Artist == "Test Artist" &&
              offers[0].Metadata.Album == "Test Album" &&
              offers[0].Jellyfin is { ServerId: ServerId, ItemId: "itemTrack1" },
            "single Jellyfin track resolves metadata, size and non-secret reference");

        // ensure wire payload carries zero credentials or server URLs
        var wireJson = JsonSerializer.Serialize(offers[0]);
        Check(!wireJson.Contains(hostProfile.AccessToken, StringComparison.Ordinal) &&
              !wireJson.Contains(hostProfile.BaseUrl, StringComparison.Ordinal),
            "MediaOffer wire JSON never contains Jellyfin tokens or server URLs");

        using var host = RoomSession.Create("Alice", "Jellyfin room", "", port: 0);
        host.Media.ConfigureJellyfin(id => id == hostProfile.ServerId ? hostProfile : null, "dev-host");
        host.Start();

        using var directGuest = await RoomSession.JoinAsync("Bob", "", null, host.Port, CancellationToken.None);
        directGuest.Media.ConfigureJellyfin(id => id == directProfile.ServerId ? directProfile : null, "dev-direct");
        var directTrackReady = new TaskCompletionSource<RoomTrack>(TaskCreationOptions.RunContinuationsAsynchronously);
        directGuest.Updated += u =>
        {
            if (u.Queue is [var t]) directTrackReady.TrySetResult(t);
        };
        directGuest.Start();

        using var fallbackGuest = await RoomSession.JoinAsync("Charlie", "", null, host.Port, CancellationToken.None);
        var fallbackTrackReady = new TaskCompletionSource<RoomTrack>(TaskCreationOptions.RunContinuationsAsynchronously);
        fallbackGuest.Updated += u =>
        {
            if (u.Queue is [var t]) fallbackTrackReady.TrySetResult(t);
        };
        fallbackGuest.Start();

        using var restrictedGuest = await RoomSession.JoinAsync("Dana", "", null, host.Port, CancellationToken.None);
        restrictedGuest.Media.ConfigureJellyfin(id => id == restrictedProfile.ServerId ? restrictedProfile : null, "dev-res");
        var restrictedTrackReady = new TaskCompletionSource<RoomTrack>(TaskCreationOptions.RunContinuationsAsynchronously);
        restrictedGuest.Updated += u =>
        {
            if (u.Queue is [var t]) restrictedTrackReady.TrySetResult(t);
        };
        restrictedGuest.Start();

        host.AddJellyfinTracks(offers);
        var fileId = offers[0].FileId;

        await Task.WhenAll(directTrackReady.Task, fallbackTrackReady.Task, restrictedTrackReady.Task)
            .WaitAsync(TimeSpan.FromSeconds(5));

        using var http = new HttpClient();
        // 1. direct guest reads through its local proxy directly from alternateOrigin using bob's token
        var directBytes = await http.GetByteArrayAsync(directGuest.Media.Source(fileId).Location);
        Check(directBytes.AsSpan().SequenceEqual(expectedBytes),
            "direct Jellyfin listener receives exact untouched bytes through local proxy");
        Check(alternateOrigin.StreamHitsForToken("tok-bob") > 0,
            "direct Jellyfin listener streamed directly from its own configured Jellyfin origin");
        Check(directGuest.Media.GetTransferSnapshot(fileId)?.Source == TransferSourceKind.Jellyfin,
            "direct Jellyfin listener reports TransferSourceKind.Jellyfin");

        // 2. fallback guest (no Jellyfin profile) receives exact bytes relayed through the host
        var fallbackBytes = await http.GetByteArrayAsync(fallbackGuest.Media.Source(fileId).Location);
        Check(fallbackBytes.AsSpan().SequenceEqual(expectedBytes),
            "listener without Jellyfin profile automatically receives exact bytes via room relay");
        Check(fallbackGuest.Media.GetTransferSnapshot(fileId)?.Source == TransferSourceKind.FromHost,
            "fallback listener reports TransferSourceKind.FromHost");

        // 3. restricted guest gets 403 from Jellyfin and seamlessly falls back to host relay
        var restrictedBytes = await http.GetByteArrayAsync(restrictedGuest.Media.Source(fileId).Location);
        Check(restrictedBytes.AsSpan().SequenceEqual(expectedBytes),
            "listener whose Jellyfin account gets 403 falls back cleanly to room relay");
        Check(restrictedGuest.Media.GetTransferSnapshot(fileId)?.Source == TransferSourceKind.FromHost,
            "after 403 fallback, transfer source switches to FromHost");

        Check(!server.SawQueryApiKey && !alternateOrigin.SawQueryApiKey,
            "Jellyfin tokens are sent only in Authorization headers, never in URL query strings");
    }

    private static async Task CheckGuestUploadAndHostRetainAsync(
        MockJellyfinServer server,
        byte[] track1Bytes,
        byte[] track2Bytes)
    {
        var uploaderProfile = await JellyfinClient.AuthenticateAsync(server.BaseUrl, "alice", "secret-pass", "dev-up", CancellationToken.None);

        // resolve a playlist containing both tracks
        Check(JellyfinLink.TryParse($"{server.BaseUrl}/web/index.html#!/details?id=playlist1&serverId={ServerId}", [uploaderProfile], out var plLink) && plLink is not null,
            "parsed Jellyfin playlist link");
        var playlistOffers = await JellyfinClient.ResolveLinkAsync(uploaderProfile, plLink!, "dev-up", 250, CancellationToken.None);
        Check(playlistOffers.Count == 2 && playlistOffers[0].Metadata.Title == "Opening Track" &&
              playlistOffers[1].Metadata.Title == "Second Track",
            "Jellyfin playlist expands into ordered playable MediaOffers");

        // Scenario 1: non-host guest uploads Jellyfin playlist; host and second guest have NO Jellyfin profiles
        using (var host = RoomSession.Create("Host", "Relay test", "", port: 0))
        {
            var membersReady = new TaskCompletionSource<RoomMember[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Updated += u =>
            {
                if (u.Members is { Length: 3 } m) membersReady.TrySetResult(m);
            };
            host.Start();

            using var uploader = await RoomSession.JoinAsync("Uploader", "", null, host.Port, CancellationToken.None);
            uploader.Media.ConfigureJellyfin(id => id == uploaderProfile.ServerId ? uploaderProfile : null, "dev-up");
            var promoted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            uploader.Updated += u =>
            {
                if (u.Members?.Any(m => m.Id == uploader.Welcome.MemberId && m.Role == RoomRole.Member) == true)
                    promoted.TrySetResult();
            };
            uploader.Start();

            using var listener = await RoomSession.JoinAsync("Listener", "", null, host.Port, CancellationToken.None);
            var listenerQueue = new TaskCompletionSource<RoomTrack[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            listener.Updated += u =>
            {
                if (u.Queue is { Length: 2 } q) listenerQueue.TrySetResult(q);
            };
            listener.Start();

            await membersReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            host.Request(new(RoomAction.SetRole, uploader.Welcome.MemberId, Role: RoomRole.Member));
            await promoted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            uploader.AddJellyfinTracks(playlistOffers);
            var queue = await listenerQueue.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var http = new HttpClient();
            var relayed1 = await http.GetByteArrayAsync(listener.Media.Source(queue[0].File.FileId).Location);
            var relayed2 = await http.GetByteArrayAsync(listener.Media.Source(queue[1].File.FileId).Location);
            Check(relayed1.AsSpan().SequenceEqual(track1Bytes) && relayed2.AsSpan().SequenceEqual(track2Bytes),
                "non-host Jellyfin upload relays through a non-Jellyfin host to non-Jellyfin listeners");
        }

        // Scenario 2: uploader leaves, host has matching Jellyfin profile so track stays retained in queue
        using (var host = RoomSession.Create("Host", "Retain test", "", port: 0))
        {
            var hostProfile = await JellyfinClient.AuthenticateAsync(server.BaseUrl, "bob", "bob-pass", "dev-host-ret", CancellationToken.None);
            host.Media.ConfigureJellyfin(id => id == hostProfile.ServerId ? hostProfile : null, "dev-host-ret");
            var left = new TaskCompletionSource<RoomUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
            var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var uploaderLeft = false;
            host.Updated += u =>
            {
                if (u.Queue is { Length: 1 }) queued.TrySetResult();
                if (uploaderLeft && u.Members is { Length: 1 }) left.TrySetResult(u);
            };
            host.Start();

            var singleOffer = await JellyfinClient.ResolveLinkAsync(uploaderProfile,
                new JellyfinLink(server.BaseUrl, "itemTrack1", ServerId), "dev-up", 250, CancellationToken.None);
            using (var uploader = await RoomSession.JoinAsync("Uploader", "", null, host.Port, CancellationToken.None))
            {
                uploader.Media.ConfigureJellyfin(id => id == uploaderProfile.ServerId ? uploaderProfile : null, "dev-up");
                var promoted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                uploader.Updated += u =>
                {
                    if (u.Members?.Any(m => m.Id == uploader.Welcome.MemberId && m.Role == RoomRole.Member) == true)
                        promoted.TrySetResult();
                };
                uploader.Start();
                host.Request(new(RoomAction.SetRole, uploader.Welcome.MemberId, Role: RoomRole.Member));
                await promoted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                uploader.AddJellyfinTracks(singleOffer);
                await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
                uploaderLeft = true;
            }

            var leaveUpdate = await left.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(leaveUpdate.Queue is null,
                "Jellyfin track stays queued when uploader leaves if host has matching Jellyfin access");
        }
    }

    private static async Task CheckVideoKeyframeDriftFloorAsync(DirectoryInfo directory)
    {
        var engine = new KeyframeSnapPlayer(snapOffsetMs: 2000);
        using var vm = new MainWindowViewModel(() => { }, engine,
            new JsonSettingsService(Path.Combine(directory.FullName, "jf-keyframe.json")));
        vm.Player.PositionStallMs = 60_000;
        using var session = RoomSession.Create("Host", "Movie room", "", port: 0);
        vm.EnterRoom(session);

        var filePath = Path.Combine(directory.FullName, "movie.mp4");
        File.WriteAllBytes(filePath, new byte[4096]);
        var offer = new MediaOffer(Guid.NewGuid(), 4096, ".mp4",
            new TrackMetadata("Long Movie", null, null, TimeSpan.FromHours(2), "movie.mp4"));
        session.AddTracks([new LocalTrack(filePath, offer, File.GetLastWriteTimeUtc(filePath))]);
        await Until(() => vm.Queue.Count == 1, "video added for keyframe drift check");

        session.Request(new(RoomAction.Play, vm.Queue[0].Id));
        await Until(() => engine.Started, "video started playing");
        // wait past the 350 ms post-start seek guard so position callbacks are evaluated
        await Task.Delay(450);

        // simulate LibVLC snapping +2000 ms ahead of host timeline on a sparse-keyframe movie
        long ExpectedMs() => vm.Player.GetSyncSnapshot(vm.Queue[0]).ExpectedPositionMs ?? 0;
        engine.EmitPosition(TimeSpan.FromMilliseconds(ExpectedMs() + 2000));
        engine.EmitPosition(TimeSpan.FromMilliseconds(ExpectedMs() + 2100));
        await Until(() => vm.Player.GetSyncSnapshot(vm.Queue[0]).CorrectionCount == 1,
            "first auto-correction attempts to fix +2s video drift");

        var seeksAfterFirst = engine.SeekCount;
        // wait past the 2s cooldown and 350ms seek guard, then report the same +2000 ms keyframe offset again
        await Task.Delay(2200);
        engine.EmitPosition(TimeSpan.FromMilliseconds(ExpectedMs() + 2000));
        engine.EmitPosition(TimeSpan.FromMilliseconds(ExpectedMs() + 2100));
        await Task.Delay(150);
        Check(engine.SeekCount == seeksAfterFirst && vm.Player.GetSyncSnapshot(vm.Queue[0]).CorrectionCount == 1,
            "video auto-correction latches keyframe drift floor instead of re-seeking forever");

        // a genuine large stall (+7000 ms) still breaks through the floor and auto-corrects
        engine.EmitPosition(TimeSpan.FromMilliseconds(ExpectedMs() + 7500));
        await Until(() => vm.Player.GetSyncSnapshot(vm.Queue[0]).CorrectionCount == 2,
            "large video drift beyond keyframe floor still triggers auto-correction");

        // advancing rendered video frames prevents false buffering when LibVLC delays Buffering(100%) or TimeChanged
        vm.Player.EngineBufferingDebounceMs = 100;
        vm.Player.PositionStallMs = 250;
        engine.EmitBuffering(true);
        for (var i = 0; i < 6; i++)
        {
            await Task.Delay(75);
            engine.AdvanceFrame();
        }
        Check(!vm.Player.IsBuffering && vm.Player.GetSyncSnapshot(vm.Queue[0]).EffectiveStalls.Count == 0,
            "actively rendering video frames suppresses false buffering spinner and stall records");

        // paused playback with historical corrections must report Paused, not Needs attention
        var nowTick = Environment.TickCount64;
        var pausedWithHistory = new SyncDetailsSnapshot(
            RoomConnectionKind.Hosting, true, RoomRole.Owner, true, true, true,
            TimeSpan.FromHours(2), 4L * 1024 * 1024 * 1024,
            new PlaybackSyncSnapshot(true, true, false, false, true, 60_000, 60_000, 0,
                CorrectionCount: 7, LastCorrection: new SyncCorrectionInfo(-252, nowTick - 2000, false),
                Stalls: StallSummary.Empty, RecentAutoCorrectionCount: 1),
            0, null, null, 0,
            new TransferItemSnapshot(TransferSourceKind.Jellyfin, 4L * 1024 * 1024 * 1024, 300L * 1024 * 1024, 7,
                1024 * 1024, 0, 0, 200, 200, 0, 0, BufferedAheadSeconds: 120, BufferedAheadBytes: 64L * 1024 * 1024,
                IsReadAheadWindowFull: true),
            nowTick);
        var pausedHint = SyncDiagnostics.EvaluateHint(pausedWithHistory);
        Check(!pausedHint.IsWarning && SyncDiagnostics.FormatStatus(pausedHint.Level, pausedWithHistory) == "Paused",
            "paused playback with historical corrections stays Paused instead of Needs attention");

        var playingWithOldCorrections = pausedWithHistory with
        {
            Playback = pausedWithHistory.Playback with { IsPlaying = true, RecentAutoCorrectionCount = 1 },
        };
        var playingOkHint = SyncDiagnostics.EvaluateHint(playingWithOldCorrections);
        Check(playingOkHint.Level == SyncStatusLevel.Good,
            "playing with historical corrections but fewer than 3 recent auto-corrections reports Good");

        var playingWithBurstCorrections = playingWithOldCorrections with
        {
            Playback = playingWithOldCorrections.Playback with { RecentAutoCorrectionCount = 3 },
        };
        var burstHint = SyncDiagnostics.EvaluateHint(playingWithBurstCorrections);
        Check(burstHint.Level == SyncStatusLevel.Warning && burstHint.Text.Contains("Repeated drift corrections"),
            "3+ recent auto-corrections within 60s still reports Repeated drift corrections warning");

        vm.LeaveRoomCommand.Execute(null);
    }

    private static async Task CheckEmbeddedTracksAndSwitchingAsync(DirectoryInfo directory)
    {
        // 1. PlayerViewModel track enrichment, toggling and fallback behavior
        var queue = new ObservableCollection<QueueTrackViewModel>();
        using var fake = new TrackFakePlayer();
        using var player = new PlayerViewModel(queue, fake, dispatchToUi: action => action());

        var moviePath = Path.Combine(directory.FullName, "fake-movie.mkv");
        File.WriteAllBytes(moviePath, [1, 2, 3, 4]);
        var movie = new QueueTrackViewModel(
            MediaSource.FromFile(moviePath),
            new TrackMetadata("Movie", null, null, TimeSpan.FromMinutes(2), "fake-movie.mkv"),
            "Alice",
            audioTrackHints: ["English - DTS 5.1 (Default)", "Japanese - AAC Stereo"],
            subtitleTrackHints: ["English - Forced - SubRip", "Hungarian - ASS"]);
        queue.Add(movie);
        Check(player.PlayTrack(movie), "started fake multi-track video");

        fake.EmitTracks(new MediaTracksSnapshot(
            AudioTracks:
            [
                new MediaTrackOption(1, "Track 1 - [English] · DTS 5.1", "eng", "DTS"),
                new MediaTrackOption(2, "Track 2 - [Japanese] · AAC Stereo", "jpn", "AAC"),
            ],
            ActiveAudioTrackId: 1,
            SubtitleTracks:
            [
                new MediaTrackOption(-1, "Off", IsOff: true),
                new MediaTrackOption(3, "Track 1 - [English] · SRT", "eng", "SRT"),
                new MediaTrackOption(4, "Track 2 - [Hungarian] · ASS", "hun", "ASS"),
            ],
            ActiveSubtitleTrackId: -1));

        Check(player.HasMultipleAudioTracks && player.AudioTracks.Count == 2 &&
              player.AudioTracks[0].Label == "English - DTS 5.1 (Default)" &&
              player.AudioTracks[0].IsSelected &&
              player.AudioTracks[1].Label == "Japanese - AAC Stereo" &&
              !player.AudioTracks[1].IsSelected,
            "Jellyfin audio track hints enrich LibVLC audio labels when counts match");
        Check(player.HasSubtitleTracks && player.SubtitleTracks.Count == 3 &&
              player.SubtitleTracks[0].IsOff && player.SubtitleTracks[0].IsSelected &&
              player.SubtitleTracks[1].Label == "English - Forced - SubRip" &&
              player.SubtitleTracks[2].Label == "Hungarian - ASS" &&
              !player.AreSubtitlesActive,
            "Jellyfin subtitle track hints enrich LibVLC subtitle labels while preserving Off");

        Check(player.SelectAudioTrack(2) && fake.LastAudioTrackId == 2 &&
              player.AudioTracks[1].IsSelected && player.AudioTrackTooltip.Contains("Japanese - AAC Stereo"),
            "selecting an audio track forwards to IMediaPlayer and updates selection state");

        Check(player.SelectSubtitleTrack(4) && fake.LastSubtitleTrackId == 4 &&
              player.AreSubtitlesActive && player.SubtitleTracks[2].IsSelected,
            "selecting a subtitle track activates captions");
        player.ToggleSubtitles();
        Check(!player.AreSubtitlesActive && fake.LastSubtitleTrackId == -1 && player.SubtitleTracks[0].IsSelected,
            "ToggleSubtitles disables active captions");
        player.ToggleSubtitles();
        Check(player.AreSubtitlesActive && fake.LastSubtitleTrackId == 4 && player.SubtitleTracks[2].IsSelected,
            "ToggleSubtitles restores the previously chosen subtitle track");

        // mismatched hint count falls back gracefully to LibVLC labels
        fake.EmitTracks(new MediaTracksSnapshot(
            AudioTracks: [new MediaTrackOption(1, "Track 1 - [English] · AAC Stereo", "eng", "AAC")],
            ActiveAudioTrackId: 1,
            SubtitleTracks: [],
            ActiveSubtitleTrackId: -1));
        Check(!player.HasMultipleAudioTracks && !player.HasSubtitleTracks &&
              player.AudioTracks[0].Label == "Track 1 - [English] · AAC Stereo",
            "mismatched hint counts fall back safely to LibVLC labels and hide single-track pickers");

        player.Stop();
        Check(player.AudioTracks.Count == 0 && player.SubtitleTracks.Count == 0 && !player.AreSubtitlesActive,
            "stopping playback clears track lists");

        // 1b. Clicking a track button inside the actual MainWindow Flyout must invoke selection and close the flyout
        {
            var uiSettings = new JsonSettingsService(Path.Combine(directory.FullName, "track-ui-settings.json"));
            using var uiFake = new TrackFakePlayer();
            using var uiVm = new MainWindowViewModel(() => { }, uiFake, uiSettings);
            var uiWindow = new MainWindow { DataContext = uiVm };
            uiWindow.Show();
            try
            {
                uiVm.IsLocalMode = true;
                uiVm.ConfirmLocalModeCommand.Execute(null);
                var uiMovie = new QueueTrackViewModel(
                    MediaSource.FromFile(moviePath),
                    new TrackMetadata("Movie", null, null, TimeSpan.FromMinutes(2), "fake-movie.mkv"),
                    "Alice",
                    audioTrackHints: ["English - DTS 5.1", "Japanese - AAC Stereo"],
                    subtitleTrackHints: ["English - ASS", "Hungarian - SRT"]);
                uiVm.Queue.Add(uiMovie);
                Check(uiVm.Player.PlayTrack(uiMovie), "UI window started multi-track video");
                uiFake.EmitTracks(new MediaTracksSnapshot(
                    AudioTracks:
                    [
                        new MediaTrackOption(1, "Track 1 - [English]", "eng"),
                        new MediaTrackOption(2, "Track 2 - [Japanese]", "jpn"),
                    ],
                    ActiveAudioTrackId: 1,
                    SubtitleTracks:
                    [
                        new MediaTrackOption(-1, "Off", IsOff: true),
                        new MediaTrackOption(3, "Track 1 - [English]", "eng"),
                        new MediaTrackOption(4, "Track 2 - [Hungarian]", "hun"),
                    ],
                    ActiveSubtitleTrackId: 3));
                await Task.Delay(50);

                uiVm.SubtitleScale = 140;
                uiVm.SubtitleFont = "DejaVu Sans";
                uiVm.SubtitleBackgroundColor = "#0F172A";
                uiVm.SubtitleBackgroundOpacity = 65;
                Check(uiFake.LastSubtitleScale == 140 &&
                      uiFake.LastSubtitleStyle == new SubtitleStyle(140, "DejaVu Sans", "#0F172A", 65),
                    "changing subtitle style forwards scale, font, background color, and opacity to IMediaPlayer");

                var audioBtn = uiWindow.GetVisualDescendants().OfType<Button>()
                    .First(b => b.Name == "InlineAudioTrackButton");
                var audioFlyout = (Flyout)audioBtn.Flyout!;
                audioFlyout.ShowAt(audioBtn);
                await Task.Delay(50);

                var flyoutRoot = (Control)audioFlyout.Content!;
                var choiceButtons = flyoutRoot.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.DataContext is MediaTrackChoiceViewModel).ToArray();
                Check(choiceButtons.Length == 2, $"audio flyout rendered 2 choice buttons (got {choiceButtons.Length})");
                typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(choiceButtons[1], null);
                await Task.Delay(50);
                Check(uiFake.LastAudioTrackId == 2 && uiVm.Player.AudioTracks[1].IsSelected,
                    $"clicking audio track choice in flyout switches audio track (got {uiFake.LastAudioTrackId})");
                Check(!audioFlyout.IsOpen, "audio flyout closes after choosing a track");

                var subBtn = uiWindow.GetVisualDescendants().OfType<Button>()
                    .First(b => b.Name == "InlineSubtitleTrackButton");
                var subFlyout = (Flyout)subBtn.Flyout!;
                subFlyout.ShowAt(subBtn);
                await Task.Delay(50);

                var subRoot = (Control)subFlyout.Content!;
                var subButtons = subRoot.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.DataContext is MediaTrackChoiceViewModel).ToArray();
                Check(subButtons.Length == 3, $"subtitle flyout rendered 3 choice buttons (got {subButtons.Length})");
                typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(subButtons[2], null);
                await Task.Delay(50);
                Check(uiFake.LastSubtitleTrackId == 4 && uiVm.Player.SubtitleTracks[2].IsSelected,
                    $"clicking subtitle track choice in flyout switches caption track (got {uiFake.LastSubtitleTrackId})");
                Check(!subFlyout.IsOpen, "subtitle flyout closes after choosing a track");
            }
            finally
            {
                uiWindow.Close();
            }
        }

        // 2. Real LibVLC integration check on a multi-audio + embedded subtitle MP4 (when ffmpeg is on PATH)
        var mp4Path = await TryCreateMultiTrackMp4Async(directory);
        if (mp4Path is null)
        {
            Console.WriteLine("SKIP: ffmpeg not on PATH for real LibVLC multi-track MP4 check");
            return;
        }

        using var vlc = new LibVlcMediaPlayer();
        Check(vlc.IsAvailable, "LibVLC available for multi-track video check");
        Check(vlc.Play(MediaSource.FromFile(mp4Path)), "LibVLC opened multi-track MP4");
        await Until(() => vlc.Tracks.AudioTracks.Count >= 2 && vlc.Tracks.SubtitleTracks.Count >= 2,
            "LibVLC discovered both embedded audio tracks and embedded subtitle track");

        var secondAudio = vlc.Tracks.AudioTracks[1];
        Check(vlc.SetAudioTrack(secondAudio.Id), "LibVLC switched to second embedded audio track");
        await Until(() => vlc.Tracks.ActiveAudioTrackId == secondAudio.Id,
            "LibVLC snapshot reflected second audio track");

        var firstSub = vlc.Tracks.SubtitleTracks.First(t => !t.IsOff);
        Check(vlc.SetSubtitleTrack(firstSub.Id), "LibVLC enabled embedded subtitle track");
        await Until(() => vlc.Tracks.ActiveSubtitleTrackId == firstSub.Id,
            "LibVLC snapshot reflected active embedded subtitle");

        Check(vlc.SetSubtitleTrack(-1), "LibVLC disabled embedded subtitle track");
        await Until(() => vlc.Tracks.ActiveSubtitleTrackId == -1,
            "LibVLC snapshot reflected disabled subtitle");

        vlc.Stop();
        Check(vlc.Tracks.AudioTracks.Count == 0 && vlc.Tracks.SubtitleTracks.Count == 0,
            "LibVLC cleared track snapshot on Stop");
    }

    private static async Task<string?> TryCreateMultiTrackMp4Async(DirectoryInfo directory)
    {
        var srtPath = Path.Combine(directory.FullName, "caption.srt");
        var mp4Path = Path.Combine(directory.FullName, "multi-track.mp4");
        await File.WriteAllTextAsync(srtPath, "1\n00:00:00,100 --> 00:00:04,000\nEmbedded caption test\n");

        var start = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[]
        {
            "-y",
            "-f", "lavfi", "-i", "color=c=black:s=320x180:d=5:r=15",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=5",
            "-f", "lavfi", "-i", "sine=frequency=880:duration=5",
            "-i", srtPath,
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:s",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-c:s", "mov_text",
            "-metadata:s:a:0", "language=eng", "-metadata:s:a:0", "title=English Original",
            "-metadata:s:a:1", "language=jpn", "-metadata:s:a:1", "title=Japanese Dub",
            "-metadata:s:s:0", "language=eng", "-metadata:s:s:0", "title=English CC",
            mp4Path,
        })
        {
            start.ArgumentList.Add(arg);
        }

        try
        {
            using var proc = Process.Start(start);
            if (proc is null) return null;
            _ = proc.StandardOutput.ReadToEndAsync();
            _ = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            return proc.ExitCode == 0 && File.Exists(mp4Path) ? mp4Path : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private sealed class TrackFakePlayer : IMediaPlayer
    {
        private MediaTracksSnapshot _tracks = MediaTracksSnapshot.Empty;

        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPlaying { get; private set; }
        public TimeSpan Position => TimeSpan.Zero;
        public TimeSpan Duration => TimeSpan.FromMinutes(2);
        public MediaTracksSnapshot Tracks => _tracks;
        public int LastAudioTrackId { get; private set; } = -1;
        public int LastSubtitleTrackId { get; private set; } = -1;
        public int LastSubtitleScale { get; private set; } = AppSettings.DefaultSubtitleScale;
        public SubtitleStyle LastSubtitleStyle { get; private set; } = SubtitleStyle.Default;

        public event Action<TimeSpan>? PositionChanged { add { } remove { } }
        public event Action<TimeSpan>? DurationChanged { add { } remove { } }
        public event Action<bool>? PlaybackStateChanged;
        public event Action<bool>? BufferingChanged { add { } remove { } }
        public event Action? MediaEnded { add { } remove { } }
        public event Action<string>? PlaybackError { add { } remove { } }
        public event Action<int, bool>? ExternalAudioChanged { add { } remove { } }
        public event Action<MediaQualityInfo?>? MediaQualityChanged { add { } remove { } }
        public event Action<MediaTracksSnapshot>? TracksChanged;

        public bool Play(MediaSource source, TimeSpan? startPosition = null)
        {
            IsPlaying = true;
            PlaybackStateChanged?.Invoke(true);
            return true;
        }

        public void Pause() => IsPlaying = false;
        public void Resume() => IsPlaying = true;
        public void Stop()
        {
            IsPlaying = false;
            _tracks = MediaTracksSnapshot.Empty;
        }

        public void Seek(TimeSpan position) { }
        public void SetVolume(int volume) { }
        public void SetMute(bool isMuted) { }

        public bool SetAudioTrack(int trackId)
        {
            LastAudioTrackId = trackId;
            return true;
        }

        public bool SetSubtitleTrack(int trackId)
        {
            LastSubtitleTrackId = trackId;
            return true;
        }

        public void SetSubtitleScale(int scalePercent)
        {
            LastSubtitleScale = scalePercent;
            LastSubtitleStyle = LastSubtitleStyle with { Scale = scalePercent };
        }

        public void SetSubtitleStyle(SubtitleStyle style)
        {
            LastSubtitleStyle = style;
            LastSubtitleScale = style.Scale;
        }

        public void EmitTracks(MediaTracksSnapshot snapshot)
        {
            _tracks = snapshot;
            TracksChanged?.Invoke(snapshot);
        }

        public void Dispose() { }
    }

    private sealed class KeyframeSnapPlayer(long snapOffsetMs) : IMediaPlayer
    {
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool IsPlaying { get; private set; }
        public TimeSpan Position { get; private set; }
        public TimeSpan Duration { get; private set; } = TimeSpan.FromHours(2);
        public bool Started { get; private set; }
        public int SeekCount { get; private set; }
        public int VideoFrameCount { get; private set; }

        public event Action<TimeSpan>? PositionChanged;
        public event Action<TimeSpan>? DurationChanged;
        public event Action<bool>? PlaybackStateChanged;
        public event Action<bool>? BufferingChanged;
        public event Action? MediaEnded;
        public event Action<string>? PlaybackError;
        public event Action<int, bool>? ExternalAudioChanged;
        public event Action<MediaQualityInfo?>? MediaQualityChanged;

        public bool Play(MediaSource source, TimeSpan? startPosition = null)
        {
            Started = true;
            IsPlaying = true;
            Position = (startPosition ?? TimeSpan.Zero) + TimeSpan.FromMilliseconds(snapOffsetMs);
            PlaybackStateChanged?.Invoke(true);
            DurationChanged?.Invoke(Duration);
            return true;
        }

        public void Pause() => IsPlaying = false;
        public void Resume() => IsPlaying = true;
        public void Stop() => IsPlaying = false;
        public void Seek(TimeSpan position)
        {
            SeekCount++;
            Position = position + TimeSpan.FromMilliseconds(snapOffsetMs);
        }

        public void SetVolume(int volume) { }
        public void SetMute(bool isMuted) { }
        public void EmitPosition(TimeSpan pos)
        {
            Position = pos;
            PositionChanged?.Invoke(pos);
        }

        public void EmitBuffering(bool buffering) => BufferingChanged?.Invoke(buffering);
        public void AdvanceFrame() => VideoFrameCount++;

        public void Dispose()
        {
            _ = BufferingChanged;
            _ = MediaEnded;
            _ = PlaybackError;
            _ = ExternalAudioChanged;
            _ = MediaQualityChanged;
        }
    }

    private sealed record MockItem(
        string Id,
        string Type,
        string Name,
        string Artist,
        string Album,
        TimeSpan Duration,
        string Path,
        string Container,
        byte[] Data);

    /// <summary>Minimal in-process HTTP server implementing the Jellyfin endpoints Playroom calls.</summary>
    private sealed class MockJellyfinServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly string _serverId;
        private readonly string _serverName;
        private readonly Dictionary<string, MockItem> _items;
        private readonly int _streamDelayMs;
        private readonly ConcurrentDictionary<string, int> _streamHits = new();
        private int _sawQueryApiKey;

        public string BaseUrl { get; }
        public bool SawQueryApiKey => Volatile.Read(ref _sawQueryApiKey) != 0;
        public int StreamHitsForToken(string token) => _streamHits.GetValueOrDefault(token);

        public MockJellyfinServer(string serverId, string serverName, Dictionary<string, MockItem> items, int streamDelayMs = 0)
        {
            _serverId = serverId;
            _serverName = serverName;
            _items = items;
            _streamDelayMs = streamDelayMs;
            _listener.Start();
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _ = Task.Run(AcceptAsync);
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = HandleAsync(client);
                }
                catch (Exception)
                {
                    break;
                }
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var raw = new MemoryStream();
                    var buf = new byte[4096];
                    int headerEnd = -1;
                    while (headerEnd < 0)
                    {
                        var n = await stream.ReadAsync(buf, _stop.Token);
                        if (n == 0) return;
                        raw.Write(buf, 0, n);
                        headerEnd = raw.ToArray().AsSpan().IndexOf("\r\n\r\n"u8);
                    }

                    var all = raw.ToArray();
                    var headerText = Encoding.UTF8.GetString(all, 0, headerEnd);
                    var lines = headerText.Split("\r\n");
                    var first = lines[0].Split(' ');
                    var method = first[0];
                    var target = first[1];
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var line in lines.Skip(1))
                    {
                        var colon = line.IndexOf(':');
                        if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                    }

                    var contentLength = headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var len) ? len : 0;
                    var bodyStart = headerEnd + 4;
                    var body = new byte[contentLength];
                    var already = Math.Min(contentLength, all.Length - bodyStart);
                    if (already > 0) Buffer.BlockCopy(all, bodyStart, body, 0, already);
                    var read = already;
                    while (read < contentLength)
                    {
                        var n = await stream.ReadAsync(body.AsMemory(read, contentLength - read), _stop.Token);
                        if (n == 0) break;
                        read += n;
                    }

                    if (target.Contains("api_key=", StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Exchange(ref _sawQueryApiKey, 1);
                    }

                    await RouteAsync(stream, method, target, headers, body);
                }
                catch (Exception)
                {
                }
            }
        }

        private async Task RouteAsync(NetworkStream stream, string method, string target,
            Dictionary<string, string> headers, byte[] body)
        {
            var qIndex = target.IndexOf('?');
            var path = qIndex >= 0 ? target[..qIndex] : target;
            var token = ExtractToken(headers.GetValueOrDefault("Authorization"));

            if (method == "GET" && path == "/System/Info/Public")
            {
                await WriteJsonAsync(stream, "200 OK", new { Id = _serverId, ServerName = _serverName });
                return;
            }

            if (method == "POST" && path == "/Users/AuthenticateByName")
            {
                using var doc = JsonDocument.Parse(body);
                var user = doc.RootElement.GetProperty("Username").GetString() ?? "";
                var pw = doc.RootElement.GetProperty("Pw").GetString() ?? "";
                var match = (user, pw) switch
                {
                    ("alice", "secret-pass") => ("user-alice", "Alice", "tok-alice"),
                    ("bob", "bob-pass") => ("user-bob", "Bob", "tok-bob"),
                    ("restricted", "res-pass") => ("user-res", "Restricted", "tok-res"),
                    _ => default,
                };
                if (match == default)
                {
                    await WriteStatusAsync(stream, "401 Unauthorized");
                    return;
                }

                await WriteJsonAsync(stream, "200 OK", new
                {
                    AccessToken = match.Item3,
                    ServerId = _serverId,
                    User = new { Id = match.Item1, Name = match.Item2 },
                });
                return;
            }

            if (string.IsNullOrEmpty(token))
            {
                await WriteStatusAsync(stream, "401 Unauthorized");
                return;
            }

            if (method == "GET" && path.Contains("/Items/playlist1", StringComparison.Ordinal))
            {
                await WriteJsonAsync(stream, "200 OK", new { Id = "playlist1", Type = "Playlist", Name = "Evening Mix", IsFolder = true });
                return;
            }

            if (method == "GET" && path == "/Playlists/playlist1/Items")
            {
                await WriteJsonAsync(stream, "200 OK", new
                {
                    Items = _items.Values.Select(ToItemDto).ToArray(),
                });
                return;
            }

            if (method == "GET" && path.Contains("/Items/", StringComparison.Ordinal))
            {
                var id = path.Split('/').Last();
                if (_items.TryGetValue(id, out var item))
                {
                    await WriteJsonAsync(stream, "200 OK", ToItemDto(item));
                    return;
                }

                await WriteStatusAsync(stream, "404 Not Found");
                return;
            }

            if (method == "GET" && (path.StartsWith("/Audio/", StringComparison.Ordinal) || path.StartsWith("/Videos/", StringComparison.Ordinal)))
            {
                if (token == "tok-res")
                {
                    await WriteStatusAsync(stream, "403 Forbidden");
                    return;
                }

                var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3 || !_items.TryGetValue(parts[1], out var item))
                {
                    await WriteStatusAsync(stream, "404 Not Found");
                    return;
                }

                _streamHits.AddOrUpdate(token, 1, (_, count) => count + 1);
                if (_streamDelayMs > 0)
                {
                    await Task.Delay(_streamDelayMs, _stop.Token);
                }
                long start = 0;
                long end = item.Data.Length - 1;
                var partial = false;
                if (headers.TryGetValue("Range", out var rangeText) &&
                    RangeHeaderValue.TryParse(rangeText, out var parsed) &&
                    parsed.Ranges.FirstOrDefault() is { } r)
                {
                    start = r.From ?? 0;
                    end = Math.Min(end, r.To ?? end);
                    partial = true;
                }

                var sliceLen = (int)(end - start + 1);
                var status = partial ? "206 Partial Content" : "200 OK";
                var extra = partial ? $"Content-Range: bytes {start}-{end}/{item.Data.Length}\r\n" : "";
                var head = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {status}\r\nAccept-Ranges: bytes\r\nContent-Length: {sliceLen}\r\n{extra}Connection: close\r\n\r\n");
                await stream.WriteAsync(head, _stop.Token);
                await stream.WriteAsync(item.Data.AsMemory((int)start, sliceLen), _stop.Token);
                return;
            }

            await WriteStatusAsync(stream, "404 Not Found");
        }

        private static object ToItemDto(MockItem item) => new
        {
            item.Id,
            item.Type,
            item.Name,
            IsFolder = false,
            Artists = new[] { item.Artist },
            item.Album,
            RunTimeTicks = item.Duration.Ticks,
            MediaSources = new[]
            {
                new { Id = "ms_" + item.Id, Size = (long)item.Data.Length, item.Path, item.Container },
            },
        };

        private static string ExtractToken(string? auth)
        {
            if (string.IsNullOrEmpty(auth)) return "";
            var marker = "Token=\"";
            var idx = auth.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return "";
            var start = idx + marker.Length;
            var end = auth.IndexOf('"', start);
            return end > start ? auth[start..end] : "";
        }

        private async Task WriteJsonAsync(NetworkStream stream, string status, object payload)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            var head = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(head, _stop.Token);
            await stream.WriteAsync(bytes, _stop.Token);
        }

        private async Task WriteStatusAsync(NetworkStream stream, string status)
        {
            var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(head, _stop.Token);
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }
}
