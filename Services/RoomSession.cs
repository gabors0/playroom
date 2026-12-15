using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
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
    public const int Protocol = 5;
    private readonly Dictionary<Guid, MediaPeer> _members = new();
    private readonly HashSet<IRoomTransport> _joining = new();
    private readonly HostedRoom? _host;
    private readonly IRoomListener? _listener;
    private readonly MediaPeer? _server;
    private readonly RoomUpdate _initial;
    private readonly string? _fingerprint;
    private bool _disposed;

    public event Action<RoomUpdate>? Updated;
    public event Action<string, bool>? Disconnected;
    public event Action<Guid, BufferState>? MemberBuffered;
    public RoomMedia Media { get; }
    public Welcome Welcome => _initial.Welcome!;
    public IPEndPoint Endpoint { get; }
    public int Port => Endpoint.Port;
    public RoomConnectionKind Kind { get; }

    private RoomSession(HostedRoom host, IRoomListener listener, IPAddress address)
    {
        _host = host;
        _listener = listener;
        _initial = host.Snapshot(host.OwnerId);
        Media = new RoomMedia(host.OwnerId, hosting: true);
        Endpoint = new IPEndPoint(address, listener.Port);
        Kind = RoomAddress.IsLan(address) ? RoomConnectionKind.HostingOnLan : RoomConnectionKind.Hosting;
    }

    private RoomSession(IRoomTransport server, RoomUpdate initial, IPEndPoint endpoint, RoomConnectionKind kind,
        string? fingerprint)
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
        Endpoint = endpoint;
        _fingerprint = fingerprint;
        Kind = kind;
    }

    public bool IsHost => _host is not null;

    public static RoomSession Create(string name, string room, string password, int port = RoomAddress.DefaultPort,
        IPAddress? address = null)
    {
        address ??= IPAddress.Loopback;
        var listener = new TcpRoomListener(address, port);
        try
        {
            var host = new HostedRoom(name, room, password, listener.VerificationCode);
            return new RoomSession(host, listener, address);
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    public static Task<RoomSession> JoinAsync(string name, string password, string? code,
        int port, CancellationToken cancellation) =>
        JoinAsync(name, password, code, new IPEndPoint(IPAddress.Loopback, port), cancellation);

    public static async Task<RoomSession> JoinAsync(string name, string password, string? code,
        IPEndPoint endpoint, CancellationToken cancellation, string? fingerprint = null, Guid? reconnectToken = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(JoinTimeout);
        var server = await TcpRoomTransport.ConnectAsync(endpoint, fingerprint, timeout.Token);
        try
        {
            await server.SendAsync(new JoinRequest(name, password, code, Protocol, reconnectToken))
                .WaitAsync(timeout.Token);
            var initial = await server.ReceiveAsync<RoomUpdate>(timeout.Token);
            if (initial.Error is not null)
            {
                throw new InvalidDataException(initial.Error);
            }

            ValidateUpdate(initial);
            if (initial.Welcome is not { Protocol: Protocol, ReconnectToken: not null } welcome ||
                initial.Queue is null || initial.Playback is null ||
                initial.Queue.Any(t => t.UploaderId == welcome.MemberId) ||
                code is not null && welcome.Code != code ||
                initial.Members?.Any(member => member.Id == welcome.MemberId) != true)
            {
                throw new InvalidDataException("Incomplete room information.");
            }

            var kind = RoomAddress.IsLan(endpoint.Address) ? RoomConnectionKind.JoinedOnLan :
                code is null ? RoomConnectionKind.JoinedOnLocalhost : RoomConnectionKind.JoinedWithCode;
            if (kind == RoomConnectionKind.JoinedOnLan)
            {
                if (welcome.Code != RoomVerificationRequired.DisplayCode(fingerprint!))
                {
                    throw new InvalidDataException("Room code does not match the host.");
                }

                initial = initial with { Playback = initial.Playback.AtReceiveTime() };
            }

            return new RoomSession(server, initial, endpoint, kind, fingerprint);
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    public async Task<RoomSession?> ReconnectAsync(string name, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        for (var delay = 500; !limit.IsCancellationRequested; delay = Math.Min(4000, delay * 2))
        {
            try
            {
                await Task.Delay(delay, limit.Token);
                return await JoinAsync(name, "", Welcome.Code, Endpoint, limit.Token, _fingerprint,
                    Welcome.ReconnectToken);
            }
            catch (RoomVerificationRequired)
            {
                // the address belongs to a different room
                break;
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                // the old connection may still be timing out at the host
            }
        }

        return null;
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
        var update = _host!.Apply(sender, command, Media.Retain);
        if (update.Error is null)
        {
            if (command.Action == RoomAction.Kick && _members.Remove(command.Target, out var removed))
            {
                _ = CloseAsync(removed, "The owner removed you from the room.");
            }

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

    // different computers do not share an uptime clock
    private RoomUpdate ForPeer(RoomUpdate update) =>
        Kind == RoomConnectionKind.HostingOnLan && update.Playback is { } playback
            ? update with { Playback = playback.AtSendTime() } : update;

    private void Publish(RoomUpdate update, Guid? uploader = null)
    {
        var packet = new RoomPacket(Update: ForPeer(update));
        if (uploader is { } id && _members.TryGetValue(id, out var source))
        {
            _ = SendAsync(source, packet);
        }

        Media.Apply(update, id => _members.GetValueOrDefault(id));
        foreach (var (memberId, peer) in _members)
        {
            if (memberId != uploader)
            {
                _ = SendAsync(peer, packet);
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
                if (_disposed || _joining.Count + _members.Count >= 16)
                {
                    peer.Dispose();
                    continue;
                }

                _joining.Add(peer);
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
        var interrupted = true;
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
            _joining.Remove(peer);
            _members.Add(id, member);
            await peer.SendAsync(ForPeer(_host.Snapshot(id)));
            while (!_disposed)
            {
                var packet = await member.ReceiveControlAsync();
                if (_disposed || !_members.ContainsKey(id) || packet.Closed is not null)
                {
                    interrupted = false;
                    break;
                }

                if (packet.Command is { } command)
                {
                    Process(id, command);
                }
                else if (packet.Buffer is { } state)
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
            _joining.Remove(peer);
            if (_members.Remove(id) && !_disposed)
            {
                Publish(_host!.Leave(id, Media.Retain, interrupted));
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
                if (packet.Closed is { } reason)
                {
                    Disconnect(reason);
                    return;
                }

                var update = packet.Update ?? throw new InvalidDataException("Expected room update.");
                if (!_disposed)
                {
                    ValidateUpdate(update);
                    if (Kind == RoomConnectionKind.JoinedOnLan && update.Playback is { } playback)
                    {
                        update = update with { Playback = playback.AtReceiveTime() };
                    }

                    Media.Apply(update, _ => _server);
                    Updated?.Invoke(update);
                }
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            Disconnect("Lost connection to the host.", retry: true);
        }
    }

    private static void ValidateUpdate(RoomUpdate update)
    {
        if (update.Members is { } members && (members.Length is < 1 or > 17 ||
                members.Any(m => m is null || !Enum.IsDefined(m.Role)) ||
                members.Select(m => m.Id).Distinct().Count() != members.Length) ||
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
            or ObjectDisposedException or JsonException or AuthenticationException;

    private static async Task CloseAsync(MediaPeer peer, string reason)
    {
        try
        {
            await SendAsync(peer, new(Closed: reason)).WaitAsync(TimeSpan.FromSeconds(1));
        }
        catch (TimeoutException)
        {
            // a stalled connection cannot hold up leaving the room
        }
        finally
        {
            peer.Dispose();
        }
    }

    private void Disconnect(string reason, bool retry = false)
    {
        if (!_disposed)
        {
            Close(notify: false);
            Disconnected?.Invoke(reason, retry);
        }
    }

    public void Dispose() => Close(notify: true);

    private void Close(bool notify)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Media.Dispose();
        _listener?.Dispose();
        if (_server is not null)
        {
            if (notify)
            {
                _ = CloseAsync(_server, "Left");
            }
            else
            {
                _server.Dispose();
            }
        }

        foreach (var peer in _joining.ToArray())
        {
            peer.Dispose();
        }

        foreach (var peer in _members.Values.ToArray())
        {
            _ = CloseAsync(peer, "The host closed the room.");
        }
    }
}
