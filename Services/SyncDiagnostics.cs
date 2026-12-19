using System;
using System.Globalization;
using System.Text;
using playroom.Models;

namespace playroom.Services;

/// <summary>Where chunks for a queued room item are fetched from.</summary>
internal enum TransferSourceKind
{
    Unknown,
    Local,
    FromHost,
    RelayedThroughHost,
    FromMember,
    Jellyfin,
}

/// <summary>One recorded local timeline realignment.</summary>
internal readonly record struct SyncCorrectionInfo(long DriftMs, long AtTickMs, bool Manual);

/// <summary>Snapshot of the most recent playback stall and transfer state when it began.</summary>
internal sealed record StallEventInfo(
    long AtTickMs,
    long PlaybackPositionMs,
    long DurationMs,
    bool IsActive,
    bool IsLocal,
    double BufferedAheadSeconds,
    long BufferedAheadBytes,
    bool IsReadAheadWindowFull,
    bool ReachedEnd,
    double RecentBytesPerSecond,
    long? FetchLatencyMs,
    int RecentFailures,
    int RecentTimeouts);

/// <summary>Aggregated stall history for the current item, recorded even while Sync details is closed.</summary>
internal sealed record StallSummary(
    int Count,
    long TotalStalledMs,
    bool IsCurrentlyStalled,
    StallEventInfo? LastStall)
{
    public static StallSummary Empty { get; } = new(0, 0, false, null);
}

/// <summary>Point-in-time playback alignment data for the inspected item.</summary>
internal sealed record PlaybackSyncSnapshot(
    bool IsCurrentTrack,
    bool HasTimeline,
    bool IsPlaying,
    bool IsPreparing,
    bool HasLoadedEngine,
    long? ExpectedPositionMs,
    long? LocalPositionMs,
    long? DriftMs,
    int CorrectionCount,
    SyncCorrectionInfo? LastCorrection,
    StallSummary? Stalls = null,
    int RecentAutoCorrectionCount = 0)
{
    public StallSummary EffectiveStalls => Stalls ?? StallSummary.Empty;

    public static PlaybackSyncSnapshot Empty { get; } = new(
        IsCurrentTrack: false,
        HasTimeline: false,
        IsPlaying: false,
        IsPreparing: false,
        HasLoadedEngine: false,
        ExpectedPositionMs: null,
        LocalPositionMs: null,
        DriftMs: null,
        CorrectionCount: 0,
        LastCorrection: null,
        Stalls: StallSummary.Empty);
}

/// <summary>Point-in-time transfer stats sampled from a fixed-size sliding window.</summary>
internal readonly record struct TransferStatsSnapshot(
    double RecentBytesPerSecond,
    long? RecentLatencyMs,
    long? LastLatencyMs,
    int Failures,
    int Timeouts,
    int RecentFailures = 0,
    int RecentTimeouts = 0);

/// <summary>Contiguous buffered-ahead estimate at the playhead.</summary>
internal readonly record struct BufferAheadInfo(
    double Seconds,
    long Bytes,
    bool IsWindowFull,
    bool ReachedEnd);

/// <summary>Point-in-time cache and transfer state for one room file.</summary>
internal sealed record TransferItemSnapshot(
    TransferSourceKind Source,
    long FileSizeBytes,
    long CachedBytes,
    int CachedPercent,
    double RecentBytesPerSecond,
    int PendingFetches,
    int TotalPendingFetches,
    long? RecentLatencyMs,
    long? LastLatencyMs,
    int Failures,
    int Timeouts,
    int RecentFailures = 0,
    int RecentTimeouts = 0,
    double BufferedAheadSeconds = 0,
    long BufferedAheadBytes = 0,
    bool IsReadAheadWindowFull = false,
    bool ReachedEnd = false,
    bool IsBufferShrinking = false);

/// <summary>Overall state shown as a color and a label in Sync details.</summary>
internal enum SyncStatusLevel
{
    Neutral,
    Good,
    Warning,
    Problem,
}

/// <summary>Plain-language diagnostic hint derived from live sync numbers.</summary>
internal readonly record struct SyncHint(string Text, SyncStatusLevel Level)
{
    public bool IsWarning => Level is SyncStatusLevel.Warning or SyncStatusLevel.Problem;
}

/// <summary>Privacy-safe snapshot of live sync, clock, transfer and media metrics.</summary>
internal sealed record SyncDetailsSnapshot(
    RoomConnectionKind ConnectionKind,
    bool IsHost,
    RoomRole Role,
    bool HasItem,
    bool IsCurrentItem,
    bool IsVideo,
    TimeSpan Duration,
    long? FileSizeBytes,
    PlaybackSyncSnapshot Playback,
    int ClockSampleCount,
    long? ClockLastRoundTripMs,
    long? ClockBestRoundTripMs,
    long ClockOffsetMs,
    TransferItemSnapshot? Transfer,
    long SampledAtTickMs,
    double UploadBytesPerSecond = 0,
    long UploadedBytes = 0)
{
    // hosts send to everyone, guests only once another member requested something from them
    public bool ShowUpload => IsHost || UploadedBytes > 0;
}

