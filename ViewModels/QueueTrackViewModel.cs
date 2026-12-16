using System;
using System.Collections.Generic;
using playroom.Models;

namespace playroom.ViewModels;

/// <summary>A queue entry with local playback state and an optional shared identity.</summary>
public sealed class QueueTrackViewModel : ViewModelBase
{
    // stores display data and media source for one queued song
    public QueueTrackViewModel(MediaSource source, TrackMetadata metadata, string addedBy, bool isReady = true, Guid id = default)
    {
        Id = id;
        Source = source;
        Title = metadata.Title;
        Artist = metadata.Artist;
        Album = metadata.Album;
        FileName = metadata.FileName;
        DisplayTitle = metadata.DisplayTitle;
        AddedBy = addedBy;
        _duration = metadata.Duration;
        _isReady = isReady;
    }

    public Guid Id { get; }

    public MediaSource Source { get; }

    public string Title { get; }

    public string? Artist { get; }

    public string? Album { get; }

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

    // false while the file is still downloading to this machine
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

    public string StatusSymbol => IsCurrent ? "▶" : IsReady ? "✓" : "⟳";

    public string StatusTooltip => IsCurrent ? "Now playing" : IsReady ? "Ready" : "Downloading...";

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
