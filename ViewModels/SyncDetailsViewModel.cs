using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>Live, on-demand sync and transfer diagnostics for the current or selected queue item.</summary>
public sealed class SyncDetailsViewModel : ViewModelBase, IDisposable
{
    private readonly Func<RoomSession?> _getSession;
    private readonly Func<RoomViewModel?> _getRoom;
    private readonly PlayerViewModel _player;
    private readonly ObservableCollection<QueueTrackViewModel> _queue;
    private readonly Func<QueueTrackViewModel?, bool> _canSyncTrack;
    private readonly Action<QueueTrackViewModel?> _syncTrackNow;
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    // keeps the charts filled while the panel is closed
    private readonly DispatcherTimer _historyTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly SyncHistory _history = new();
    private readonly HistoryChartViewModel _downloadChart;
    private readonly HistoryChartViewModel _uploadChart;
    private readonly HistoryChartViewModel _bufferChart;
    private readonly HistoryChartViewModel _driftChart;
    private readonly HistoryChartViewModel _roundTripChart;
    private readonly DispatcherTimer _copyFeedbackTimer = new() { Interval = TimeSpan.FromSeconds(1.8) };

    private QueueTrackViewModel? _selectedTrack;
    private bool _followCurrent = true;
    private bool _subscribed;
    private bool _copyTimerSubscribed;
    private SyncDetailsSnapshot? _lastSnapshot;
    private Guid _prevSampleFileId;
    private long _prevSampleTickMs;
    private double _prevBufferedAheadSeconds;
    private long _prevBufferedAheadBytes;
    private Guid _prevHistoryTrackId;
    private int _prevHistoryStallCount;

    internal SyncDetailsViewModel(
        Func<RoomSession?> getSession,
        Func<RoomViewModel?> getRoom,
        PlayerViewModel player,
        ObservableCollection<QueueTrackViewModel> queue,
        Func<QueueTrackViewModel?, bool> canSyncTrack,
        Action<QueueTrackViewModel?> syncTrackNow)
    {
        _getSession = getSession;
        _getRoom = getRoom;
        _player = player;
        _queue = queue;
        _canSyncTrack = canSyncTrack;
        _syncTrackNow = syncTrackNow;

        CloseCommand = new RelayCommand(Close);
        FollowCurrentCommand = new RelayCommand(FollowCurrent);
        SyncNowCommand = new RelayCommand(RunSyncNow);

        _downloadChart = new("Download", s => s.DownloadBytesPerSecond, SyncDiagnostics.FormatBitsPerSec,
            (values, needed) => needed is { } rate
                ? $"Needs {SyncDiagnostics.FormatBitsPerSec(rate)} (dashed)"
                : $"Peak {SyncDiagnostics.FormatBitsPerSec(values.Max())}",
            minimumSpan: 12_500, aroundZero: false, ShareHover);
        _uploadChart = new("Upload", s => s.UploadBytesPerSecond, SyncDiagnostics.FormatBitsPerSec,
            (values, _) => $"Peak {SyncDiagnostics.FormatBitsPerSec(values.Max())}",
            minimumSpan: 12_500, aroundZero: false, ShareHover);
        _bufferChart = new("Buffered ahead", s => s.BufferedAheadSeconds, SyncDiagnostics.FormatSpanCompact,
            (values, _) => $"Lowest {SyncDiagnostics.FormatSpanCompact(values.Min())}",
            minimumSpan: 5, aroundZero: false, ShareHover);
        _driftChart = new("Drift", s => s.DriftMs, FormatMs,
            (values, _) => $"{FormatMs(values.Min())} to {FormatMs(values.Max())}",
            minimumSpan: 250, aroundZero: true, ShareHover);
        _roundTripChart = new("Round trip", s => s.RoundTripMs, value => $"{value:0} ms",
            (values, _) => $"{values.Min():0} to {values.Max():0} ms",
            minimumSpan: 50, aroundZero: false, ShareHover);
        _historyTimer.Tick += OnHistoryTick;
    }

    private static string FormatMs(double value) => SyncDiagnostics.FormatSignedMs((long)Math.Round(value));

    public ICommand CloseCommand { get; }
    public ICommand FollowCurrentCommand { get; }
    public ICommand SyncNowCommand { get; }

    internal bool IsTimerRunning => _refreshTimer.IsEnabled;
    internal bool HasActiveSubscriptions => _subscribed;
    internal bool IsRecordingHistory => _historyTimer.IsEnabled;
    internal SyncHistory History => _history;
    internal SyncDetailsSnapshot? LastSnapshot => _lastSnapshot;

