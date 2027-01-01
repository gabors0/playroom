using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Threading.Channels;
using playroom.Models;
using playroom.Services;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Exercises the real proxy and cache with a sender that deliberately stalls one chunk.</summary>
internal static class StreamingChecks
{
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(5),
    };

    public static async Task PlayBeforeCompletionAsync(string path)
    {
        var data = await File.ReadAllBytesAsync(path);
        var offer = new MediaOffer(Guid.NewGuid(), data.Length, ".wav", AudioMetadataReader.Read(path));
        var track = new RoomTrack(Guid.NewGuid(), offer, Guid.NewGuid(), "sender");
        using var media = new RoomMedia(Guid.NewGuid(), hosting: false);
        var transport = new StallingSender(data, holdIndex: 10);
        using var peer = new MediaPeer(transport, media);
        var reader = peer.ReceiveControlAsync();
        var complete = false;
        media.Progress += (_, value, _) => complete = value == 100;
        media.Apply(new(Queue: [track]), _ => peer);
        using var player = new LibVlcMediaPlayer();
        Check(player.Play(media.Source(offer.FileId)), "LibVLC opened progressive stream");
        try
        {
            await Until(() => transport.Held is not null && player.IsPlaying &&
                player.Position.TotalMilliseconds > 200 && !complete, "LibVLC advancing with an outstanding chunk");
        }
        finally
        {
            if (transport.Held is not null)
            {
                transport.Release();
            }
        }

        await Until(() => complete, "background download finished during playback");
        player.Stop();
        transport.Control();
        await reader.WaitAsync(TimeSpan.FromSeconds(3));
    }

    public static async Task RunAsync()
    {
        const int block = MediaOffer.BlockSize;
        var original = new byte[block * 7 + 211];
        new Random(42).NextBytes(original);
        var file = new MediaOffer(Guid.NewGuid(), original.Length, ".wav",
            new TrackMetadata("test", null, null, TimeSpan.FromSeconds(10), "test.wav"));
        var track = new RoomTrack(Guid.NewGuid(), file, Guid.NewGuid(), "sender");
        using var media = new RoomMedia(Guid.NewGuid(), hosting: false);
        var transport = new StallingSender(original);
        using var peer = new MediaPeer(transport, media);
        var reader = peer.ReceiveControlAsync();
        var percent = 0;
        media.Progress += (_, value, _) => percent = value;
        media.Apply(new(Queue: [track]), _ => peer);
        var url = media.Source(file.FileId).Location;
        await Until(() => transport.Held is not null, "third chunk deliberately held back");
        var path = media.CachePath;
        Check(path is not null && File.Exists(path) && percent < 100, "partial download in app cache");

        using var head = await Http.SendAsync(new HttpRequestMessage(HttpMethod.Head, url));
        Check(head.StatusCode == HttpStatusCode.OK && head.Content.Headers.ContentLength == original.Length &&
              head.Headers.AcceptRanges.Contains("bytes") && head.Content.Headers.ContentType?.MediaType == "audio/wav",
              "HEAD reports length, range support and content type");

        using var response = await GetRangeAsync(url, block - 20, block + 41);
        var slice = await response.Content.ReadAsByteArrayAsync();
        Check(response.StatusCode == HttpStatusCode.PartialContent &&
              response.Content.Headers.ContentRange?.ToString() == $"bytes {block - 20}-{block + 41}/{original.Length}" &&
              slice.SequenceEqual(original[(block - 20)..(block + 42)]) && percent < 100,
              "bytes cross a chunk boundary before the full download");

        using var suffix = await GetRangeAsync(url, null, 25);
        using var tail = await GetRangeAsync(url, original.Length - 25, null);
        Check((await suffix.Content.ReadAsByteArrayAsync()).SequenceEqual(original[^25..]) &&
              (await tail.Content.ReadAsByteArrayAsync()).SequenceEqual(original[^25..]) &&
              transport.Requests[7] == 1, "seek to uncached tail and replay from disk");

        using var invalid = await GetRangeAsync(url, original.Length, null);
        Check(invalid.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable &&
              invalid.Content.Headers.ContentRange?.ToString() == $"bytes */{original.Length}", "HTTP 416 past end");
        var sync = new PlaybackSync(new RoomClock(), media.PrepareAsync);
        var duration = file.Metadata.Duration;
        using var cancel = new CancellationTokenSource();
        var buffered = new Playback(track.Id, true, 3000, sync.NowMs);
        var stale = sync.PrepareAsync(buffered, duration, cancel.Token);
        await Task.Delay(50);
        Check(!stale.IsCompleted, "missing target delays a mid-track start");
        cancel.Cancel();
        try
        {
            await stale;
            throw new InvalidOperationException("Superseded preparation completed.");
        }
        catch (OperationCanceledException)
        {
        }

        var later = new Playback(track.Id, true, 8000, sync.NowMs);
        await sync.PrepareAsync(later, duration, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        Check(transport.Requests.ContainsKey(5) && !transport.Requests.ContainsKey(4),
            "uncached seek prioritizes the target range past a stalled download");
        buffered = buffered with { AtMs = sync.NowMs };
        var late = sync.PrepareAsync(buffered, duration, CancellationToken.None);
        await Task.Delay(850);
        Check(!late.IsCompleted, "mid-track buffer held beyond the drift threshold");
        var pending = GetRangeAsync(url, block * 2, block * 2 + 5);
        transport.Release();
        var caughtUp = await late.WaitAsync(TimeSpan.FromSeconds(2));
        Check(caughtUp >= 3800 && Math.Abs(caughtUp - buffered.PositionAt(sync.NowMs)) < 100,
            "buffered start catches up to the moving host timeline");
        using var awaited = await pending;
        Check(awaited.StatusCode == HttpStatusCode.PartialContent && transport.Requests[2] == 1,
            "prefetch and demand share one chunk request");
        await Until(() => percent == 100, "cache completion");
        Check((await Http.GetByteArrayAsync(url)).SequenceEqual(original) &&
              transport.Requests.Values.All(n => n == 1), "full GET is byte-identical with no repeat transfers");
        media.Apply(new(Queue: []), _ => peer);
        using var gone = await Http.GetAsync(url);
        Check(gone.StatusCode == HttpStatusCode.NotFound && !File.Exists(path), "queue removal releases cache and URL");
        transport.Control();
        await reader.WaitAsync(TimeSpan.FromSeconds(3));

        using var small = new ChunkCache(2);
        for (var i = 0; i < 3; i++)
        {
            small.Write(file, i, original[(block * i)..(block * (i + 1))], CancellationToken.None);
        }

        Check(small.Count(file.FileId) == 2 && small.Read(file, 0) is null &&
              small.Read(file, 2)!.SequenceEqual(original[(2 * block)..(3 * block)]),
              "bounded cache evicts old chunks without corrupting new ones");

        await CheckUnavailableNextTrackAsync(track, original);
        await CheckExplicitSyncAsync(track, original);
        await CheckExplicitSyncConcurrencyAsync(track, original);
        await CheckLargePausedRecoveryAndParallelismAsync();
        await CheckOutboundLimitsLatencyAndLargeSyncNowAsync();
    }

    private static async Task CheckExplicitSyncConcurrencyAsync(RoomTrack template, byte[] original)
    {
        var memberId = Guid.NewGuid();
        var localOffer1 = template.File with { FileId = Guid.NewGuid() };
        var localOffer2 = template.File with { FileId = Guid.NewGuid() };
        var local1 = new RoomTrack(Guid.NewGuid(), localOffer1, memberId, "local");
        var local2 = new RoomTrack(Guid.NewGuid(), localOffer2, memberId, "local");
        var remoteTarget = template with { Id = Guid.NewGuid(), File = template.File with { FileId = Guid.NewGuid() } };
        var cancelTarget = template with { Id = Guid.NewGuid(), File = template.File with { FileId = Guid.NewGuid() } };

        using var media = new RoomMedia(memberId, hosting: false);
        media.Register([
            new LocalTrack("unused-1.wav", localOffer1, DateTime.UnixEpoch),
            new LocalTrack("unused-2.wav", localOffer2, DateTime.UnixEpoch),
        ]);
        var sender = new DelayedSender(original, TimeSpan.FromMilliseconds(50));
        using var peer = new MediaPeer(sender, media);
        var reader = peer.ReceiveControlAsync();
        var complete = false;
        media.Progress += (id, value, _) => complete |= id == remoteTarget.File.FileId && value == 100;
        media.Apply(new(Queue: [local1, local2, remoteTarget]), _ => peer);

        Check(media.SyncNow(remoteTarget.File.FileId), "delayed explicit sync started");
        await Until(() => complete, "delayed explicit sync cached all chunks");
        Check(sender.MaxConcurrent == 2,
            $"explicit sync overlapped 2 fetches without exceeding the limit (max {sender.MaxConcurrent})");
        Check(sender.TotalRequests == remoteTarget.File.ChunkCount,
            "every chunk fetched exactly once during 2-way explicit sync");
        Check((await Http.GetByteArrayAsync(media.Source(remoteTarget.File.FileId).Location)).SequenceEqual(original),
            "2-way explicit sync cached exact file bytes");

        // verify removal while 2 fetches overlap cancels cleanly without exceeding concurrency
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sender.HoldAll = barrier;
        media.Apply(new(Queue: [local1, local2, remoteTarget, cancelTarget]), _ => peer);
        Check(media.SyncNow(cancelTarget.File.FileId), "explicit sync started for concurrent removal check");
        await Until(() => sender.Active == 2, "two explicit fetches simultaneously in flight");
        await Task.Delay(50);
        Check(sender.MaxConcurrent == 2 && sender.Active == 2,
            "explicit sync stays capped at 2 concurrent fetches while delayed");
        media.Apply(new(Queue: [local1, local2, remoteTarget]), _ => peer);
        Check(!media.CanSync(cancelTarget.File.FileId), "removing track cancels 2-way explicit sync");
        barrier.TrySetResult();

        sender.Control();
        await reader.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private static async Task CheckExplicitSyncAsync(RoomTrack first, byte[] original)
    {
        var second = first with { Id = Guid.NewGuid(), File = first.File with { FileId = Guid.NewGuid() } };
        var third = first with { Id = Guid.NewGuid(), File = first.File with { FileId = Guid.NewGuid() } };
        var fourth = first with { Id = Guid.NewGuid(), File = first.File with { FileId = Guid.NewGuid() } };
        using var media = new RoomMedia(Guid.NewGuid(), hosting: false);
        var sender = new StallingSender(original, holdIndex: 1) { HoldFileId = first.File.FileId };
        using var peer = new MediaPeer(sender, media);
        var reader = peer.ReceiveControlAsync();
        var thirdComplete = false;
        media.Progress += (id, value, _) => thirdComplete |= id == third.File.FileId && value == 100;
        media.Apply(new(Queue: [first, second, third, fourth]), _ => peer);

        await Until(() => sender.Held is not null, "ordinary prefetch stalled on first track");
        Check(media.CanSync(third.File.FileId) && !thirdComplete,
            "third track is neither current nor next and remains uncached while stopped");
        Check(media.SyncNow(third.File.FileId), "explicit sync starts downloading third track immediately");
        await Until(() => thirdComplete, "explicit sync downloads third track ahead of background prefetch");
        Check(!media.CanSync(third.File.FileId) && !media.SyncNow(third.File.FileId),
            "explicit sync reports nothing to do once fully cached");

        // verify removal stops an in-flight explicit download cleanly
        sender.HoldFileId = fourth.File.FileId;
        sender.Held = null;
        Check(media.SyncNow(fourth.File.FileId), "explicit sync starts on fourth track");
        await Until(() => sender.Held?.FileId == fourth.File.FileId, "fourth track chunk held in flight");
        media.Apply(new(Queue: [first, second, third]), _ => peer);
        Check(!media.CanSync(fourth.File.FileId), "removing track cancels its explicit sync");

        sender.Release();
        sender.Control();
        await reader.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private static async Task CheckLargePausedRecoveryAndParallelismAsync()
    {
        const int block = MediaOffer.BlockSize;
        // 1. Paused sole item > 256 MiB (300 MiB = 2400 chunks > 2048 threshold) must prefetch in parallel well past 12 chunks
        const int largeChunks = 2400;
        var largeOffer = new MediaOffer(Guid.NewGuid(), (long)largeChunks * block, ".mp4",
            new TrackMetadata("Large movie", null, null, TimeSpan.FromMinutes(60), "movie.mp4"));
        var largeTrack = new RoomTrack(Guid.NewGuid(), largeOffer, Guid.NewGuid(), "sender");
        using (var media = new RoomMedia(Guid.NewGuid(), hosting: false))
        {
            var sender = new SyntheticSender(largeOffer, replyDelayMs: 5);
            using var peer = new MediaPeer(sender, media);
            var reader = peer.ReceiveControlAsync();
            var percent = 0;
            media.Progress += (id, value, _) => { if (id == largeOffer.FileId) percent = value; };
            media.Apply(new(Queue: [largeTrack]), _ => peer);
            await Until(() => sender.Completed >= 64 && percent > 0,
                "paused sole >256 MiB item loads past 12 chunks");
            Check(sender.MaxInFlight >= 2,
                $"prefetch pipelines multiple chunks in parallel (maxInFlight={sender.MaxInFlight})");

            // paused seek to 50% (chunk 1200) must load ahead from the new paused position and warm the tail seek table
            var midMs = (long)TimeSpan.FromMinutes(30).TotalMilliseconds;
            media.Apply(new(Playback: new Playback(largeTrack.Id, false, midMs, Environment.TickCount64)), _ => peer);
            await media.PrepareAsync(largeTrack.Id, midMs, CancellationToken.None);
            await Until(() => media.IsChunkCached(largeOffer.FileId, largeChunks - 1),
                "PrepareAsync warms the tail seek-table chunk for remote videos");
            await Until(() => sender.CompletedAtOrAbove(1200) >= 40,
                "paused seek on >256 MiB item loads ahead from seek position");

            sender.Control();
            await reader.WaitAsync(TimeSpan.FromSeconds(3));
        }

        // 2. Transient failure while paused must recover automatically without user action
        var smallOffer = new MediaOffer(Guid.NewGuid(), 12L * block, ".mp4",
            new TrackMetadata("Transient test", null, null, TimeSpan.FromSeconds(30), "clip.mp4"));
        var smallTrack = new RoomTrack(Guid.NewGuid(), smallOffer, Guid.NewGuid(), "sender");
        using (var media = new RoomMedia(Guid.NewGuid(), hosting: false))
        {
            var sender = new SyntheticSender(smallOffer, failOnceIndex: 3);
            using var peer = new MediaPeer(sender, media);
            var reader = peer.ReceiveControlAsync();
            var percent = 0;
            media.Progress += (id, value, _) => { if (id == smallOffer.FileId) percent = value; };
            media.Apply(new(Queue: [smallTrack]), _ => peer);
            await Until(() => percent == 100,
                "paused track recovers after transient chunk failure");
            sender.Control();
            await reader.WaitAsync(TimeSpan.FromSeconds(3));
        }

        // 3. File larger than cache capacity advances to EOF without evicting header or playhead read-ahead
        const int oversizedChunks = 100;
        var oversizedOffer = new MediaOffer(Guid.NewGuid(), (long)oversizedChunks * block, ".mp4",
            new TrackMetadata("Oversized movie", null, null, TimeSpan.FromSeconds(100), "oversized.mp4"));
        var oversizedTrack = new RoomTrack(Guid.NewGuid(), oversizedOffer, Guid.NewGuid(), "sender");
        using (var media = new RoomMedia(Guid.NewGuid(), hosting: false,
            cacheCapacity: 64, largeFileThreshold: 32, readAheadChunks: 16))
        {
            var sender = new SyntheticSender(oversizedOffer);
            using var peer = new MediaPeer(sender, media);
            var reader = peer.ReceiveControlAsync();
            media.Apply(new(Queue: [oversizedTrack]), _ => peer);
            await Until(() => media.IsChunkCached(oversizedOffer.FileId, 16),
                "initial read-ahead fills 16 chunks ahead while paused");

            // advance playhead past cache capacity (64 chunks) all the way to EOF
            foreach (var cursor in new[] { 20, 40, 60, 75, 90 })
            {
                var posMs = cursor * 1000L;
                media.SetPositionHint(oversizedOffer.FileId, TimeSpan.FromMilliseconds(posMs),
                    oversizedOffer.Metadata.Duration);
                var expectedEnd = Math.Min(oversizedChunks - 1, cursor + 16);
                await Until(() => media.IsChunkCached(oversizedOffer.FileId, expectedEnd),
                    $"read-ahead reaches chunk {expectedEnd} from cursor {cursor}");
                Check(media.IsChunkCached(oversizedOffer.FileId, 0) &&
                      media.IsChunkCached(oversizedOffer.FileId, 1) &&
                      Enumerable.Range(cursor, expectedEnd - cursor + 1)
                          .All(idx => media.IsChunkCached(oversizedOffer.FileId, idx)),
                    $"header and read-ahead [{cursor}..{expectedEnd}] preserved after eviction");
            }

            sender.Control();
            await reader.WaitAsync(TimeSpan.FromSeconds(3));
        }

        // 4. Demand reads stay unblocked even when background prefetch slots are stalled
        var demandOffer = new MediaOffer(Guid.NewGuid(), 40L * block, ".mp4",
            new TrackMetadata("Demand priority", null, null, TimeSpan.FromSeconds(40), "demand.mp4"));
        var demandTrack = new RoomTrack(Guid.NewGuid(), demandOffer, Guid.NewGuid(), "sender");
        using (var media = new RoomMedia(Guid.NewGuid(), hosting: false))
        {
            var sender = new SyntheticSender(demandOffer, holdIndices: [2, 3, 4, 5]);
            using var peer = new MediaPeer(sender, media);
            var reader = peer.ReceiveControlAsync();
            media.Apply(new(Queue: [demandTrack]), _ => peer);
            await Until(() => sender.HeldCount >= 2, "prefetch saturates stalled chunks");

            var url = media.Source(demandOffer.FileId).Location;
            using var resp = await GetRangeAsync(url, 20L * block, 20L * block + 15);
            var payload = await resp.Content.ReadAsByteArrayAsync();
            Check(resp.StatusCode == HttpStatusCode.PartialContent && payload.Length == 16 && payload[0] == 20,
                "demand read completes immediately while prefetch is stalled");

            sender.ReleaseAll();
            sender.Control();
            await reader.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    private static async Task CheckOutboundLimitsLatencyAndLargeSyncNowAsync()
    {
        const int block = MediaOffer.BlockSize;

        // 1. Prefetch + Sync now share the 4-slot background limit, and total outbound (with demand) never exceeds 6
        var trackA = new RoomTrack(Guid.NewGuid(),
            new MediaOffer(Guid.NewGuid(), 40L * block, ".mp4",
                new TrackMetadata("Active A", null, null, TimeSpan.FromSeconds(40), "a.mp4")),
            Guid.NewGuid(), "sender");
        var trackB = new RoomTrack(Guid.NewGuid(),
            new MediaOffer(Guid.NewGuid(), 40L * block, ".mp4",
                new TrackMetadata("Next B", null, null, TimeSpan.FromSeconds(40), "b.mp4")),
            Guid.NewGuid(), "sender");
        var trackC = new RoomTrack(Guid.NewGuid(),
            new MediaOffer(Guid.NewGuid(), 40L * block, ".mp4",
                new TrackMetadata("Explicit C", null, null, TimeSpan.FromSeconds(40), "c.mp4")),
            Guid.NewGuid(), "sender");

        using (var media = new RoomMedia(Guid.NewGuid(), hosting: false))
        {
            var sender = new MultiOfferSender([trackA.File, trackB.File, trackC.File], replyDelayMs: 40);
            using var peer = new MediaPeer(sender, media);
            var reader = peer.ReceiveControlAsync();
            media.Apply(new(Queue: [trackA, trackB, trackC]), _ => peer);
            Check(media.SyncNow(trackC.File.FileId), "Sync now started on third track alongside active prefetch");

            // let background prefetch + Sync now overlap for a sustained window
            await Until(() => sender.CompletedFor(trackA.File.FileId) >= 12 &&
                              sender.CompletedFor(trackC.File.FileId) >= 6,
                "prefetch and Sync now both made progress concurrently");
            Check(sender.MaxInFlight <= MediaPeer.MaxBackgroundOutbound,
                $"background prefetch + Sync now stayed within {MediaPeer.MaxBackgroundOutbound} slots (max={sender.MaxInFlight})");

            // fire 4 simultaneous demand reads while background work is active -> total must stay <= 6
            var urlA = media.Source(trackA.File.FileId).Location;
            var demandTasks = new[] { 30, 31, 32, 33 }
                .Select(i => GetRangeAsync(urlA, (long)i * block, (long)i * block + 15))
                .ToArray();
            var responses = await Task.WhenAll(demandTasks);
            foreach (var resp in responses)
            {
                Check(resp.StatusCode == HttpStatusCode.PartialContent, "concurrent demand read succeeded");
                resp.Dispose();
            }

            Check(sender.MaxInFlight <= MediaPeer.MaxOutbound,
                $"total outbound with prefetch + Sync now + demand never exceeded {MediaPeer.MaxOutbound} (max={sender.MaxInFlight})");

            sender.Control();
            await reader.WaitAsync(TimeSpan.FromSeconds(3));
        }

        // 2. Latency measures the request itself, not waiting for a background slot
        var holdOffer = new MediaOffer(Guid.NewGuid(), 20L * block, ".mp4",
            new TrackMetadata("Held", null, null, TimeSpan.FromSeconds(20), "held.mp4"));
        var spacerOffer = new MediaOffer(Guid.NewGuid(), 4L * block, ".mp4",
            new TrackMetadata("Spacer", null, null, TimeSpan.FromSeconds(4), "spacer.mp4"));
        var waitOffer = new MediaOffer(Guid.NewGuid(), 4L * block, ".mp4",
            new TrackMetadata("Queued", null, null, TimeSpan.FromSeconds(4), "queued.mp4"));
        var memberId = Guid.NewGuid();
        var holdTrack = new RoomTrack(Guid.NewGuid(), holdOffer, Guid.NewGuid(), "sender");
        var spacerTrack = new RoomTrack(Guid.NewGuid(), spacerOffer, memberId, "local");
        var waitTrack = new RoomTrack(Guid.NewGuid(), waitOffer, Guid.NewGuid(), "sender");
        using (var media = new RoomMedia(memberId, hosting: false))
        {
            media.Register([new LocalTrack("unused-spacer.mp4", spacerOffer, DateTime.UnixEpoch)]);
            // hold chunks 10..13 so slow-start reaches window 4 before saturating all 4 background slots
            var sender = new MultiOfferSender([holdOffer, waitOffer], replyDelayMs: 10);
            sender.Hold(holdOffer.FileId, [10, 11, 12, 13]);
            using var peer = new MediaPeer(sender, media);
            var reader = peer.ReceiveControlAsync();
            // saturate all 4 background slots with held prefetch chunks on holdTrack while waitTrack sits uncached
            media.Apply(new(Queue: [holdTrack, spacerTrack, waitTrack]), _ => peer);
            await Until(() => sender.HeldCount == 4, "prefetch saturated all 4 background slots");

            // queue Sync now while all 4 background slots are saturated for 250 ms
            Check(media.SyncNow(waitOffer.FileId), "Sync now queued while background slots are full");
            await Task.Delay(250);
            sender.ReleaseAll();
            await Until(() => media.GetTransferSnapshot(waitOffer.FileId)?.CachedPercent == 100,
                "queued Sync now completed after slots freed");
            var snap = media.GetTransferSnapshot(waitOffer.FileId)!;
            Check(snap.LastLatencyMs is <= 150 && snap.RecentLatencyMs is <= 150,
                $"fetch latency excludes 250ms slot wait (recent={snap.RecentLatencyMs}ms, last={snap.LastLatencyMs}ms)");

            sender.Control();
            await reader.WaitAsync(TimeSpan.FromSeconds(3));
        }

        // 3. Sync now on playing large video stays anchored to playhead and never evicts active read-ahead
        const int largeChunks = 100;
        var largeOffer = new MediaOffer(Guid.NewGuid(), (long)largeChunks * block, ".mp4",
            new TrackMetadata("Playing movie", null, null, TimeSpan.FromSeconds(100), "playing.mp4"));
        var largeTrack = new RoomTrack(Guid.NewGuid(), largeOffer, Guid.NewGuid(), "sender");
        using (var media = new RoomMedia(Guid.NewGuid(), hosting: false,
            cacheCapacity: 64, largeFileThreshold: 32, readAheadChunks: 16))
        {
            var sender = new MultiOfferSender([largeOffer], replyDelayMs: 5);
            using var peer = new MediaPeer(sender, media);
            var reader = peer.ReceiveControlAsync();
            media.Apply(new(
                Queue: [largeTrack],
                Playback: new Playback(largeTrack.Id, true, 30_000, Environment.TickCount64)), _ => peer);
            Check(media.SyncNow(largeOffer.FileId), "Sync now accepted on playing large video");
            await Until(() => media.IsChunkCached(largeOffer.FileId, 46),
                "read-ahead filled [30..46] for playing large video");
            await Task.Delay(150);

            var requested = sender.RequestedIndices(largeOffer.FileId);
            Check(requested.All(i => i < 2 || (i >= 30 && i <= 46)),
                $"Sync now on playing large video stayed inside header + [30..46] (min={requested.Min()}, max={requested.Max()})");
            Check(media.IsChunkCached(largeOffer.FileId, 0) &&
                  media.IsChunkCached(largeOffer.FileId, 1) &&
                  Enumerable.Range(30, 17).All(i => media.IsChunkCached(largeOffer.FileId, i)),
                "header and active read-ahead [30..46] were not evicted during Sync now");
            Check(!media.CanSync(largeOffer.FileId),
                "large video reports nothing more to sync once playhead window is cached");

            sender.Control();
            await reader.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    private static async Task CheckUnavailableNextTrackAsync(RoomTrack current, byte[] original)
    {
        var next = current with { Id = Guid.NewGuid(), File = current.File with { FileId = Guid.NewGuid() } };
        using var media = new RoomMedia(Guid.NewGuid(), hosting: false);
        var sender = new StallingSender(original, holdIndex: -1) { Unavailable = next.File.FileId };
        using var peer = new MediaPeer(sender, media);
        var reader = peer.ReceiveControlAsync();
        var complete = false;
        media.Progress += (id, value, _) => complete |= id == current.File.FileId && value == 100;
        media.Apply(new(Queue: [current, next]), _ => peer);
        await Until(() => complete && sender.UnavailableRequested,
            "a missing next track does not interrupt caching the current track");
        sender.Control();
        await reader.WaitAsync(TimeSpan.FromSeconds(3));
    }

    public static async Task CheckRelayAsync(Guid fileId, string code, string? service = null)
    {
        string? path;
        using (var receiver = service == null
                   ? await RoomSession.JoinAsync("Relay listener", "sample", code,
                       RoomAddress.DefaultPort, CancellationToken.None)
                   : await RoomSession.JoinInternetAsync("Relay listener", "sample", service, code,
                       CancellationToken.None))
        {
            receiver.Start();
            var source = receiver.Media.Source(fileId);
            using var response = await GetRangeAsync(source.Location, null, 10);
            Check(!source.IsLocalFile && response.StatusCode == HttpStatusCode.PartialContent &&
                  (await response.Content.ReadAsByteArrayAsync()).SequenceEqual("relay test"u8.ToArray()),
                  "third listener received the uploader's exact bytes via the host");
            path = receiver.Media.CachePath;
            Check(path is not null && File.Exists(path), "listener has an independent cache");
        }

        Check(!File.Exists(path), "leaving deletes the room cache");
    }

    public static async Task CheckUploaderExitAsync(string path)
    {
        using var host = RoomSession.Create("Owner", "Upload lifecycle", "", port: 0);
        RoomTrack[] queue = [];
        host.Updated += update => queue = update.Queue ?? queue;
        host.Start();
        using var uploader = await RoomSession.JoinAsync("Uploader", "", null, host.Port, CancellationToken.None);
        uploader.Start();

        var metadata = AudioMetadataReader.Read(path);
        var file = new FileInfo(path);
        LocalTrack Offer() => new(path, new MediaOffer(Guid.NewGuid(), file.Length, ".wav", metadata),
            file.LastWriteTimeUtc);
        var first = Offer();
        var rejected = false;
        uploader.Updated += update => rejected |= update.RejectedFiles?.Contains(first.Offer.FileId) == true;
        uploader.AddTracks([first]);
        await Until(() => rejected && queue.Length == 0, "unauthorized upload rejected without queuing a file");
        host.Request(new(RoomAction.SetRole, uploader.Welcome.MemberId, Role: RoomRole.Member));
        var second = Offer();
        var third = Offer();
        var cached = new HashSet<Guid>();
        host.Media.Progress += (id, percent, _) =>
        {
            if (percent == 100)
            {
                cached.Add(id);
            }
        };
        uploader.AddTracks([first, second, third]);
        await Until(() => queue.Length == 3 && cached.Contains(first.Offer.FileId) &&
            cached.Contains(second.Offer.FileId), "host cached current and next uploads");
        uploader.Dispose();
        await Until(() => queue.Length == 2 && queue[0].File.FileId == first.Offer.FileId &&
            queue[1].File.FileId == second.Offer.FileId,
            "uploader exit removes only incomplete uploads");

        using var newcomer = await RoomSession.JoinAsync("New listener", "", null, host.Port, CancellationToken.None);
        newcomer.Start();
        var source = newcomer.Media.Source(first.Offer.FileId);
        var bytes = await Http.GetByteArrayAsync(source.Location);
        var original = await File.ReadAllBytesAsync(path);
        Check(bytes.SequenceEqual(original), "host serves retained upload after sender exit");
    }

    private static async Task<HttpResponseMessage> GetRangeAsync(string url, long? from, long? to)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(from, to);
        return await Http.SendAsync(request);
    }

    /// <summary>Supplies known bytes out of order so a cache miss can never read a local original.</summary>
    private sealed class StallingSender(byte[] data, int holdIndex = 2) : IRoomTransport
    {
        private readonly Channel<RoomPacket> _replies = Channel.CreateUnbounded<RoomPacket>();
        public ConcurrentDictionary<int, int> Requests { get; } = new();
        public volatile ChunkRequest? Held;
        public Guid? HoldFileId { get; set; }
        public Guid? Unavailable { get; init; }
        public volatile bool UnavailableRequested;

        public Task SendAsync<T>(T message)
        {
            var request = ((RoomPacket)(object)message!).Request!;
            if (request.FileId == Unavailable)
            {
                UnavailableRequested = true;
                _replies.Writer.TryWrite(new(Data: new ChunkData(request.RequestId, null)));
                return Task.CompletedTask;
            }

            Requests.AddOrUpdate(request.Index, 1, (_, n) => n + 1);
            if (request.Index == holdIndex && (HoldFileId is null || request.FileId == HoldFileId))
            {
                Held = request;
            }
            else
            {
                Reply(request);
            }

            return Task.CompletedTask;
        }

        public void Release() => Reply(Held!);

        private void Reply(ChunkRequest request)
        {
            var offset = request.Index * MediaOffer.BlockSize;
            var bytes = data[offset..Math.Min(data.Length, offset + MediaOffer.BlockSize)];
            _replies.Writer.TryWrite(new(Data: new ChunkData(request.RequestId, bytes)));
        }

        public void Control() => _replies.Writer.TryWrite(new(Update: new RoomUpdate()));

        public async Task<T> ReceiveAsync<T>(CancellationToken cancellation = default) where T : class =>
            (T)(object)await _replies.Reader.ReadAsync(cancellation);

        public void Dispose() => _replies.Writer.TryComplete();
    }

    /// <summary>Replies to every chunk after a delay while recording peak concurrent in-flight fetches.</summary>
    private sealed class DelayedSender(byte[] data, TimeSpan delay) : IRoomTransport
    {
        private readonly Channel<RoomPacket> _replies = Channel.CreateUnbounded<RoomPacket>();
        private int _active;
        private int _maxConcurrent;
        private int _totalRequests;

        public int Active => Volatile.Read(ref _active);
        public int MaxConcurrent => Volatile.Read(ref _maxConcurrent);
        public int TotalRequests => Volatile.Read(ref _totalRequests);
        public TaskCompletionSource? HoldAll { get; set; }

        public Task SendAsync<T>(T message)
        {
            if (message is RoomPacket { Request: { } request })
            {
                var current = Interlocked.Increment(ref _active);
                Interlocked.Increment(ref _totalRequests);
                int observed;
                while (current > (observed = Volatile.Read(ref _maxConcurrent)))
                {
                    if (Interlocked.CompareExchange(ref _maxConcurrent, current, observed) == observed)
                    {
                        break;
                    }
                }

                var barrier = HoldAll;
                _ = Task.Run(async () =>
                {
                    if (barrier is not null)
                    {
                        await barrier.Task;
                    }
                    else
                    {
                        await Task.Delay(delay);
                    }

                    Interlocked.Decrement(ref _active);
                    var offset = request.Index * MediaOffer.BlockSize;
                    var bytes = data[offset..Math.Min(data.Length, offset + MediaOffer.BlockSize)];
                    _replies.Writer.TryWrite(new(Data: new ChunkData(request.RequestId, bytes)));
                });
            }

            return Task.CompletedTask;
        }

        public void Control() => _replies.Writer.TryWrite(new(Update: new RoomUpdate()));

        public async Task<T> ReceiveAsync<T>(CancellationToken cancellation = default) where T : class =>
            (T)(object)await _replies.Reader.ReadAsync(cancellation);

        public void Dispose() => _replies.Writer.TryComplete();
    }

    /// <summary>Generates deterministic chunks on the fly for large files without allocating full payloads.</summary>
    private sealed class SyntheticSender(MediaOffer offer, int replyDelayMs = 0, int failOnceIndex = -1,
        int[]? holdIndices = null) : IRoomTransport
    {
        private readonly Channel<RoomPacket> _replies = Channel.CreateUnbounded<RoomPacket>();
        private readonly ConcurrentDictionary<int, int> _completedIndices = new();
        private readonly ConcurrentBag<ChunkRequest> _held = new();
        private readonly HashSet<int> _holdSet = holdIndices is null ? [] : [.. holdIndices];
        private int _inFlight;
        private int _maxInFlight;
        private int _completed;
        private int _failedOnce;
        public int HeldCount => _held.Count;
        public int MaxInFlight => Volatile.Read(ref _maxInFlight);
        public int Completed => Volatile.Read(ref _completed);

        public int CompletedAtOrAbove(int minIndex) => _completedIndices.Keys.Count(i => i >= minIndex);

        public Task SendAsync<T>(T message)
        {
            var request = ((RoomPacket)(object)message!).Request!;
            var current = Interlocked.Increment(ref _inFlight);
            while (true)
            {
                var seen = Volatile.Read(ref _maxInFlight);
                if (current <= seen || Interlocked.CompareExchange(ref _maxInFlight, current, seen) == seen)
                    break;
            }

            if (_holdSet.Contains(request.Index))
            {
                _held.Add(request);
                return Task.CompletedTask;
            }

            if (request.Index == failOnceIndex && Interlocked.Exchange(ref _failedOnce, 1) == 0)
            {
                Interlocked.Decrement(ref _inFlight);
                _replies.Writer.TryWrite(new(Data: new ChunkData(request.RequestId, null)));
                return Task.CompletedTask;
            }

            _ = Task.Run(async () =>
            {
                if (replyDelayMs > 0) await Task.Delay(replyDelayMs);
                Reply(request);
            });
            return Task.CompletedTask;
        }

        public void ReleaseAll()
        {
            while (_held.TryTake(out var held))
            {
                Reply(held);
            }
        }

        private void Reply(ChunkRequest request)
        {
            Interlocked.Decrement(ref _inFlight);
            var len = offer.LengthOf(request.Index);
            var bytes = new byte[len];
            if (len > 0) bytes[0] = (byte)(request.Index & 0xFF);
            _completedIndices[request.Index] = 1;
            Interlocked.Increment(ref _completed);
            _replies.Writer.TryWrite(new(Data: new ChunkData(request.RequestId, bytes)));
        }

        public void Control() => _replies.Writer.TryWrite(new(Update: new RoomUpdate()));

        public async Task<T> ReceiveAsync<T>(CancellationToken cancellation = default) where T : class =>
            (T)(object)await _replies.Reader.ReadAsync(cancellation);

        public void Dispose() => _replies.Writer.TryComplete();
    }

    /// <summary>Multi-file synthetic sender tracking peak concurrency, per-file requests and optional holds.</summary>
    private sealed class MultiOfferSender(MediaOffer[] offers, int replyDelayMs = 0) : IRoomTransport
    {
        private readonly Dictionary<Guid, MediaOffer> _offers = offers.ToDictionary(o => o.FileId);
        private readonly Channel<RoomPacket> _replies = Channel.CreateUnbounded<RoomPacket>();
        private readonly ConcurrentDictionary<Guid, ConcurrentBag<int>> _requested = new();
        private readonly ConcurrentDictionary<Guid, int> _completedByFile = new();
        private readonly ConcurrentDictionary<(Guid, int), byte> _holdSet = new();
        private readonly ConcurrentBag<ChunkRequest> _held = new();
        private int _inFlight;
        private int _maxInFlight;

        public int MaxInFlight => Volatile.Read(ref _maxInFlight);
        public int HeldCount => _held.Count;

        public void Hold(Guid fileId, IEnumerable<int> indices)
        {
            foreach (var index in indices)
            {
                _holdSet[(fileId, index)] = 1;
            }
        }

        public int CompletedFor(Guid fileId) => _completedByFile.GetValueOrDefault(fileId);

        public int[] RequestedIndices(Guid fileId) =>
            _requested.TryGetValue(fileId, out var bag) ? bag.ToArray() : [];

        public Task SendAsync<T>(T message)
        {
            if (message is not RoomPacket { Request: { } request })
            {
                return Task.CompletedTask;
            }

            _requested.GetOrAdd(request.FileId, _ => []).Add(request.Index);
            var current = Interlocked.Increment(ref _inFlight);
            while (true)
            {
                var seen = Volatile.Read(ref _maxInFlight);
                if (current <= seen || Interlocked.CompareExchange(ref _maxInFlight, current, seen) == seen)
                {
                    break;
                }
            }

            if (_holdSet.ContainsKey((request.FileId, request.Index)))
            {
                _held.Add(request);
                return Task.CompletedTask;
            }

            _ = Task.Run(async () =>
            {
                if (replyDelayMs > 0)
                {
                    await Task.Delay(replyDelayMs);
                }

                Reply(request);
            });
            return Task.CompletedTask;
        }

        public void ReleaseAll()
        {
            _holdSet.Clear();
            while (_held.TryTake(out var held))
            {
                Reply(held);
            }
        }

        private void Reply(ChunkRequest request)
        {
            Interlocked.Decrement(ref _inFlight);
            var offer = _offers[request.FileId];
            var len = offer.LengthOf(request.Index);
            var bytes = new byte[len];
            if (len > 0)
            {
                bytes[0] = (byte)(request.Index & 0xFF);
            }

            _completedByFile.AddOrUpdate(request.FileId, 1, (_, n) => n + 1);
            _replies.Writer.TryWrite(new(Data: new ChunkData(request.RequestId, bytes)));
        }

        public void Control() => _replies.Writer.TryWrite(new(Update: new RoomUpdate()));

        public async Task<T> ReceiveAsync<T>(CancellationToken cancellation = default) where T : class =>
            (T)(object)await _replies.Reader.ReadAsync(cancellation);

        public void Dispose() => _replies.Writer.TryComplete();
    }
}
