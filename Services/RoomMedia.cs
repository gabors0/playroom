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
    MediaLink? Link = null, LinkStream? Stream = null)
{
    // a link that is still downloading plays through its own range endpoint, which waits for missing data
    public MediaSource Source => Stream is { } stream
        ? MediaSource.FromUri(stream.Url, MediaSource.VideoExtension(Offer.Extension))
        : MediaSource.FromFile(Path);
}

/// <summary>Resolves queued file IDs, relays uploads through the host and feeds the local player.</summary>
internal sealed class RoomMedia : IDisposable
{
    internal const int DefaultCacheCapacity = 4096;
    internal const int DefaultLargeFileThreshold = 2048;
    internal const int DefaultReadAheadChunks = 512;
    internal const int DefaultPrefetchConcurrency = 4;
    // how long an uploader holds a request for a part of a link that is still downloading
    internal static readonly TimeSpan PendingWait = TimeSpan.FromSeconds(3);
    private const int DefaultJellyfinBlockChunks = 8;
    private const int LargeJellyfinBlockChunks = 16;

    private readonly Dictionary<Guid, LocalTrack> _offered = new();
    private readonly Dictionary<Guid, MediaOffer> _offeredJellyfin = new();
    private readonly ConcurrentDictionary<Guid, Entry> _files = new();
    private Func<string, JellyfinServerProfile?>? _jellyfinResolver;
    private string _jellyfinDeviceId = "playroom";
    private readonly ChunkCache _cache;
    private readonly int _largeFileThreshold;
    private readonly int _readAheadChunks;
    private readonly LocalMediaProxy _proxy;
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;
    private readonly Guid _memberId;
    private readonly bool _hosting;
    private RoomTrack[] _queue = [];
    private Guid _playing;
    private Guid _hostId;
    private HashSet<Guid>? _presentMembers;
    private Playback? _lastPlayback;
    private volatile Entry? _activeEntry;
    private CancellationTokenSource? _prefetch;
    private CancellationTokenSource? _prefetchNext;
    private readonly object _trimGate = new();
    private readonly object _syncGate = new();
    private readonly LinkedList<Guid> _syncOrder = new();
    private readonly CancellationTokenSource _syncStop = new();
    private bool _syncRunning;
    private int _activeDemandReads;
    private readonly TransferStats _uploads = new();
    private long _uploadedBytes;
    private bool _disposed;

    public event Action<Guid, int, bool>? Progress;
    public event Action<Guid>? ActiveCacheChanged;
    public event Action<string>? Error;
    internal string? CachePath => _cache.FilePath;
    public long CachedBytes => _cache.OccupiedBytes;
    internal int ReadAheadChunks => _readAheadChunks;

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

    public RoomMedia(Guid memberId, bool hosting, int cacheCapacity = DefaultCacheCapacity,
        int largeFileThreshold = DefaultLargeFileThreshold, int readAheadChunks = DefaultReadAheadChunks)
    {
        _memberId = memberId;
        _hosting = hosting;
        _cache = new ChunkCache(cacheCapacity);
        _largeFileThreshold = largeFileThreshold;
        _readAheadChunks = Math.Clamp(readAheadChunks, 4, Math.Max(4, cacheCapacity - 4));
        // each transfer attempt has its own timeout, while parts of a link still downloading may take longer
        _proxy = new LocalMediaProxy(id => _files.GetValueOrDefault(id)?.File, ReadForPlayerAsync,
            TimeSpan.FromMinutes(5));
    }