    /// <summary>Charts that apply to the current item and role.</summary>
    public ObservableCollection<HistoryChartViewModel> Charts { get; } = [];

    private bool _hasCharts;
    public bool HasCharts
    {
        get => _hasCharts;
        private set => SetProperty(ref _hasCharts, value);
    }

    private bool _hasStallsInCharts;
    public bool HasStallsInCharts
    {
        get => _hasStallsInCharts;
        private set => SetProperty(ref _hasStallsInCharts, value);
    }

    private SyncStatusLevel _statusLevel;
    internal SyncStatusLevel StatusLevel
    {
        get => _statusLevel;
        private set
        {
            if (SetProperty(ref _statusLevel, value))
            {
                OnPropertyChanged(nameof(IsGood));
                OnPropertyChanged(nameof(IsWarning));
                OnPropertyChanged(nameof(IsProblem));
            }
        }
    }

    public bool IsGood => _statusLevel == SyncStatusLevel.Good;
    public bool IsWarning => _statusLevel == SyncStatusLevel.Warning;
    public bool IsProblem => _statusLevel == SyncStatusLevel.Problem;

    private string _statusText = "Nothing playing";
    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    private bool _showUpload;
    public bool ShowUpload
    {
        get => _showUpload;
        private set => SetProperty(ref _showUpload, value);
    }

    private string _uploadText = "-";
    public string UploadText
    {
        get => _uploadText;
        private set => SetProperty(ref _uploadText, value);
    }

    private bool _isOpen;
    public bool IsOpen
    {
        get => _isOpen;
        private set => SetProperty(ref _isOpen, value);
    }

    private string _scopeText = "Room";
    public string ScopeText
    {
        get => _scopeText;
        private set => SetProperty(ref _scopeText, value);
    }

    private string _itemTitle = string.Empty;
    public string ItemTitle
    {
        get => _itemTitle;
        private set
        {
            if (SetProperty(ref _itemTitle, value))
            {
                OnPropertyChanged(nameof(HasItemTitle));
            }
        }
    }

    public bool HasItemTitle => _itemTitle.Length > 0;

    private bool _canFollowCurrent;
    public bool CanFollowCurrent
    {
        get => _canFollowCurrent;
        private set => SetProperty(ref _canFollowCurrent, value);
    }

    private bool _canSyncNow;
    public bool CanSyncNow
    {
        get => _canSyncNow;
        private set => SetProperty(ref _canSyncNow, value);
    }

    private string _connectionText = "-";
    public string ConnectionText
    {
        get => _connectionText;
        private set => SetProperty(ref _connectionText, value);
    }

    private bool _showPlaybackRows;
    public bool ShowPlaybackRows
    {
        get => _showPlaybackRows;
        private set => SetProperty(ref _showPlaybackRows, value);
    }

    private string _playbackStateText = "Stopped";
    public string PlaybackStateText
    {
        get => _playbackStateText;
        private set => SetProperty(ref _playbackStateText, value);
    }

    private string _expectedPositionText = "-";
    public string ExpectedPositionText
    {
        get => _expectedPositionText;
        private set => SetProperty(ref _expectedPositionText, value);
    }

    private string _localPositionText = "-";
    public string LocalPositionText
    {
        get => _localPositionText;
        private set => SetProperty(ref _localPositionText, value);
    }

    private string _driftText = "-";
    public string DriftText
    {
        get => _driftText;
        private set => SetProperty(ref _driftText, value);
    }

    private string _correctionsText = "0";
    public string CorrectionsText
    {
        get => _correctionsText;
        private set => SetProperty(ref _correctionsText, value);
    }

    private string _lastCorrectionText = "None";
    public string LastCorrectionText
    {
        get => _lastCorrectionText;
        private set => SetProperty(ref _lastCorrectionText, value);
    }

    private string _stallsText = "0";
    public string StallsText
    {
        get => _stallsText;
        private set => SetProperty(ref _stallsText, value);
    }

    private string _lastStallText = string.Empty;
    public string LastStallText
    {
        get => _lastStallText;
        private set
        {
            if (SetProperty(ref _lastStallText, value))
            {
                OnPropertyChanged(nameof(HasLastStall));
            }
        }
    }

    public bool HasLastStall => _lastStallText.Length > 0;

    private string _roundTripText = "-";
    public string RoundTripText
    {
        get => _roundTripText;
        private set => SetProperty(ref _roundTripText, value);
    }

