using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using LibVLCSharp.Shared;

namespace playroom.Services;

/// <summary>One pinned LibVLC output buffer. The UI samples completed frames at its own rate.</summary>
internal sealed class VideoFrames
{
    private const double MaxWidth = 1920, MaxHeight = 1080;

    private readonly object _gate = new();
    private byte[]? _pixels;
    private int _offset, _width, _height, _pitch;
    private bool _ready;
    private bool _writing;
    private int _displayed;
    internal int Displayed => System.Threading.Volatile.Read(ref _displayed);

    public void Attach(MediaPlayer player)
    {
        player.SetVideoFormatCallbacks(Configure, Cleanup);
        player.SetVideoCallbacks(Lock, Unlock, Display);
    }

    private uint Configure(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height,
        ref uint pitches, ref uint lines)
    {
        if (width == 0 || height == 0) return 0;
        // fit within 1080p so a 4k source doesn't hold 4k-sized frame copies in memory
        var scale = Math.Min(1, Math.Min(MaxWidth / width, MaxHeight / height));
        width = (uint)Math.Max(1, Math.Round(width * scale));
        height = (uint)Math.Max(1, Math.Round(height * scale));
        pitches = (width * 4 + 31) & ~31u;
        lines = (height + 31) & ~31u;
        Marshal.WriteInt32(chroma, 0x32335652); // RV32
        lock (_gate)
        {
            _width = (int)width;
            _height = (int)height;
            _pitch = (int)pitches;
            _pixels = GC.AllocateArray<byte>((int)(pitches * lines) + 32, pinned: true);
            _offset = (int)(-Marshal.UnsafeAddrOfPinnedArrayElement(_pixels, 0).ToInt64() & 31);
            _ready = false;
            _writing = false;
        }
        return 1;
    }

    private IntPtr Lock(IntPtr opaque, IntPtr planes)
    {
        lock (_gate)
        {
            _writing = true;
            Marshal.WriteIntPtr(planes, Marshal.UnsafeAddrOfPinnedArrayElement(_pixels!, _offset));
        }
        return IntPtr.Zero;
    }

    private void Unlock(IntPtr opaque, IntPtr picture, IntPtr planes)
    {
        lock (_gate) _writing = false;
    }

    private void Display(IntPtr opaque, IntPtr picture)
    {
        lock (_gate)
        {
            _ready = true;
            _displayed++;
        }
    }

    private void Cleanup(ref IntPtr opaque)
    {
        lock (_gate)
        {
            _pixels = null;
            _ready = false;
        }
    }

    public void Reset()
    {
        lock (_gate) _ready = false;
    }

    // Both layouts can request the same paused frame after a resize.
    public bool TryRead(ref WriteableBitmap? bitmap, ref int lastFrame)
    {
        lock (_gate)
        {
            if (_writing || !_ready || _pixels == null || lastFrame == _displayed) return false;
            var size = new PixelSize(_width, _height);
            if (bitmap == null || bitmap.PixelSize != size)
            {
                bitmap?.Dispose();
                bitmap = new WriteableBitmap(size, new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Opaque);
            }
            using var target = bitmap.Lock();
            for (var row = 0; row < _height; row++)
            {
                Marshal.Copy(_pixels, _offset + row * _pitch, target.Address + row * target.RowBytes, _width * 4);
            }
            lastFrame = _displayed;
            return true;
        }
    }
}