/// <summary>Fixed-size, lock-guarded transfer counters for recent speed, latency and errors.</summary>
internal sealed class TransferStats
{
    internal const long BucketMs = 500;
    internal const int BucketCount = 10;
    internal const long WindowMs = BucketMs * BucketCount;
    internal const long RecentErrorWindowMs = 30_000;
    private const int LatencyCapacity = 16;
    private const int ErrorHistoryCapacity = 32;

    private readonly object _gate = new();
    private readonly long[] _bucketStarts = new long[BucketCount];
    private readonly long[] _bucketBytes = new long[BucketCount];
    private readonly long[] _latencies = new long[LatencyCapacity];
    private readonly long[] _failureTicks = new long[ErrorHistoryCapacity];
    private readonly long[] _timeoutTicks = new long[ErrorHistoryCapacity];
    private int _latencyCursor;
    private int _latencyCount;
    private long _lastLatencyMs = -1;
    private int _failureCursor;
    private int _failureCount;
    private int _timeoutCursor;
    private int _timeoutCount;
    private int _failures;
    private int _timeouts;

    public void RecordSuccess(int bytes, long latencyMs, long nowMs)
    {
        if (bytes < 0)
        {
            return;
        }

        var clampedLatency = Math.Max(0, latencyMs);
        var bucketStart = (nowMs / BucketMs) * BucketMs;
        var slot = (int)((bucketStart / BucketMs) % BucketCount);
        if (slot < 0)
        {
            slot += BucketCount;
        }

        lock (_gate)
        {
            if (_bucketStarts[slot] != bucketStart)
            {
                _bucketStarts[slot] = bucketStart;
                _bucketBytes[slot] = 0;
            }

            _bucketBytes[slot] += bytes;
            _latencies[_latencyCursor] = clampedLatency;
            _latencyCursor = (_latencyCursor + 1) % LatencyCapacity;
            if (_latencyCount < LatencyCapacity)
            {
                _latencyCount++;
            }

            _lastLatencyMs = clampedLatency;
        }
    }

    public void RecordFailure(long? nowMs = null)
    {
        var tick = nowMs ?? Environment.TickCount64;
        lock (_gate)
        {
            _failures++;
            _failureTicks[_failureCursor] = tick;
            _failureCursor = (_failureCursor + 1) % ErrorHistoryCapacity;
            if (_failureCount < ErrorHistoryCapacity)
            {
                _failureCount++;
            }
        }
    }

    public void RecordTimeout(long? nowMs = null)
    {
        var tick = nowMs ?? Environment.TickCount64;
        lock (_gate)
        {
            _timeouts++;
            _timeoutTicks[_timeoutCursor] = tick;
            _timeoutCursor = (_timeoutCursor + 1) % ErrorHistoryCapacity;
            if (_timeoutCount < ErrorHistoryCapacity)
            {
                _timeoutCount++;
            }
        }
    }

    public TransferStatsSnapshot Snapshot(long nowMs)
    {
        lock (_gate)
        {
            long bytes = 0;
            var oldestStart = long.MaxValue;
            for (var i = 0; i < BucketCount; i++)
            {
                var start = _bucketStarts[i];
                if (start > 0 && nowMs >= start && nowMs - start < WindowMs && _bucketBytes[i] > 0)
                {
                    bytes += _bucketBytes[i];
                    if (start < oldestStart)
                    {
                        oldestStart = start;
                    }
                }
            }

            double speed = 0;
            if (bytes > 0)
            {
                var elapsedMs = Math.Clamp(nowMs - oldestStart, 1000, WindowMs);
                speed = bytes * 1000d / elapsedMs;
            }

            long? averageLatency = null;
            if (_latencyCount > 0)
            {
                long sum = 0;
                for (var i = 0; i < _latencyCount; i++)
                {
                    sum += _latencies[i];
                }

                averageLatency = (long)Math.Round(sum / (double)_latencyCount);
            }

            var recentFailures = CountRecent(_failureTicks, _failureCount, nowMs);
            var recentTimeouts = CountRecent(_timeoutTicks, _timeoutCount, nowMs);
            long? lastLatency = _lastLatencyMs >= 0 ? _lastLatencyMs : null;
            return new TransferStatsSnapshot(
                speed, averageLatency, lastLatency, _failures, _timeouts, recentFailures, recentTimeouts);
        }
    }

