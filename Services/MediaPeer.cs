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
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<byte[]?>> _pending = new();
    private readonly SemaphoreSlim _outbound = new(4);
    private readonly SemaphoreSlim _inbound = new(8);
    private readonly CancellationTokenSource _closed = new();

    public Task SendAsync(RoomPacket packet) => transport.SendAsync(packet);

    public async Task<byte[]> FetchAsync(MediaOffer file, int index, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await _outbound.WaitAsync(timeout.Token).ConfigureAwait(false);
        var request = new ChunkRequest(Guid.NewGuid(), file.FileId, index);
        var reply = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[request.RequestId] = reply;
        try
        {
            await SendAsync(new(Request: request)).ConfigureAwait(false);
            var bytes = await reply.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (bytes is null || bytes.Length != file.LengthOf(index))
            {
                throw new IOException("The sender could not provide this audio chunk.");
            }

            return bytes;
        }
        finally
        {
            _pending.TryRemove(request.RequestId, out _);
            _outbound.Release();
        }
    }

    public async Task<RoomPacket> ReceiveControlAsync()
    {
        while (true)
        {
            var packet = await transport.ReceiveAsync<RoomPacket>(_closed.Token).ConfigureAwait(false);
            if (packet.Data is { } data)
            {
                if (data.Bytes?.Length > MediaOffer.BlockSize)
                {
                    throw new InvalidDataException("Oversized audio chunk.");
                }

                if (_pending.TryGetValue(data.RequestId, out var reply))
                {
                    reply.TrySetResult(data.Bytes);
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
            try
            {
                bytes = await media.ReadForPeerAsync(this, request, _closed.Token);
            }
            catch (Exception ex) when (RoomMedia.IsTransferError(ex))
            {
                // a removed track or a missing original must not disconnect the room
            }

            await SendAsync(new(Data: new ChunkData(request.RequestId, bytes)));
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
        _closed.Cancel();
        transport.Dispose();
    }
}
