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
    internal int Capacity => _slots.Length;

    public long OccupiedBytes
    {
        get { lock (_gate) return _disk?.Length ?? 0; }
    }

    public Guid[] Trim(Guid playing)
    {
        lock (_gate)
        {
            var cleared = new List<Guid>();
            foreach (var id in new List<Guid>(_files.Keys))
            {
                if (id == playing || _pinned.Contains(id)) continue;
                Remove(id);
                cleared.Add(id);
            }

            if (_disk != null)
            {
                var last = Array.FindLastIndex(_slots, slot => slot.File != Guid.Empty);
                var end = (long)(last + 1) * MediaOffer.BlockSize;
                if (end < _disk.Length) _disk.SetLength(end);
                _cursor = (last + 1) % _slots.Length;
            }
            return cleared.ToArray();
        }
    }

    private static FileStream Open()
    {
        var folder = Directory.CreateDirectory(AppPaths.Cache);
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

    // returns the last contiguous cached chunk index starting at startIndex, or -1 if startIndex is absent
    public int ContiguousEnd(Guid id, int startIndex, int maxIndex)
    {
        lock (_gate)
        {
            if (!_files.TryGetValue(id, out var map) || !map.ContainsKey(startIndex))
            {
                return -1;
            }

            var end = startIndex;
            while (end < maxIndex && map.ContainsKey(end + 1))
            {
                end++;
            }

            return end;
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

    public Guid Write(MediaOffer file, int index, byte[] bytes, CancellationToken cancellation,
        Func<Guid, int, bool>? isProtected = null)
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
            // pass 0 skips pinned and protected active read-ahead slots; pass 1 falls back to any unpinned slot
            for (var pass = 0; pass < (isProtected is null ? 1 : 2); pass++)
            {
                for (var attempt = 0; attempt < _slots.Length; attempt++)
                {
                    var slot = _cursor;
                    _cursor = (_cursor + 1) % _slots.Length;
                    var old = _slots[slot];
                    if (old.File != Guid.Empty && (_pinned.Contains(old.File) ||
                            (pass == 0 && isProtected?.Invoke(old.File, old.Index) == true)))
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
