using System.Net;
using System.Net.Sockets;
using System.Reflection;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Exercises the actual room commands, network connection and recovery on the dispatcher.</summary>
internal static class LanChecks
{
    public static void CheckAddresses()
    {
        Check(RoomAddress.Parse("LOCALHOST").Equals(new IPEndPoint(IPAddress.Loopback, RoomAddress.DefaultPort)) &&
              RoomAddress.Parse(" 192.168.10.2:50123 ").Port == 50123 &&
              RoomAddress.Parse("10.0.0.2").Port == RoomAddress.DefaultPort &&
              RoomAddress.Parse("172.31.0.5:65535").Port == 65535, "private and local endpoints");
        foreach (var address in new[] { "", "0.0.0.0", "127.1", "localhost:0", "localhost:65536", "10.1.1.1:",
                     "172.32.0.1", "192.168.1.1:12:34", "https://10.0.0.2", "::1", "10.0.01.02" })
        {
            try
            {
                RoomAddress.Parse(address);
                throw new InvalidOperationException($"Unexpectedly accepted {address}.");
            }
            catch (InvalidDataException)
            {
            }
        }

        Check(true, "ambiguous and unsupported addresses rejected");
        var state = new HostedRoom("Owner", "Reconnect", "test");
        var member = Guid.NewGuid();
        state.Join(member, new("Admin", "test", null, RoomSession.Protocol));
        state.Apply(state.OwnerId, new(RoomAction.SetRole, member, Role: RoomRole.Admin), _ => false);
        var token = state.Snapshot(member).Welcome!.ReconnectToken;
        state.Leave(member, _ => false, interrupted: true);
        var request = new JoinRequest("Admin", "", state.Code, RoomSession.Protocol, token);
        var next = Guid.NewGuid();
        Check(state.Join(next, request).Members!.Single(m => m.Id == next).Role == RoomRole.Admin &&
              state.Join(Guid.NewGuid(), request).Error is not null, "automatic return restores a role only once");
        var nextToken = state.Snapshot(next).Welcome!.ReconnectToken;
        state.Apply(state.OwnerId, new(RoomAction.Kick, next), _ => false);
        Check(state.Join(Guid.NewGuid(), request with { ReconnectToken = nextToken }).Error is not null,
            "removal revokes reconnect permission");
    }

    public static async Task ListenAsync(MainWindowViewModel client, LibVlcMediaPlayer engine, string address)
    {
        client.UserName = "Second process";
        client.LanAddressDraft = address;
        client.JoinPasswordDraft = "wrong";
        await ((IAsyncRelayCommand)client.JoinLocalCommand).ExecuteAsync(null);
        Check(client.CurrentRoom is null && client.StatusError.Contains("password"), "incorrect LAN password rejected");
        client.JoinPasswordDraft = (await Console.In.ReadLineAsync())!;
        await ((IAsyncRelayCommand)client.JoinLocalCommand).ExecuteAsync(null);
        await Until(() => client.CurrentRoom?.Members.Count == 3 && engine.IsPlaying &&
            engine.Position.TotalSeconds > 0.4, "third LAN listener playing in a separate process");
        client.ChatDraft = "LAN playback started";
        client.SendChatMessageCommand.Execute(null);
        await Until(() => client.ChatMessages.Any(m => m.Body == "LAN playback started"), "LAN chat echoed");
        client.LeaveRoomCommand.Execute(null);
    }

