using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using playroom.Models;

namespace playroom.Services;

/// <summary>Local information held only by the window that selected the file.</summary>
internal sealed record LocalTrack(string Path, MediaOffer Offer, DateTime ModifiedUtc, DirectoryInfo? Import = null,
    MediaLink? Link = null);

/// <summary>Resolves queued file IDs, relays uploads through the host and feeds the local player.</summary>
internal sealed class RoomMedia : IDisposable
{
    private readonly Dictionary<Guid, LocalTrack> _offered = new();
    private readonly ConcurrentDictionary<Guid, Entry> _files = new();
    private readonly ChunkCache _cache = new();
    private readonly LocalMediaProxy _proxy;
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;
    private readonly Guid _memberId;
    private readonly bool _hosting;
    private RoomTrack[] _queue = [];
    private Guid _playing;
    private Guid _hostId;
    private HashSet<Guid>? _presentMembers;
    private CancellationTokenSource? _prefetch;
    private CancellationTokenSource? _prefetchNext;
    private readonly object _trimGate = new();
    private readonly object _syncGate = new();
    private readonly LinkedList<Guid> _syncOrder = new();
    private readonly CancellationTokenSource _syncStop = new();
    private bool _syncRunning;
    private int _activeDemandReads;
    private bool _disposed;

    public event Action<Guid, int, bool>? Progress;
    public event Action<string>? Error;
    internal string? CachePath => _cache.FilePath;
    public long CachedBytes => _cache.OccupiedBytes;

    // paths currently referenced by the room's active cache, queued tracks or pending uploads
    internal IEnumerable<string> ActiveLocalPaths()
    {
        if (CachePath is { } cachePath) yield return cachePath;
        foreach (var entry in _files.Values)
        {
            if (entry.Local is not { } local) continue;
            yield return local.Path;
            if (local.Import is { } import) yield return import.FullName;
        }
        foreach (var offered in _offered.Values)
        {
            yield return offered.Path;
            if (offered.Import is { } import) yield return import.FullName;
        }
    }

    public void ClearIdleCache()
    {
        var current = Array.Find(_queue, t => t.Id == _playing)?.File.FileId ?? Guid.Empty;
        if (current == Guid.Empty) _prefetch?.Cancel();
        _prefetchNext?.Cancel();
        Guid[] cleared;
        lock (_trimGate)
        {
            foreach (var entry in _files.Values)
                if (entry.File.FileId != current) entry.CacheVersion++;
            cleared = _cache.Trim(current);
        }
        foreach (var id in cleared)
        {
            if (_files.TryGetValue(id, out var entry)) Report(entry, false);
        }
    }

    public RoomMedia(Guid memberId, bool hosting)
    {
        _memberId = memberId;
        _hosting = hosting;
        _proxy = new LocalMediaProxy(id => _files.GetValueOrDefault(id)?.File, ReadForPlayerAsync);
    }

    public void Register(IEnumerable<LocalTrack> tracks)
    {
        foreach (var track in tracks)
        {
            _offered.Add(track.Offer.FileId, track);
        }
    }

    public MediaSource Source(Guid fileId) => _files[fileId].Local is { } local
        ? MediaSource.FromFile(local.Path)
        : MediaSource.FromUri(_proxy.Url(fileId), MediaSource.VideoExtension(_files[fileId].File.Extension));

    public bool Retain(Guid fileId) =>
        _files.TryGetValue(fileId, out var entry) && _cache.PinIfComplete(entry.File);

    public MediaLink? OriginalLink(Guid fileId) => _files.GetValueOrDefault(fileId)?.Local?.Link;

