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
}

/// <summary>One recorded local timeline realignment.</summary>
internal readonly record struct SyncCorrectionInfo(long DriftMs, long AtTickMs, bool Manual);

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
    SyncCorrectionInfo? LastCorrection)
{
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
        LastCorrection: null);
}

/// <summary>Point-in-time transfer stats sampled from a fixed-size sliding window.</summary>
internal readonly record struct TransferStatsSnapshot(
    double RecentBytesPerSecond,
    long? RecentLatencyMs,
    long? LastLatencyMs,
    int Failures,
    int Timeouts);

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
    int Timeouts);

/// <summary>Plain-language diagnostic hint derived from live sync numbers.</summary>
internal readonly record struct SyncHint(string Text, bool IsWarning);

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
    long SampledAtTickMs);

/// <summary>Fixed-size, lock-guarded transfer counters for recent speed, latency and errors.</summary>
internal sealed class TransferStats
{
    internal const long BucketMs = 500;
    internal const int BucketCount = 10;
    internal const long WindowMs = BucketMs * BucketCount;
    private const int LatencyCapacity = 16;

    private readonly object _gate = new();
    private readonly long[] _bucketStarts = new long[BucketCount];
    private readonly long[] _bucketBytes = new long[BucketCount];
    private readonly long[] _latencies = new long[LatencyCapacity];
    private int _latencyCursor;
    private int _latencyCount;
    private long _lastLatencyMs = -1;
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

    public void RecordFailure()
    {
        lock (_gate)
        {
            _failures++;
        }
    }

    public void RecordTimeout()
    {
        lock (_gate)
        {
            _timeouts++;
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

            long? lastLatency = _lastLatencyMs >= 0 ? _lastLatencyMs : null;
            return new TransferStatsSnapshot(speed, averageLatency, lastLatency, _failures, _timeouts);
        }
    }
}

/// <summary>Calculations, hints and privacy-safe plain-text formatting for sync diagnostics.</summary>
internal static class SyncDiagnostics
{
    public static double? AverageBytesPerSecondNeeded(long? fileSizeBytes, TimeSpan duration) =>
        fileSizeBytes is > 0 && duration > TimeSpan.Zero
            ? fileSizeBytes.Value / duration.TotalSeconds
            : null;

    public static SyncHint EvaluateHint(SyncDetailsSnapshot snapshot)
    {
        if (!snapshot.HasItem)
        {
            return new("", false);
        }

        var needed = AverageBytesPerSecondNeeded(snapshot.FileSizeBytes, snapshot.Duration);
        if (snapshot.Transfer is { Source: not TransferSourceKind.Local } transfer && transfer.CachedPercent < 100)
        {
            if (transfer.Timeouts > 0)
            {
                return new("Chunk requests are timing out. The host or uploader connection may be stalled.", true);
            }

            if (transfer.Failures > 0)
            {
                return new("Some chunks failed to download. Check the uploader's file and connection.", true);
            }

            if (needed is > 0 and var neededRate && transfer.RecentBytesPerSecond > 0 &&
                transfer.RecentBytesPerSecond < neededRate * 0.95)
            {
                var media = snapshot.IsVideo ? "video" : "track";
                var via = transfer.Source == TransferSourceKind.RelayedThroughHost
                    ? " (relayed through the host)"
                    : "";
                return new($"Download is slower than this {media} needs{via}.", true);
            }

            if (transfer.PendingFetches > 0 && transfer.RecentBytesPerSecond <= 0 &&
                (transfer.LastLatencyMs is >= 1000 || snapshot.Playback.IsPreparing))
            {
                var origin = transfer.Source switch
                {
                    TransferSourceKind.RelayedThroughHost => "relayed through the host from another member",
                    TransferSourceKind.FromMember => "from another member",
                    _ => "from the host",
                };
                return new($"Waiting on chunks {origin}.", true);
            }

            if (transfer.PendingFetches == 0 && transfer.RecentBytesPerSecond <= 0)
            {
                return new("Not downloading right now. Use Sync now to cache it ahead of playback.", false);
            }

            if (needed is > 0 and var okRate && transfer.RecentBytesPerSecond >= okRate)
            {
                return new("Downloading faster than playback needs.", false);
            }
        }

        if (snapshot.Playback is { HasTimeline: true, DriftMs: { } drift } && Math.Abs(drift) > 750)
        {
            return new("Player is out of sync with the host. Use Sync now to realign.", true);
        }

        if (!snapshot.IsHost && snapshot.ClockLastRoundTripMs is >= 250)
        {
            return new("High round-trip latency to the host may affect sync accuracy.", true);
        }

        if (snapshot.Playback is { HasTimeline: true, CorrectionCount: >= 3, LastCorrection: { } last } &&
            snapshot.SampledAtTickMs - last.AtTickMs <= 60_000)
        {
            return new("Repeated drift corrections detected. Check CPU load or connection stability.", true);
        }

        if (snapshot.Transfer is { Source: TransferSourceKind.Local })
        {
            return new(snapshot.IsCurrentItem
                ? "Playing from a local file; no network download needed."
                : "Local file; no network download needed.", false);
        }

        if (snapshot.Transfer is { CachedPercent: >= 100 })
        {
            if (snapshot.Playback is { HasTimeline: true, DriftMs: { } okDrift } && Math.Abs(okDrift) <= 250)
            {
                return new("Fully cached and in sync with the host.", false);
            }

            return new("Fully cached locally.", false);
        }

        return new("", false);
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
            return "—";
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
            return "—";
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
            return "—";
        }

