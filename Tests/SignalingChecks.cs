using CommunityToolkit.Mvvm.Input;
using playroom.Services;
using playroom.ViewModels;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Exercises the desktop client and room controls against the local Worker runtime.</summary>
internal static class SignalingChecks
{
    public static async Task RunAsync(MainWindowViewModel host, DirectoryInfo directory, string service)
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

        Check(!host.HasSignalingService && !host.IsSignaling, "signaling disabled by default");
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
        await StartAsync(guest);
        await Until(() => guest.SignalingStatus.Contains("Connected") && host.SignalingStatus.Contains("1 waiting"),
            "host sees the guest in setup");
        Check(!guest.IsUserInRoom && room.Members.Count == 1 && !guest.CanAddMedia &&
              guest.Queue.Count == 0, "signaling never grants room access");
        guest.StopSignalingCommand.Execute(null);
        await Until(() => host.SignalingStatus.Contains("0 waiting"), "pending guest removed on cancellation");
        guest.InternetJoinDraft = code;
        await StartAsync(guest);
        await Until(() => guest.SignalingStatus.Contains("Connected"), "guest reconnected to setup");
        host.StopSignalingCommand.Execute(null);
        await Until(() => !guest.IsSignaling && !host.HasInternetCode, "host stop releases the internet code");
        Check(host.CurrentRoom == room && room.Members.Count == 1, "local room survived signaling shutdown");
        guest.InternetJoinDraft = code;
        await StartAsync(guest);
        Check(!guest.IsSignaling && guest.StatusError.Contains("expired"), "expired code rejected by the app");
        await StartAsync(host);
        Check(host.HasInternetCode, "host can create another code");
        guest.InternetJoinDraft = host.InternetCode;
        await StartAsync(guest);
        await Until(() => guest.SignalingStatus.Contains("Connected"), "new code accepts setup connections");
        host.LeaveRoomCommand.Execute(null);
        Check(!host.IsSignaling && host.InternetCode == "", "leaving clears the host code");
        await Until(() => !guest.IsSignaling, "leaving a room releases pending joiners");
        Check(!File.ReadAllText(path).Contains(code) && new JsonSettingsService(path).Load().SignalingUrl == service,
            "settings retain only the service address");
        guest.SignalingUrlDraft = "";
        guest.SaveSignalingUrlCommand.Execute(null);
        Check(!guest.HasSignalingService, "service can be disabled");
        Console.WriteLine("PASS: desktop signaling with the local Cloudflare Worker");
    }

    private static Task StartAsync(MainWindowViewModel vm) =>
        ((IAsyncRelayCommand)vm.StartSignalingCommand).ExecuteAsync(null);
}