    public static async Task CheckRoomAsync(MainWindowViewModel host, DirectoryInfo directory, string path,
        bool lan, string? service = null)
    {
        host.UserName = "Owner";
        host.NewRoomNameDraft = "Room checks";
        var password = Guid.NewGuid().ToString("N");
        host.NewRoomPasswordDraft = password;
        var address = IPAddress.Loopback;
        var port = RoomAddress.DefaultPort;
        if (lan)
        {
            host.RefreshNetworksCommand.Execute(null);
            var choice = host.HostAddresses.FirstOrDefault(a => a != RoomAddress.ThisComputer) ??
                throw new InvalidOperationException("The LAN test needs a private IPv4 interface.");
            host.HostAddress = choice;
            address = IPAddress.Parse(choice);
            using var listener = new TcpListener(address, 0);
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            host.HostPort = port.ToString();
        }

        host.CreateRoomCommand.Execute(null);
        var room = host.CurrentRoom ?? throw new InvalidOperationException(host.StatusError);
        Check(room.IsHost && room.LanAddress == $"{address}:{port}" &&
              room.ConnectionKind == (lan ? RoomConnectionKind.HostingOnLan : RoomConnectionKind.Hosting),
            lan ? "LAN room advertised the selected interface and port" : "loopback remains the default");
        await host.AddLocalFilesAsync([path, path]);
        host.Player.PlayPauseCommand.Execute(null);
        await Until(() => host.Player.Position > 0.4, "room playing before client arrival");
        var engine = new LibVlcMediaPlayer();
        using var client = new MainWindowViewModel(() => { }, engine,
            new JsonSettingsService(Path.Combine(directory.FullName, "listener.json")));
        client.UserName = "Guest";
        if (service != null)
        {
            client.SignalingUrlDraft = service;
            client.SaveSignalingUrlCommand.Execute(null);
            await ((IAsyncRelayCommand)host.StartSignalingCommand).ExecuteAsync(null);
            Check(host.HasInternetCode, "room also accepts WebRTC guests");
        }

        async Task JoinAsync()
        {
            client.JoinPasswordDraft = password;
            if (service != null)
            {
                client.InternetJoinDraft = host.InternetCode;
                await ((IAsyncRelayCommand)client.StartSignalingCommand).ExecuteAsync(null);
                Check(client.CurrentRoom?.ConnectionKind == RoomConnectionKind.JoinedOverWebRtc,
                    "joined over WebRTC");
            }
            else
            {
                client.LanAddressDraft = room.LanAddress;
                await ((IAsyncRelayCommand)client.JoinLocalCommand).ExecuteAsync(null);
            }
            Check(client.CurrentRoom?.LocalMember?.Role == RoomRole.Guest && room.Members.Count == 2,
                "fresh join as guest");
        }

        await JoinAsync();
        await Until(() => engine.IsPlaying && client.Queue.Count == 2 && client.Queue[0].CachedPercent == 100,
            "client plays and caches remote audio");
        if (lan)
        {
            using var listener = StartClient("--lan-listener", room.LanAddress);
            await listener.StandardInput.WriteLineAsync(password);
            await listener.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
            Check(listener.ExitCode == 0, "LAN subprocess completed");
            await Until(() => room.Members.Count == 2 && client.ChatMessages.Any(m => m.Body == "LAN playback started"),
                "LAN listener saw third member chat and exit");
        }

        var original = client.Queue[0];
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var sourceBytes = await File.ReadAllBytesAsync(path);
        Check(new Uri(original.Source.Location).IsLoopback &&
              (await http.GetByteArrayAsync(original.Source.Location)).SequenceEqual(sourceBytes),
            "private playback URL serves exact audio bytes");
        var session = client.Player.Session!;
        var owner = host.Player.Session!.Welcome.MemberId;
        session.Request(new(RoomAction.MoveDown, original.Id));
        await Until(() => client.StatusError.Contains("role"), "listener cannot reorder");
        client.ClearStatusError();
        session.Request(new(RoomAction.Kick, owner));
        await Until(() => client.StatusError.Contains("role"), "listener cannot remove owner");
        client.ClearStatusError();
        room.Members[1].SelectedRole = RoomRole.Admin;
        await Until(() => client.CanEditQueue, "owner grants queue editing");
        session.Request(new(RoomAction.SetRole, session.Welcome.MemberId, Role: RoomRole.Owner));
        await Until(() => client.StatusError.Contains("role"), "admin cannot grant ownership");
        client.MoveTrack(original, up: false);
        await Until(() => client.Queue[1] == original && host.Queue[1].Id == original.Id,
            "admin reorder replicated to host and client");
        Check(client.Player.CurrentTrack == original && host.Player.CurrentTrack?.Id == original.Id && engine.IsPlaying,
            "move preserves the playing track and its cache");
        host.MoveTrack(host.Queue[1], up: true);
        await Until(() => client.Queue[0] == original, "owner reorder replicated to admin");
        client.ChatDraft = "before disconnect";
        client.SendChatMessageCommand.Execute(null);
        await Until(() => host.ChatMessages.Any(m => m.Body == "before disconnect"), "chat reached the owner");
        await SyncChecks.CheckPlayerAsync(host, client, engine);

        DropConnection(client);
        await Until(() => client.IsConnecting && room.Members.Count == 1, "interrupted connection detected");
        host.Player.PlayPauseCommand.Execute(null);
        host.Player.Position = 5;
        host.RemoveTrackCommand.Execute(host.Queue[1]);
        await Until(() => !client.IsConnecting && client.CanEditQueue && room.Members.Count == 2,
            "automatic reconnect restores admin and a single membership");
        Check(client.Queue.Count == 1 && client.Player.CurrentTrack == client.Queue[0] &&
              Math.Abs(client.Player.Position - 5) < 0.1 && !client.Player.IsPlaying &&
              client.ChatMessages.Any(m => m.Body == "before disconnect"),
            "reconnect refreshes queue and paused position and preserves local chat");
        // remove immediately while clock probes and range requests are in flight
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var disconnected = new TaskCompletionSource<(string Reason, bool Retry)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            client.Player.Session!.Disconnected += (reason, retry) => disconnected.TrySetResult((reason, retry));
            room.Members[1].RemoveCommand!.Execute(null);
            var result = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(!result.Retry && client.CurrentRoom is null && client.StatusError.Contains("removed") &&
                  !client.IsConnecting, $"owner removal ends the session without retry ({result.Reason})");
            await JoinAsync();
        }

