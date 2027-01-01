using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace playroom.Views;

/// <summary>
/// Horizontal seek slider that renders a buffered-range bar inside Semi's unfilled track
/// while keeping stock Slider dragging, wheel seeking, tooltips, keyboard navigation, and theming.
/// </summary>
public sealed class BufferedSlider : Slider
{
    public static readonly StyledProperty<double> BufferedValueProperty =
        AvaloniaProperty.Register<BufferedSlider, double>(nameof(BufferedValue));

    public static readonly StyledProperty<IBrush?> BufferedBrushProperty =
        AvaloniaProperty.Register<BufferedSlider, IBrush?>(nameof(BufferedBrush));

    private RepeatButton? _increaseButton;
    private Grid? _increaseGrid;
    private Border? _bufferedBar;

    protected override Type StyleKeyOverride => typeof(Slider);

    public double BufferedValue
    {
        get => GetValue(BufferedValueProperty);
        set => SetValue(BufferedValueProperty, value);
    }

    public IBrush? BufferedBrush
    {
        get => GetValue(BufferedBrushProperty);
        set => SetValue(BufferedBrushProperty, value);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        DetachIncreaseTrack();
        base.OnApplyTemplate(e);

        _increaseButton = e.NameScope.Find<RepeatButton>("PART_IncreaseButton");
        if (_increaseButton is null)
        {
            return;
        }

        _increaseButton.TemplateApplied += OnIncreaseButtonTemplateApplied;
        TryAttachIncreaseGrid();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == BufferedBrushProperty && _bufferedBar is not null)
        {
            _bufferedBar.Background = BufferedBrush;
            return;
        }

        if (change.Property == BufferedValueProperty ||
            change.Property == ValueProperty ||
            change.Property == MinimumProperty ||
            change.Property == MaximumProperty)
        {
            UpdateBufferedBar();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachIncreaseTrack();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnIncreaseButtonTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        TryAttachIncreaseGrid();
    }

    private void TryAttachIncreaseGrid()
    {
        if (_increaseButton is null)
        {
            return;
        }

        var grid = _increaseButton.GetVisualChildren().OfType<Grid>().FirstOrDefault();
        if (grid is null || ReferenceEquals(grid, _increaseGrid))
        {
            UpdateBufferedBar();
            return;
        }

        DetachIncreaseGrid();
        _increaseGrid = grid;
        _increaseGrid.PropertyChanged += OnIncreaseGridPropertyChanged;

        var trackBg = grid.Children.OfType<Border>().FirstOrDefault(b => b.Name == "TrackBackground");
        var height = trackBg is not null && !double.IsNaN(trackBg.Height) ? trackBg.Height : 4;
        var radius = trackBg?.CornerRadius ?? new CornerRadius(2);

        _bufferedBar = new Border
        {
            Name = "PART_BufferedTrack",
            IsHitTestVisible = false,
            Height = height,
            CornerRadius = new CornerRadius(0, radius.TopRight, radius.BottomRight, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.45,
            Background = BufferedBrush,
            IsVisible = false,
        };

        var insertAt = trackBg is not null ? grid.Children.IndexOf(trackBg) + 1 : grid.Children.Count;
        grid.Children.Insert(insertAt, _bufferedBar);
        UpdateBufferedBar();
    }

    private void OnIncreaseGridPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty)
        {
            UpdateBufferedBar();
        }
    }

    private void UpdateBufferedBar()
    {
        if (_bufferedBar is null || _increaseGrid is null)
        {
            return;
        }

        var remaining = Maximum - Value;
        var trackWidth = _increaseGrid.Bounds.Width;
        if (remaining <= 0 || trackWidth <= 0 || BufferedValue <= Value)
        {
            _bufferedBar.Width = 0;
            _bufferedBar.IsVisible = false;
            return;
        }

        var fraction = Math.Clamp((BufferedValue - Value) / remaining, 0, 1);
        var width = trackWidth * fraction;
        _bufferedBar.Width = width;
        _bufferedBar.IsVisible = width > 0.5;
    }

    private void DetachIncreaseTrack()
    {
        if (_increaseButton is not null)
        {
            _increaseButton.TemplateApplied -= OnIncreaseButtonTemplateApplied;
            _increaseButton = null;
        }

        DetachIncreaseGrid();
    }

    private void DetachIncreaseGrid()
    {
        if (_increaseGrid is not null)
        {
            _increaseGrid.PropertyChanged -= OnIncreaseGridPropertyChanged;
            if (_bufferedBar is not null)
            {
                _increaseGrid.Children.Remove(_bufferedBar);
            }

            _increaseGrid = null;
        }

        _bufferedBar = null;
    }
}