    private string _clockOffsetText = "-";
    public string ClockOffsetText
    {
        get => _clockOffsetText;
        private set => SetProperty(ref _clockOffsetText, value);
    }

    private bool _showTransferSection;
    public bool ShowTransferSection
    {
        get => _showTransferSection;
        private set => SetProperty(ref _showTransferSection, value);
    }

    private string _transferSourceText = "-";
    public string TransferSourceText
    {
        get => _transferSourceText;
        private set => SetProperty(ref _transferSourceText, value);
    }

    private string _cachedText = "-";
    public string CachedText
    {
        get => _cachedText;
        private set => SetProperty(ref _cachedText, value);
    }

    private string _bufferedAheadText = "-";
    public string BufferedAheadText
    {
        get => _bufferedAheadText;
        private set => SetProperty(ref _bufferedAheadText, value);
    }

    private string _downloadSpeedText = "-";
    public string DownloadSpeedText
    {
        get => _downloadSpeedText;
        private set => SetProperty(ref _downloadSpeedText, value);
    }

    private string _pendingFetchesText = "0";
    public string PendingFetchesText
    {
        get => _pendingFetchesText;
        private set => SetProperty(ref _pendingFetchesText, value);
    }

    private string _fetchLatencyText = "-";
    public string FetchLatencyText
    {
        get => _fetchLatencyText;
        private set => SetProperty(ref _fetchLatencyText, value);
    }

    private string _transferErrorsText = "0 failures, 0 timeouts";
    public string TransferErrorsText
    {
        get => _transferErrorsText;
        private set => SetProperty(ref _transferErrorsText, value);
    }

    private bool _showMediaSection;
    public bool ShowMediaSection
    {
        get => _showMediaSection;
        private set => SetProperty(ref _showMediaSection, value);
    }

    private string _fileSizeText = "-";
    public string FileSizeText
    {
        get => _fileSizeText;
        private set => SetProperty(ref _fileSizeText, value);
    }

    private string _bitrateNeededText = "-";
    public string BitrateNeededText
    {
        get => _bitrateNeededText;
        private set => SetProperty(ref _bitrateNeededText, value);
    }

    private string _hintText = string.Empty;
    public string HintText
    {
        get => _hintText;
        private set
        {
            if (SetProperty(ref _hintText, value))
            {
                OnPropertyChanged(nameof(HasHint));
            }
        }
    }

    public bool HasHint => _hintText.Length > 0;

    private string _copyButtonText = "Copy details";
    public string CopyButtonText
    {
        get => _copyButtonText;
        private set => SetProperty(ref _copyButtonText, value);
    }

    public void Toggle()
    {
        if (IsOpen)
        {
            Close();
        }
        else
        {
            Open(null);
        }
    }

    public void Open(QueueTrackViewModel? target)
    {
        if (_getRoom() is not { IsLocal: false })
        {
            Close();
            return;
        }

        if (target is null || ReferenceEquals(target, _player.CurrentTrack))
        {
            _selectedTrack = null;
            _followCurrent = true;
        }
        else
        {
            _selectedTrack = target;
            _followCurrent = false;
        }

        if (!IsOpen)
        {
            IsOpen = true;
            Subscribe();
        }

        Refresh();
    }

    public void Close()
    {
        Unsubscribe();
        StopCopyFeedback();
        _selectedTrack = null;
        _followCurrent = true;
        _lastSnapshot = null;
        _prevSampleFileId = Guid.Empty;
        _prevSampleTickMs = 0;
        ShareHover(null);
        IsOpen = false;
    }

    public string BuildReportText()
    {
        Refresh();
        return _lastSnapshot is { } snapshot
            ? SyncDiagnostics.FormatReport(snapshot)
            : "playroom Sync Details\nConnection: Disconnected";
    }

    public void NotifyCopied()
    {
        CopyButtonText = "Copied";
        _copyFeedbackTimer.Stop();
        if (!_copyTimerSubscribed)
        {
            _copyFeedbackTimer.Tick += OnCopyFeedbackTick;
            _copyTimerSubscribed = true;
        }

        _copyFeedbackTimer.Start();
    }