    private static int CountRecent(long[] ticks, int count, long nowMs)
    {
        var recent = 0;
        for (var i = 0; i < count; i++)
        {
            var tick = ticks[i];
            if (tick > 0 && nowMs >= tick && nowMs - tick <= RecentErrorWindowMs)
            {
                recent++;
            }
        }

        return recent;
    }
}

/// <summary>Calculations, hints and privacy-safe plain-text formatting for sync diagnostics.</summary>
internal static class SyncDiagnostics
{
    internal const double LowBufferSecondsThreshold = 10.0;
    internal const long LowBufferBytesThreshold = 2L * 1024 * 1024;
    internal const long PlentyBufferBytesThreshold = 4L * 1024 * 1024;
    internal const long RecentStallHintWindowMs = 30_000;

    public static double? AverageBytesPerSecondNeeded(long? fileSizeBytes, TimeSpan duration) =>
        fileSizeBytes is > 0 && duration > TimeSpan.Zero
            ? fileSizeBytes.Value / duration.TotalSeconds
            : null;

    public static bool IsBufferLow(TransferItemSnapshot transfer, TimeSpan duration)
    {
        if (transfer.Source == TransferSourceKind.Local ||
            transfer.CachedPercent >= 100 ||
            transfer.IsReadAheadWindowFull ||
            transfer.ReachedEnd)
        {
            return false;
        }

        return duration > TimeSpan.Zero
            ? transfer.BufferedAheadSeconds < LowBufferSecondsThreshold
            : transfer.BufferedAheadBytes < LowBufferBytesThreshold;
    }

    public static bool HasPlentyBuffered(TransferItemSnapshot? transfer, TimeSpan duration)
    {
        if (transfer is null)
        {
            return false;
        }

        if (transfer.Source == TransferSourceKind.Local ||
            transfer.CachedPercent >= 100 ||
            transfer.IsReadAheadWindowFull ||
            transfer.ReachedEnd)
        {
            return true;
        }

        return duration > TimeSpan.Zero
            ? transfer.BufferedAheadSeconds >= LowBufferSecondsThreshold
            : transfer.BufferedAheadBytes >= PlentyBufferBytesThreshold;
    }

    public static bool HasPlentyBufferedAtStall(StallEventInfo stall, TimeSpan duration)
    {
        if (stall.IsLocal || stall.IsReadAheadWindowFull || stall.ReachedEnd)
        {
            return true;
        }

        return duration > TimeSpan.Zero
            ? stall.BufferedAheadSeconds >= LowBufferSecondsThreshold
            : stall.BufferedAheadBytes >= PlentyBufferBytesThreshold;
    }

    // picks the plain-language message, then rates the overall state for the status banner
    public static SyncHint EvaluateHint(SyncDetailsSnapshot snapshot)
    {
        var hint = EvaluateMessage(snapshot);
        if (snapshot.Playback.EffectiveStalls.IsCurrentlyStalled && hint.Level != SyncStatusLevel.Problem)
        {
            return hint.IsWarning
                ? hint with { Level = SyncStatusLevel.Problem }
                : new("Playback is stalled while it waits for data.", SyncStatusLevel.Problem);
        }

        if (hint.Level != SyncStatusLevel.Neutral || !IsPlayingNow(snapshot))
        {
            return hint;
        }

        // drift in this range waits for the next playback command, so it can stay audible for a while
        if (snapshot.Playback.DriftMs is { } drift && Math.Abs(drift) > PlaybackSync.SmallDriftMs)
        {
            return new($"Playing slightly {(drift < 0 ? "behind" : "ahead of")} the room. Use Sync now to realign.",
                SyncStatusLevel.Warning);
        }

        return hint with { Level = SyncStatusLevel.Good };
    }

    private static bool IsPlayingNow(SyncDetailsSnapshot snapshot) =>
        snapshot is { HasItem: true, IsCurrentItem: true, Playback: { HasTimeline: true, IsPlaying: true, IsPreparing: false } };

    // short label shown next to the status color, so the color never carries the meaning alone
    public static string FormatStatus(SyncStatusLevel level, SyncDetailsSnapshot snapshot) => level switch
    {
        SyncStatusLevel.Problem => snapshot.Playback.EffectiveStalls.IsCurrentlyStalled ? "Stalled" : "Problem",
        SyncStatusLevel.Warning => "Needs attention",
        SyncStatusLevel.Good => "Good",
        _ when !snapshot.HasItem => "Nothing playing",
        _ when !snapshot.IsCurrentItem => "Not playing",
        _ when snapshot.Playback.IsPreparing => "Preparing",
        _ when snapshot.Playback.HasTimeline => "Paused",
        _ => "Stopped",
    };

