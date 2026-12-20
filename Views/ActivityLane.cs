using System;
using Avalonia;
using Avalonia.Controls;

namespace playroom.Views;

/// <summary>
/// Vertically centres its children and places each child's centre at a horizontal fraction of the width,
/// keeping the child inside the lane.
/// </summary>
public sealed class ActivityLane : Panel
{
    public static readonly StyledProperty<double> AnchorProperty =
        AvaloniaProperty.Register<ActivityLane, double>(nameof(Anchor), 0.5);

    // smallest gap between a child and the left or right edge
    private const double Inset = 12;

    static ActivityLane() => AffectsArrange<ActivityLane>(AnchorProperty);

    // 0 is the left edge and 1 the right edge
    public double Anchor
    {
        get => GetValue(AnchorProperty);
        set => SetValue(AnchorProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var height = 0d;
        foreach (var child in Children)
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }

        // the lane takes whatever width its parent gives it, so it asks for none
        return new Size(0, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children)
        {
            var size = child.DesiredSize;
            var max = finalSize.Width - Inset - size.Width;

            // a child too wide for the insets is centred instead
            var x = max < Inset
                ? (finalSize.Width - size.Width) / 2
                : Math.Clamp(Anchor * finalSize.Width - size.Width / 2, Inset, max);
            child.Arrange(new Rect(new Point(x, (finalSize.Height - size.Height) / 2), size));
        }

        return finalSize;
    }
}