    // extracts embedded cover art from a fully cached remote track without extra network requests
    internal (byte[] Bytes, string? MimeType)? TryReadCachedArtwork(Guid fileId)
    {
        if (!_files.TryGetValue(fileId, out var entry) || entry.Local is not null ||
            _cache.Count(fileId) != entry.File.ChunkCount)
        {
            return null;
        }

        try
        {
            using var stream = new CachedFileStream(_cache, entry.File);
            using var media = TagLib.File.Create(new CachedTagAbstraction($"cached{entry.File.Extension}", stream));
            var art = media.Tag.Pictures.FirstOrDefault();
            if (art?.Data.Count is not (> 0 and <= 4194304))
            {
                return null;
            }

            return (art.Data.Data, art.MimeType);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // hint the cache with the approximate time range, leaving exact byte seeks to the decoder
    public Task PrepareAsync(Guid trackId, long positionMs, CancellationToken cancellation)
    {
        var track = Array.Find(_queue, item => item.Id == trackId);
        if (track is null || !_files.TryGetValue(track.File.FileId, out var entry) || entry.Local is not null)
        {
            return Task.CompletedTask;
        }

        var file = entry.File;
        var duration = file.Metadata.Duration.TotalMilliseconds;
        var fraction = duration > 0 ? Math.Clamp(positionMs / duration, 0, 1) : 0;
        var target = Math.Min(file.ChunkCount - 1, (int)(file.Size * fraction / file.ChunkSize));
        Volatile.Write(ref entry.Cursor, target);
        return Task.Run(async () =>
        {
            Interlocked.Increment(ref _activeDemandReads);
            try
            {
                // these requests share in-flight transfers with prefetch and the range proxy
                var header = ReadAsync(entry, 0, cancellation);
                if (target > 0)
                {
                    await Task.WhenAll(header, ReadAsync(entry, target, cancellation));
                }
                else
                {
                    await header;
                }
            }
            finally
            {
                Interlocked.Decrement(ref _activeDemandReads);
            }
        }, cancellation);
    }

    // checks whether an explicit local download would fetch missing chunks for this remote item
    public bool CanSync(Guid fileId) =>
        !_disposed &&
        _files.TryGetValue(fileId, out var entry) &&
        entry.Local is null &&
        _cache.Count(fileId) < entry.File.ChunkCount;

    // prioritizes downloading one remote track on demand without starving playback demand reads
    public bool SyncNow(Guid fileId)
    {
        if (!CanSync(fileId))
        {
            return false;
        }

        var startWorker = false;
        lock (_syncGate)
        {
            if (_disposed)
            {
                return false;
            }

            if (_syncOrder.Find(fileId) is { } existing)
            {
                _syncOrder.Remove(existing);
            }

            _syncOrder.AddFirst(fileId);
            if (!_syncRunning)
            {
                _syncRunning = true;
                startWorker = true;
            }
        }

        if (startWorker)
        {
            _ = Task.Run(RunExplicitSyncAsync);
        }

        return true;
    }

    private async Task RunExplicitSyncAsync()
    {
        while (true)
        {
            Guid fileId;
            lock (_syncGate)
            {
                if (_disposed || _syncOrder.First is null)
                {
                    _syncRunning = false;
                    return;
                }

                fileId = _syncOrder.First.Value;
            }

            var preempted = false;
            if (_files.TryGetValue(fileId, out var entry) && entry.Local is null)
            {
                preempted = await SyncEntryAsync(entry, _syncStop.Token);
            }

            if (!preempted)
            {
                lock (_syncGate)
                {
                    _syncOrder.Remove(fileId);
                }
            }
        }
    }

    private async Task<bool> SyncEntryAsync(Entry entry, CancellationToken stop)
    {
        const int maxConcurrent = 2;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, entry.Stop.Token);
        var token = linked.Token;
        var fileId = entry.File.FileId;
        var startVersion = Volatile.Read(ref entry.CacheVersion);
        var count = entry.File.ChunkCount;
        var budget = Math.Min(count, _cache.Capacity);
        var launched = 0;
        var inFlight = new List<Task<byte[]>>(maxConcurrent);
        var preempted = false;
        Exception? transferError = null;

        bool IsPreempted()
        {
            lock (_syncGate)
            {
                return _syncOrder.First?.Value != fileId;
            }
        }

        IEnumerable<int> ChunkOrder()
        {
            var headerCount = Math.Min(2, count);
            for (var i = 0; i < headerCount; i++)
            {
                yield return i;
            }

            if (count <= 2)
            {
                yield break;
            }

            var bodyCount = count - 2;
            var start = Math.Clamp(Volatile.Read(ref entry.Cursor), 2, count - 1);
            for (var step = 0; step < bodyCount; step++)
            {
                yield return 2 + ((start - 2 + step) % bodyCount);
            }
        }

        async Task DrainOneAsync()
        {
            var finished = await Task.WhenAny(inFlight);
            inFlight.Remove(finished);
            await finished;
        }

        try
        {
            foreach (var chunk in ChunkOrder())
            {
                token.ThrowIfCancellationRequested();
                if (Volatile.Read(ref entry.CacheVersion) != startVersion)
                {
                    linked.Cancel();
                    break;
                }

                if (IsPreempted())
                {
                    preempted = true;
                    break;
                }

                if (launched >= budget || _cache.Count(fileId) >= count)
                {
                    break;
                }

                if (_cache.Contains(fileId, chunk))
                {
                    continue;
                }

                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref entry.CacheVersion) != startVersion)
                    {
                        linked.Cancel();
                        goto Finish;
                    }

                    if (IsPreempted())
                    {
                        preempted = true;
                        goto Finish;
                    }

                    if (Volatile.Read(ref _activeDemandReads) > 0)
                    {
                        if (inFlight.Count > 0)
                        {
                            var delay = Task.Delay(25, token);
                            var done = await Task.WhenAny([.. inFlight, delay]);
                            if (done is Task<byte[]> completed)
                            {
                                inFlight.Remove(completed);
                                await completed;
                            }
                            else
                            {
                                await delay;
                            }
                        }
                        else
                        {
                            await Task.Delay(25, token);
                        }

                        continue;
                    }

                    if (inFlight.Count < maxConcurrent)
                    {
                        break;
                    }

                    await DrainOneAsync();
                }

                if (_cache.Contains(fileId, chunk))
                {
                    continue;
                }

                inFlight.Add(ReadAsync(entry, chunk, token));
                launched++;
            }

