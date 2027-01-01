using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Exercises the desktop client and room controls against the local Worker runtime.</summary>
internal static class SignalingChecks
{
    public static async Task RunAsync(MainWindowViewModel host, DirectoryInfo directory, string service, string audio)
    {
        Check(SignalingClient.ServiceUri(service).IsLoopback, "isolated local signaling service");
        foreach (var invalid in new[] { "https://example.test/rooms", "http://example.test",
                     "https://example.test/?x=1", "ftp://localhost", "https://user@example.test" })
        {
            try
            {
                SignalingClient.ServiceUri(invalid);
                throw new InvalidOperationException("Accepted invalid service address.");
            }
            catch (InvalidDataException)
            {
            }
        }

        Check(host.HasSignalingService && host.SignalingUrlDraft == AppSettings.DefaultSignalingUrl && !host.IsSignaling,
            "default signaling server is preconfigured without connecting");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        await using var first = await SignalingClient.OpenAsync(service, null, token);
        await using var second = await SignalingClient.OpenAsync(service, first.Code.ToLowerInvariant(), token);
        Check(first.IsHost && !second.IsHost && first.Code == second.Code &&
              first.ExpiresAt > second.ExpiresAt, "desktop host and listener obtained distinct, temporary roles");
        Check(await first.ReceiveAsync(token) == new SignalFrame("peerJoined", second.PeerId) &&
              await second.ReceiveAsync(token) == new SignalFrame("hostReady"), "setup participants introduced");
        const string sdp = "v=0\r\ns=playroom\r\n";
        await first.SendAsync(new("offer", second.PeerId, Sdp: sdp), token);
        Check(await second.ReceiveAsync(token) == new SignalFrame("offer", Sdp: sdp), "targeted offer");
        await second.SendAsync(new("answer", Sdp: sdp), token);
        Check(await first.ReceiveAsync(token) == new SignalFrame("answer", second.PeerId, Sdp: sdp), "identified answer");
        var ice = new SignalFrame("ice", Candidate: "candidate:1 1 UDP 1 127.0.0.1 5000 typ host",
            SdpMid: "0", SdpMLineIndex: 0);
        await second.SendAsync(ice, token);
        Check(await first.ReceiveAsync(token) == (ice with { PeerId = second.PeerId }), "identified ICE candidate");
        await first.DisposeAsync();
        Check(await second.ReceiveAsync(token) is null, "client receives room close");

        var path = Path.Combine(directory.FullName, "signaling.json");
        using var guest = new MainWindowViewModel(() => { }, null, new JsonSettingsService(path));
        foreach (var vm in new[] { host, guest })
        {
            vm.SignalingUrlDraft = service;
            vm.SaveSignalingUrlCommand.Execute(null);
            Check(vm.HasSignalingService, "service address saved");
        }

        host.NewRoomPasswordDraft = "local-room-only";
        host.CreateRoomCommand.Execute(null);
        Check(host.CanOfferInternetCode && host.CurrentRoom?.HasPassword == true, "existing host can request a code");
        var room = host.CurrentRoom!;
        await StartAsync(host);
        Check(host.HasInternetCode && host.InternetCode.Length == 8,
            "internet code issued independently of the local room");
        var code = host.InternetCode;
        guest.InternetJoinDraft = code.Replace("-", "").ToLowerInvariant();
        var opening = StartAsync(guest);
        guest.StopSignalingCommand.Execute(null);
        await opening;
        Check(!guest.IsConnecting && !guest.IsUserInRoom && !guest.IsSignaling, "cancelled internet join");
        guest.JoinPasswordDraft = "wrong";
        await StartAsync(guest);
        Check(!guest.IsUserInRoom && room.Members.Count == 1 && guest.StatusError.Contains("password"),
            "WebRTC rejects a wrong password");
        guest.JoinPasswordDraft = "local-room-only";
        await StartAsync(guest);
        Check(guest.CurrentRoom is { ConnectionKind: RoomConnectionKind.JoinedOverWebRtc,
                  Members.Count: 2, HasLanAddress: false, HasJoinCode: false } && !guest.CanAddMedia &&
              !guest.IsSignaling && room.Members.Count == 2, "WebRTC listener admitted");
        await CheckConcurrentJoinsAsync(host, guest, service, audio);
        host.StopSignalingCommand.Execute(null);
        guest.ChatDraft = "Still here";
        guest.SendChatMessageCommand.Execute(null);
        await Until(() => host.ChatMessages.Any(m => m.Body == "Still here"),
            "connected guest survives code retirement");
        guest.LeaveRoomCommand.Execute(null);
        await Until(() => room.Members.Count == 1, "WebRTC member left");
        guest.InternetJoinDraft = code;
        await StartAsync(guest);
        Check(!guest.IsSignaling && guest.StatusError.Contains("expired"), "expired code rejected by the app");
        await StartAsync(host);
        Check(host.HasInternetCode, "host can create another code");
        guest.JoinCodeDraft = host.InternetCode;
        guest.JoinPasswordDraft = "local-room-only";
        await ((IAsyncRelayCommand)guest.JoinWithCodeCommand).ExecuteAsync(null);
        Check(guest.IsUserInRoom && guest.CurrentRoom?.ConnectionKind == RoomConnectionKind.JoinedOverWebRtc,
            "unified code input falls back from local host to online WebRTC room");
        host.LeaveRoomCommand.Execute(null);
        Check(!host.IsSignaling && host.InternetCode == "", "leaving clears the host code");
        await Until(() => !guest.IsUserInRoom && guest.StatusError.Contains("host"), "host closes WebRTC room");
        await CheckOneStepRoomAsync(host);
        Check(!File.ReadAllText(path).Contains(code) && new JsonSettingsService(path).Load().SignalingUrl == service,
            "settings retain only the service address");
        guest.SignalingUrlDraft = "";
        guest.SaveSignalingUrlCommand.Execute(null);
        Check(!guest.HasSignalingService, "service can be disabled");
        Console.WriteLine("PASS: WebRTC admission with the local Cloudflare Worker");
    }