        DropConnection(client);
        await Until(() => client.IsConnecting && room.Members.Count == 1, "second interruption detected");
        client.LeaveRoomCommand.Execute(null);
        await Task.Delay(750);
        Check(!client.IsConnecting && client.CurrentRoom is null && room.Members.Count == 1,
            "leaving cancels automatic reconnect");
        await JoinAsync();
        if (lan)
        {
            DropConnection(client);
            await Until(() => client.IsConnecting && room.Members.Count == 1, "client waiting to retry");
            var oldCode = host.Player.Session!.Welcome.Code;
            host.LeaveRoomCommand.Execute(null);
            host.HostAddress = address.ToString();
            host.HostPort = port.ToString();
            host.NewRoomPasswordDraft = password;
            host.CreateRoomCommand.Execute(null);
            room = host.CurrentRoom ?? throw new InvalidOperationException(host.StatusError);
            Check(host.Player.Session!.Welcome.Code != oldCode && room.LanAddress == $"{address}:{port}",
                "new LAN room has a distinct identity on the same address");
            await Until(() => !client.IsConnecting && client.CurrentRoom is null &&
                client.StatusError.Contains("reconnect") && room.Members.Count == 1,
                "automatic reconnect stops when the host identity changes");
            await JoinAsync();
        }

        host.LeaveRoomCommand.Execute(null);
        await Until(() => client.CurrentRoom is null && client.StatusError.Contains("host") && !client.IsConnecting,
            "room closure ends reconnect attempts");
        Console.WriteLine(service != null ? "PASS: WebRTC room recovery" :
            lan ? "PASS: encrypted LAN room" : "PASS: localhost room recovery");
    }

    private static void DropConnection(MainWindowViewModel client)
    {
        // cut the real transport without going through the normal leave command
        var field = typeof(RoomSession).GetField("_server", BindingFlags.NonPublic | BindingFlags.Instance)!;
        ((MediaPeer)field.GetValue(client.Player.Session)!).Dispose();
    }
}
