using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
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
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);
    public const int Protocol = 11;
    private readonly Dictionary<Guid, MediaPeer> _members = new();
    private readonly HashSet<IRoomTransport> _joining = new();
    private readonly HostedRoom? _host;
    private readonly IRoomListener? _listener;
    private readonly MediaPeer? _server;
    private readonly RoomUpdate _initial;
    private readonly string? _fingerprint;
    private readonly InternetInvite? _invite;
    private readonly CancellationTokenSource _stopProbes = new();
    private long? _probeSent;
    private TaskCompletionSource? _probeReply;
    private bool _disposed;

    public event Action<RoomUpdate>? Updated;
    public event Action<string, bool>? Disconnected;
    public event Action<Guid, BufferState>? MemberBuffered;
    public RoomMedia Media { get; }
    public RoomClock Clock { get; }
    public PlaybackSync Sync { get; }
    public Welcome Welcome => _initial.Welcome!;
    public IPEndPoint? Endpoint { get; }
    public int Port => Endpoint?.Port ?? 0;
    public RoomConnectionKind Kind { get; }

    private RoomSession(HostedRoom host, IRoomListener listener, IPAddress address)
    {
        _host = host;
        _listener = listener;
        _initial = host.Snapshot(host.OwnerId);
        Media = new RoomMedia(host.OwnerId, hosting: true);
        Clock = new RoomClock();
        Sync = new PlaybackSync(Clock, Media.PrepareAsync);
        Endpoint = new IPEndPoint(address, listener.Port);
        Kind = RoomAddress.IsLan(address) ? RoomConnectionKind.HostingOnLan : RoomConnectionKind.Hosting;
    }

    private RoomSession(IRoomTransport server, RoomUpdate initial, IPEndPoint? endpoint, RoomConnectionKind kind,
        string? fingerprint, RoomClock clock, InternetInvite? invite)
    {
        _initial = initial;
        Media = new RoomMedia(Welcome.MemberId, hosting: false);
        Clock = clock;
        Sync = new PlaybackSync(clock, Media.PrepareAsync);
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
        _invite = invite;
        Kind = kind;
    }

    public bool IsHost => _host is not null;

    // only the host admits people, so clients ignore this
    public void SetNewMemberRole(RoomRole role)
    {
        if (_host is not null) _host.NewMemberRole = role;
    }

    public static RoomSession Create(string name, string room, string password, int port = RoomAddress.DefaultPort,
        IPAddress? address = null, NameColor color = NameColor.Auto)
    {
        address ??= IPAddress.Loopback;
        var listener = new TcpRoomListener(address, port);
        try
        {
            var host = new HostedRoom(name, room, password, ownerColor: color);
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
        IPEndPoint endpoint, CancellationToken cancellation, string? fingerprint = null, Guid? reconnectToken = null,
        NameColor color = NameColor.Auto)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(JoinTimeout);
        var server = await TcpRoomTransport.ConnectAsync(endpoint, fingerprint, timeout.Token);
        var kind = RoomAddress.IsLan(endpoint.Address) ? RoomConnectionKind.JoinedOnLan :
            code is null ? RoomConnectionKind.JoinedOnLocalhost : RoomConnectionKind.JoinedWithCode;
        return await AdmitAsync(server, new JoinRequest(name, password, code, Protocol, reconnectToken, color),
            kind, timeout.Token, endpoint, server.RemoteFingerprint);
    }

    /// <summary>In-memory return route for a dropped internet connection.</summary>
    internal sealed record InternetInvite(string Service, string Code);

    public static async Task<RoomSession> JoinInternetAsync(string name, string password, string service,
        string code, CancellationToken cancellation, Guid? reconnectToken = null, NameColor color = NameColor.Auto)
    {
        await using var signal = await SignalingClient.OpenAsync(service, code, cancellation);
        var server = await WebRtcSetup.JoinAsync(signal, cancellation);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(JoinTimeout);
        return await AdmitAsync(server, new JoinRequest(name, password, null, Protocol, reconnectToken, color),
            RoomConnectionKind.JoinedOverWebRtc, timeout.Token, invite: new InternetInvite(service, signal.Code));
    }

    internal static async Task<RoomSession> AdmitAsync(IRoomTransport server, JoinRequest request,
        RoomConnectionKind kind, CancellationToken cancellation, IPEndPoint? endpoint = null,
        string? fingerprint = null, InternetInvite? invite = null)
    {
        try
        {
            var sent = Environment.TickCount64;
            await server.SendAsync(request).WaitAsync(cancellation);
            var initial = await server.ReceiveAsync<RoomUpdate>(cancellation);
            var received = Environment.TickCount64;
            if (initial.Error is not null)
            {
                throw new InvalidDataException(initial.Error);
            }

            var clock = new RoomClock();
            if (initial.Welcome is not { Protocol: Protocol, ReconnectToken: not null, Stamp: { } stamp } welcome ||
                !clock.Observe(sent, stamp, received) ||
                initial.Playback is null || initial.Queue is null || initial.Buffering is null)
            {
                throw new InvalidDataException("Incomplete room information.");
            }

            ValidateUpdate(initial, clock.NowMs);
            if (initial.Queue.Any(t => t.UploaderId == welcome.MemberId) ||
                request.Code is not null && welcome.Code != request.Code ||
                initial.Members?.Any(member => member.Id == welcome.MemberId) != true)
            {
                throw new InvalidDataException("Incomplete room information.");
            }

            return new RoomSession(server, initial, endpoint, kind, fingerprint, clock, invite);
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    public async Task<RoomSession?> ReconnectAsync(string name, CancellationToken cancellation,
        NameColor color = NameColor.Auto)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        for (var delay = 500; !limit.IsCancellationRequested; delay = Math.Min(4000, delay * 2))
        {
            try
            {
                await Task.Delay(delay, limit.Token);
                if (_invite is { } invite)
                {
                    return await JoinInternetAsync(name, "", invite.Service, invite.Code, limit.Token,
                        Welcome.ReconnectToken, color: color);
                }

                return await JoinAsync(name, "", Welcome.Code, Endpoint!, limit.Token, _fingerprint,
                    Welcome.ReconnectToken, color: color);
            }
            catch (HostIdentityChangedException)
            {
                // the address belongs to a different room
                break;
            }
            catch (Exception ex) when (SignalingClient.IsConnectionError(ex))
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
        if (_server is not null)
        {
            _ = ProbeClockAsync(_stopProbes.Token);
        }

        _ = _host is not null ? AcceptMembersAsync() : ReceiveUpdatesAsync();
    }

    private async Task ProbeClockAsync(CancellationToken cancellation)
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var sent = Environment.TickCount64;
                var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _probeSent = sent;
                _probeReply = reply;
                await SendAsync(_server!, new(ProbeMs: sent));
                try
                {
                    // wait for the reply before sending another probe so links with RTT > 350 ms do not starve
                    await reply.Task.WaitAsync(ProbeTimeout, cancellation);
                }
                catch (TimeoutException)
                {
                    if (_probeSent == sent)
                    {
                        _probeSent = null;
                        _probeReply = null;
                    }
                }

                await Task.Delay(Clock.SampleCount < 4 ? 350 : 2500, cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
    }

    public void AddTracks(List<LocalTrack> tracks, Guid replaceVideo = default)
    {
        Media.Register(tracks);
        Request(new(replaceVideo == Guid.Empty ? RoomAction.Add : RoomAction.ReplaceVideo,
            replaceVideo, Tracks: tracks.Select(t => t.Offer).ToArray()));
    }

    public void AddJellyfinTracks(IReadOnlyList<MediaOffer> offers)
    {
        Media.RegisterJellyfin(offers);
        Request(new(RoomAction.Add, Tracks: offers.ToArray()));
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
            if (IsEmptyUpdate(update))
            {
                return;
            }

            if (command.Action == RoomAction.Kick && _members.Remove(command.Target, out var removed))
            {
                _ = removed.CloseAsync("The owner removed you from the room.");
            }

            // let the uploader register its accepted file IDs before anyone requests chunks
            Publish(update, command.Action is RoomAction.Add or RoomAction.ReplaceVideo ? sender : null);
            return;
        }

        if (command.Action is RoomAction.Add or RoomAction.ReplaceVideo && command.Tracks is { } files)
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
        var packet = new RoomPacket(Update: update);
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
                AcceptPeer(await _listener!.AcceptAsync());
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            Disconnect("The local room stopped accepting connections.");
        }
    }

    public void AcceptPeer(IRoomTransport peer)
    {
        if (_disposed || _host is null || _joining.Count + _members.Count >= 16)
        {
            peer.Dispose();
            return;
        }

        _joining.Add(peer);
        _ = HandleMemberAsync(peer);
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
            var received = Clock.NowMs;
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
            var snapshot = _host.Snapshot(id);
            await peer.SendAsync(snapshot with
            {
                Welcome = snapshot.Welcome! with { Stamp = new ClockStamp(received, Clock.NowMs) }
            });
            while (true)
            {
                var packet = await member.ReceiveControlAsync();
                if (packet.Closed is not null)
                {
                    interrupted = false;
                    break;
                }

                if (_disposed || !_members.ContainsKey(id))
                {
                    continue;
                }

                if (packet.ProbeMs is { } probe)
                {
                    var now = Clock.NowMs;
                    _ = SendAsync(member, new(ProbeMs: probe, Stamp: new ClockStamp(now, now)));
                }
                else if (packet.Command is { } command)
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
            while (true)
            {
                var packet = await _server!.ReceiveControlAsync();
                if (packet.Stamp is { } stamp && packet.ProbeMs is { } probe)
                {
                    if (probe == _probeSent)
                    {
                        _probeSent = null;
                        var reply = _probeReply;
                        _probeReply = null;
                        Clock.Observe(probe, stamp, Environment.TickCount64);
                        reply?.TrySetResult();
                    }

                    continue;
                }

                if (packet.Closed is { } reason)
                {
                    Disconnect(reason);
                    return;
                }

                var update = packet.Update ?? throw new InvalidDataException("Expected room update.");
                if (!_disposed)
                {
                    ValidateUpdate(update, Clock.NowMs);
                    Media.Apply(update, _ => _server);
                    Updated?.Invoke(update);
                }
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            Disconnect("Lost connection to the host.", retry: true);
        }
        finally
        {
            _server!.Dispose();
        }
    }

    private static void ValidateUpdate(RoomUpdate update, long hostMs)
    {
        if (update.Members is { } members && (members.Length is < 1 or > 17 ||
                members.Any(m => m is null || !Enum.IsDefined(m.Role)) ||
                members.Select(m => m.Id).Distinct().Count() != members.Length) ||
            update.Queue is { Length: > HostedRoom.MaxTracks } ||
            update.Queue?.Any(t => t is null || !AudioMetadataReader.IsValidOffer(t.File)) == true ||
            update.Queue is { } queue && (queue.Select(t => t.File.FileId).Distinct().Count() != queue.Length ||
                queue.Select(t => t.Id).Distinct().Count() != queue.Length) ||
            update.Playback is { } playback && (playback.PositionMs < 0 ||
                playback.PositionMs > (long)TimeSpan.MaxValue.TotalMilliseconds / 2 ||
                playback.AtMs < 0 || playback.AtMs > hostMs + 10_000) ||
            update.Buffering is { } buffering && (buffering.WaitingMembers is null ||
                buffering.WaitingMembers.Length > 17 ||
                buffering.WaitingMembers.Distinct().Count() != buffering.WaitingMembers.Length) ||
            update.Activity is { } activity && (string.IsNullOrWhiteSpace(activity.Name) || activity.Name.Length > 48 ||
                !Enum.IsDefined(activity.Kind) || activity.PositionMs < 0))
        {
            throw new InvalidDataException("Invalid room data.");
        }
    }

    private static bool IsEmptyUpdate(RoomUpdate update) =>
        update.Welcome is null && update.Members is null && update.Queue is null &&
        update.Playback is null && update.Message is null && update.Error is null &&
        update.RejectedFiles is null && update.Buffering is null && update.Activity is null;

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
            or ObjectDisposedException or JsonException or AuthenticationException or CryptographicException;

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
        _stopProbes.Cancel();
        _stopProbes.Dispose();
        Media.Dispose();
        foreach (var peer in _joining.ToArray())
        {
            peer.Dispose();
        }

        _listener?.Dispose();
        if (_server is not null)
        {
            if (notify)
            {
                _ = _server.CloseAsync("Left");
            }
            else
            {
                _server.Dispose();
            }
        }

        foreach (var peer in _members.Values.ToArray())
        {
            _ = peer.CloseAsync("The host closed the room.");
        }
    }
}
