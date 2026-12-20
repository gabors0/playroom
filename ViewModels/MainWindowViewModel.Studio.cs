using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>How the active video is displayed inside the app window.</summary>
public enum VideoViewMode
{
    Inline,
    Window,
    Fullscreen,
}

/// <summary>Media imports, invites and the active room's cache controls.</summary>
public partial class MainWindowViewModel
{
    private readonly Dictionary<QueueTrackViewModel, LocalTrack> _soloImports = new();
    private readonly DispatcherTimer _cacheFeedbackTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private CancellationTokenSource? _import;
    private string _cacheFeedback = "";
    private string _linkDraft = "";
    private string _linkStatus = "";
    private VideoViewMode _videoViewMode = VideoViewMode.Inline;
    private Bitmap? _cover;
    private byte[]? _coverBytes;
    private string? _coverMimeType;
    private int _coverVersion;
    private int _coverRevision;
    public Bitmap? Cover => _cover;
    public bool HasCover => _cover != null;
    internal byte[]? CoverBytes => _coverBytes;
    internal string? CoverMimeType => _coverMimeType;
    internal int CoverRevision => _coverRevision;
    internal event Action? CoverChanged;

    private async Task UpdateCoverAsync(QueueTrackViewModel? track)
    {
        var version = ++_coverVersion;
        var old = _cover;
        _cover = null;
        _coverBytes = null;
        _coverMimeType = null;
        _coverRevision++;
        OnPropertyChanged(nameof(Cover));
        OnPropertyChanged(nameof(HasCover));
        CoverChanged?.Invoke();
        old?.Dispose();
        if (track is null) return;

        var session = _session;
        var result = await Task.Run(async () =>
        {
            try
            {
                byte[]? raw = null;
                string? mime = null;
                if (track.Source.IsLocalFile)
                {
                    using var media = TagLib.File.Create(track.Source.Location);
                    var art = media.Tag.Pictures.FirstOrDefault();
                    if (art?.Data.Count is > 0 and <= 4194304)
                    {
                        raw = art.Data.Data;
                        mime = art.MimeType;
                    }
                }
                else
                {
                    if (track.CachedPercent >= 100 && session?.Media.TryReadCachedArtwork(track.FileId) is { } cached)
                    {
                        raw = cached.Bytes;
                        mime = cached.MimeType;
                    }
                    else if (session?.Media.TryGetJellyfinArtworkSource(track.FileId) is { } jfArt &&
                        await JellyfinClient.TryFetchArtworkAsync(jfArt.Profile, jfArt.DeviceId, jfArt.ItemId, CancellationToken.None) is { } remoteArt)
                    {
                        raw = remoteArt.Bytes;
                        mime = remoteArt.MimeType;
                    }
                }

                if (raw is null) return ((Bitmap?)null, (byte[]?)null, (string?)null);

                Bitmap? bitmap = null;
                if (!track.Source.IsVideo)
                {
                    try
                    {
                        using var bytes = new MemoryStream(raw, writable: false);
                        bitmap = Bitmap.DecodeToWidth(bytes, 224);
                    }
                    catch (Exception)
                    {
                        // keep raw bytes for OS media art even if UI decode fails (e.g. headless)
                    }
                }

                return (bitmap, raw, mime);
            }
            catch (Exception)
            {
                // a missing or damaged cover must never interrupt playback
                return ((Bitmap?)null, (byte[]?)null, (string?)null);
            }
        });
        if (version != _coverVersion)
        {
            result.Item1?.Dispose();
            return;
        }
        _cover = result.Item1;
        _coverBytes = result.Item2;
        _coverMimeType = result.Item3;
        _coverRevision++;
        OnPropertyChanged(nameof(Cover));
        OnPropertyChanged(nameof(HasCover));
        CoverChanged?.Invoke();
    }

