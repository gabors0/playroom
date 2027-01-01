using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using DataChannelDotnet;
using DataChannelDotnet.Bindings;
using DataChannelDotnet.Data;
using DataChannelDotnet.Impl;
using playroom.Models;

namespace playroom.Services;

/// <summary>A direct peer connection with independent ordered control and file data channels.</summary>
internal sealed class WebRtcRoomTransport : IRoomTransport
{
    private const int FragmentSize = 16 * 1024;
    private const int MaxPendingPerPipe = 32;
    private const int MaxQueuedBytes = 2 * RoomWire.MaxFrameBytes;
    private readonly RtcPeerConnection _peer;
    private readonly Pipe _control;
    private readonly Pipe _files;
    // both independent pipes allow up to MaxPendingPerPipe in flight, so the shared receive queue holds both budgets
    private readonly Channel<(Pipe Source, byte[] Message)> _incoming =
        Channel.CreateBounded<(Pipe, byte[])>(2 * MaxPendingPerPipe);
    private readonly CancellationTokenSource _closed = new();
    private int _openChannels;
    private int _disposed;
    private static readonly Lock Initialization = new();
    private static bool _initialized;

    // a host should know the native library is missing before it shares an invite
    internal static void EnsureAvailable()
    {
        lock (Initialization)
        {
            if (_initialized) return;
            try { RtcTools.Preload(); }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or
                EntryPointNotFoundException or TypeInitializationException)
            {
                var hint = OperatingSystem.IsWindows()
                    ? "Use the x64 build and check the x64 Visual C++ runtime."
                    : "Check the x64 build, OpenSSL 3, glibc and libstdc++.";
                throw new InvalidDataException($"WebRTC unavailable. {hint}", ex);
            }

            // let native worker threads finish before the CLR unloads the callbacks
            AppDomain.CurrentDomain.ProcessExit += (_, _) => RtcTools.Cleanup();
            _initialized = true;
        }
    }

    internal WebRtcRoomTransport(WebRtcSetup setup, bool useStun)
    {
        EnsureAvailable();
        _peer = new RtcPeerConnection(new RtcPeerConfiguration
        {
            DisableAutoNegotiation = true,
            IceServers = useStun ? ["stun:stun.cloudflare.com:3478"] : [],
            MaxMessageSize = FragmentSize
        });
        try
        {
            _peer.OnConnectionStateChange += (_, state) =>
            {
                if (state is rtcState.RTC_FAILED or rtcState.RTC_CLOSED or rtcState.RTC_DISCONNECTED)
                {
                    End();
                }
            };
            _peer.OnLocalDescriptionSafe += (_, description) =>
                setup.Local(new(description.Type == RtcDescriptionType.Offer ? "offer" : "answer",
                    Sdp: description.Sdp));
            _peer.OnCandidateSafe += (_, candidate) =>
                setup.Local(new("ice", Candidate: candidate.Content, SdpMid: candidate.Mid));
            _peer.OnDataChannel += (_, _) => End();
            _peer.OnTrack += (_, _) => End();
            _control = CreatePipe(0, "playroom.control", setup);
            _files = CreatePipe(1, "playroom.files", setup);
        }
        catch
        {
            _peer.Dispose();
            throw;
        }
    }

    private Pipe CreatePipe(ushort stream, string label, WebRtcSetup setup)
    {
        var channel = _peer.CreateDataChannel(new RtcCreateDataChannelArgs
        {
            Label = label, Protocol = RtcDataChannelProtocol.Binary,
            Negotiated = true, ManualStream = true, Stream = stream
        });
        channel.OnOpen += _ =>
        {
            if (Interlocked.Increment(ref _openChannels) == 2) setup.Opened();
        };
        channel.OnClose += _ => End();
        channel.OnError += (_, _) => End();
        channel.OnTextReceivedSafe += (_, _) => End();
        return new Pipe(this, channel);
    }

    internal CancellationToken Closed => _closed.Token;

    internal void Offer() => _peer.SetLocalDescription(RtcDescriptionType.Offer);

    internal void ApplyDescription(string sdp, bool host)
    {
        _peer.SetRemoteDescription(new RtcDescription
        {
            Type = host ? RtcDescriptionType.Answer : RtcDescriptionType.Offer, Sdp = sdp
        });
        if (!host) _peer.SetLocalDescription(RtcDescriptionType.Answer);
    }

    internal void AddCandidate(string candidate, string mid) =>
        _peer.AddRemoteCandidate(new RtcCandidate { Content = candidate, Mid = mid });

    public Task SendAsync<T>(T message) =>
        (message is RoomPacket { Data: not null } ? _files : _control).SendAsync(message);

    public async Task<T> ReceiveAsync<T>(CancellationToken cancellation = default) where T : class
    {
        try
        {
            var (pipe, bytes) = await _incoming.Reader.ReadAsync(cancellation).ConfigureAwait(false);
            pipe.ReleaseReceived(bytes.Length);
            var message = RoomWire.Decode<T>(bytes);
            if ((pipe == _files) != (message is RoomPacket { Data: not null }))
            {
                throw new InvalidDataException("Room message on the wrong WebRTC channel.");
            }

            // release the sender's credit only after the reader consumes the whole frame
            pipe.Acknowledge();
            return message;
        }
        catch (ChannelClosedException ex)
        {
            throw new IOException("WebRTC connection closed.", ex);
        }
    }

    private void End()
    {
        _incoming.Writer.TryComplete();
        _ = _closed.CancelAsync();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        End();
        // the connection owns both channels. never dispose it inside a native callback
        _peer.Dispose();
    }

    /// <summary>Fragments one reliable SCTP stream and bounds unacknowledged writes in both directions.</summary>
    private sealed class Pipe
    {
        private const byte Ack = 0, More = 1, Last = 2;
        private readonly WebRtcRoomTransport _owner;
        private readonly IRtcDataChannel _channel;
        private readonly MemoryStream _assembly = new();
        private readonly ConcurrentQueue<TaskCompletionSource> _receipts = new();
        private readonly SemaphoreSlim _writer = new(1, 1);
        private int _pending;
        private int _outstandingBytes;
        private int _receivedPending;
        private int _receivedQueuedBytes;

        public Pipe(WebRtcRoomTransport owner, IRtcDataChannel channel)
        {
            _owner = owner;
            _channel = channel;
            channel.OnBinaryReceivedSafe += (_, message) => Receive(message.Data);
        }

        private void Receive(ReadOnlySpan<byte> fragment)
        {
            if (_owner.Closed.IsCancellationRequested) return;
            if (fragment is [Ack] && _receipts.TryDequeue(out var received))
            {
                received.TrySetResult();
                return;
            }

            if (fragment.Length is < 2 or > FragmentSize || fragment[0] is not (More or Last) ||
                _assembly.Length + fragment.Length - 1 > RoomWire.MaxFrameBytes)
            {
                _owner.End();
                return;
            }

            _assembly.Write(fragment[1..]);
            if (fragment[0] != Last) return;
            var bytes = _assembly.ToArray();
            _assembly.SetLength(0);
            if (Interlocked.Increment(ref _receivedPending) > MaxPendingPerPipe ||
                Interlocked.Add(ref _receivedQueuedBytes, bytes.Length) > MaxQueuedBytes ||
                !_owner._incoming.Writer.TryWrite((this, bytes)))
            {
                _owner.End();
            }
        }

        public void ReleaseReceived(int length)
        {
            Interlocked.Add(ref _receivedQueuedBytes, -length);
            Interlocked.Decrement(ref _receivedPending);
        }

        public void Acknowledge() => Write([Ack]);

        private void Write(ReadOnlySpan<byte> bytes)
        {
            _owner.Closed.ThrowIfCancellationRequested();
            try
            {
                _channel.Send(bytes);
            }
            catch (Exception ex)
            {
                _owner.End();
                throw new IOException("Could not send on the WebRTC connection.", ex);
            }
        }

        public async Task SendAsync<T>(T message)
        {
            if (Interlocked.Increment(ref _pending) > MaxPendingPerPipe)
            {
                Interlocked.Decrement(ref _pending);
                throw new IOException("The receiver fell behind.");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_owner.Closed);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var length = 0;
            try
            {
                var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await _writer.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                    var bytes = RoomWire.Encode(message);
                    length = bytes.Length;
                    if (Interlocked.Add(ref _outstandingBytes, length) > MaxQueuedBytes)
                    {
                        throw new IOException("The receiver fell behind.");
                    }

                    _receipts.Enqueue(receipt);
                    var buffer = new byte[Math.Min(FragmentSize, length + 1)];
                    for (var offset = 0; offset < length;)
                    {
                        var count = Math.Min(length - offset, buffer.Length - 1);
                        bytes.AsSpan(offset, count).CopyTo(buffer.AsSpan(1));
                        offset += count;
                        buffer[0] = offset == length ? Last : More;
                        Write(buffer.AsSpan(0, count + 1));
                    }
                }
                finally
                {
                    _writer.Release();
                }

                await receipt.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // a missing receipt invalidates the ordering of all later confirmations
                _owner.End();
                throw;
            }
            finally
            {
                Interlocked.Add(ref _outstandingBytes, -length);
                Interlocked.Decrement(ref _pending);
            }
        }
    }
}
