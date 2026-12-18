using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>One plotted sample. A null value leaves a gap in the line.</summary>
public readonly record struct HistoryPoint(long TickMs, double? Value, bool Stalled);

/// <summary>Everything one chart draws: the points, the value range and an optional reference line.</summary>
public sealed record HistoryChartData(
    IReadOnlyList<HistoryPoint> Points,
    long StartTickMs,
    long EndTickMs,
    double Minimum,
    double Maximum,
    double? Reference);

/// <summary>A small Sync details chart of one measurement over the last two minutes.</summary>
public sealed class HistoryChartViewModel : ViewModelBase
{
    private readonly Func<SyncSample, double?> _read;
    private readonly Func<double, string> _format;
    private readonly Func<double[], double?, string> _describe;
    private readonly double _minimumSpan;
    private readonly bool _aroundZero;
    private readonly Action<long?> _hoverChanged;

    internal HistoryChartViewModel(string title, Func<SyncSample, double?> read, Func<double, string> format,
        Func<double[], double?, string> describe, double minimumSpan, bool aroundZero, Action<long?> hoverChanged)
    {
        Title = title;
        _read = read;
        _format = format;
        _describe = describe;
        _minimumSpan = minimumSpan;
        _aroundZero = aroundZero;
        _hoverChanged = hoverChanged;
    }

    public string Title { get; }

    private HistoryChartData? _data;
    public HistoryChartData? Data
    {
        get => _data;
        private set => SetProperty(ref _data, value);
    }

    private string _valueText = "-";
    public string ValueText
    {
        get => _valueText;
        private set => SetProperty(ref _valueText, value);
    }

    private string _captionText = string.Empty;
    public string CaptionText
    {
        get => _captionText;
        private set => SetProperty(ref _captionText, value);
    }

    private long? _hoverTick;
    // time under the pointer, shared by all charts so one moment can be compared across them
    public long? HoverTick
    {
        get => _hoverTick;
        set
        {
            if (SetProperty(ref _hoverTick, value))
            {
                UpdateText();
                _hoverChanged(value);
            }
        }
    }

    internal void Update(IReadOnlyList<SyncSample> samples, double? reference)
    {
        if (samples.Count == 0)
        {
            Data = null;
            UpdateText();
            return;
        }

        var points = samples.Select(s => new HistoryPoint(s.TickMs, _read(s), s.Stalled)).ToArray();
        // leave a little room above the line so peaks and the reference are not cut off
        var peak = 1.1 * Math.Max(_minimumSpan, Math.Max(reference ?? 0,
            points.Max(p => Math.Abs(p.Value ?? 0))));
        var end = points[^1].TickMs;
        Data = new HistoryChartData(points, end - SyncHistory.WindowMs, end, _aroundZero ? -peak : 0, peak, reference);
        UpdateText();
    }

    private void UpdateText()
    {
        if (Data is not { } data)
        {
            ValueText = "-";
            CaptionText = string.Empty;
            return;
        }

        if (HoverTick is { } tick && data.Points.FirstOrDefault(p => p.TickMs == tick) is { TickMs: > 0 } hovered)
        {
            ValueText = Format(hovered.Value);
            CaptionText = string.Create(CultureInfo.InvariantCulture, $"{(data.EndTickMs - tick) / 1000} s ago");
            return;
        }

        ValueText = Format(data.Points[^1].Value);
        var values = data.Points.Where(p => p.Value is not null).Select(p => p.Value!.Value).ToArray();
        CaptionText = values.Length == 0 ? "No data yet" : _describe(values, data.Reference);
    }

    private string Format(double? value) => value is { } number ? _format(number) : "-";
}
