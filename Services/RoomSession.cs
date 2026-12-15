using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using playroom.Models;

namespace playroom.Services;

/// <summary>
/// Coordinates one room on the caller's UI synchronization context. Network waits yield
/// to the dispatcher, so membership, host decisions and their broadcasts stay ordered.
/// </summary>
internal sealed class RoomSession : IDisposable
{
    private static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(5);
    public const int Protocol = 4;
    private readonly Dictionary<Guid, MediaPeer> _members = new();
    private readonly HashSet<IRoomTransport> _connections = new();
    private readonly HostedRoom? _host;
    private readonly IRoomListener? _listener;
    private readonly MediaPeer? _server;
    private readonly RoomUpdate _initial;
    private bool _disposed;

    public event Action<RoomUpdate>? Updated;
    public event Action<string>? Disconnected;
    public event Action<Guid, BufferState>? MemberBuffered;
    public RoomMedia Media { get; }
    public Welcome Welcome => _initial.Welcome!;
    public int Port { get; }
    public RoomConnectionKind Kind { get; }

    private RoomSession(HostedRoom host, IRoomListener listener)
    {
        _host = host;
        _listener = listener;
        _initial = host.Snapshot(host.OwnerId);
        Media = new RoomMedia(host.OwnerId, hosting: true);
        Port = listener.Port;
        Kind = RoomConnectionKind.Hosting;
    }

    private RoomSession(IRoomTransport server, RoomUpdate initial, int port, RoomConnectionKind kind)
    {
        _initial = initial;
        Media = new RoomMedia(Welcome.MemberId, hosting: false);
        _server = new MediaPeer(server, Media);
        Media.Progress += (id, percent, report) =>
        {
            if (report && !_disposed)
            {
                _ = SendAsync(_server, new(Buffer: new BufferState(id, percent == 100)));
            }
        };
        Port = port;
        Kind = kind;
    }

