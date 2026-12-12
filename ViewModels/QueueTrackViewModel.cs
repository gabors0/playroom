using System;

namespace playroom.ViewModels;

public sealed class QueueTrackViewModel : ViewModelBase
{
    // stores display data for one queued song
    public QueueTrackViewModel(string title, string addedBy, TimeSpan duration, bool isReady)
    {
        Title = title;
        AddedBy = addedBy;
        Duration = duration;
        _isReady = isReady;
    }

    public string Title { get; }

    public string AddedBy { get; }

    public TimeSpan Duration { get; }

    public string DurationText => FormatTime(Duration);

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
    public static string FormatTime(TimeSpan time) =>
        time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
}
