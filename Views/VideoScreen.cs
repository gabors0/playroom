using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using playroom.ViewModels;

namespace playroom.Views;

/// <summary>Samples decoded frames without blocking the decoder on the Avalonia dispatcher.</summary>
public sealed class VideoScreen : Image
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private WriteableBitmap? _bitmap;
    private QueueTrackViewModel? _track;
    private int _lastFrame = -1;

    public VideoScreen()
    {
        _timer.Tick += (_, _) =>
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (_track != vm.Player.CurrentTrack)
            {
                _track = vm.Player.CurrentTrack;
                _lastFrame = -1;
                Source = null;
            }
            if (!IsEffectivelyVisible || !vm.Player.HasVideo ||
                vm.Frames?.TryRead(ref _bitmap, ref _lastFrame) != true) return;
            Source = _bitmap;
            InvalidateVisual();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (IsVisible) _timer.Start();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty) return;
        if (IsVisible && TopLevel.GetTopLevel(this) != null) _timer.Start();
        else ReleaseFrame();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ReleaseFrame();
        base.OnDetachedFromVisualTree(e);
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