    internal void Refresh()
    {
        var session = _getSession();
        var room = _getRoom();
        if (room is null || room.IsLocal)
        {
            if (IsOpen)
            {
                Close();
            }

            return;
        }

        var track = ResolveInspectedTrack();
        var nowTickMs = Environment.TickCount64;
        var isCurrent = track is not null && ReferenceEquals(track, _player.CurrentTrack);
        var playback = _player.GetSyncSnapshot(track);
        var positionSeconds = isCurrent && playback.LocalPositionMs is { } posMs
            ? Math.Max(0, posMs / 1000d)
            : 0;
        var durationSeconds = track?.Duration.TotalSeconds ?? 0;
        var transfer = track is not null && session is not null
            ? session.Media.GetTransferSnapshot(track.FileId, nowTickMs, positionSeconds, durationSeconds)
            : null;
        if (track is not null && transfer is not null)
        {
            var shrinking = false;
            if (track.FileId == _prevSampleFileId && playback.IsPlaying && !playback.IsPreparing &&
                !transfer.IsReadAheadWindowFull && !transfer.ReachedEnd &&
                nowTickMs - _prevSampleTickMs is >= 400 and <= 5000)
            {
                shrinking = durationSeconds > 0
                    ? transfer.BufferedAheadSeconds < _prevBufferedAheadSeconds - 0.35
                    : transfer.BufferedAheadBytes < _prevBufferedAheadBytes - MediaOffer.BlockSize;
            }

            _prevSampleFileId = track.FileId;
            _prevSampleTickMs = nowTickMs;
            _prevBufferedAheadSeconds = transfer.BufferedAheadSeconds;
            _prevBufferedAheadBytes = transfer.BufferedAheadBytes;
            if (shrinking)
            {
                transfer = transfer with { IsBufferShrinking = true };
            }
        }
        else
        {
            _prevSampleFileId = Guid.Empty;
            _prevSampleTickMs = 0;
        }

        long? fileSize = transfer?.FileSizeBytes;
        var clock = session?.Clock;

        var snapshot = new SyncDetailsSnapshot(
            ConnectionKind: room.ConnectionKind,
            IsHost: room.IsHost,
            Role: room.LocalMember?.Role ?? RoomRole.Guest,
            HasItem: track is not null,
            IsCurrentItem: isCurrent,
            IsVideo: track?.Source.IsVideo == true,
            Duration: track?.Duration ?? TimeSpan.Zero,
            FileSizeBytes: fileSize,
            Playback: playback,
            ClockSampleCount: clock?.SampleCount ?? 0,
            ClockLastRoundTripMs: clock?.LastRoundTripMs,
            ClockBestRoundTripMs: clock?.BestRoundTripMs,
            ClockOffsetMs: clock?.OffsetMs ?? 0,
            Transfer: transfer,
            SampledAtTickMs: nowTickMs,
            UploadBytesPerSecond: session?.Media.GetUploadBytesPerSecond(nowTickMs) ?? 0,
            UploadedBytes: session?.Media.UploadedBytes ?? 0);

        _lastSnapshot = snapshot;
        ApplySnapshot(snapshot, track);
    }

    private QueueTrackViewModel? ResolveInspectedTrack()
    {
        if (_followCurrent)
        {
            return _player.CurrentTrack;
        }

        if (_selectedTrack is not null && _queue.Contains(_selectedTrack))
        {
            return _selectedTrack;
        }

        _selectedTrack = null;
        _followCurrent = true;
        return _player.CurrentTrack;
    }

