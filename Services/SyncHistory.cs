using System;
using System.Collections.Generic;

namespace playroom.Services;

/// <summary>One second of sync and transfer numbers. Null means the value did not apply at that time.</summary>
internal readonly record struct SyncSample(
    long TickMs,
    double? DownloadBytesPerSecond,
    double? UploadBytesPerSecond,
    double? BufferedAheadSeconds,
    double? DriftMs,
    double? RoundTripMs,
    bool Stalled);

/// <summary>Fixed window of recent samples, so the moments before a freeze are still there when someone looks.</summary>
internal sealed class SyncHistory
{
    internal const long WindowMs = 120_000;

    private readonly List<SyncSample> _samples = [];

    public IReadOnlyList<SyncSample> Samples => _samples;

    public void Add(SyncSample sample)
    {
        _samples.Add(sample);
        var expired = _samples.FindIndex(s => s.TickMs >= sample.TickMs - WindowMs);
        if (expired > 0)
        {
            _samples.RemoveRange(0, expired);
        }
    }

    public void Clear() => _samples.Clear();
}
