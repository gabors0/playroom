using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace playroom.Services;

/// <summary>One short-lived offer, answer and trickle ICE exchange for a pair of peers.</summary>
internal sealed class WebRtcSetup
{
    private readonly Channel<(bool Local, SignalFrame? Frame)> _events =
        Channel.CreateBounded<(bool, SignalFrame?)>(128);

    public void Local(SignalFrame frame) => Post(true, frame);
    public void Remote(SignalFrame frame) => Post(false, frame);
    public void Opened() => Post(true, null);
    public void Stop() => _events.Writer.TryComplete();
    internal ChannelReader<(bool Local, SignalFrame? Frame)> Events => _events.Reader;

    private void Post(bool local, SignalFrame? frame)
    {
        if (!_events.Writer.TryWrite((local, frame))) Stop();
    }

    public async Task<WebRtcRoomTransport> ConnectAsync(SignalingClient signal, string? guestId,
        CancellationToken cancellation)
    {
        WebRtcRoomTransport? connection = null;
        try
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            cancellation.ThrowIfCancellationRequested();
            var host = guestId is not null;
            var stun = !signal.Origin.IsLoopback;
            connection = new WebRtcRoomTransport(this, stun);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation, connection.Closed);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            if (host) connection.Offer();

            var described = false;
            var earlyCandidates = new List<(string Candidate, string Mid)>();
            while (true)
            {
                var (local, frame) = await _events.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                if (frame is null)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    var result = connection;
                    connection = null;
                    return result;
                }

                if (local)
                {
                    await signal.SendAsync(frame with { PeerId = guestId }, timeout.Token).ConfigureAwait(false);
                }
                else if (!described && frame.Type == (host ? "answer" : "offer") &&
                         frame.Sdp is { } sdp && sdp.StartsWith("v=0", StringComparison.Ordinal))
                {
                    connection.ApplyDescription(sdp, host);
                    described = true;
                    foreach (var early in earlyCandidates)
                    {
                        connection.AddCandidate(early.Candidate, early.Mid);
                    }
                    earlyCandidates.Clear();
                }
                else if (frame.Type == "ice" && frame.Candidate is { } candidate)
                {
                    if (candidate.Length == 0) continue;
                    var mid = frame.SdpMid ?? "0";
                    // native callbacks can report a candidate before the description
                    if (described) connection.AddCandidate(candidate, mid);
                    else if (earlyCandidates.Count < 64) earlyCandidates.Add((candidate, mid));
                    else throw new InvalidDataException("Too many pending WebRTC candidates.");
                }
                else
                {
                    throw new InvalidDataException("Unexpected WebRTC setup message.");
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new InvalidDataException("WebRTC is unavailable. Check your platform and native libraries.", ex);
        }
        catch (Exception ex)
        {
            cancellation.ThrowIfCancellationRequested();
            throw new InvalidDataException(
                "Could not establish a direct WebRTC connection. Check the code and both networks.", ex);
        }
        finally
        {
            Stop();
            connection?.Dispose();
        }
    }

    // keep the guest socket alive until the host has handed its channel to the room
    public static async Task<WebRtcRoomTransport> JoinAsync(SignalingClient signal, CancellationToken cancellation)
    {
        var setup = new WebRtcSetup();
        _ = setup.ReadHostAsync(signal, cancellation);
        return await setup.ConnectAsync(signal, null, cancellation);
    }

    private async Task ReadHostAsync(SignalingClient signal, CancellationToken cancellation)
    {
        try
        {
            while (await signal.ReceiveAsync(cancellation).ConfigureAwait(false) is { } frame)
            {
                if (frame.Type != "hostReady") Remote(frame);
            }
        }
        catch (Exception ex) when (SignalingClient.IsConnectionError(ex))
        {
            // the room owns the data channels once setup is complete
        }
        finally
        {
            Stop();
        }
    }
}

/// <summary>Demultiplexes a host's signaling socket into independent, temporary peer negotiations.</summary>
internal sealed class WebRtcInvites(SignalingClient signal, RoomSession room)
{
    private readonly Dictionary<string, WebRtcSetup> _pending = new();
    private bool _stopped;

    public void Stop()
    {
        _stopped = true;
        foreach (var setup in _pending.Values) setup.Stop();
        _pending.Clear();
    }

    public async Task ListenAsync(Action<int> progress, Action<string> failure)
    {
        try
        {
            while (await signal.ReceiveAsync(CancellationToken.None) is { } frame && !_stopped)
            {
                if (!Guid.TryParseExact(frame.PeerId, "D", out _) || frame.PeerId is not { } id) continue;
                if (frame.Type == "peerJoined" && _pending.Count < 16 && !_pending.ContainsKey(id))
                {
                    var setup = new WebRtcSetup();
                    _pending.Add(id, setup);
                    progress(_pending.Count);
                    _ = AcceptAsync(id, setup, progress, failure);
                }
                else if (_pending.TryGetValue(id, out var current))
                {
                    if (frame.Type == "peerLeft")
                    {
                        _pending.Remove(id);
                        current.Stop();
                        progress(_pending.Count);
                    }
                    else
                    {
                        current.Remote(frame);
                    }
                }
            }
        }
        finally
        {
            Stop();
        }
    }

    private async Task AcceptAsync(string id, WebRtcSetup setup, Action<int> progress, Action<string> failure)
    {
        try
        {
            var transport = await setup.ConnectAsync(signal, id, CancellationToken.None);
            if (_pending.ContainsKey(id)) room.AcceptPeer(transport);
            else transport.Dispose();
        }
        catch (Exception ex) when (SignalingClient.IsConnectionError(ex))
        {
            if (_pending.ContainsKey(id)) failure(ex.Message);
        }
        finally
        {
            if (_pending.Remove(id)) progress(_pending.Count);
        }
    }
}