    private static SyncHint EvaluateMessage(SyncDetailsSnapshot snapshot)
    {
        if (!snapshot.HasItem)
        {
            return new("", SyncStatusLevel.Neutral);
        }

        var needed = AverageBytesPerSecondNeeded(snapshot.FileSizeBytes, snapshot.Duration);
        var stalls = snapshot.Playback.EffectiveStalls;
        var remoteIncomplete = snapshot.Transfer is { Source: not TransferSourceKind.Local, CachedPercent: < 100 }
            ? snapshot.Transfer
            : null;

        // 1. Recent transfer errors (last 30 s) take priority without becoming permanent after an old error
        if (remoteIncomplete is not null)
        {
            if (remoteIncomplete.RecentTimeouts > 0)
            {
                return new("Chunk requests are timing out. The host or uploader connection may be stalled.", SyncStatusLevel.Problem);
            }

            if (remoteIncomplete.RecentFailures > 0)
            {
                return new("Some chunks failed to download recently. Check the uploader's file and connection.", SyncStatusLevel.Warning);
            }
        }

        // 2. Active stall while plenty of data is buffered ahead points to decoding or the player, not download speed
        if (stalls.IsCurrentlyStalled &&
            (HasPlentyBuffered(snapshot.Transfer, snapshot.Duration) ||
             (stalls.LastStall is { } activeStall && HasPlentyBufferedAtStall(activeStall, snapshot.Duration))))
        {
            return new("Playback stalled with plenty buffered ahead. Download is not the cause - check video decoding or the player.", SyncStatusLevel.Problem);
        }

        // 3. Only blame download speed when the read-ahead window is not full, requests are pending, and the buffer is low or shrinking
        if (remoteIncomplete is not null && !remoteIncomplete.IsReadAheadWindowFull && !remoteIncomplete.ReachedEnd)
        {
            var lowBuffer = IsBufferLow(remoteIncomplete, snapshot.Duration);
            if (remoteIncomplete.PendingFetches > 0 &&
                (lowBuffer || remoteIncomplete.IsBufferShrinking) &&
                needed is > 0 and var neededRate &&
                remoteIncomplete.RecentBytesPerSecond > 0 &&
                remoteIncomplete.RecentBytesPerSecond < neededRate * 0.95)
            {
                var media = snapshot.IsVideo ? "video" : "track";
                var via = remoteIncomplete.Source switch
                {
                    TransferSourceKind.RelayedThroughHost => " (relayed through the host)",
                    TransferSourceKind.Jellyfin => " (from Jellyfin)",
                    _ => "",
                };
                return new($"Download is slower than this {media} needs{via}.", SyncStatusLevel.Warning);
            }

            if (remoteIncomplete.PendingFetches > 0 && remoteIncomplete.RecentBytesPerSecond <= 0 &&
                (remoteIncomplete.LastLatencyMs is >= 1000 || snapshot.Playback.IsPreparing || lowBuffer))
            {
                var origin = remoteIncomplete.Source switch
                {
                    TransferSourceKind.RelayedThroughHost => "relayed through the host from another member",
                    TransferSourceKind.FromMember => "from another member",
                    TransferSourceKind.Jellyfin => "from Jellyfin",
                    _ => "from the host",
                };
                return new($"Waiting on chunks {origin}.", SyncStatusLevel.Warning);
            }
        }

        // 4. Playback sync and clock warnings
        if (snapshot.Playback is { HasTimeline: true, DriftMs: { } drift } && Math.Abs(drift) > 750)
        {
            return new("Player is out of sync with the host. Use Sync now to realign.", SyncStatusLevel.Warning);
        }

        if (!snapshot.IsHost && snapshot.ClockLastRoundTripMs is >= 250)
        {
            return new("High round-trip latency to the host may affect sync accuracy.", SyncStatusLevel.Warning);
        }

        if (snapshot.Playback is { HasTimeline: true, IsPlaying: true, RecentAutoCorrectionCount: >= 3, LastCorrection: { } last } &&
            snapshot.SampledAtTickMs - last.AtTickMs <= 60_000)
        {
            return new("Repeated drift corrections detected. Check CPU load or connection stability.", SyncStatusLevel.Warning);
        }

        // 5. Recent stall with plenty buffered ahead (visible right after a freeze when the user opens Sync details)
        if (!stalls.IsCurrentlyStalled &&
            stalls.LastStall is { } lastStall &&
            snapshot.SampledAtTickMs >= lastStall.AtTickMs &&
            snapshot.SampledAtTickMs - lastStall.AtTickMs <= RecentStallHintWindowMs &&
            HasPlentyBufferedAtStall(lastStall, snapshot.Duration))
        {
            return new("Last stall happened with plenty buffered ahead. Download was not the cause - check video decoding or the player.", SyncStatusLevel.Warning);
        }

        // 6. Healthy / informational transfer states
        if (remoteIncomplete is not null)
        {
            if (remoteIncomplete.IsReadAheadWindowFull)
            {
                return snapshot.Playback is { HasTimeline: true, IsPlaying: true }
                    ? new("Read-ahead window is full; download speed is limited by the full buffer, not the connection.", SyncStatusLevel.Neutral)
                    : new("Read-ahead window is full; downloading is paused until playback advances.", SyncStatusLevel.Neutral);
            }

            if (remoteIncomplete.ReachedEnd)
            {
                return new("Buffered through the end of the file ahead of the playhead.", SyncStatusLevel.Neutral);
            }

            if (remoteIncomplete.PendingFetches == 0 && remoteIncomplete.RecentBytesPerSecond <= 0)
            {
                return new("Not downloading right now. Use Sync now to cache it ahead of playback.", SyncStatusLevel.Neutral);
            }

            if (needed is > 0 and var okRate && remoteIncomplete.RecentBytesPerSecond >= okRate)
            {
                return new("Downloading faster than playback needs.", SyncStatusLevel.Neutral);
            }
        }

        if (snapshot.Transfer is { Source: TransferSourceKind.Local })
        {
            return new(snapshot.IsCurrentItem
                ? "Playing from a local file; no network download needed."
                : "Local file; no network download needed.", SyncStatusLevel.Neutral);
        }

        if (snapshot.Transfer is { CachedPercent: >= 100 })
        {
            if (snapshot.Playback is { HasTimeline: true, DriftMs: { } okDrift } && Math.Abs(okDrift) <= 250)
            {
                return new("Fully cached and in sync with the host.", SyncStatusLevel.Neutral);
            }

            return new("Fully cached locally.", SyncStatusLevel.Neutral);
        }

        return new("", SyncStatusLevel.Neutral);
    }