    internal void ApplySnapshot(SyncDetailsSnapshot snapshot, QueueTrackViewModel? track)
    {
        if (!snapshot.HasItem)
        {
            ScopeText = "Room · No item playing";
            ItemTitle = string.Empty;
        }
        else
        {
            var mediaType = snapshot.IsVideo ? "Video" : "Audio";
            ScopeText = snapshot.IsCurrentItem ? $"Current · {mediaType}" : $"Selected · {mediaType}";
            ItemTitle = track?.DisplayTitle ?? string.Empty;
        }

        CanFollowCurrent = !_followCurrent && _player.CurrentTrack is not null;
        CanSyncNow = _canSyncTrack(track);
        ConnectionText = SyncDiagnostics.FormatConnectionKind(snapshot.ConnectionKind);

        var stalls = snapshot.Playback.EffectiveStalls;
        ShowPlaybackRows = snapshot.Playback.HasTimeline;
        if (!snapshot.Playback.HasTimeline)
        {
            PlaybackStateText = snapshot.HasItem && !snapshot.IsCurrentItem
                ? "Not currently playing"
                : "Stopped";
            ExpectedPositionText = "-";
            LocalPositionText = "-";
            DriftText = "-";
            CorrectionsText = "0";
            LastCorrectionText = "None";
            StallsText = "0";
            LastStallText = string.Empty;
        }
        else
        {
            PlaybackStateText = snapshot.Playback.IsPreparing
                ? "Preparing"
                : stalls.IsCurrentlyStalled
                    ? "Buffering"
                    : snapshot.Playback.IsPlaying ? "Playing" : "Paused";
            ExpectedPositionText = SyncDiagnostics.FormatPosition(snapshot.Playback.ExpectedPositionMs);
            LocalPositionText = SyncDiagnostics.FormatPosition(snapshot.Playback.LocalPositionMs);
            DriftText = SyncDiagnostics.FormatDrift(snapshot.Playback.DriftMs, snapshot.Playback.IsPreparing);
            CorrectionsText = snapshot.Playback.CorrectionCount.ToString(CultureInfo.InvariantCulture);
            LastCorrectionText = SyncDiagnostics.FormatLastCorrection(snapshot.Playback.LastCorrection, snapshot.SampledAtTickMs);
            StallsText = SyncDiagnostics.FormatStallSummary(stalls, snapshot.SampledAtTickMs);
            LastStallText = stalls.LastStall is not null
                ? SyncDiagnostics.FormatLastStall(stalls.LastStall, snapshot.SampledAtTickMs)
                : string.Empty;
        }

        RoundTripText = SyncDiagnostics.FormatRoundTrip(
            snapshot.IsHost, snapshot.ClockLastRoundTripMs, snapshot.ClockBestRoundTripMs, snapshot.ClockSampleCount);
        ClockOffsetText = SyncDiagnostics.FormatClockOffset(
            snapshot.IsHost, snapshot.ClockOffsetMs, snapshot.ClockSampleCount);

        ShowTransferSection = snapshot.Transfer is not null;
        if (snapshot.Transfer is { } transfer)
        {
            TransferSourceText = SyncDiagnostics.FormatTransferSource(transfer.Source);
            CachedText = SyncDiagnostics.FormatCached(transfer);
            BufferedAheadText = SyncDiagnostics.FormatBufferedAhead(transfer, snapshot.Duration);
            DownloadSpeedText = SyncDiagnostics.FormatRecentSpeed(transfer);
            PendingFetchesText = SyncDiagnostics.FormatPendingFetches(transfer);
            FetchLatencyText = SyncDiagnostics.FormatFetchLatency(transfer);
            TransferErrorsText = SyncDiagnostics.FormatErrors(transfer);
        }

        ShowMediaSection = snapshot.HasItem;
        if (snapshot.HasItem)
        {
            var needed = SyncDiagnostics.AverageBytesPerSecondNeeded(snapshot.FileSizeBytes, snapshot.Duration);
            FileSizeText = snapshot.FileSizeBytes is > 0 and var size
                ? SyncDiagnostics.FormatBytes(size)
                : "Unknown";
            BitrateNeededText = SyncDiagnostics.FormatBitrateNeeded(needed);
        }

        var hint = SyncDiagnostics.EvaluateHint(snapshot);
        HintText = hint.Text;
        StatusLevel = hint.Level;
        StatusText = SyncDiagnostics.FormatStatus(hint.Level, snapshot);
        ShowUpload = snapshot.ShowUpload;
        UploadText = SyncDiagnostics.FormatUpload(snapshot);
        UpdateCharts(snapshot);
    }

    // starts a fresh recording for a joined or hosted room
    internal void StartHistory()
    {
        StopHistory();
        _historyTimer.Start();
    }

    internal void StopHistory()
    {
        _historyTimer.Stop();
        _history.Clear();
        _prevHistoryTrackId = Guid.Empty;
        _prevHistoryStallCount = 0;
        ShareHover(null);
    }

