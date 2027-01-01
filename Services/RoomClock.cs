using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using playroom.Models;

namespace playroom.Services;

/// <summary>Estimates host monotonic time from recent, low-latency round trips.</summary>
internal sealed class RoomClock
{
    private readonly Queue<(long RoundTrip, long Offset)> _samples = new();
    private long _offset;
    private long _lastRoundTripMs = -1;
    private long _bestRoundTripMs = -1;
    private int _sampleCount;

    public long NowMs => Environment.TickCount64 + OffsetMs;
    internal long OffsetMs => Interlocked.Read(ref _offset);
    internal int SampleCount => Volatile.Read(ref _sampleCount);
    internal long? LastRoundTripMs => Interlocked.Read(ref _lastRoundTripMs) is >= 0 and var value ? value : null;
    internal long? BestRoundTripMs => Interlocked.Read(ref _bestRoundTripMs) is >= 0 and var value ? value : null;

    public bool Observe(long localSend, ClockStamp host, long localReceive)
    {
        if (localSend < 0 || localReceive < localSend || localReceive - localSend > 10_000 ||
            host.ReceivedMs < 0 || host.SentMs < host.ReceivedMs ||
            host.SentMs > (long)TimeSpan.MaxValue.TotalMilliseconds / 4)
        {
            return false;
        }

        // exclude time spent processing the request at the host
        var trip = localReceive - localSend - (host.SentMs - host.ReceivedMs);
        // allow for tick rounding on both systems
        if (trip < -32)
        {
            return false;
        }

        var clampedTrip = Math.Max(0, trip);
        var offset = ((host.ReceivedMs - localSend) + (host.SentMs - localReceive)) / 2;
        _samples.Enqueue((clampedTrip, offset));
        if (_samples.Count > 8)
        {
            _samples.Dequeue();
        }

        // delayed replies behind large media transfers should not move the clock
        var best = _samples.Min(s => s.RoundTrip);
        var offsets = _samples.Where(s => s.RoundTrip <= best + 10).Select(s => s.Offset).Order().ToArray();
        Interlocked.Exchange(ref _offset, offsets[offsets.Length / 2]);
        Interlocked.Exchange(ref _lastRoundTripMs, clampedTrip);
        Interlocked.Exchange(ref _bestRoundTripMs, best);
        Volatile.Write(ref _sampleCount, _samples.Count);
        return true;
    }
}