    public ICommand ImportCommand { get; private set; } = null!;
    public ICommand ChangeQualityCommand { get; private set; } = null!;
    public ICommand CancelImportCommand { get; private set; } = null!;
    public ICommand ClearCacheCommand { get; private set; } = null!;
    public ICommand OpenCacheFolderCommand { get; private set; } = null!;
    public ICommand OpenDownloadsFolderCommand { get; private set; } = null!;
    public ICommand CancelJoinCommand { get; private set; } = null!;
    public ICommand TheaterCommand { get; private set; } = null!;
    public ICommand MaximizeVideoCommand { get; private set; } = null!;
    public ICommand CheckForUpdatesCommand { get; private set; } = null!;
    public ICommand DismissUpdateCommand { get; private set; } = null!;
    internal VideoFrames? Frames { get; private set; }

    private void InitializeStudio(IMediaPlayer? player)
    {
        InitializeDiscovery();
        Frames = (player as LibVlcMediaPlayer)?.Frames;
        _preset = Presets.FirstOrDefault(p => p.Name == _settings.Preset) ?? Presets[0];
        ImportCommand = new AsyncRelayCommand(() => ImportAsync());
        ChangeQualityCommand = new AsyncRelayCommand(() => CanChangeQuality
            ? ImportAsync(Player.CurrentTrack) : Task.CompletedTask);
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CanEditQueue)) OnPropertyChanged(nameof(CanChangeQuality));
        };
        CancelImportCommand = new RelayCommand(CancelImport);
        _cacheFeedbackTimer.Tick += (_, _) => ClearCacheFeedback();
        ClearCacheCommand = new RelayCommand(ClearCache);
        OpenCacheFolderCommand = new RelayCommand(() => OpenFolder(CacheFolderPath));
        OpenDownloadsFolderCommand = new RelayCommand(() => OpenFolder(DownloadsFolderPath));
        // solo track removal discards temporary downloads right after mutating Queue
        Queue.CollectionChanged += (_, _) =>
            Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(CacheDetails)), DispatcherPriority.Background);
        CancelJoinCommand = new RelayCommand(() => _joining?.Cancel());
        TheaterCommand = new RelayCommand(() => VideoViewMode = IsVideoFullscreen ? VideoViewMode.Inline : VideoViewMode.Fullscreen);
        MaximizeVideoCommand = new RelayCommand(() => VideoViewMode = IsVideoWindowMaximized ? VideoViewMode.Inline : VideoViewMode.Window);
        CheckForUpdatesCommand = new AsyncRelayCommand(() => CheckForUpdatesAsync(userInitiated: true));
        DismissUpdateCommand = new RelayCommand(DismissUpdate);
    }

    // update check state against GitHub Releases (including prereleases)
    private UpdateInfo? _availableUpdate;
    private bool _isUpdateDismissed;
    private bool _isCheckingForUpdates;
    private bool _startupUpdateChecked;
    private bool _updateDisposed;
    private string _updateCheckStatus = "";
    private CancellationTokenSource? _updateCheck;

    internal Func<string, CancellationToken, Task<UpdateInfo?>> UpdateFetcher { get; set; } = UpdateChecker.CheckAsync;

    public bool HasUpdateAvailable => _availableUpdate is not null;

    public bool ShowStatusBarUpdate => HasUpdateAvailable && !_isUpdateDismissed;

    public bool IsCheckingForUpdates
    {
        get => _isCheckingForUpdates;
        private set => SetProperty(ref _isCheckingForUpdates, value);
    }

    public string UpdateReleaseUrl => _availableUpdate?.ReleaseUrl ?? UpdateChecker.ReleasesPageUrl;

    public string UpdateLabel => _availableUpdate?.IsPrerelease == false
        ? "New release available"
        : "New prerelease available";

    public string UpdateAboutLabel => _availableUpdate is { } info
        ? $"{UpdateLabel} ({info.TagName})"
        : "";

    public string UpdateTooltip => _availableUpdate is { } info
        ? $"playroom {info.TagName} - open release on GitHub"
        : "";

    public string UpdateCheckStatus
    {
        get => _updateCheckStatus;
        private set
        {
            if (SetProperty(ref _updateCheckStatus, value))
                OnPropertyChanged(nameof(HasUpdateCheckStatus));
        }
    }

    public bool HasUpdateCheckStatus => !string.IsNullOrEmpty(_updateCheckStatus);

    internal void CheckForUpdatesOnStartup()
    {
        if (_startupUpdateChecked || _updateDisposed) return;
        _startupUpdateChecked = true;
        _ = CheckForUpdatesAsync(userInitiated: false);
    }

    internal async Task CheckForUpdatesAsync(bool userInitiated = false)
    {
        if (_updateDisposed || _isCheckingForUpdates) return;

        IsCheckingForUpdates = true;
        if (userInitiated) UpdateCheckStatus = "Checking…";

        var cts = new CancellationTokenSource();
        _updateCheck?.Cancel();
        _updateCheck?.Dispose();
        _updateCheck = cts;

        try
        {
            var result = await UpdateFetcher(AppVersionLabel, cts.Token);
            if (_updateDisposed || cts.IsCancellationRequested) return;

            _availableUpdate = result;
            if (result is not null)
            {
                if (userInitiated) _isUpdateDismissed = false;
                UpdateCheckStatus = "";
            }
            else if (userInitiated)
            {
                UpdateCheckStatus = "Up to date";
            }

            NotifyUpdateProperties();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            if (userInitiated && !_updateDisposed && !cts.IsCancellationRequested)
            {
                UpdateCheckStatus = "Could not check for updates.";
            }
        }
        finally
        {
            if (ReferenceEquals(_updateCheck, cts))
            {
                _updateCheck = null;
            }
            cts.Dispose();
            if (!_updateDisposed)
            {
                IsCheckingForUpdates = false;
            }
        }
    }

    private void DismissUpdate()
    {
        if (_isUpdateDismissed) return;
        _isUpdateDismissed = true;
        OnPropertyChanged(nameof(ShowStatusBarUpdate));
    }

    private void NotifyUpdateProperties()
    {
        OnPropertyChanged(nameof(HasUpdateAvailable));
        OnPropertyChanged(nameof(ShowStatusBarUpdate));
        OnPropertyChanged(nameof(UpdateReleaseUrl));
        OnPropertyChanged(nameof(UpdateLabel));
        OnPropertyChanged(nameof(UpdateAboutLabel));
        OnPropertyChanged(nameof(UpdateTooltip));
    }

    private void DisposeUpdateCheck()
    {
        _updateDisposed = true;
        var cts = _updateCheck;
        _updateCheck = null;
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    public VideoViewMode VideoViewMode
    {
        get => _videoViewMode;
        set
        {
            var next = value != VideoViewMode.Inline && Player?.HasVideo != true
                ? VideoViewMode.Inline
                : value;
            if (SetProperty(ref _videoViewMode, next))
            {
                OnPropertyChanged(nameof(ShowVideoLarge));
                OnPropertyChanged(nameof(IsVideoFullscreen));
                OnPropertyChanged(nameof(IsVideoWindowMaximized));
                OnPropertyChanged(nameof(ShowInlineVideo));
                OnPropertyChanged(nameof(MaximizeVideoTooltip));
                OnPropertyChanged(nameof(FullscreenVideoTooltip));
            }
        }
    }

    public bool ShowVideoLarge
    {
        get => _videoViewMode != VideoViewMode.Inline;
        set => VideoViewMode = value ? VideoViewMode.Fullscreen : VideoViewMode.Inline;
    }

    public bool IsVideoFullscreen => _videoViewMode == VideoViewMode.Fullscreen;

    public bool IsVideoWindowMaximized => _videoViewMode == VideoViewMode.Window;

    public bool ShowInlineVideo => Player.HasVideo && _videoViewMode == VideoViewMode.Inline;

    public string MaximizeVideoTooltip => IsVideoWindowMaximized
        ? "Restore inline video (Esc / T)"
        : "Maximize in window (T)";

    public string FullscreenVideoTooltip => IsVideoFullscreen
        ? "Exit fullscreen (Esc / F)"
        : "Enter fullscreen (F)";

    public string CacheFolderPath
    {
        get
        {
            try { return AppPaths.Cache; }
            catch (IOException) { return ""; }
        }
    }

    public string DownloadsFolderPath
    {
        get
        {
            try { return AppPaths.Downloads; }
            catch (IOException) { return ""; }
        }
    }

    public string CacheFeedback
    {
        get => _cacheFeedback;
        private set
        {
            if (SetProperty(ref _cacheFeedback, value))
                OnPropertyChanged(nameof(HasCacheFeedback));
        }
    }

    public bool HasCacheFeedback => !string.IsNullOrEmpty(_cacheFeedback);

    public string CacheDetails
    {
        get
        {
            var usage = CacheStorage.GetUsage(
                activeChunkBytes: _session?.Media.CachedBytes ?? 0,
                activeChunkPath: _session?.Media.CachePath);
            if (usage.TotalBytes <= 0) return "No cached or downloaded files on disk";
            var roomCacheBytes = usage.ActiveChunkBytes + usage.StaleCacheBytes;
            return $"{FormatStorageSize(usage.TotalBytes)} used (room cache: {FormatStorageSize(roomCacheBytes)} · downloads: {FormatStorageSize(usage.DownloadsBytes)})";
        }
    }

    private void ClearCache()
    {
        ClearCacheFeedback();
        var beforeCached = _session?.Media.CachedBytes ?? 0;
        _session?.Media.ClearIdleCache();
        var freedActive = Math.Max(0, beforeCached - (_session?.Media.CachedBytes ?? 0));

        var protectedPaths = new HashSet<string>();
        if (_session is { } session)
        {
            foreach (var path in session.Media.ActiveLocalPaths()) protectedPaths.Add(path);
        }
        foreach (var item in _soloImports.Values)
        {
            protectedPaths.Add(item.Path);
            if (item.Import is { } import) protectedPaths.Add(import.FullName);
        }
        if (Player.CurrentTrack?.Source is { IsLocalFile: true } current)
            protectedPaths.Add(current.Location);
        foreach (var track in Queue)
        {
            if (track.Source.IsLocalFile) protectedPaths.Add(track.Source.Location);
        }
        if (IsDownloading && !string.IsNullOrEmpty(DownloadsFolderPath))
            protectedPaths.Add(DownloadsFolderPath);

        var result = CacheStorage.ClearUnused(protectedPaths: protectedPaths);
        var totalFreed = freedActive + result.BytesFreed;
        OnPropertyChanged(nameof(CacheDetails));

        var message = totalFreed > 0
            ? result.SkippedLocked > 0
                ? $"Cleared {FormatStorageSize(totalFreed)} ({result.SkippedLocked} in use)."
                : $"Cleared {FormatStorageSize(totalFreed)}."
            : result.ItemsRemoved > 0
                ? $"Removed {result.ItemsRemoved} unused {(result.ItemsRemoved == 1 ? "item" : "items")}."
                : result.SkippedLocked > 0
                    ? "Some files are in use and could not be cleared."
                    : "Cache and downloads are already clean.";
        ShowCacheFeedback(message);
    }

    private void OpenFolder(string path)
    {
        if (!CacheStorage.TryOpenFolder(path, out var error))
            ShowStatusError(error ?? "Could not open the folder in your file manager.");
    }

    private void ShowCacheFeedback(string message)
    {
        CacheFeedback = message;
        _cacheFeedbackTimer.Stop();
        _cacheFeedbackTimer.Start();
    }

    private void ClearCacheFeedback()
    {
        _cacheFeedbackTimer.Stop();
        CacheFeedback = "";
    }

    private static string FormatStorageSize(long bytes) => bytes switch
    {
        <= 0 => "0 B",
        < 1024 => $"{bytes} B",
        < 1048576 => $"{bytes / 1024d:0.0} KiB",
        < 1073741824 => $"{bytes / 1048576d:0.0} MiB",
        _ => $"{bytes / 1073741824d:0.00} GiB"
    };

    public string LinkDraft
    {
        get => _linkDraft;
        set
        {
            if (!SetProperty(ref _linkDraft, value)) return;
            OnPropertyChanged(nameof(IsSearchQueryDraft));
            OnPropertyChanged(nameof(ShowImportFormat));
            OnPropertyChanged(nameof(ShowImportAction));
            OnPropertyChanged(nameof(ImportLabel));
        }
    }

    // spotify links count as searches because they only supply a song name
    public static bool IsSearchQuery(string? text)
    {
        var trimmed = text?.Trim();
        return !string.IsNullOrEmpty(trimmed) &&
            (!trimmed.Contains("://", StringComparison.Ordinal) || SpotifyTrack.IsSpotifyLink(trimmed));
    }

    public bool IsSearchQueryDraft => IsSearchQuery(LinkDraft);

    public bool AudioOnly
    {
        get => _settings.AudioOnly;
        set
        {
            if (_settings.AudioOnly == value) return;
            SaveSettings(_settings with { AudioOnly = value });
            OnPropertyChanged();
            OnPropertyChanged(nameof(ImportLabel));
            OnPropertyChanged(nameof(ImportFormat));
        }
    }

    // only show the format/resolution picker when a direct media link is pasted (not Jellyfin static streams)
    public bool ShowImportFormat => !string.IsNullOrWhiteSpace(LinkDraft) && !IsSearchQueryDraft && !IsJellyfinDraft;

    // hide the action button when the bar is empty unless link tools still need setup
    public bool ShowImportAction => !string.IsNullOrWhiteSpace(LinkDraft) || NeedsTool;

    public string LinkStatus
    {
        get => _linkStatus;
        private set => SetProperty(ref _linkStatus, value);
    }

    public bool IsImporting => _import != null;
    public string[] VideoQualities { get; } = LinkImport.Qualities.Select(q => $"{q}p").ToArray();
    public string VideoQuality
    {
        get => LinkImport.Qualities.Contains(_settings.VideoQuality) ? $"{_settings.VideoQuality}p" : "1080p";
        set
        {
            var index = Array.IndexOf(VideoQualities, value);
            if (index < 0 || VideoQuality == value) return;
            SaveSettings(_settings with { VideoQuality = LinkImport.Qualities[index] });
            OnPropertyChanged();
            OnPropertyChanged(nameof(ImportFormat));
        }
    }

    private const string AudioOnlyFormat = "Audio only";
    public string[] ImportFormats { get; } = [AudioOnlyFormat, .. LinkImport.Qualities.Select(q => $"{q}p")];

    // one choice for new links: audio only, or video at a preferred quality
    public string ImportFormat
    {
        get => AudioOnly ? AudioOnlyFormat : VideoQuality;
        set
        {
            if (Array.IndexOf(ImportFormats, value) < 0) return;
            if (value != AudioOnlyFormat) VideoQuality = value;
            AudioOnly = value == AudioOnlyFormat;
        }
    }

    private MediaLink? OriginalLink(QueueTrackViewModel track) =>
        _session?.Media.OriginalLink(track.FileId) ?? _soloImports.GetValueOrDefault(track)?.Link;
    public bool CanChangeQuality => CanEditQueue && Player.CurrentTrack is { Source.IsVideo: true } track &&
        OriginalLink(track) != null;
    private bool? _needsTool;
    public bool NeedsTool => _needsTool ??= LinkImport.NeedsSetup;
    public string ImportLabel => IsSearchQueryDraft ? "Search"
        : IsJellyfinDraft ? "Add link"
        : NeedsTool ? "Set up links"
        : AudioOnly ? "Add audio"
        : "Add link";

    private void ClearSoloImports()
    {
        foreach (var item in _soloImports.Values) LinkImport.Discard(item);
        _soloImports.Clear();
        OnPropertyChanged(nameof(CacheDetails));
    }

    private void CancelImport() => _import?.Cancel();

    // shows download progress for a solo link that plays while it is still arriving
    private void WatchSoloStream(QueueTrackViewModel item, LinkStream stream)
    {
        item.CachedPercent = stream.Percent;
        stream.Progressed += percent => Dispatcher.UIThread.Post(() =>
        {
            item.CachedPercent = percent;
            if (ReferenceEquals(item, Player.CurrentTrack)) Player.RefreshBufferedPosition(force: percent == 100);
        });
        stream.Failed += message => Dispatcher.UIThread.Post(() =>
        {
            if (_soloImports.ContainsKey(item)) ShowStatusError(message);
        });
    }

    private async Task<bool> ImportAsync(QueueTrackViewModel? replace = null, string? urlOverride = null,
        bool? audioOnlyOverride = null)
    {
        if (IsImporting || !CanAddMedia || CurrentRoom == null) return false;
        if (replace == null && urlOverride == null && IsSearchQueryDraft)
        {
            var query = LinkDraft.Trim();
            LinkDraft = "";
            SearchText = query;
            DiscoverOpen = true;
            await SearchAsync();
            return false;
        }
        var room = CurrentRoom;
        using var import = new CancellationTokenSource();
        _import = import;
        OnPropertyChanged(nameof(IsImporting));
        OnPropertyChanged(nameof(IsDownloading));
        ClearStatusError();
        LocalTrack? track = null;
        try
        {
            var link = replace != null ? OriginalLink(replace) : null;
            var draft = urlOverride ?? LinkDraft;
            if (replace == null && !string.IsNullOrWhiteSpace(draft))
            {
                if (await TryImportJellyfinAsync(draft, room, import.Token) is { } jellyfinAdded)
                {
                    if (jellyfinAdded && urlOverride == null && LinkDraft == draft) LinkDraft = "";
                    return jellyfinAdded;
                }
            }

            var quality = LinkImport.Qualities[Array.IndexOf(VideoQualities, VideoQuality)];
            if (replace == null && !string.IsNullOrWhiteSpace(draft)) link = MediaLink.Parse(draft);
            if (NeedsTool) await SetupAsync(import.Token);
            if (link == null) return false;
            var useAudioOnly = replace == null && (audioOnlyOverride ?? AudioOnly);
            LinkStatus = useAudioOnly ? $"Preparing {link.Provider} audio…" : $"Preparing {link.Provider}…";
            track = await LinkImport.PrepareAsync(link, quality, new Progress<string>(message =>
            {
                if (_import == import) LinkStatus = message;
            }), import.Token, audioOnly: useAudioOnly);
            if (import.IsCancellationRequested || !ReferenceEquals(CurrentRoom, room) || !CanAddMedia) return false;
            if (replace != null && (!CanChangeQuality || !ReferenceEquals(replace, Player.CurrentTrack))) return false;

            if (_session is { } session)
            {
                session.AddTracks([track], replace?.Id ?? Guid.Empty);
            }
            else
            {
                var item = new QueueTrackViewModel(track.Source, track.Offer.Metadata, UserName);
                _soloImports.Add(item, track);
                if (track.Stream is { } stream) WatchSoloStream(item, stream);
                if (replace == null) Queue.Add(item);
                else
                {
                    Queue[Queue.IndexOf(replace)] = item;
                    Player.ReplaceLocalVideo(item);
                    if (_soloImports.Remove(replace, out var previous)) LinkImport.Discard(previous);
                }
            }
            track = null;
            if (replace == null && urlOverride == null && LinkDraft == draft) LinkDraft = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or
            UnauthorizedAccessException or OperationCanceledException or JsonException or Win32Exception)
        {
            RefreshLinkTools();
            if (!import.IsCancellationRequested)
                ShowStatusError(ex is InvalidDataException ? ex.Message :
                    "Could not prepare this link. Check your connection, yt-dlp installation and available disk space.");
            return false;
        }
        finally
        {
            LinkImport.Discard(track);
            _import = null;
            LinkStatus = "";
            OnPropertyChanged(nameof(IsImporting));
            OnPropertyChanged(nameof(IsDownloading));
            OnPropertyChanged(nameof(CacheDetails));
        }
    }
}