    public static RoomSession Create(string name, string room, string password, int port = LocalhostTransport.DefaultPort)
    {
        var host = new HostedRoom(name, room, password);
        var listener = new LocalhostListener(port);
        try
        {
            return new RoomSession(host, listener);
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    public static async Task<RoomSession> JoinAsync(string name, string password, string? code,
        int port, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(JoinTimeout);
        var server = await LocalhostTransport.ConnectAsync(port, timeout.Token);
        try
        {
            await server.SendAsync(new JoinRequest(name, password, code, Protocol));
            var initial = await server.ReceiveAsync<RoomUpdate>(timeout.Token);
            if (initial.Error is not null)
            {
                throw new InvalidDataException(initial.Error);
            }

            ValidateUpdate(initial);
            if (initial.Welcome is not { Protocol: Protocol } welcome || initial.Queue is null || initial.Playback is null ||
                initial.Queue.Any(t => t.UploaderId == welcome.MemberId) ||
                initial.Members?.Any(member => member.Id == welcome.MemberId) != true)
            {
                throw new InvalidDataException("Incomplete room information.");
            }

            var kind = code is null ? RoomConnectionKind.JoinedOnLocalhost : RoomConnectionKind.JoinedWithCode;
            return new RoomSession(server, initial, port, kind);
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    public void Start()
    {
        Media.Apply(_initial, _ => _server);
        Updated?.Invoke(_initial);
        _ = _host is not null ? AcceptMembersAsync() : ReceiveUpdatesAsync();
    }

    public void AddTracks(List<LocalTrack> tracks)
    {
        Media.Register(tracks);
        Request(new(RoomAction.Add, Tracks: tracks.Select(t => t.Offer).ToArray()));
    }

    public void Request(RoomCommand command)
    {
        if (_disposed)
        {
            return;
        }

        if (_server is not null)
        {
            _ = SendAsync(_server, new(Command: command));
        }
        else
        {
            Process(_host!.OwnerId, command);
        }
    }

    private void Process(Guid sender, RoomCommand command)
    {
        var update = _host!.Apply(sender, command);
        if (update.Error is null)
        {
            // let the uploader register its accepted file IDs before anyone requests chunks
            Publish(update, command.Action == RoomAction.Add ? sender : null);
            return;
        }

        if (command.Action == RoomAction.Add && command.Tracks is { } files)
        {
            update = update with
            {
                RejectedFiles = files.OfType<MediaOffer>().Take(HostedRoom.MaxTracks).Select(f => f.FileId).ToArray()
            };
        }

        if (_members.TryGetValue(sender, out var peer))
        {
            _ = SendAsync(peer, new(Update: update));
        }
        else
        {
            Media.Apply(update, _ => null);
            Updated?.Invoke(update);
        }
    }

    private void Publish(RoomUpdate update, Guid? uploader = null)
    {
        if (uploader is { } id && _members.TryGetValue(id, out var source))
        {
            _ = SendAsync(source, new(Update: update));
        }

        Media.Apply(update, id => _members.GetValueOrDefault(id));
        foreach (var (memberId, peer) in _members)
        {
            if (memberId != uploader)
            {
                _ = SendAsync(peer, new(Update: update));
            }
        }

        Updated?.Invoke(update);
    }

    private async Task AcceptMembersAsync()
    {
        try
        {
            while (!_disposed)
            {
                var peer = await _listener!.AcceptAsync();
                if (_disposed || _connections.Count >= 16)
                {
                    peer.Dispose();
                    continue;
                }

                _connections.Add(peer);
                _ = HandleMemberAsync(peer);
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            Disconnect("The local room stopped accepting connections.");
        }
    }

    private async Task HandleMemberAsync(IRoomTransport peer)
    {
        var id = Guid.NewGuid();
        using var member = new MediaPeer(peer, Media);
        try
        {
            using var timeout = new CancellationTokenSource(JoinTimeout);
            var request = await peer.ReceiveAsync<JoinRequest>(timeout.Token);
            if (_disposed)
            {
                return;
            }

            var admission = _host!.Join(id, request);
            if (admission.Error is not null)
            {
                await peer.SendAsync(admission);
                return;
            }

            Publish(admission);
            _members.Add(id, member);
            await peer.SendAsync(_host.Snapshot(id));
            while (!_disposed)
            {
                var packet = await member.ReceiveControlAsync();
                if (!_disposed && packet.Command is { } command)
                {
                    Process(id, command);
                }
                else if (!_disposed && packet.Buffer is { } state)
                {
                    MemberBuffered?.Invoke(id, state);
                }
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            // invalid messages and interrupted connections end just this membership
        }
        finally
        {
            _connections.Remove(peer);
            peer.Dispose();
            if (_members.Remove(id) && !_disposed)
            {
                Publish(_host!.Leave(id, Media.Retain));
            }
        }
    }

    private async Task ReceiveUpdatesAsync()
    {
        try
        {
            while (!_disposed)
            {
                var packet = await _server!.ReceiveControlAsync();
                var update = packet.Update ?? throw new InvalidDataException("Expected room update.");
                if (!_disposed)
                {
                    ValidateUpdate(update);
                    Media.Apply(update, _ => _server);
                    Updated?.Invoke(update);
                }
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            Disconnect("The host closed the room or the connection was lost.");
        }
    }

    private static void ValidateUpdate(RoomUpdate update)
    {
        if (update.Members?.Any(m => m is null || !Enum.IsDefined(m.Role)) == true ||
            update.Queue is { Length: > HostedRoom.MaxTracks } ||
            update.Queue?.Any(t => t is null || !AudioMetadataReader.IsValidOffer(t.File)) == true ||
            update.Queue is { } queue && (queue.Select(t => t.File.FileId).Distinct().Count() != queue.Length ||
                queue.Select(t => t.Id).Distinct().Count() != queue.Length) ||
            update.Playback is { } playback && (playback.PositionMs < 0 ||
                playback.PositionMs > (long)TimeSpan.MaxValue.TotalMilliseconds / 2 || playback.AtMs < 0))
        {
            throw new InvalidDataException("Invalid room data.");
        }
    }

    private static async Task SendAsync(MediaPeer peer, RoomPacket message)
    {
        try
        {
            await peer.SendAsync(message);
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            // closing the reader lets the receive loop handle the disconnect once
            peer.Dispose();
        }
    }

    public static bool IsConnectionError(Exception ex) =>
        ex is IOException or SocketException or InvalidDataException or OperationCanceledException
            or ObjectDisposedException or JsonException;

    private void Disconnect(string reason)
    {
        if (!_disposed)
        {
            Dispose();
            Disconnected?.Invoke(reason);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Media.Dispose();
        _listener?.Dispose();
        _server?.Dispose();
        foreach (var peer in _connections)
        {
            peer.Dispose();
        }
    }
}