    // creating a room hands out the online code straight away and never advertises the local one beside it
    private static async Task CheckOneStepRoomAsync(MainWindowViewModel host)
    {
        await ((IAsyncRelayCommand)host.CreateOnlineRoomCommand).ExecuteAsync(null);
        var room = host.CurrentRoom!;
        Check(room.IsHost && host.HasInternetCode && !host.IsConnectionDetailsOpen,
            "one command creates a room with an invite code");
        Check(host.RoomSummary == "Hosting online" && host.StatusText.Contains(host.InternetCode) &&
              !host.StatusText.Contains(room.JoinCode), "status shows the invite code instead of the local code");
        host.StopSignalingCommand.Execute(null);
        Check(host.CurrentRoom == room && host.RoomSummary == room.ConnectionSummary && !host.HasInternetCode,
            "stopping the invite keeps the room");
        host.LeaveRoomCommand.Execute(null);
    }

    private static async Task CheckConcurrentJoinsAsync(MainWindowViewModel host, MainWindowViewModel guest,
        string service, string audio)
    {
        await host.AddLocalFilesAsync(Enumerable.Repeat(audio, 80).ToArray());
        await Until(() => guest.Queue.Count == 80, "multi-fragment queue update");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var local = await RoomSession.JoinAsync("Local listener", "local-room-only", host.CurrentRoom!.JoinCode,
            RoomAddress.DefaultPort, limit.Token);
        var heard = false;
        local.Updated += update => heard |= update.Message?.Body == "mixed transports";
        local.Start();

        var joins = await Task.WhenAll(Enumerable.Range(1, 2).Select(i =>
            RoomSession.JoinInternetAsync($"Remote {i}", "local-room-only", service, host.InternetCode, limit.Token)));
        try
        {
            foreach (var listener in joins)
            {
                var ids = Array.Empty<Guid>();
                listener.Updated += update =>
                {
                    if (update.Queue != null) ids = update.Queue.Select(track => track.Id).ToArray();
                };
                listener.Start();
                Check(ids.SequenceEqual(host.Queue.Select(track => track.Id)), "fragmented welcome matches host queue");
            }

            await Until(() => guest.CurrentRoom?.Members.Count == 5 && host.CurrentRoom?.Members.Count == 5,
                "simultaneous WebRTC joins alongside a local member");
            joins[0].Request(new(RoomAction.Chat, Text: "mixed transports"));
            await Until(() => heard && guest.ChatMessages.Any(m => m.Body == "mixed transports"),
                "one chat reaches both TCP and WebRTC listeners");
        }
        finally
        {
            foreach (var listener in joins) listener.Dispose();
        }
    }

    private static Task StartAsync(MainWindowViewModel vm) =>
        ((IAsyncRelayCommand)vm.StartSignalingCommand).ExecuteAsync(null);
}
