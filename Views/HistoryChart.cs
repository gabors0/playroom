using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using playroom.ViewModels;

namespace playroom.Views;

/// <summary>
/// Small line chart of recent samples with an optional dashed reference line, shaded stalls
/// and a crosshair. The surrounding view shows the title, current value and range as text.
/// </summary>
public sealed class HistoryChart : Control
{
    // samples normally arrive every second, so a longer pause is drawn as a gap
    private const long GapMs = 5000;

    public static readonly StyledProperty<HistoryChartData?> DataProperty =
        AvaloniaProperty.Register<HistoryChart, HistoryChartData?>(nameof(Data));

    public static readonly StyledProperty<long?> HoverTickProperty =
        AvaloniaProperty.Register<HistoryChart, long?>(nameof(HoverTick), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IBrush?> LineBrushProperty =
        AvaloniaProperty.Register<HistoryChart, IBrush?>(nameof(LineBrush));

    public static readonly StyledProperty<IBrush?> AxisBrushProperty =
        AvaloniaProperty.Register<HistoryChart, IBrush?>(nameof(AxisBrush));

    public static readonly StyledProperty<IBrush?> ReferenceBrushProperty =
        AvaloniaProperty.Register<HistoryChart, IBrush?>(nameof(ReferenceBrush));

    public static readonly StyledProperty<IBrush?> StallBrushProperty =
        AvaloniaProperty.Register<HistoryChart, IBrush?>(nameof(StallBrush));

    static HistoryChart()
    {
        AffectsRender<HistoryChart>(DataProperty, HoverTickProperty, LineBrushProperty, AxisBrushProperty,
            ReferenceBrushProperty, StallBrushProperty);
    }

    public HistoryChartData? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public long? HoverTick
    {
        get => GetValue(HoverTickProperty);
        set => SetValue(HoverTickProperty, value);
    }

    public IBrush? LineBrush
    {
        get => GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    public IBrush? AxisBrush
    {
        get => GetValue(AxisBrushProperty);
        set => SetValue(AxisBrushProperty, value);
    }

    public IBrush? ReferenceBrush
    {
        get => GetValue(ReferenceBrushProperty);
        set => SetValue(ReferenceBrushProperty, value);
    }

    public IBrush? StallBrush
    {
        get => GetValue(StallBrushProperty);
        set => SetValue(StallBrushProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        // transparent fill keeps the whole plot hoverable, not only the line
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if (Data is not { Points.Count: > 0 } data || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        using var clip = context.PushClip(new Rect(Bounds.Size));
        DrawStalls(context, data);

        var zero = Snap(Y(data, 0));
        context.DrawLine(new Pen(AxisBrush, 1), new Point(0, zero), new Point(Bounds.Width, zero));
        DrawValues(context, data);

        if (data.Reference is { } reference)
        {
            var y = Y(data, reference);
            context.DrawLine(new Pen(ReferenceBrush, 1, new ImmutableDashStyle([3, 2], 0)),
                new Point(0, y), new Point(Bounds.Width, y));
        }

        DrawCrosshair(context, data);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Data is not { Points.Count: > 0 } data || Bounds.Width <= 0)
        {
            return;
        }

        var tick = data.StartTickMs +
            e.GetPosition(this).X / Bounds.Width * (data.EndTickMs - data.StartTickMs);
        var nearest = data.Points[0].TickMs;
        foreach (var point in data.Points)
        {
            if (Math.Abs(point.TickMs - tick) < Math.Abs(nearest - tick))
            {
                nearest = point.TickMs;
            }
        }

        SetCurrentValue(HoverTickProperty, nearest);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetCurrentValue(HoverTickProperty, null);
    }

    private void DrawStalls(DrawingContext context, HistoryChartData data)
    {
        for (var i = 0; i < data.Points.Count; i++)
        {
            if (!data.Points[i].Stalled)
            {
                continue;
            }

            // each sample covers the time since the previous one
            var right = X(data, data.Points[i].TickMs);
            var left = X(data, i > 0 && data.Points[i].TickMs - data.Points[i - 1].TickMs <= GapMs
                ? data.Points[i - 1].TickMs
                : data.Points[i].TickMs - 1000);
            using var faint = context.PushOpacity(0.28);
            context.FillRectangle(StallBrush ?? Brushes.Transparent,
                new Rect(left, 0, Math.Max(1, right - left), Bounds.Height));
        }
    }

    private void DrawValues(DrawingContext context, HistoryChartData data)
    {
        var pen = new Pen(LineBrush, 1.25, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        var start = 0;
        while (start < data.Points.Count)
        {
            if (data.Points[start].Value is null)
            {
                start++;
                continue;
            }

            var end = start;
            while (end + 1 < data.Points.Count && data.Points[end + 1].Value is not null &&
                   data.Points[end + 1].TickMs - data.Points[end].TickMs <= GapMs)
            {
                end++;
            }

            DrawRun(context, data, start, end, pen);
            start = end + 1;
        }
    }

    private void DrawRun(DrawingContext context, HistoryChartData data, int start, int end, IPen pen)
    {
        if (start == end)
        {
            var only = Position(data, data.Points[start]);
            context.DrawEllipse(LineBrush, null, only, 1.5, 1.5);
            return;
        }

        var line = new StreamGeometry();
        using (var figure = line.Open())
        {
            figure.BeginFigure(Position(data, data.Points[start]), false);
            for (var i = start + 1; i <= end; i++)
            {
                figure.LineTo(Position(data, data.Points[i]));
            }

            figure.EndFigure(false);
        }

        context.DrawGeometry(null, pen, line);
    }

    private void DrawCrosshair(DrawingContext context, HistoryChartData data)
    {
        if (HoverTick is not { } tick)
        {
            return;
        }

        foreach (var point in data.Points)
        {
            if (point.TickMs != tick)
            {
                continue;
            }

            var x = Snap(X(data, tick));
            context.DrawLine(new Pen(ReferenceBrush, 1), new Point(x, 0), new Point(x, Bounds.Height));
            if (point.Value is not null)
            {
                context.DrawEllipse(LineBrush, null, Position(data, point), 3, 3);
            }

            return;
        }
    }

    private Point Position(HistoryChartData data, HistoryPoint point) =>
        new(X(data, point.TickMs), Y(data, point.Value ?? 0));

    private double X(HistoryChartData data, long tick) =>
        (tick - data.StartTickMs) / (double)Math.Max(1, data.EndTickMs - data.StartTickMs) * Bounds.Width;

    // strips stack without gaps, so keep lines away from the neighbours above and below
    private const double Inset = 5;

    private double Y(HistoryChartData data, double value) =>
        Inset + (data.Maximum - value) / (data.Maximum - data.Minimum) * Math.Max(0, Bounds.Height - 2 * Inset);

    private static double Snap(double value) => Math.Floor(value) + 0.5;
}