        return transfer.LastLatencyMs is { } last && last != avg
            ? string.Create(CultureInfo.InvariantCulture, $"{avg} ms avg ({last} ms last)")
            : string.Create(CultureInfo.InvariantCulture, $"{avg} ms");
    }

    public static string FormatErrors(TransferItemSnapshot transfer)
    {
        var failures = transfer.Failures == 1 ? "1 failure" : $"{transfer.Failures} failures";
        var timeouts = transfer.Timeouts == 1 ? "1 timeout" : $"{transfer.Timeouts} timeouts";
        return $"{failures}, {timeouts}";
    }

    // produces a privacy-safe plain-text report omitting file paths, room codes, passwords, IPs and member names
    public static string FormatReport(SyncDetailsSnapshot snapshot)
    {
        var sb = new StringBuilder(512);
        sb.AppendLine("Playroom Sync Details");
        sb.AppendLine($"Connection: {FormatConnectionKind(snapshot.ConnectionKind)}");
        sb.AppendLine($"Role: {snapshot.Role}");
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
                : snapshot.Playback.IsPlaying ? "Playing" : "Paused";
            sb.AppendLine($"  State: {state}");
            sb.AppendLine($"  Expected host position: {FormatPosition(snapshot.Playback.ExpectedPositionMs)}");
            sb.AppendLine($"  Local position: {FormatPosition(snapshot.Playback.LocalPositionMs)}");
            sb.AppendLine($"  Drift: {FormatDrift(snapshot.Playback.DriftMs, snapshot.Playback.IsPreparing)}");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"  Corrections: {snapshot.Playback.CorrectionCount} (last: {FormatLastCorrection(snapshot.Playback.LastCorrection, snapshot.SampledAtTickMs)})"));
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
            sb.AppendLine($"  Recent speed: {(transfer.Source == TransferSourceKind.Local ? "—" : FormatSpeed(transfer.RecentBytesPerSecond))}");
            sb.AppendLine($"  Pending fetches: {FormatPendingFetches(transfer)}");
            sb.AppendLine($"  Recent fetch latency: {FormatFetchLatency(transfer)}");
            sb.AppendLine($"  Errors: {FormatErrors(transfer)}");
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

        var hint = EvaluateHint(snapshot);
        if (!string.IsNullOrEmpty(hint.Text))
        {
            sb.AppendLine();
            sb.AppendLine($"Hint: {hint.Text}");
        }

        return sb.ToString().TrimEnd();
    }
}
