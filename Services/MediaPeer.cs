using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using playroom.Models;

namespace playroom.Services;

/// <summary>Routes chunk traffic without blocking the room's command reader.</summary>
internal sealed class MediaPeer(IRoomTransport transport, RoomMedia media) : IDisposable
{
    // reserve half of the 8 outbound slots for playback demand and relay reads while staying well under MaxInbound
    internal const int MaxOutbound = 8;
    internal const int MaxBackgroundOutbound = 4;
    internal const int MaxInbound = 16;

    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<ChunkData>> _pending = new();
    private readonly SemaphoreSlim _outbound = new(MaxOutbound);
    private readonly SemaphoreSlim _backgroundOutbound = new(MaxBackgroundOutbound);
    private readonly SemaphoreSlim _inbound = new(MaxInbound);
    private readonly CancellationTokenSource _closed = new();
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _sendLock = new();
    private volatile bool _closing;

    public Task SendAsync(RoomPacket packet)
    {
        lock (_sendLock)
        {
            return _closing ? Task.CompletedTask : transport.SendAsync(packet);
        }
    }

    public async Task CloseAsync(string reason)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            Task notice;
            lock (_sendLock)
            {
                _closing = true;
                notice = transport.SendAsync(new RoomPacket(Closed: reason));
            }

            await notice.WaitAsync(timeout.Token).ConfigureAwait(false);
            // let the other side read the reason and close first, even with requests in flight
            await _finished.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (RoomSession.IsConnectionError(ex))
        {
            // a stalled or broken peer cannot hold up leaving the room
        }
        finally
        {
            Dispose();
        }
    }

    public async Task<byte[]> FetchAsync(MediaOffer file, int index, CancellationToken cancellation,
        TransferStats? stats = null, bool background = false)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, cancellation);
        // cap background prefetch and Sync now so outbound slots stay free for playback and relay reads
        if (background)
        {
            await _backgroundOutbound.WaitAsync(linked.Token).ConfigureAwait(false);
        }

        try
        {
            await _outbound.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch
        {
            if (background)
            {
                _backgroundOutbound.Release();
            }

            throw;
        }

        // start the per-chunk response timeout and latency timer after acquiring an outbound slot
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var request = new ChunkRequest(Guid.NewGuid(), file.FileId, index);
        var reply = new TaskCompletionSource<ChunkData>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[request.RequestId] = reply;
        var started = Environment.TickCount64;
        try
        {
            await SendAsync(new(Request: request)).ConfigureAwait(false);
            var data = await reply.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (data.Pending)
            {
                throw new ChunkPendingException();
            }

            var bytes = data.Bytes;
            if (bytes is null || bytes.Length != file.LengthOf(index))
            {
                throw new IOException("The sender could not provide this audio chunk.");
            }

            var now = Environment.TickCount64;
            stats?.RecordSuccess(bytes.Length, Math.Max(0, now - started), now);
            return bytes;
        }
        catch (OperationCanceledException) when (!_closed.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            stats?.RecordTimeout();
            throw;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ChunkPendingException) &&
                                   RoomSession.IsConnectionError(ex) &&
                                   !_closed.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            stats?.RecordFailure();
            throw;
        }
        finally
        {
            _pending.TryRemove(request.RequestId, out _);
            _outbound.Release();
            if (background)
            {
                _backgroundOutbound.Release();
            }
        }
    }

    public async Task<RoomPacket> ReceiveControlAsync()
    {
        while (true)
        {
            var packet = await transport.ReceiveAsync<RoomPacket>(_closed.Token).ConfigureAwait(false);
            if (_closing && packet.Closed is null)
            {
                // drain pending packets without servicing new work after removal
                continue;
            }

            if (packet.Data is { } data)
            {
                if (data.Bytes?.Length > MediaOffer.BlockSize)
                {
                    throw new InvalidDataException("Oversized audio chunk.");
                }

                if (_pending.TryGetValue(data.RequestId, out var reply))
                {
                    reply.TrySetResult(data);
                }
            }
            else if (packet.Request is { } request)
            {
                // the reader must remain free to process responses from the uploader
                if (!_inbound.Wait(0))
                {
                    throw new InvalidDataException("Too many concurrent chunk requests.");
                }

                _ = Task.Run(() => ServeAsync(request));
            }
            else
            {
                return packet;
            }
        }
    }

    private async Task ServeAsync(ChunkRequest request)
    {
        try
        {
            byte[]? bytes = null;
            var pending = false;
            try
            {
                bytes = await media.ReadForPeerAsync(this, request, _closed.Token);
            }
            catch (ChunkPendingException)
            {
                // the uploader is still downloading this part, so the requester retries later
                pending = true;
            }
            catch (Exception ex) when (RoomMedia.IsTransferError(ex))
            {
                // a removed track or a missing original must not disconnect the room
            }

            var started = Environment.TickCount64;
            await SendAsync(new(Data: new ChunkData(request.RequestId, bytes, pending)));
            if (bytes is not null)
            {
                media.RecordUpload(bytes.Length, started);
            }
        }
        catch (Exception ex) when (RoomMedia.IsTransferError(ex))
        {
            Dispose();
        }
        finally
        {
            _inbound.Release();
        }
    }

    public void Dispose()
    {
        if (!_finished.TrySetResult())
        {
            return;
        }

        _closed.Cancel();
        transport.Dispose();
    }
}