        Finish:
            while (inFlight.Count > 0)
            {
                await DrainOneAsync();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            preempted = false;
        }
        catch (Exception ex) when (IsTransferError(ex))
        {
            preempted = false;
            transferError = ex;
            linked.Cancel();
        }
        finally
        {
            // observe every started task so cancellation or errors never leave unobserved task exceptions
            foreach (var pending in inFlight)
            {
                try
                {
                    await pending;
                }
                catch (Exception)
                {
                }
            }
        }

        if (transferError is not null && !stop.IsCancellationRequested && !entry.Stop.IsCancellationRequested)
        {
            Post(() => Error?.Invoke("Unable to download this item right now. Check the uploader."));
        }

        return preempted && !stop.IsCancellationRequested && !entry.Stop.IsCancellationRequested;
    }

    // reads live cache, transfer speed, latency and error counters for one queued room file
    public TransferItemSnapshot? GetTransferSnapshot(Guid fileId, long? nowMs = null)
    {
        if (_disposed || !_files.TryGetValue(fileId, out var entry))
        {
            return null;
        }

        var file = entry.File;
        var source = ResolveSource(entry);
        var totalPending = 0;
        foreach (var item in _files.Values)
        {
            totalPending += item.Fetches.Count;
        }

        if (entry.Local is not null)
        {
            return new TransferItemSnapshot(
                Source: TransferSourceKind.Local,
                FileSizeBytes: file.Size,
                CachedBytes: file.Size,
                CachedPercent: 100,
                RecentBytesPerSecond: 0,
                PendingFetches: 0,
                TotalPendingFetches: totalPending,
                RecentLatencyMs: null,
                LastLatencyMs: null,
                Failures: 0,
                Timeouts: 0);
        }

        var cachedChunks = _cache.Count(fileId);
        var cachedBytes = CachedSizeBytes(file, cachedChunks);
        var percent = (int)(100L * cachedChunks / file.ChunkCount);
        var stats = entry.Stats.Snapshot(nowMs ?? Environment.TickCount64);
        return new TransferItemSnapshot(
            Source: source,
            FileSizeBytes: file.Size,
            CachedBytes: cachedBytes,
            CachedPercent: percent,
            RecentBytesPerSecond: stats.RecentBytesPerSecond,
            PendingFetches: entry.Fetches.Count,
            TotalPendingFetches: totalPending,
            RecentLatencyMs: stats.RecentLatencyMs,
            LastLatencyMs: stats.LastLatencyMs,
            Failures: stats.Failures,
            Timeouts: stats.Timeouts);
    }

    private TransferSourceKind ResolveSource(Entry entry)
    {
        if (entry.Local is not null)
        {
            return TransferSourceKind.Local;
        }

        if (_hosting)
        {
            return TransferSourceKind.FromMember;
        }

        var hostId = _hostId;
        var present = Volatile.Read(ref _presentMembers);
        if (hostId == Guid.Empty || entry.UploaderId == hostId ||
            (present is not null && !present.Contains(entry.UploaderId)))
        {
            return TransferSourceKind.FromHost;
        }

        return TransferSourceKind.RelayedThroughHost;
    }

    private long CachedSizeBytes(MediaOffer file, int cachedChunks)
    {
        if (cachedChunks <= 0)
        {
            return 0;
        }

        if (cachedChunks >= file.ChunkCount)
        {
            return file.Size;
        }

        var bytes = (long)cachedChunks * file.ChunkSize;
        var lastIndex = file.ChunkCount - 1;
        if (_cache.Contains(file.FileId, lastIndex))
        {
            bytes -= file.ChunkSize - file.LengthOf(lastIndex);
        }

        return Math.Clamp(bytes, 0, file.Size);
    }

    public void Apply(RoomUpdate update, Func<Guid, MediaPeer?> findPeer)
    {
        if (update.Members is { } members)
        {
            var owner = members.FirstOrDefault(m => m.Role == RoomRole.Owner);
            if (owner is not null)
            {
                _hostId = owner.Id;
            }

            Volatile.Write(ref _presentMembers, members.Select(m => m.Id).ToHashSet());
        }

        if (update.RejectedFiles is { } rejected)
        {
            foreach (var id in rejected)
            {
                if (_offered.Remove(id, out var item)) LinkImport.Discard(item.Import);
            }
        }

        if (update.Queue is { } queue)
        {
            var ids = queue.Select(t => t.File.FileId).ToHashSet();
            foreach (var id in _files.Keys.Where(id => !ids.Contains(id)))
            {
                if (_files.TryRemove(id, out var removed))
                {
                    lock (_syncGate)
                    {
                        _syncOrder.Remove(id);
                    }

                    removed.Stop.Cancel();
                    LinkImport.Discard(removed.Local?.Import);
                    _cache.Remove(id);
                }
            }

            foreach (var track in queue)
            {
                var file = track.File;
                if (_files.TryGetValue(file.FileId, out var existing))
                {
                    if (existing.File != file || existing.TrackId != track.Id)
                    {
                        throw new InvalidDataException("A shared file changed identity.");
                    }

                    continue;
                }

                if (track.UploaderId == _memberId)
                {
                    if (!_offered.Remove(file.FileId, out var original) || original.Offer != file)
                    {
                        throw new InvalidDataException("Unknown upload.");
                    }

                    _files[file.FileId] = new Entry(track.Id, file, track.UploaderId, original, null);
                }
                else
                {
                    var peer = findPeer(track.UploaderId) ?? throw new InvalidDataException("Missing uploader.");
                    _files[file.FileId] = new Entry(track.Id, file, track.UploaderId, null, peer);
                }
            }

            _queue = queue;
        }

        if (update.Queue is not null || update.Playback is { } playback && playback.TrackId != _playing)
        {
            _playing = update.Playback?.TrackId ?? _playing;
            _prefetch?.Cancel();
            _prefetchNext?.Cancel();
            _prefetch = new CancellationTokenSource();
            _prefetchNext = new CancellationTokenSource();
            var activeToken = _prefetch.Token;
            var nextToken = _prefetchNext.Token;
            var index = Math.Max(0, Array.FindIndex(_queue, t => t.Id == _playing));
            var active = index < _queue.Length ? _files[_queue[index].File.FileId] : null;
            var next = index + 1 < _queue.Length ? _files[_queue[index + 1].File.FileId] : null;
            if (active is { Local: null })
            {
                _ = Task.Run(async () =>
                {
                    await WarmAsync(active, prefixOnly: false, activeToken);
                    // once the current track finishes caching, continue downloading the next track in full
                    if (next is { Local: null } && _cache.Count(active.File.FileId) == active.File.ChunkCount)
                    {
                        await WarmAsync(next, prefixOnly: false, nextToken);
                    }
                });
            }

            // warm the next track independently so an unavailable next track never stalls the current download
            if (next is { Local: null })
            {
                _ = Task.Run(() => WarmAsync(next, prefixOnly: active is { Local: null }, nextToken));
            }
        }
    }

    public Task<byte[]> ReadForPeerAsync(MediaPeer sender, ChunkRequest request, CancellationToken token)
    {
        if (!_files.TryGetValue(request.FileId, out var file) || file.Peer == sender ||
            (!_hosting && file.Local is null))
        {
            throw new InvalidDataException("Unknown shared file.");
        }

        return ReadAsync(file, request.Index, token);
    }

    private async Task<byte[]> ReadForPlayerAsync(Guid id, int index, CancellationToken token)
    {
        if (!_files.TryGetValue(id, out var entry))
        {
            throw new IOException("Track removed.");
        }

        var demand = entry.Local is null && !_cache.Contains(id, index);
        if (demand)
        {
            Interlocked.Increment(ref _activeDemandReads);
        }

        try
        {
            var bytes = await ReadAsync(entry, index, token);
            Volatile.Write(ref entry.Cursor, index);
            return bytes;
        }
        catch (Exception ex) when (IsTransferError(ex))
        {
            if (!entry.Stop.IsCancellationRequested && !token.IsCancellationRequested)
            {
                Post(() => Error?.Invoke("Unable to buffer this item. Check the original file and uploader."));
            }

            throw;
        }
        finally
        {
            if (demand)
            {
                Interlocked.Decrement(ref _activeDemandReads);
            }
        }
    }

    // warm the current and next tracks, then read ahead from the most recent seek
    private async Task WarmAsync(Entry current, bool prefixOnly, CancellationToken token)
    {
        try
        {
            var count = current.File.ChunkCount;
            for (var i = 0; i < Math.Min(2, count); i++)
            {
                if (!_cache.Contains(current.File.FileId, i))
                {
                    await ReadAsync(current, i, token);
                }
            }

            if (prefixOnly)
            {
                return;
            }

            var lastCursor = Volatile.Read(ref current.Cursor);
            var next = Math.Max(2, lastCursor + 1);
            var visited = 0;
            while (visited < count && _cache.Count(current.File.FileId) < count)
            {
                token.ThrowIfCancellationRequested();
                var cursor = Volatile.Read(ref current.Cursor);
                if (Math.Abs(cursor - lastCursor) > 1)
                {
                    next = cursor + 1;
                    visited = 0;
                }

                lastCursor = cursor;
                // bound prefetch on long tracks, leaving space for the next track and seeks
                if (count > 2048 && next > cursor + 12)
                {
                    await Task.Delay(150, token);
                    continue;
                }

                var chunk = next % count;
                if (!_cache.Contains(current.File.FileId, chunk))
                {
                    await ReadAsync(current, chunk, token);
                }

                next++;
                visited++;
            }
        }
        catch (Exception ex) when (IsTransferError(ex))
        {
            // demand reads retry transient failures and report errors to the player
        }
    }

    private async Task<byte[]> ReadAsync(Entry entry, int index, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        entry.Stop.Token.ThrowIfCancellationRequested();
        var length = entry.File.LengthOf(index);
        if (length == 0)
        {
            throw new InvalidDataException("Invalid audio chunk.");
        }

        if (entry.Local is { } source)
        {
            var info = new FileInfo(source.Path);
            if (!info.Exists || info.Length != source.Offer.Size || info.LastWriteTimeUtc != source.ModifiedUtc)
            {
                throw new IOException("The original audio file changed.");
            }

            using var stream = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                1, FileOptions.Asynchronous | FileOptions.RandomAccess);
            stream.Position = (long)index * entry.File.ChunkSize;
            var bytes = new byte[length];
            await stream.ReadExactlyAsync(bytes, token);
            return bytes;
        }

        if (_cache.Read(entry.File, index) is { } cached)
        {
            return cached;
        }

        // concurrent HTTP requests, prefetch and relay work share one transfer per chunk
        var version = Volatile.Read(ref entry.CacheVersion);
        token.ThrowIfCancellationRequested();
        var pending = entry.Fetches.GetOrAdd(index,
            i => new Lazy<Task<byte[]>>(() => FetchAsync(entry, i, version)));
        return await pending.Value.WaitAsync(token);
    }

    private async Task<byte[]> FetchAsync(Entry entry, int index, int version)
    {
        try
        {
            if (_cache.Read(entry.File, index) is { } cached)
            {
                return cached;
            }

            var bytes = await entry.Peer!.FetchAsync(entry.File, index, entry.Stop.Token, entry.Stats);
            Guid evicted;
            lock (_trimGate)
            {
                // Finish any pending relay request without refilling a just-cleared cache.
                if (version != entry.CacheVersion) return bytes;
                evicted = _cache.Write(entry.File, index, bytes, entry.Stop.Token);
            }
            if (evicted != Guid.Empty && evicted != entry.File.FileId && _files.TryGetValue(evicted, out var old))
            {
                Report(old, false);
            }

            Report(entry, index == 0);
            return bytes;
        }
        finally
        {
            entry.Fetches.TryRemove(index, out _);
        }
    }

    private void Report(Entry entry, bool first)
    {
        var count = _cache.Count(entry.File.FileId);
        var percent = (int)(100L * count / entry.File.ChunkCount);
        var previous = Interlocked.Exchange(ref entry.Percent, percent);
        if (previous != percent || first || percent == 100)
        {
            Post(() =>
            {
                if (!entry.Stop.IsCancellationRequested)
                {
                    // read the current cache count so concurrent finishes never regress progress
                    var latest = (int)(100L * _cache.Count(entry.File.FileId) / entry.File.ChunkCount);
                    var changed = latest != entry.DisplayedPercent;
                    if (first || changed)
                    {
                        var report = first || latest == 100 || entry.DisplayedPercent == 100;
                        entry.DisplayedPercent = latest;
                        Progress?.Invoke(entry.File.FileId, latest, report);
                    }
                }
            });
        }
    }

    private void Post(Action callback)
    {
        if (_context is null)
        {
            callback();
        }
        else
        {
            _context.Post(_ => { if (!_disposed) callback(); }, null);
        }
    }

    internal static bool IsTransferError(Exception ex) =>
        RoomSession.IsConnectionError(ex) || ex is UnauthorizedAccessException;

    public void Dispose()
    {
        _disposed = true;
        _syncStop.Cancel();
        _prefetch?.Cancel();
        _prefetchNext?.Cancel();
        _proxy.Dispose();
        foreach (var entry in _files.Values)
        {
            entry.Stop.Cancel();
            LinkImport.Discard(entry.Local?.Import);
        }

        foreach (var item in _offered.Values) LinkImport.Discard(item.Import);
        _offered.Clear();
        _files.Clear();
        _cache.Dispose();
    }

    /// <summary>One local original or remote cache entry, valid only while queued.</summary>
    private sealed class Entry(Guid trackId, MediaOffer file, Guid uploaderId, LocalTrack? local, MediaPeer? peer)
    {
        public Guid TrackId { get; } = trackId;
        public MediaOffer File { get; } = file;
        public Guid UploaderId { get; } = uploaderId;
        public LocalTrack? Local { get; } = local;
        public MediaPeer? Peer { get; } = peer;
        public CancellationTokenSource Stop { get; } = new();
        public ConcurrentDictionary<int, Lazy<Task<byte[]>>> Fetches { get; } = new();
        public TransferStats Stats { get; } = new();
        public int Cursor;
        public int CacheVersion;
        public int Percent;
        public int DisplayedPercent;
    }

    /// <summary>Read-only seekable view over a fully cached remote file for local tag inspection.</summary>
    private sealed class CachedFileStream(ChunkCache cache, MediaOffer file) : Stream
    {
        private long _position;
        private int _cachedIndex = -1;
        private byte[]? _cachedChunk;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => file.Size;
        public override long Position
        {
            get => _position;
            set => _position = Math.Clamp(value, 0, file.Size);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var total = 0;
            while (count > 0 && _position < file.Size)
            {
                var index = (int)(_position / file.ChunkSize);
                if (index != _cachedIndex)
                {
                    _cachedChunk = cache.Read(file, index);
                    _cachedIndex = _cachedChunk is not null ? index : -1;
                }

                if (_cachedChunk is null)
                {
                    break;
                }

                var chunkOffset = (int)(_position % file.ChunkSize);
                var take = Math.Min(count, _cachedChunk.Length - chunkOffset);
                if (take <= 0)
                {
                    break;
                }

                Buffer.BlockCopy(_cachedChunk, chunkOffset, buffer, offset, take);
                offset += take;
                count -= take;
                _position += take;
                total += take;
            }

            return total;
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => file.Size + offset,
            _ => _position,
        };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CachedTagAbstraction(string name, Stream stream) : TagLib.File.IFileAbstraction
    {
        public string Name { get; } = name;
        public Stream ReadStream => stream;
        public Stream WriteStream => throw new NotSupportedException();
        public void CloseStream(Stream toClose) { }
    }
}