    public static string FormatConnectionKind(RoomConnectionKind kind) => kind switch
    {
        RoomConnectionKind.Hosting => "Hosting (local loopback)",
        RoomConnectionKind.JoinedWithCode => "Local loopback (code)",
        RoomConnectionKind.JoinedOnLocalhost => "Local loopback",
        RoomConnectionKind.HostingOnLan => "Hosting on LAN (TLS)",
        RoomConnectionKind.JoinedOnLan => "LAN (TLS)",
        RoomConnectionKind.JoinedOverWebRtc => "Internet (WebRTC direct)",
        RoomConnectionKind.Local => "Local solo mode",
        _ => "Unknown",
    };

    public static string FormatTransferSource(TransferSourceKind source) => source switch
    {
        TransferSourceKind.Local => "Local file",
        TransferSourceKind.FromHost => "From host",
        TransferSourceKind.RelayedThroughHost => "Through host (from another member)",
        TransferSourceKind.FromMember => "From another member",
        TransferSourceKind.Jellyfin => "Direct from Jellyfin",
        _ => "Unknown",
    };

    public static string FormatBytes(long bytes) => bytes switch
    {
        <= 0 => "0 B",
        < 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes} B"),
        < 1048576 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024d:0.0} KiB"),
        < 1073741824 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1048576d:0.0} MiB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1073741824d:0.00} GiB"),
    };

    public static string FormatRateBytesPerSec(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0)
        {
            return "0 B/s";
        }

        return bytesPerSecond switch
        {
            < 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytesPerSecond:0} B/s"),
            < 1048576 => string.Create(CultureInfo.InvariantCulture, $"{bytesPerSecond / 1024d:0.0} KiB/s"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{bytesPerSecond / 1048576d:0.00} MiB/s"),
        };
    }

    public static string FormatBitsPerSec(double bytesPerSecond)
    {
        var bitsPerSecond = bytesPerSecond * 8d;
        if (bitsPerSecond <= 0)
        {
            return "0 bps";
        }

        return bitsPerSecond switch
        {
            < 1_000 => string.Create(CultureInfo.InvariantCulture, $"{bitsPerSecond:0} bps"),
            < 1_000_000 => string.Create(CultureInfo.InvariantCulture, $"{bitsPerSecond / 1_000d:0} kbps"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{bitsPerSecond / 1_000_000d:0.00} Mbps"),
        };
    }

    public static string FormatSpeed(double bytesPerSecond) => bytesPerSecond <= 0
        ? "0 B/s"
        : $"{FormatRateBytesPerSec(bytesPerSecond)} ({FormatBitsPerSec(bytesPerSecond)})";

    public static string FormatBitrateNeeded(double? bytesPerSecond) => bytesPerSecond is > 0 and var rate
        ? $"{FormatBitsPerSec(rate)} ({FormatRateBytesPerSec(rate)})"
        : "Unknown";

    public static string FormatPosition(long? positionMs)
    {
        if (positionMs is not { } ms)
        {
            return "-";
        }

        var clamped = Math.Max(0, ms);
        var time = TimeSpan.FromMilliseconds(clamped);
        var tenths = (int)(clamped % 1000 / 100);
        return time.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}.{tenths}")
            : string.Create(CultureInfo.InvariantCulture, $"{time.Minutes}:{time.Seconds:00}.{tenths}");
    }

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return "Unknown";
        }

        return duration.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{duration.Minutes}:{duration.Seconds:00}");
    }

    public static string FormatSignedMs(long ms) => ms switch
    {
        > 0 => string.Create(CultureInfo.InvariantCulture, $"+{ms} ms"),
        < 0 => string.Create(CultureInfo.InvariantCulture, $"{ms} ms"),
        _ => "0 ms",
    };

    public static string FormatDrift(long? driftMs, bool isPreparing)
    {
        if (isPreparing)
        {
            return "Preparing…";
        }

        if (driftMs is not { } ms)
        {
            return "-";
        }

        return ms switch
        {
            > 0 => string.Create(CultureInfo.InvariantCulture, $"+{ms} ms (ahead)"),
            < 0 => string.Create(CultureInfo.InvariantCulture, $"{ms} ms (behind)"),
            _ => "0 ms",
        };
    }

    public static string FormatLastCorrection(SyncCorrectionInfo? last, long sampledAtTickMs)
    {
        if (last is not { } info)
        {
            return "None";
        }

        var mode = info.Manual ? "manual" : "auto";
        var ageSeconds = Math.Max(0, (sampledAtTickMs - info.AtTickMs) / 1000);
        var ago = ageSeconds switch
        {
            0 => "just now",
            < 60 => string.Create(CultureInfo.InvariantCulture, $"{ageSeconds}s ago"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{ageSeconds / 60}m {ageSeconds % 60}s ago"),
        };
        return $"{FormatSignedMs(info.DriftMs)} ({mode}, {ago})";
    }

    public static string FormatRoundTrip(bool isHost, long? lastRttMs, long? bestRttMs, int sampleCount)
    {
        if (isHost)
        {
            return "0 ms (host)";
        }

        if (sampleCount == 0 || lastRttMs is not { } last)
        {
            return "Measuring…";
        }

        return bestRttMs is { } best && best != last
            ? string.Create(CultureInfo.InvariantCulture, $"{last} ms (best {best} ms)")
            : string.Create(CultureInfo.InvariantCulture, $"{last} ms");
    }

    public static string FormatClockOffset(bool isHost, long offsetMs, int sampleCount)
    {
        if (isHost)
        {
            return "0 ms (host)";
        }

        if (sampleCount == 0)
        {
            return "Measuring…";
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"{FormatSignedMs(offsetMs)} ({sampleCount} {(sampleCount == 1 ? "sample" : "samples")})");
    }

    public static string FormatCached(TransferItemSnapshot transfer)
    {
        if (transfer.Source == TransferSourceKind.Local)
        {
            return $"{FormatBytes(transfer.FileSizeBytes)} (100%, local)";
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"{FormatBytes(transfer.CachedBytes)} / {FormatBytes(transfer.FileSizeBytes)} ({transfer.CachedPercent}%)");
    }

    public static string FormatPendingFetches(TransferItemSnapshot transfer)
    {
        if (transfer.Source == TransferSourceKind.Local)
        {
            return "0";
        }

        return transfer.TotalPendingFetches > transfer.PendingFetches
            ? string.Create(CultureInfo.InvariantCulture, $"{transfer.PendingFetches} ({transfer.TotalPendingFetches} room total)")
            : string.Create(CultureInfo.InvariantCulture, $"{transfer.PendingFetches}");
    }

    public static string FormatFetchLatency(TransferItemSnapshot transfer)
    {
        if (transfer.Source == TransferSourceKind.Local || transfer.RecentLatencyMs is not { } avg)
        {
            return "-";
        }

        return transfer.LastLatencyMs is { } last && last != avg
            ? string.Create(CultureInfo.InvariantCulture, $"{avg} ms avg ({last} ms last)")
            : string.Create(CultureInfo.InvariantCulture, $"{avg} ms");
    }

    public static string FormatBufferedAhead(TransferItemSnapshot transfer, TimeSpan duration)
    {
        if (transfer.Source == TransferSourceKind.Local)
        {
            return duration > TimeSpan.Zero
                ? $"{FormatSpanCompact(transfer.BufferedAheadSeconds)} ({FormatBytes(transfer.BufferedAheadBytes)}, local)"
                : $"{FormatBytes(transfer.BufferedAheadBytes)} (local)";
        }

        var sizeText = FormatBytes(transfer.BufferedAheadBytes);
        var suffix = transfer.IsReadAheadWindowFull && transfer.CachedPercent < 100
            ? ", window full"
            : transfer.ReachedEnd && transfer.CachedPercent < 100
                ? ", to end"
                : "";
        return duration > TimeSpan.Zero
            ? $"{FormatSpanCompact(transfer.BufferedAheadSeconds)} ({sizeText}{suffix})"
            : $"{sizeText}{suffix}";
    }

    public static string FormatRecentSpeed(TransferItemSnapshot transfer)
    {
        if (transfer.Source == TransferSourceKind.Local)
        {
            return "-";
        }

        var baseSpeed = FormatSpeed(transfer.RecentBytesPerSecond);
        if (transfer.IsReadAheadWindowFull && transfer.CachedPercent < 100)
        {
            return $"{baseSpeed} (limited by full buffer)";
        }

        return baseSpeed;
    }

    public static string FormatUpload(SyncDetailsSnapshot snapshot) =>
        $"{FormatSpeed(snapshot.UploadBytesPerSecond)}, {FormatBytes(snapshot.UploadedBytes)} sent";

    public static string FormatErrors(TransferItemSnapshot transfer)
    {
        var failures = transfer.Failures == 1 ? "1 failure" : $"{transfer.Failures} failures";
        var timeouts = transfer.Timeouts == 1 ? "1 timeout" : $"{transfer.Timeouts} timeouts";
        var recentTotal = transfer.RecentFailures + transfer.RecentTimeouts;
        return recentTotal > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{failures}, {timeouts} ({recentTotal} in last 30s)")
            : $"{failures}, {timeouts}";
    }

    public static string FormatStallSummary(StallSummary stalls, long sampledAtTickMs)
    {
        if (stalls.Count == 0)
        {
            return "0";
        }

        var liveTotalMs = stalls.TotalStalledMs;
        if (stalls.IsCurrentlyStalled && stalls.LastStall is { } active)
        {
            liveTotalMs += Math.Max(0, sampledAtTickMs - active.AtTickMs);
        }

        var totalText = FormatSpanCompact(liveTotalMs / 1000d);
        return stalls.IsCurrentlyStalled
            ? string.Create(CultureInfo.InvariantCulture, $"{stalls.Count} ({totalText} total, active)")
            : string.Create(CultureInfo.InvariantCulture, $"{stalls.Count} ({totalText} total)");
    }

    public static string FormatLastStall(StallEventInfo? stall, long sampledAtTickMs)
    {
        if (stall is not { } info)
        {
            return "None";
        }

        var ageText = FormatAgo(sampledAtTickMs - info.AtTickMs);
        var durationMs = info.IsActive ? Math.Max(0, sampledAtTickMs - info.AtTickMs) : info.DurationMs;
        var durationText = info.IsActive
            ? $"{FormatSpanCompact(durationMs / 1000d)} ongoing"
            : FormatSpanCompact(durationMs / 1000d);
        var bufText = string.Create(CultureInfo.InvariantCulture, $"buf {FormatSpanCompact(info.BufferedAheadSeconds)}");
        var speedText = info.IsLocal ? "local" : FormatRateBytesPerSec(info.RecentBytesPerSecond);
        var latText = info.IsLocal || info.FetchLatencyMs is not { } lat
            ? "lat -"
            : string.Create(CultureInfo.InvariantCulture, $"lat {lat} ms");
        var errText = (info.RecentFailures, info.RecentTimeouts) switch
        {
            (0, 0) => "0 err",
            ( > 0, 0) => string.Create(CultureInfo.InvariantCulture, $"{info.RecentFailures} fail"),
            (0, > 0) => string.Create(CultureInfo.InvariantCulture, $"{info.RecentTimeouts} timeout"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{info.RecentFailures} fail/{info.RecentTimeouts} timeout"),
        };
        return $"{FormatPosition(info.PlaybackPositionMs)} ({ageText}), {durationText} · {bufText}, {speedText}, {latText}, {errText}";
    }

    internal static string FormatSpanCompact(double seconds)
    {
        var clamped = Math.Max(0, seconds);
        if (clamped < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{clamped:0.0} s");
        }

        var totalSeconds = (int)Math.Floor(clamped);
        if (totalSeconds < 3600)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{totalSeconds / 60}m {totalSeconds % 60:00}s");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{totalSeconds / 3600}h {(totalSeconds % 3600) / 60:00}m");
    }

    private static string FormatAgo(long elapsedMs)
    {
        var ageSeconds = Math.Max(0, elapsedMs / 1000);
        return ageSeconds switch
        {
            0 => "just now",
            < 60 => string.Create(CultureInfo.InvariantCulture, $"{ageSeconds}s ago"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{ageSeconds / 60}m {ageSeconds % 60}s ago"),
        };
    }

    // produces a privacy-safe plain-text report omitting file paths, room codes, passwords, IPs and member names
    public static string FormatReport(SyncDetailsSnapshot snapshot)
    {
        var sb = new StringBuilder(640);
        sb.AppendLine("Playroom Sync Details");
        sb.AppendLine($"Connection: {FormatConnectionKind(snapshot.ConnectionKind)}");
        sb.AppendLine($"Role: {snapshot.Role}");
        var hint = EvaluateHint(snapshot);
        sb.AppendLine($"Status: {FormatStatus(hint.Level, snapshot)}");
        if (!snapshot.HasItem)
        {
            sb.AppendLine("Scope: Room (no item selected)");
        }
        else
        {
            var scope = snapshot.IsCurrentItem ? "Current item" : "Selected item";
            var mediaType = snapshot.IsVideo ? "Video" : "Audio";
            sb.AppendLine($"Scope: {scope} ({mediaType})");
        }

        var stalls = snapshot.Playback.EffectiveStalls;
        sb.AppendLine();
        sb.AppendLine("Playback");
        if (!snapshot.Playback.HasTimeline)
        {
            sb.AppendLine(snapshot.HasItem && !snapshot.IsCurrentItem
                ? "  State: Not currently playing"
                : "  State: Stopped");
        }
        else
        {
            var state = snapshot.Playback.IsPreparing
                ? "Preparing"
                : stalls.IsCurrentlyStalled
                    ? "Buffering"
                    : snapshot.Playback.IsPlaying ? "Playing" : "Paused";
            sb.AppendLine($"  State: {state}");
            sb.AppendLine($"  Expected host position: {FormatPosition(snapshot.Playback.ExpectedPositionMs)}");
            sb.AppendLine($"  Local position: {FormatPosition(snapshot.Playback.LocalPositionMs)}");
            sb.AppendLine($"  Drift: {FormatDrift(snapshot.Playback.DriftMs, snapshot.Playback.IsPreparing)}");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"  Corrections: {snapshot.Playback.CorrectionCount} (last: {FormatLastCorrection(snapshot.Playback.LastCorrection, snapshot.SampledAtTickMs)})"));
            sb.AppendLine($"  Stalls: {FormatStallSummary(stalls, snapshot.SampledAtTickMs)}");
            if (stalls.LastStall is not null)
            {
                sb.AppendLine($"  Last stall: {FormatLastStall(stalls.LastStall, snapshot.SampledAtTickMs)}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("Clock");
        sb.AppendLine($"  Round trip: {FormatRoundTrip(snapshot.IsHost, snapshot.ClockLastRoundTripMs, snapshot.ClockBestRoundTripMs, snapshot.ClockSampleCount)}");
        sb.AppendLine($"  Host offset: {FormatClockOffset(snapshot.IsHost, snapshot.ClockOffsetMs, snapshot.ClockSampleCount)}");

        if (snapshot.Transfer is { } transfer)
        {
            sb.AppendLine();
            sb.AppendLine("Transfer");
            sb.AppendLine($"  Source: {FormatTransferSource(transfer.Source)}");
            sb.AppendLine($"  Cached: {FormatCached(transfer)}");
            sb.AppendLine($"  Buffered ahead: {FormatBufferedAhead(transfer, snapshot.Duration)}");
            sb.AppendLine($"  Recent speed: {FormatRecentSpeed(transfer)}");
            sb.AppendLine($"  Pending fetches: {FormatPendingFetches(transfer)}");
            sb.AppendLine($"  Recent fetch latency: {FormatFetchLatency(transfer)}");
            sb.AppendLine($"  Errors: {FormatErrors(transfer)}");
        }

        if (snapshot.ShowUpload)
        {
            sb.AppendLine();
            sb.AppendLine($"Upload (whole room): {FormatUpload(snapshot)}");
        }

        if (snapshot.HasItem)
        {
            var needed = AverageBytesPerSecondNeeded(snapshot.FileSizeBytes, snapshot.Duration);
            sb.AppendLine();
            sb.AppendLine("Media");
            sb.AppendLine($"  Type: {(snapshot.IsVideo ? "Video" : "Audio")}");
            sb.AppendLine($"  Duration: {FormatDuration(snapshot.Duration)}");
            sb.AppendLine($"  File size: {(snapshot.FileSizeBytes is > 0 and var size ? FormatBytes(size) : "Unknown")}");
            sb.AppendLine($"  Average bitrate needed: {FormatBitrateNeeded(needed)}");
        }

        if (!string.IsNullOrEmpty(hint.Text))
        {
            sb.AppendLine();
            sb.AppendLine($"Hint: {hint.Text}");
        }

        return sb.ToString().TrimEnd();
    }
}