    public void ConfigureJellyfin(Func<string, JellyfinServerProfile?>? resolver, string? deviceId = null)
    {
        _jellyfinResolver = resolver;
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            _jellyfinDeviceId = deviceId;
        }
    }

    public void Register(IEnumerable<LocalTrack> tracks)
    {
        foreach (var track in tracks)
        {
            _offered.Add(track.Offer.FileId, track);
        }
    }

    public void RegisterJellyfin(IEnumerable<MediaOffer> offers)
    {
        foreach (var offer in offers)
        {
            _offeredJellyfin.Add(offer.FileId, offer);
        }
    }

    public MediaSource Source(Guid fileId) => _files[fileId].Local is { } local
        ? local.Source
        : MediaSource.FromUri(_proxy.Url(fileId), MediaSource.VideoExtension(_files[fileId].File.Extension));

    public bool Retain(Guid fileId) =>
        _files.TryGetValue(fileId, out var entry) &&
        (_cache.PinIfComplete(entry.File) || entry.ActiveJellyfin is not null);

    public (JellyfinServerProfile Profile, string ItemId, string DeviceId)? TryGetJellyfinArtworkSource(Guid fileId) =>
        _files.TryGetValue(fileId, out var entry) &&
        entry.ActiveJellyfin is { } profile &&
        entry.File.Jellyfin is { } jf
            ? (profile, jf.ItemId, _jellyfinDeviceId)
            : null;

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

    internal bool IsChunkCached(Guid fileId, int index) => _cache.Contains(fileId, index);

    internal static int ChunkForPosition(MediaOffer file, long positionMs, TimeSpan duration)
    {
        var totalMs = duration.TotalMilliseconds > 0 ? duration.TotalMilliseconds : file.Metadata.Duration.TotalMilliseconds;
        var fraction = totalMs > 0 ? Math.Clamp(positionMs / totalMs, 0, 1) : 0;
        return Math.Clamp((int)(file.Size * fraction / file.ChunkSize), 0, file.ChunkCount - 1);
    }

    // checks whether enough contiguous data is cached ahead of position (capped within read-ahead so it can never deadlock)
    internal bool HasBufferedAhead(Guid fileId, TimeSpan position, TimeSpan duration, double requiredSeconds = 5.0,
        TimeSpan? currentPosition = null)
    {
        if (!_files.TryGetValue(fileId, out var entry))
        {
            return true;
        }

        var file = entry.File;
        var totalSec = duration.TotalSeconds > 0 ? duration.TotalSeconds : file.Metadata.Duration.TotalSeconds;
        if (entry.Local is { } local)
        {
            return local.Stream is not { IsComplete: false } stream ||
                stream.BufferedSeconds(totalSec) >= Math.Min(totalSec, position.TotalSeconds + requiredSeconds);
        }

        int startChunk;
        var playerAnchor = entry.PlayerAnchor;
        if (playerAnchor >= 0)
        {
            var offsetChunks = 0;
            if (currentPosition is { } localPos && totalSec > 0)
            {
                var deltaSec = (position - localPos).TotalSeconds;
                var deltaBytes = (file.Size / totalSec) * deltaSec;
                offsetChunks = deltaBytes >= 0
                    ? (int)Math.Ceiling(deltaBytes / file.ChunkSize)
                    : (int)Math.Floor(deltaBytes / file.ChunkSize);
            }

            startChunk = Math.Clamp(playerAnchor + offsetChunks, 0, file.ChunkCount - 1);
        }
        else
        {
            startChunk = ChunkForPosition(file, (long)Math.Max(0, position.TotalMilliseconds), duration);
        }

        var rawNeeded = totalSec > 0
            ? (int)Math.Ceiling((file.Size / totalSec) * requiredSeconds / file.ChunkSize)
            : 8;
        var maxReachable = Math.Max(1, _readAheadChunks / 2);
        var needed = Math.Clamp(rawNeeded, 1, maxReachable);
        var endChunk = Math.Min(file.ChunkCount - 1, startChunk + needed - 1);
        return _cache.Contains(fileId, 0) && _cache.ContiguousEnd(fileId, startChunk, endChunk) >= endChunk;
    }

    // moves the prefetch anchor for a track without issuing a demand read
    internal void SetPositionHint(Guid fileId, TimeSpan position, TimeSpan duration, bool onlyIfUnanchored = false)
    {
        if (_files.TryGetValue(fileId, out var entry) && entry.Local is null &&
            (!onlyIfUnanchored || entry.PlayerAnchor < 0))
        {
            entry.ResetPlayerAnchor(ChunkForPosition(entry.File, (long)Math.Max(0, position.TotalMilliseconds), duration));
        }
    }

    // estimates contiguous cached seconds and bytes ahead of the playhead, and whether the read-ahead window is full
    internal BufferAheadInfo GetBufferAhead(Guid fileId, double positionSeconds, double durationSeconds)
    {
        if (!_files.TryGetValue(fileId, out var entry))
        {
            return default;
        }

        var file = entry.File;
        var effectiveDuration = durationSeconds > 0 ? durationSeconds : file.Metadata.Duration.TotalSeconds;
        var clampedPos = effectiveDuration > 0 ? Math.Clamp(positionSeconds, 0, effectiveDuration) : 0;

        if (entry.Local is { Stream: { IsComplete: false } stream })
        {
            var downloadedSec = Math.Max(0, stream.BufferedSeconds(effectiveDuration) - clampedPos);
            var downloadedBytes = effectiveDuration > 0 ? (long)(file.Size * (downloadedSec / effectiveDuration)) : 0;
            return new BufferAheadInfo(downloadedSec, downloadedBytes, IsWindowFull: false, ReachedEnd: false);
        }

        if (entry.Local is not null)
        {
            var remainingSec = effectiveDuration > 0 ? Math.Max(0, effectiveDuration - clampedPos) : 0;
            var remainingBytes = effectiveDuration > 0
                ? (long)Math.Round(file.Size * (remainingSec / effectiveDuration))
                : file.Size;
            return new BufferAheadInfo(
                remainingSec,
                Math.Clamp(remainingBytes, 0, file.Size),
                IsWindowFull: true,
                ReachedEnd: true);
        }

        var playerAnchor = entry.PlayerAnchor;
        var hasPlayerAnchor = playerAnchor >= 0;
        var startChunk = hasPlayerAnchor
            ? playerAnchor
            : effectiveDuration > 0
                ? ChunkForPosition(file, (long)(clampedPos * 1000), TimeSpan.FromSeconds(effectiveDuration))
                : Math.Clamp(Volatile.Read(ref entry.Cursor), 0, Math.Max(0, file.ChunkCount - 1));
        var endChunk = _cache.ContiguousEnd(fileId, startChunk, file.ChunkCount - 1);
        if (endChunk < 0)
        {
            return default;
        }

        var reachedEnd = endChunk >= file.ChunkCount - 1;
        var startByte = !hasPlayerAnchor && effectiveDuration > 0
            ? Math.Min(file.Size, (long)Math.Round(file.Size * (clampedPos / effectiveDuration)))
            : Math.Min(file.Size, (long)startChunk * file.ChunkSize);
        var endByte = reachedEnd
            ? file.Size
            : Math.Min(file.Size, (long)(endChunk + 1) * file.ChunkSize);
        var aheadBytes = Math.Max(0, endByte - startByte);

        double aheadSec = 0;
        if (effectiveDuration > 0)
        {
            if (reachedEnd)
            {
                aheadSec = Math.Max(0, effectiveDuration - clampedPos);
            }
            else if (file.Size > 0)
            {
                var remainingSec = Math.Max(0, effectiveDuration - clampedPos);
                aheadSec = Math.Clamp(effectiveDuration * ((double)aheadBytes / file.Size), 0, remainingSec);
            }
        }

        var large = file.ChunkCount > _largeFileThreshold;
        bool isWindowFull;
        if (large)
        {
            var targetEnd = Math.Min(file.ChunkCount - 1, startChunk + _readAheadChunks);
            var fullThreshold = Math.Max(startChunk, targetEnd - 2);
            isWindowFull = endChunk >= fullThreshold && (startChunk < 2 || _cache.Contains(fileId, 0));
        }
        else
        {
            isWindowFull = reachedEnd && _cache.Count(fileId) >= file.ChunkCount;
        }

        return new BufferAheadInfo(aheadSec, aheadBytes, isWindowFull, reachedEnd);
    }

    // maps contiguous cached chunks from the playhead to an approximate time in seconds
    internal double GetBufferedEndSeconds(Guid fileId, double positionSeconds, double durationSeconds)
    {
        if (!_files.TryGetValue(fileId, out var entry))
        {
            return 0;
        }

        if (entry.Local is not null)
        {
            return entry.Local.Stream is { IsComplete: false } stream
                ? stream.BufferedSeconds(Math.Max(0, durationSeconds))
                : Math.Max(0, durationSeconds);
        }

        if (durationSeconds <= 0)
        {
            return 0;
        }

        var clampedPos = Math.Clamp(positionSeconds, 0, durationSeconds);
        var ahead = GetBufferAhead(fileId, clampedPos, durationSeconds);
        if (ahead.ReachedEnd)
        {
            return durationSeconds;
        }

        return Math.Clamp(clampedPos + ahead.Seconds, clampedPos, durationSeconds);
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
        var playerAnchor = entry.ConsumePrepareAnchor();
        var target = playerAnchor >= 0
            ? playerAnchor
            : ChunkForPosition(file, positionMs, file.Metadata.Duration);
        if (playerAnchor < 0)
        {
            entry.ResetPlayerAnchor(target);
        }
        return Task.Run(async () =>
        {
            Interlocked.Increment(ref _activeDemandReads);
            try
            {
                // these requests share in-flight transfers with prefetch and the range proxy
                var tasks = new List<Task>(3) { Hint(ReadAsync(entry, 0, cancellation)) };
                if (target > 0)
                {
                    tasks.Add(Hint(ReadAsync(entry, target, cancellation)));
                }

                // Jellyfin MKV/MP4 movies keep Cues/moov seek tables at the tail; warm it in parallel on direct Jellyfin streams
                var tail = file.ChunkCount - 1;
                if (entry.ActiveJellyfin is not null && tail > 1 && tail != target &&
                    MediaSource.VideoExtension(file.Extension))
                {
                    tasks.Add(Hint(ReadAsync(entry, tail, cancellation)));
                }

                await Task.WhenAll(tasks);
            }
            finally
            {
                Interlocked.Decrement(ref _activeDemandReads);
            }
        }, cancellation);
    }

    // a part of a link that is still downloading is not an error here; the player waits for it instead
    private static async Task Hint(Task<byte[]> read)
    {
        try
        {
            await read;
        }
        catch (ChunkPendingException)
        {
        }
    }

    // checks whether an explicit local download would fetch missing chunks for this remote item
    public bool CanSync(Guid fileId)
    {
        if (_disposed || !_files.TryGetValue(fileId, out var entry) || entry.Local is not null)
        {
            return false;
        }

        var count = entry.File.ChunkCount;
        if (count <= _largeFileThreshold)
        {
            return _cache.Count(fileId) < count;
        }

        // for large files (> 256 MiB), explicit sync only fills header and the playhead read-ahead window
        var headerCount = Math.Min(2, count);
        for (var i = 0; i < headerCount; i++)
        {
            if (!_cache.Contains(fileId, i))
            {
                return true;
            }
        }

        var cursor = Volatile.Read(ref entry.Cursor);
        var start = Math.Max(headerCount, cursor);
        var maxTarget = Math.Min(count - 1, cursor + _readAheadChunks);
        return start <= maxTarget && _cache.ContiguousEnd(fileId, start, maxTarget) < maxTarget;
    }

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
        var large = count > _largeFileThreshold;
        var headerCount = Math.Min(2, count);
        var budget = large ? Math.Min(count, _readAheadChunks + headerCount) : Math.Min(count, _cache.Capacity);
        var launched = 0;
        var inFlight = new Dictionary<int, Task<byte[]>>(maxConcurrent);
        var preempted = false;
        Exception? transferError = null;

        bool IsPreempted()
        {
            lock (_syncGate)
            {
                return _syncOrder.First?.Value != fileId;
            }
        }

        bool IsInLargeWindow(int chunk)
        {
            if (chunk < headerCount)
            {
                return true;
            }

            var cursor = Volatile.Read(ref entry.Cursor);
            var start = Math.Max(headerCount, cursor);
            var maxTarget = Math.Min(count - 1, cursor + _readAheadChunks);
            return chunk >= start && chunk <= maxTarget;
        }

        int NextLargeChunk()
        {
            for (var i = 0; i < headerCount; i++)
            {
                if (!_cache.Contains(fileId, i) && !inFlight.ContainsKey(i))
                {
                    return i;
                }
            }

            var cursor = Volatile.Read(ref entry.Cursor);
            var start = Math.Max(headerCount, cursor);
            var maxTarget = Math.Min(count - 1, cursor + _readAheadChunks);
            for (var idx = start; idx <= maxTarget; idx++)
            {
                if (!_cache.Contains(fileId, idx) && !inFlight.ContainsKey(idx))
                {
                    return idx;
                }
            }

            return -1;
        }

        IEnumerable<int> SmallChunkOrder()
        {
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
            var finished = await Task.WhenAny(inFlight.Values);
            var key = -1;
            foreach (var pair in inFlight)
            {
                if (ReferenceEquals(pair.Value, finished))
                {
                    key = pair.Key;
                    break;
                }
            }

            if (key >= 0)
            {
                inFlight.Remove(key);
            }

            await finished;
        }

        async Task<bool> WaitForSlotAsync()
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (Volatile.Read(ref entry.CacheVersion) != startVersion)
                {
                    linked.Cancel();
                    return false;
                }

                if (IsPreempted())
                {
                    preempted = true;
                    return false;
                }

                if (Volatile.Read(ref _activeDemandReads) > 0)
                {
                    if (inFlight.Count > 0)
                    {
                        var delay = Task.Delay(25, token);
                        var waitList = new Task[inFlight.Count + 1];
                        var i = 0;
                        foreach (var pending in inFlight.Values)
                        {
                            waitList[i++] = pending;
                        }

                        waitList[i] = delay;
                        var done = await Task.WhenAny(waitList);
                        if (done is Task<byte[]> completed)
                        {
                            foreach (var pair in inFlight)
                            {
                                if (ReferenceEquals(pair.Value, completed))
                                {
                                    inFlight.Remove(pair.Key);
                                    break;
                                }
                            }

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
                    return true;
                }

                await DrainOneAsync();
            }
        }

        try
        {
            if (large)
            {
                // keep explicit sync anchored to the playhead read-ahead window so it never steals slots or evicts active data
                while (launched < budget)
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

                    var chunk = NextLargeChunk();
                    if (chunk < 0)
                    {
                        if (inFlight.Count == 0)
                        {
                            break;
                        }

                        await DrainOneAsync();
                        continue;
                    }

                    if (!await WaitForSlotAsync())
                    {
                        break;
                    }

                    if (_cache.Contains(fileId, chunk) || inFlight.ContainsKey(chunk) || !IsInLargeWindow(chunk))
                    {
                        continue;
                    }

                    inFlight[chunk] = ReadAsync(entry, chunk, token, background: true);
                    launched++;
                }
            }
            else
            {
                foreach (var chunk in SmallChunkOrder())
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

                    if (_cache.Contains(fileId, chunk) || inFlight.ContainsKey(chunk))
                    {
                        continue;
                    }

                    if (!await WaitForSlotAsync())
                    {
                        break;
                    }

                    if (_cache.Contains(fileId, chunk) || inFlight.ContainsKey(chunk))
                    {
                        continue;
                    }

                    inFlight[chunk] = ReadAsync(entry, chunk, token, background: true);
                    launched++;
                }
            }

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
            foreach (var pending in inFlight.Values)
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

    // reads live cache, buffered-ahead, transfer speed, latency and error counters for one queued room file
    public TransferItemSnapshot? GetTransferSnapshot(Guid fileId, long? nowMs = null,
        double positionSeconds = 0, double durationSeconds = 0)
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

        var effectiveDuration = durationSeconds > 0 ? durationSeconds : file.Metadata.Duration.TotalSeconds;
        var ahead = GetBufferAhead(fileId, positionSeconds, effectiveDuration);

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
                Timeouts: 0,
                RecentFailures: 0,
                RecentTimeouts: 0,
                BufferedAheadSeconds: ahead.Seconds,
                BufferedAheadBytes: ahead.Bytes,
                IsReadAheadWindowFull: true,
                ReachedEnd: true);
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
            Timeouts: stats.Timeouts,
            RecentFailures: stats.RecentFailures,
            RecentTimeouts: stats.RecentTimeouts,
            BufferedAheadSeconds: ahead.Seconds,
            BufferedAheadBytes: ahead.Bytes,
            IsReadAheadWindowFull: ahead.IsWindowFull,
            ReachedEnd: ahead.ReachedEnd);
    }

    private TransferSourceKind ResolveSource(Entry entry)
    {
        if (entry.Local is not null)
        {
            return TransferSourceKind.Local;
        }

        if (entry.ActiveJellyfin is not null)
        {
            return TransferSourceKind.Jellyfin;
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
                if (_offered.Remove(id, out var item)) LinkImport.Discard(item);
                _offeredJellyfin.Remove(id);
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
                    removed.Unwatch?.Invoke();
                    LinkImport.Discard(removed.Local);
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
                    if (file.Jellyfin is { } jf)
                    {
                        if (!_offeredJellyfin.Remove(file.FileId, out var offered) || offered != file)
                        {
                            throw new InvalidDataException("Unknown upload.");
                        }

                        var profile = _jellyfinResolver?.Invoke(jf.ServerId)
                            ?? throw new InvalidDataException("Missing Jellyfin server profile.");
                        _files[file.FileId] = new Entry(track.Id, file, track.UploaderId, null, null, profile);
                    }
                    else
                    {
                        if (!_offered.Remove(file.FileId, out var original) || original.Offer != file)
                        {
                            throw new InvalidDataException("Unknown upload.");
                        }

                        var entry = new Entry(track.Id, file, track.UploaderId, original, null, null);
                        _files[file.FileId] = entry;
                        if (original.Stream is { } stream)
                        {
                            Watch(entry, stream);
                        }
                    }
                }
                else
                {
                    var peer = findPeer(track.UploaderId) ?? throw new InvalidDataException("Missing uploader.");
                    var profile = file.Jellyfin is { } jf ? _jellyfinResolver?.Invoke(jf.ServerId) : null;
                    _files[file.FileId] = new Entry(track.Id, file, track.UploaderId, null, peer, profile);
                }
            }

            _queue = queue;
        }

        var trackChanged = update.Playback is { } pb && pb.TrackId != _playing;
        if (update.Playback is { } playback)
        {
            _playing = playback.TrackId;
        }

        var index = Math.Max(0, Array.FindIndex(_queue, t => t.Id == _playing));
        var active = index < _queue.Length ? _files[_queue[index].File.FileId] : null;
        var next = index + 1 < _queue.Length ? _files[_queue[index + 1].File.FileId] : null;
        var previousActive = _activeEntry;
        _activeEntry = active;

        if (previousActive is not null && !ReferenceEquals(previousActive, active))
        {
            previousActive.ClearPlayerAnchor();
        }

        if (update.Playback is { } state && active is { Local: null } &&
            (trackChanged || state != _lastPlayback))
        {
            var sameTrack = !trackChanged && _lastPlayback is { } prev && prev.TrackId == state.TrackId;
            var isPause = sameTrack && _lastPlayback!.Playing && !state.Playing;
            var isResumeSamePos = sameTrack && !_lastPlayback!.Playing && state.Playing &&
                Math.Abs(state.PositionMs - _lastPlayback.PositionMs) <= 2000;
            var isSamePausedPos = sameTrack && !_lastPlayback!.Playing && !state.Playing &&
                Math.Abs(state.PositionMs - _lastPlayback.PositionMs) <= 2000;

            if (!isPause && !isResumeSamePos && !isSamePausedPos)
            {
                // track change, initial join, or seek: clear the old player anchor and use linear estimate until player reads
                var target = ChunkForPosition(active.File, state.PositionMs, active.File.Metadata.Duration);
                active.ResetPlayerAnchor(target);
            }
            else if (isResumeSamePos && active.PlayerAnchor >= 0)
            {
                active.MarkResumePreserveAnchor();
            }
            else if (active.PlayerAnchor < 0)
            {
                var target = ChunkForPosition(active.File, state.PositionMs, active.File.Metadata.Duration);
                if (Math.Abs(target - Volatile.Read(ref active.Cursor)) > 1)
                {
                    active.SetCursor(target);
                }
            }
        }

        if (update.Playback is not null)
        {
            _lastPlayback = update.Playback;
        }

        if (update.Queue is not null || trackChanged || (_prefetch is null && active is { Local: null }))
        {
            _prefetch?.Cancel();
            _prefetchNext?.Cancel();
            _prefetch = new CancellationTokenSource();
            _prefetchNext = new CancellationTokenSource();
            var activeToken = _prefetch.Token;
            var nextToken = _prefetchNext.Token;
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

    // counts chunks sent to other members across every queued file
    internal void RecordUpload(int bytes, long startedTickMs)
    {
        var now = Environment.TickCount64;
        _uploads.RecordSuccess(bytes, now - startedTickMs, now);
        Interlocked.Add(ref _uploadedBytes, bytes);
    }

    public long UploadedBytes => Interlocked.Read(ref _uploadedBytes);

    public double GetUploadBytesPerSecond(long nowMs) => _uploads.Snapshot(nowMs).RecentBytesPerSecond;

    public Task<byte[]> ReadForPeerAsync(MediaPeer sender, ChunkRequest request, CancellationToken token)
    {
        if (!_files.TryGetValue(request.FileId, out var file) || file.Peer == sender ||
            (!_hosting && file.Local is null && (file.UploaderId != _memberId || file.ActiveJellyfin is null)))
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
            byte[] bytes;
            while (true)
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                attempt.CancelAfter(TimeSpan.FromSeconds(20));
                try
                {
                    bytes = await ReadAsync(entry, index, attempt.Token);
                    break;
                }
                catch (ChunkPendingException)
                {
                    // the uploader is still downloading this part of a link; wait like a slow network
                    await Task.Delay(500, token);
                }
            }

            if (entry.Local is null)
            {
                entry.RecordPlayerRead(index);
            }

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

    // warm the current and next tracks in parallel, keeping read-ahead anchored to the playhead even while paused
    private async Task WarmAsync(Entry current, bool prefixOnly, CancellationToken token)
    {
        var count = current.File.ChunkCount;
        var large = count > _largeFileThreshold;
        var windowLimit = Math.Min(DefaultPrefetchConcurrency, Math.Max(1, MediaPeer.MaxBackgroundOutbound));
        var backoffMs = 0;

        while (!token.IsCancellationRequested && !current.Stop.IsCancellationRequested)
        {
            using var loopStop = CancellationTokenSource.CreateLinkedTokenSource(token, current.Stop.Token);
            var loopToken = loopStop.Token;
            try
            {
                var headerCount = Math.Min(2, count);
                for (var i = 0; i < headerCount; i++)
                {
                    loopToken.ThrowIfCancellationRequested();
                    if (!_cache.Contains(current.File.FileId, i))
                    {
                        await ReadAsync(current, i, loopToken, background: true);
                        backoffMs = 0;
                    }
                }

                if (prefixOnly)
                {
                    return;
                }

                var lastCursor = Volatile.Read(ref current.Cursor);
                var head = Math.Max(headerCount, lastCursor);
                if (head >= count)
                {
                    head = large ? count : 0;
                }

                var window = 2;
                var inFlight = new Dictionary<int, Task<byte[]>>();
                Task? cursorWait = null;

                while (!loopToken.IsCancellationRequested)
                {
                    if (!large && _cache.Count(current.File.FileId) >= count)
                    {
                        return;
                    }

                    var cursor = Volatile.Read(ref current.Cursor);
                    if (cursor < lastCursor || cursor - lastCursor > 32)
                    {
                        lastCursor = cursor;
                        head = large ? Math.Max(headerCount, cursor) : cursor;
                        window = 2;
                        inFlight.Clear();
                    }
                    else
                    {
                        lastCursor = cursor;
                        if (large && head < Math.Max(headerCount, cursor))
                        {
                            head = Math.Max(headerCount, cursor);
                        }
                    }

                    if (large)
                    {
                        var maxTarget = Math.Min(count - 1, cursor + _readAheadChunks);
                        while (head <= maxTarget && _cache.Contains(current.File.FileId, head))
                        {
                            head++;
                        }

                        if (head > maxTarget)
                        {
                            inFlight.Clear();
                            await WaitCursorOrDelayAsync(current, 250, loopToken);
                            continue;
                        }

                        if (current.ActiveJellyfin is not null)
                        {
                            // pipeline distinct aligned Jellyfin blocks so large movies fill read-ahead at full speed
                            var blockChunks = JellyfinBlockChunks(current);
                            var maxConcurrentBlocks = Math.Min(3, window);
                            var idx = head;
                            var launched = 0;
                            while (idx <= maxTarget && launched < maxConcurrentBlocks)
                            {
                                if (!_cache.Contains(current.File.FileId, idx))
                                {
                                    if (!inFlight.ContainsKey(idx))
                                    {
                                        inFlight[idx] = ReadAsync(current, idx, loopToken, background: true);
                                    }

                                    launched++;
                                    idx = ((idx / blockChunks) + 1) * blockChunks;
                                }
                                else
                                {
                                    idx++;
                                }
                            }
                        }
                        else
                        {
                            var spanEnd = Math.Min(maxTarget, head + window - 1);
                            for (var idx = head; idx <= spanEnd; idx++)
                            {
                                if (!_cache.Contains(current.File.FileId, idx) && !inFlight.ContainsKey(idx))
                                {
                                    inFlight[idx] = ReadAsync(current, idx, loopToken, background: true);
                                }
                            }
                        }
                    }
                    else
                    {
                        var previousHead = head;
                        var skipped = 0;
                        while (skipped < count && _cache.Contains(current.File.FileId, head))
                        {
                            head = (head + 1) % count;
                            skipped++;
                        }

                        if (skipped >= count)
                        {
                            return;
                        }

                        if (head < previousHead)
                        {
                            // reset slow-start after wrapping around to avoid racing past an earlier stalled chunk
                            window = 2;
                        }

                        var span = Math.Min(window, count);
                        for (var offset = 0; offset < span; offset++)
                        {
                            var idx = (head + offset) % count;
                            if (!_cache.Contains(current.File.FileId, idx) && !inFlight.ContainsKey(idx))
                            {
                                inFlight[idx] = ReadAsync(current, idx, loopToken, background: true);
                            }
                        }
                    }

                    if (inFlight.Count == 0)
                    {
                        await WaitCursorOrDelayAsync(current, 150, loopToken);
                        continue;
                    }

                    cursorWait ??= current.CursorMoved.WaitAsync(loopToken);
                    var waitList = new Task[inFlight.Count + 1];
                    var k = 0;
                    foreach (var task in inFlight.Values)
                    {
                        waitList[k++] = task;
                    }

                    waitList[k] = cursorWait;
                    var finished = await Task.WhenAny(waitList);
                    if (finished == cursorWait)
                    {
                        cursorWait = null;
                        await finished;
                        continue;
                    }

                    var headCompleted = false;
                    var advanced = false;
                    foreach (var pair in inFlight.ToArray())
                    {
                        if (!pair.Value.IsCompleted)
                        {
                            continue;
                        }

                        inFlight.Remove(pair.Key);
                        await pair.Value;
                        backoffMs = 0;
                        if (pair.Key == head)
                        {
                            headCompleted = true;
                        }

                        // a chunk can be cached and skipped before its task is seen here, which is still progress
                        advanced |= pair.Key <= head;
                    }

                    if (advanced && window < windowLimit)
                    {
                        window++;
                    }

                    if (headCompleted)
                    {
                        if (!_cache.Contains(current.File.FileId, head))
                        {
                            // cache is full of pinned tracks; avoid spinning on uncacheable writes
                            if (!large)
                            {
                                return;
                            }

                            await WaitCursorOrDelayAsync(current, 500, loopToken);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || current.Stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (IsTransferError(ex))
            {
                if (prefixOnly)
                {
                    return;
                }

                // transient failure while playing or paused: back off and retry automatically
                backoffMs = backoffMs == 0 ? 500 : Math.Min(5000, backoffMs * 2);
                try
                {
                    await WaitCursorOrDelayAsync(current, backoffMs, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested || current.Stop.IsCancellationRequested)
                {
                    return;
                }
            }
            finally
            {
                // cancel any pending CursorMoved wait before starting a retry or exiting
                loopStop.Cancel();
            }
        }
    }

    private static async Task WaitCursorOrDelayAsync(Entry current, int delayMs, CancellationToken token)
    {
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        delayCts.CancelAfter(delayMs);
        try
        {
            await current.CursorMoved.WaitAsync(delayCts.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
        }
    }

    private bool IsProtectedChunk(Guid fileId, int index)
    {
        var active = _activeEntry;
        if (active is null || active.File.FileId != fileId)
        {
            return false;
        }

        if (index < 2)
        {
            return true;
        }

        var cursor = Volatile.Read(ref active.Cursor);
        return index >= cursor && index <= cursor + _readAheadChunks;
    }

    private async Task<byte[]> ReadAsync(Entry entry, int index, CancellationToken token, bool background = false)
    {
        token.ThrowIfCancellationRequested();
        entry.Stop.Token.ThrowIfCancellationRequested();
        var length = entry.File.LengthOf(index);
        if (length == 0)
        {
            throw new InvalidDataException("Invalid audio chunk.");
        }

        if (entry.Local is { Stream: { } download })
        {
            // answer before the requester's timeout, so it can retry instead of failing
            return await download.ReadChunkAsync(index, PendingWait, token);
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
            i => new Lazy<Task<byte[]>>(() => FetchAsync(entry, i, version, background)));
        return await pending.Value.WaitAsync(token);
    }

    private async Task<byte[]> FetchAsync(Entry entry, int index, int version, bool background)
    {
        try
        {
            if (_cache.Read(entry.File, index) is { } cached)
            {
                return cached;
            }

            if (entry.ActiveJellyfin is { } profile && entry.File.Jellyfin is { } jellyfin)
            {
                try
                {
                    return await FetchJellyfinChunkAsync(entry, profile, jellyfin, index, version);
                }
                catch (Exception ex) when (entry.Peer is not null && !entry.Stop.IsCancellationRequested &&
                    (ex is JellyfinAccessException or IOException))
                {
                    // fall back to room peer relay if local Jellyfin access fails or the server is unreachable
                    entry.DisableJellyfin();
                }
            }

            var peer = entry.Peer ?? throw new IOException("Jellyfin media is unavailable.");
            var bytes = await peer.FetchAsync(entry.File, index, entry.Stop.Token, entry.Stats, background);
            Guid evicted;
            lock (_trimGate)
            {
                // Finish any pending relay request without refilling a just-cleared cache.
                if (version != entry.CacheVersion) return bytes;
                evicted = _cache.Write(entry.File, index, bytes, entry.Stop.Token, IsProtectedChunk);
            }
            if (evicted != Guid.Empty && evicted != entry.File.FileId && _files.TryGetValue(evicted, out var old))
            {
                Report(old, false);
            }

            Report(entry, index == 0);
            NotifyActiveCacheChanged(entry, force: index == 0 || _cache.Count(entry.File.FileId) == entry.File.ChunkCount);
            return bytes;
        }
        finally
        {
            entry.Fetches.TryRemove(index, out _);
        }
    }

    // shows the uploader's download progress for a link that is still arriving, like a remote cache
    private void Watch(Entry entry, LinkStream stream)
    {
        void OnProgress(int percent)
        {
            Post(() =>
            {
                if (entry.Stop.IsCancellationRequested) return;
                entry.DisplayedPercent = percent;
                Progress?.Invoke(entry.File.FileId, percent, percent == 100);
            });
            NotifyActiveCacheChanged(entry, force: percent == 100);
        }

        void OnFailed(string message) => Post(() =>
        {
            if (!entry.Stop.IsCancellationRequested) Error?.Invoke(message);
        });

        stream.Progressed += OnProgress;
        stream.Failed += OnFailed;
        entry.Unwatch = () =>
        {
            stream.Progressed -= OnProgress;
            stream.Failed -= OnFailed;
        };
        OnProgress(stream.Percent);
        if (stream.Failure is { } failure) OnFailed(failure);
    }

    private int JellyfinBlockChunks(Entry entry) => entry.File.ChunkCount > _largeFileThreshold
        ? Math.Min(LargeJellyfinBlockChunks, Math.Max(1, _cache.Capacity / 8))
        : Math.Min(DefaultJellyfinBlockChunks, Math.Max(1, _cache.Capacity / 4));

    // fetches aligned multi-chunk ranges from Jellyfin so high-bitrate streams avoid per-chunk HTTP overhead
    private async Task<byte[]> FetchJellyfinChunkAsync(
        Entry entry,
        JellyfinServerProfile profile,
        JellyfinRef jellyfin,
        int index,
        int version)
    {
        var blockChunks = JellyfinBlockChunks(entry);
        var blockStart = (index / blockChunks) * blockChunks;
        var blockEnd = Math.Min(entry.File.ChunkCount - 1, blockStart + blockChunks - 1);
        var pending = entry.JellyfinBlocks.GetOrAdd(blockStart,
            b => new Lazy<Task<byte[]>>(() => FetchJellyfinBlockAsync(entry, profile, jellyfin, b, blockEnd, version)));
        var blockBytes = await pending.Value;
        var offset = (index - blockStart) * entry.File.ChunkSize;
        var length = entry.File.LengthOf(index);
        var slice = new byte[length];
        Buffer.BlockCopy(blockBytes, offset, slice, 0, length);
        return slice;
    }

    private async Task<byte[]> FetchJellyfinBlockAsync(
        Entry entry,
        JellyfinServerProfile profile,
        JellyfinRef jellyfin,
        int blockStart,
        int blockEnd,
        int version)
    {
        try
        {
            var startByte = (long)blockStart * entry.File.ChunkSize;
            var endByte = Math.Min(entry.File.Size - 1, (long)(blockEnd + 1) * entry.File.ChunkSize - 1);
            var started = Environment.TickCount64;
            byte[] blockBytes;
            try
            {
                blockBytes = await JellyfinClient.FetchRangeAsync(
                    profile, _jellyfinDeviceId, jellyfin, entry.File.Extension,
                    startByte, endByte, entry.Stop.Token);
                entry.Stats.RecordSuccess(blockBytes.Length, Environment.TickCount64 - started, Environment.TickCount64);
            }
            catch (OperationCanceledException) when (!entry.Stop.IsCancellationRequested)
            {
                entry.Stats.RecordTimeout();
                throw new IOException("Jellyfin stream timed out.");
            }
            catch (Exception ex) when (ex is JellyfinAccessException or IOException)
            {
                entry.Stats.RecordFailure();
                throw;
            }

            var offset = 0;
            var wroteFirst = false;
            for (var c = blockStart; c <= blockEnd; c++)
            {
                var len = entry.File.LengthOf(c);
                var chunk = new byte[len];
                Buffer.BlockCopy(blockBytes, offset, chunk, 0, len);
                offset += len;

                Guid evicted;
                lock (_trimGate)
                {
                    if (version != entry.CacheVersion || _cache.Contains(entry.File.FileId, c))
                    {
                        continue;
                    }

                    evicted = _cache.Write(entry.File, c, chunk, entry.Stop.Token, IsProtectedChunk);
                }

                if (c == 0) wroteFirst = true;
                if (evicted != Guid.Empty && evicted != entry.File.FileId && _files.TryGetValue(evicted, out var old))
                {
                    Report(old, false);
                }
            }

            Report(entry, wroteFirst);
            NotifyActiveCacheChanged(entry, force: wroteFirst || _cache.Count(entry.File.FileId) == entry.File.ChunkCount);
            return blockBytes;
        }
        finally
        {
            entry.JellyfinBlocks.TryRemove(blockStart, out _);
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

    private void NotifyActiveCacheChanged(Entry entry, bool force)
    {
        if (!ReferenceEquals(entry, _activeEntry))
        {
            return;
        }

        var now = Environment.TickCount64;
        var last = Volatile.Read(ref entry.LastActiveNotifyMs);
        if (!force && now - last < 250)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref entry.LastActiveNotifyMs, now, last) == last || force)
        {
            Post(() =>
            {
                if (!entry.Stop.IsCancellationRequested)
                {
                    ActiveCacheChanged?.Invoke(entry.File.FileId);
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
            entry.Unwatch?.Invoke();
            LinkImport.Discard(entry.Local);
        }

        foreach (var item in _offered.Values) LinkImport.Discard(item);
        _offered.Clear();
        _offeredJellyfin.Clear();
        _files.Clear();
        _cache.Dispose();
    }

    /// <summary>One local original or remote cache entry, valid only while queued.</summary>
    private sealed class Entry(Guid trackId, MediaOffer file, Guid uploaderId, LocalTrack? local, MediaPeer? peer,
        JellyfinServerProfile? jellyfin)
    {
        private JellyfinServerProfile? _activeJellyfin = jellyfin;

        public Guid TrackId { get; } = trackId;
        public MediaOffer File { get; } = file;
        public Guid UploaderId { get; } = uploaderId;
        public LocalTrack? Local { get; } = local;
        public MediaPeer? Peer { get; } = peer;
        public JellyfinServerProfile? ActiveJellyfin => Volatile.Read(ref _activeJellyfin);
        public void DisableJellyfin() => Volatile.Write(ref _activeJellyfin, null);
        public CancellationTokenSource Stop { get; } = new();
        public ConcurrentDictionary<int, Lazy<Task<byte[]>>> Fetches { get; } = new();
        public ConcurrentDictionary<int, Lazy<Task<byte[]>>> JellyfinBlocks { get; } = new();
        public TransferStats Stats { get; } = new();
        public SemaphoreSlim CursorMoved { get; } = new(0, 1);
        public int Cursor;
        public int CacheVersion;
        public int Percent;
        public int DisplayedPercent;
        public long LastActiveNotifyMs;
        public Action? Unwatch;

        private readonly object _anchorGate = new();
        private int _playerAnchor = -1;
        private int _candidateChunk = -1;
        private int _candidateStreak;
        private bool _preserveAnchorOnPrepare;

        public int PlayerAnchor => Volatile.Read(ref _playerAnchor);

        public void SetCursor(int index)
        {
            var clamped = Math.Clamp(index, 0, Math.Max(0, File.ChunkCount - 1));
            if (Interlocked.Exchange(ref Cursor, clamped) != clamped && CursorMoved.CurrentCount == 0)
            {
                try { CursorMoved.Release(); } catch (SemaphoreFullException) { }
            }
        }

        // marks the next PrepareAsync as a same-position resume so it keeps the real player anchor
        public void MarkResumePreserveAnchor()
        {
            lock (_anchorGate)
            {
                _preserveAnchorOnPrepare = _playerAnchor >= 0;
            }
        }

        // returns the preserved player anchor once for a resume PrepareAsync, or -1 for seeks/starts
        public int ConsumePrepareAnchor()
        {
            lock (_anchorGate)
            {
                if (!_preserveAnchorOnPrepare)
                {
                    return -1;
                }

                _preserveAnchorOnPrepare = false;
                return _playerAnchor;
            }
        }

        // clears the tracked player read anchor without moving the prefetch cursor
        public void ClearPlayerAnchor()
        {
            lock (_anchorGate)
            {
                Volatile.Write(ref _playerAnchor, -1);
                _candidateChunk = -1;
                _candidateStreak = 0;
                _preserveAnchorOnPrepare = false;
            }
        }

        // clears the player read anchor on track change or seek and falls back to the linear cursor estimate
        public void ResetPlayerAnchor(int cursorIndex)
        {
            ClearPlayerAnchor();
            SetCursor(cursorIndex);
        }

        // tracks the player's actual sequential read position without letting one-off container index reads hijack it
        public void RecordPlayerRead(int index)
        {
            var maxIndex = Math.Max(0, File.ChunkCount - 1);
            var clamped = Math.Clamp(index, 0, maxIndex);
            var newCursor = -1;

            lock (_anchorGate)
            {
                if (File.ChunkCount <= 3)
                {
                    Volatile.Write(ref _playerAnchor, clamped);
                    _candidateChunk = -1;
                    _candidateStreak = 0;
                    newCursor = clamped;
                }
                else if (_playerAnchor >= 0)
                {
                    // sequential or small local step around the established player anchor
                    if (clamped >= _playerAnchor - 4 && clamped <= _playerAnchor + 16)
                    {
                        Volatile.Write(ref _playerAnchor, clamped);
                        _candidateChunk = -1;
                        _candidateStreak = 0;
                        newCursor = clamped;
                    }
                    else
                    {
                        // far-away read (container index, header probe, or seek): require 3 sequential chunks
                        if (_candidateChunk >= 0 && clamped >= _candidateChunk && clamped <= _candidateChunk + 2)
                        {
                            if (clamped > _candidateChunk)
                            {
                                _candidateChunk = clamped;
                                _candidateStreak++;
                            }
                        }
                        else
                        {
                            _candidateChunk = clamped;
                            _candidateStreak = 1;
                        }

                        if (_candidateStreak >= 3)
                        {
                            Volatile.Write(ref _playerAnchor, clamped);
                            _candidateChunk = -1;
                            _candidateStreak = 0;
                            newCursor = clamped;
                        }
                    }
                }
                else
                {
                    // startup or post-seek: accept reads near the linear cursor immediately, or confirm 3 sequential reads elsewhere
                    var cursor = Volatile.Read(ref Cursor);
                    if (clamped >= cursor - 2 && clamped <= cursor + 8)
                    {
                        Volatile.Write(ref _playerAnchor, clamped);
                        _candidateChunk = -1;
                        _candidateStreak = 0;
                        newCursor = clamped;
                    }
                    else
                    {
                        if (_candidateChunk >= 0 && clamped >= _candidateChunk && clamped <= _candidateChunk + 2)
                        {
                            if (clamped > _candidateChunk)
                            {
                                _candidateChunk = clamped;
                                _candidateStreak++;
                            }
                        }
                        else
                        {
                            _candidateChunk = clamped;
                            _candidateStreak = 1;
                        }

                        if (_candidateStreak >= 3)
                        {
                            Volatile.Write(ref _playerAnchor, clamped);
                            _candidateChunk = -1;
                            _candidateStreak = 0;
                            newCursor = clamped;
                        }
                    }
                }
            }

            if (newCursor >= 0)
            {
                SetCursor(newCursor);
            }
        }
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
