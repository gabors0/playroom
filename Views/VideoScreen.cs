using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using playroom.ViewModels;

namespace playroom.Views;

/// <summary>Samples decoded frames without blocking the decoder on the Avalonia dispatcher.</summary>
public sealed class VideoScreen : Image
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly List<Visual> _watchedAncestors = [];
    private WriteableBitmap? _bitmap;
    private QueueTrackViewModel? _track;
    private int _lastFrame = -1;

    internal bool IsTimerRunning => _timer.IsEnabled;
    internal bool HasAllocatedBitmap => _bitmap is not null;

    public VideoScreen()
    {
        _timer.Tick += (_, _) =>
        {
            if (!IsEffectivelyVisible)
            {
                ReleaseFrame();
                return;
            }

            if (DataContext is not MainWindowViewModel vm) return;
            if (_track != vm.Player.CurrentTrack)
            {
                _track = vm.Player.CurrentTrack;
                _lastFrame = -1;
                Source = null;
            }

            if (!vm.Player.HasVideo || vm.Frames?.TryRead(ref _bitmap, ref _lastFrame) != true) return;
            Source = _bitmap;
            InvalidateVisual();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        WatchAncestors();
        UpdatePlaybackTimer();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty) return;
        UpdatePlaybackTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        UnwatchAncestors();
        ReleaseFrame();
        base.OnDetachedFromVisualTree(e);
    }

    private void WatchAncestors()
    {
        UnwatchAncestors();
        foreach (var ancestor in this.GetVisualAncestors())
        {
            ancestor.PropertyChanged += OnAncestorPropertyChanged;
            _watchedAncestors.Add(ancestor);
        }
    }

    private void UnwatchAncestors()
    {
        foreach (var ancestor in _watchedAncestors)
        {
            ancestor.PropertyChanged -= OnAncestorPropertyChanged;
        }

        _watchedAncestors.Clear();
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty)
        {
            UpdatePlaybackTimer();
        }
    }

    private void UpdatePlaybackTimer()
    {
        if (TopLevel.GetTopLevel(this) is not null && IsEffectivelyVisible)
        {
            if (!_timer.IsEnabled) _timer.Start();
        }
        else
        {
            ReleaseFrame();
        }
    }

    private void ReleaseFrame()
    {
        _timer.Stop();
        _track = null;
        _lastFrame = -1;
        Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
    }
}
