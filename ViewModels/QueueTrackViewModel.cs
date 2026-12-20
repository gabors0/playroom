using System;
using System.Collections.Generic;
using System.Linq;
using playroom.Models;

namespace playroom.ViewModels;

/// <summary>A queue entry with local playback state and an optional shared identity.</summary>
public sealed class QueueTrackViewModel : ViewModelBase
{
    // stores display data and media source for one queued song
    public QueueTrackViewModel(MediaSource source, TrackMetadata metadata, string addedBy, bool isReady = true,
        Guid id = default, Guid fileId = default,
        IReadOnlyList<string>? audioTrackHints = null, IReadOnlyList<string>? subtitleTrackHints = null)
    {
        Id = id;
        MediaTrackId = id == Guid.Empty ? Guid.NewGuid() : id;
        FileId = fileId;
        Source = source;
        Title = metadata.Title;
        Artist = metadata.Artist;
        Album = metadata.Album;
        FileName = metadata.FileName;
        DisplayTitle = metadata.DisplayTitle;
        AddedBy = addedBy;
        AudioTrackHints = audioTrackHints;
        SubtitleTrackHints = subtitleTrackHints;
        _duration = metadata.Duration;
        _isReady = isReady;
    }

    public Guid Id { get; }
    // unique per queue entry even in solo mode so OS media controls can identify tracks
    internal Guid MediaTrackId { get; }
    public Guid FileId { get; }
    internal IReadOnlyList<string>? AudioTrackHints { get; }
    internal IReadOnlyList<string>? SubtitleTrackHints { get; }

    private readonly Dictionary<Guid, bool> _buffers = new();
    private int _cachedPercent;

    public bool IsRemote => !Source.IsLocalFile;
    public bool ShowCacheProgress => IsRemote && CachedPercent < 100;
    public string Subtitle => string.Join("  ·  ", new[] { Artist, Album,
        Source.IsVideo ? "Video" : string.IsNullOrWhiteSpace(Artist) ? System.IO.Path.GetExtension(FileName)
            .TrimStart('.').ToUpperInvariant() : null }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public string TransferText => IsRemote ? $"{CachedPercent}%" : Source.IsVideo ? "Video" : "Local";
    public int CachedPercent
    {
        get => _cachedPercent;
        internal set
        {
            if (SetProperty(ref _cachedPercent, value))
            {
                OnPropertyChanged(nameof(ShowCacheProgress));
                OnPropertyChanged(nameof(StatusSymbol));
                OnPropertyChanged(nameof(TransferText));
                OnPropertyChanged(nameof(StatusTooltip));
            }
        }
    }

    internal void SetBufferState(Guid member, bool? complete)
    {
        if (complete.HasValue)
        {
            _buffers[member] = complete.Value;
        }
        else
        {
            _buffers.Remove(member);
        }

        OnPropertyChanged(nameof(StatusTooltip));
    }

    public MediaSource Source { get; }

    public string Title { get; }

    public string? Artist { get; }

    public string? Album { get; }

    public string ArtistText => string.IsNullOrWhiteSpace(Artist) ? "-" : Artist;

    public string AlbumText => string.IsNullOrWhiteSpace(Album) ? "-" : Album;

    public string? ArtistTooltip => string.IsNullOrWhiteSpace(Artist) ? null : Artist;

    public string? AlbumTooltip => string.IsNullOrWhiteSpace(Album) ? null : Album;

    public string FileName { get; }

    public string DisplayTitle { get; }

    public string AddedBy { get; }

    private TimeSpan _duration;

    public TimeSpan Duration
    {
        get => _duration;
        set
        {
            var normalized = value < TimeSpan.Zero ? TimeSpan.Zero : value;

            if (SetProperty(ref _duration, normalized))
            {
                OnPropertyChanged(nameof(DurationText));
            }
        }
    }

    public string DurationText => Duration > TimeSpan.Zero ? FormatTime(Duration) : "--:--";

    public string DetailsTooltip
    {
        get
        {
            var lines = new List<string> { Title };

            if (!string.IsNullOrWhiteSpace(Artist))
            {
                lines.Add($"Artist: {Artist}");
            }

            if (!string.IsNullOrWhiteSpace(Album))
            {
                lines.Add($"Album: {Album}");
            }

            if (!string.Equals(FileName, Title, StringComparison.OrdinalIgnoreCase))
            {
                lines.Add($"File: {FileName}");
            }

            return string.Join(Environment.NewLine, lines);
        }
    }

    // a proxy source is playable before the entire track is cached
    private bool _isReady;

    public bool IsReady
    {
        get => _isReady;
        set
        {
            if (SetProperty(ref _isReady, value))
            {
                OnPropertyChanged(nameof(IsDownloading));
                OnPropertyChanged(nameof(StatusSymbol));
                OnPropertyChanged(nameof(StatusTooltip));
            }
        }
    }

    public bool IsDownloading => !IsReady;

    // true for the track loaded in the player
    private bool _isCurrent;

    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (SetProperty(ref _isCurrent, value))
            {
                OnPropertyChanged(nameof(StatusSymbol));
                OnPropertyChanged(nameof(StatusTooltip));
            }
        }
    }

    public string StatusSymbol => IsCurrent ? "▶" : IsRemote && CachedPercent < 100 ? "↓" : IsReady ? "✓" : "⟳";

    public string StatusTooltip
    {
        get
        {
            var status = IsRemote ? $"Cached {CachedPercent}%" : "Local file";
            if (_buffers.Count > 0)
            {
                status += $" · {_buffers.Count} buffered · {_buffers.Values.Count(v => v)} cached";
            }

            return IsCurrent ? $"Now playing · {status}" : status;
        }
    }

    // formats as m:ss, or h:mm:ss for long files
    public static string FormatTime(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
        {
            time = TimeSpan.Zero;
        }

        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
    }
}
