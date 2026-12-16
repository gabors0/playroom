using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace playroom.Views;

/// <summary>A small animated playing indicator next to the current title.</summary>
public sealed class PlaybackMeter : Control
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(55) };
    private readonly Pen _pen = new(Brushes.White, 2.5, lineCap: PenLineCap.Round);

    public PlaybackMeter()
    {
        _timer.Tick += (_, _) => { if (IsEffectivelyVisible) InvalidateVisual(); };
        AttachedToVisualTree += (_, _) => UpdateTimer();
        DetachedFromVisualTree += (_, _) => _timer.Stop();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty) UpdateTimer();
    }

    private void UpdateTimer()
    {
        if (IsVisible && TopLevel.GetTopLevel(this) != null) _timer.Start();
        else _timer.Stop();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var time = Environment.TickCount64 * 0.008;
        for (var i = 0; i < 5; i++)
        {
            var half = 1.5 + 5 * Math.Abs(Math.Sin(time + i * 1.2));
            var x = 3 + i * 5;
            context.DrawLine(_pen, new Point(x, 8 - half), new Point(x, 8 + half));
        }
    }
}
