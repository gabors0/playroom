using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using playroom.Models;

namespace playroom.Services;

/// <summary>Bounded, session-private disk cache. Random seeks allocate only the chunks received.</summary>
internal sealed class ChunkCache(int capacity = 4096) : IDisposable
{
    private readonly object _gate = new();
    private readonly (Guid File, int Index)[] _slots = new (Guid, int)[capacity];
    private readonly Dictionary<Guid, Dictionary<int, int>> _files = new();
    private readonly HashSet<Guid> _pinned = new();
    private FileStream? _disk;
    private int _cursor;
    private bool _disposed;

    internal string? FilePath => _disk?.Name;

    private static FileStream Open()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (OperatingSystem.IsLinux())
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            root = !string.IsNullOrEmpty(xdg) && Path.IsPathFullyQualified(xdg)
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
        }

        var folder = Directory.CreateDirectory(Path.Combine(root, "playroom", "cache"));
        return new FileStream(Path.Combine(folder.FullName, $"{Guid.NewGuid():N}.chunks"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1,
            FileOptions.RandomAccess | FileOptions.DeleteOnClose);
    }

    public byte[]? Read(MediaOffer file, int index)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_files.TryGetValue(file.FileId, out var map) || !map.TryGetValue(index, out var slot))
            {
                return null;
            }

            var bytes = new byte[file.LengthOf(index)];
            _disk!.Position = (long)slot * MediaOffer.BlockSize;
            _disk.ReadExactly(bytes);
            return bytes;
        }
    }

    public bool Contains(Guid id, int index)
    {
        lock (_gate)
        {
            return _files.TryGetValue(id, out var map) && map.ContainsKey(index);
        }
    }

    public int Count(Guid id)
    {
        lock (_gate)
        {
            return _files.GetValueOrDefault(id)?.Count ?? 0;
        }
    }

    // keep the host's only copy of a completed upload if the uploader leaves
    public bool PinIfComplete(MediaOffer file)
    {
        lock (_gate)
        {
            if (Count(file.FileId) != file.ChunkCount)
            {
                return false;
            }

            _pinned.Add(file.FileId);
            return true;
        }
    }

    public Guid Write(MediaOffer file, int index, byte[] bytes, CancellationToken cancellation)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellation.ThrowIfCancellationRequested();
            if (bytes.Length == 0 || bytes.Length != file.LengthOf(index))
            {
                throw new InvalidDataException("Unexpected audio chunk length.");
            }

            if (_files.TryGetValue(file.FileId, out var existing) && existing.ContainsKey(index))
            {
                return Guid.Empty;
            }

            _disk ??= Open();
            for (var attempt = 0; attempt < _slots.Length; attempt++)
            {
                var slot = _cursor;
                _cursor = (_cursor + 1) % _slots.Length;
                var old = _slots[slot];
                if (_pinned.Contains(old.File))
                {
                    continue;
                }

                _files.GetValueOrDefault(old.File)?.Remove(old.Index);
                _slots[slot] = default;
                _disk.Position = (long)slot * MediaOffer.BlockSize;
                _disk.Write(bytes);
                _slots[slot] = (file.FileId, index);
                if (!_files.TryGetValue(file.FileId, out var map))
                {
                    _files[file.FileId] = map = new();
                }

                map[index] = slot;
                return old.File;
            }

            // when all slots are pinned, the caller can still stream the requested bytes
            return Guid.Empty;
        }
    }

    public void Remove(Guid id)
    {
        lock (_gate)
        {
            _pinned.Remove(id);
            if (_files.Remove(id, out var map))
            {
                foreach (var slot in map.Values)
                {
                    _slots[slot] = default;
                }
            }

            if (_files.Count == 0)
            {
                _disk?.Dispose();
                _disk = null;
                _cursor = 0;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _disk?.Dispose();
            _disk = null;
            _files.Clear();
        }
    }
}
