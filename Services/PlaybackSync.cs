using System;
using System.Threading;
using System.Threading.Tasks;
using playroom.Models;

namespace playroom.Services;

/// <summary>Schedules queue items on the host timeline independently of the media source.</summary>
internal sealed class PlaybackSync(RoomClock clock, Func<Guid, long, CancellationToken, Task> prepare)
{
    public const int StartLeadMs = 350;
    internal const int SmallDriftMs = 250;
    private const int LargeDriftMs = 750;

    public long NowMs => clock.NowMs;

    public static long Position(Playback state, long hostMs, TimeSpan duration)
    {
        var target = state.PositionAt(hostMs);
        return duration > TimeSpan.Zero ? Math.Min(target, (long)duration.TotalMilliseconds) : target;
    }

    public async Task<long> PrepareAsync(Playback state, TimeSpan duration, CancellationToken cancellation)
    {
        var position = Position(state, NowMs, duration);
        await prepare(state.TrackId, position, cancellation);
        cancellation.ThrowIfCancellationRequested();

        // recheck the clock while waiting, since the first few samples can refine the estimate
        while (state.Playing)
        {
            var remaining = state.AtMs - NowMs;
            if (remaining <= 0)
            {
                break;
            }

            await Task.Delay((int)Math.Min(remaining, 100), cancellation);
        }

        // an opening buffer may have taken longer than the entire lead time
        return Position(state, NowMs, duration);
    }

    public static bool NeedsCorrection(long driftMs, bool onCommand)
    {
        var error = Math.Abs(driftMs);
        return error > LargeDriftMs || (onCommand && error >= SmallDriftMs);
    }
}