    internal void RecordSample()
    {
        if (_getSession() is not { } session || _getRoom() is not { IsLocal: false } room)
        {
            return;
        }

        var now = Environment.TickCount64;
        var track = _player.CurrentTrack;
        var playback = _player.GetSyncSnapshot(track);
        var transfer = track is not null
            ? session.Media.GetTransferSnapshot(track.FileId, now,
                Math.Max(0, (playback.LocalPositionMs ?? 0) / 1000d), track.Duration.TotalSeconds)
            : null;
        if (transfer?.Source == TransferSourceKind.Local)
        {
            transfer = null;
        }

        // a stall shorter than one sample still raises the counter
        var stalls = playback.EffectiveStalls;
        var trackId = track?.Id ?? Guid.Empty;
        var stalled = stalls.IsCurrentlyStalled ||
            (trackId == _prevHistoryTrackId && stalls.Count > _prevHistoryStallCount);
        _prevHistoryTrackId = trackId;
        _prevHistoryStallCount = stalls.Count;

        _history.Add(new SyncSample(
            TickMs: now,
            DownloadBytesPerSecond: transfer?.RecentBytesPerSecond,
            UploadBytesPerSecond: session.Media.GetUploadBytesPerSecond(now),
            BufferedAheadSeconds: transfer is not null && track!.Duration > TimeSpan.Zero
                ? transfer.BufferedAheadSeconds
                : null,
            DriftMs: playback is { HasTimeline: true, IsPlaying: true } ? playback.DriftMs : null,
            RoundTripMs: room.IsHost ? null : session.Clock?.LastRoundTripMs,
            Stalled: stalled));
    }

    private void UpdateCharts(SyncDetailsSnapshot snapshot)
    {
        // history follows playback, so it says nothing about another selected item
        var current = snapshot.IsCurrentItem && _history.Samples.Count > 0;
        var remote = current && snapshot.Transfer is { Source: not TransferSourceKind.Local };
        var position = 0;
        Show(_downloadChart, remote,
            SyncDiagnostics.AverageBytesPerSecondNeeded(snapshot.FileSizeBytes, snapshot.Duration));
        Show(_bufferChart, remote && snapshot.Duration > TimeSpan.Zero);
        Show(_uploadChart, current && snapshot.ShowUpload);
        Show(_driftChart, current);
        Show(_roundTripChart, current && !snapshot.IsHost);
        HasCharts = Charts.Count > 0;
        HasStallsInCharts = current && _history.Samples.Any(s => s.Stalled);

        void Show(HistoryChartViewModel chart, bool visible, double? reference = null)
        {
            var index = Charts.IndexOf(chart);
            if (!visible)
            {
                if (index >= 0)
                {
                    Charts.RemoveAt(index);
                }

                return;
            }

            chart.Update(_history.Samples, reference);
            if (index < 0)
            {
                Charts.Insert(position, chart);
            }

            position++;
        }
    }

    // a null tick clears the crosshair everywhere
    private void ShareHover(long? tick)
    {
        foreach (var chart in new[] { _downloadChart, _uploadChart, _bufferChart, _driftChart, _roundTripChart })
        {
            chart.HoverTick = tick;
        }
    }

    private void OnHistoryTick(object? sender, EventArgs e)
    {
        // an open panel records on its own timer so the charts and rows show the same moment
        if (!IsOpen)
        {
            RecordSample();
        }
    }

    private void FollowCurrent()
    {
        _selectedTrack = null;
        _followCurrent = true;
        Refresh();
    }

    private void RunSyncNow()
    {
        var track = ResolveInspectedTrack();
        if (track is not null)
        {
            _syncTrackNow(track);
            Refresh();
        }
    }

    private void Subscribe()
    {
        if (_subscribed)
        {
            return;
        }

        _subscribed = true;
        _refreshTimer.Tick += OnRefreshTick;
        _player.PropertyChanged += OnPlayerPropertyChanged;
        _queue.CollectionChanged += OnQueueCollectionChanged;
        _refreshTimer.Start();
    }

    private void Unsubscribe()
    {
        if (!_subscribed)
        {
            return;
        }

        _subscribed = false;
        _refreshTimer.Stop();
        _refreshTimer.Tick -= OnRefreshTick;
        _player.PropertyChanged -= OnPlayerPropertyChanged;
        _queue.CollectionChanged -= OnQueueCollectionChanged;
    }

    private void StopCopyFeedback()
    {
        _copyFeedbackTimer.Stop();
        if (_copyTimerSubscribed)
        {
            _copyFeedbackTimer.Tick -= OnCopyFeedbackTick;
            _copyTimerSubscribed = false;
        }

        CopyButtonText = "Copy details";
    }

    private void OnRefreshTick(object? sender, EventArgs e)
    {
        RecordSample();
        Refresh();
    }

    private void OnCopyFeedbackTick(object? sender, EventArgs e) => StopCopyFeedback();

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.CurrentTrack) or
            nameof(PlayerViewModel.IsPlaying) or
            nameof(PlayerViewModel.IsBuffering))
        {
            Refresh();
        }
    }

    private void OnQueueCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Refresh();

    public void Dispose()
    {
        Close();
        StopHistory();
    }
}
