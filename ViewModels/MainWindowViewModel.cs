using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

public partial class MainWindowViewModel : ViewModelBase, IDisposable
{
    // sender name used for room events shown in chat
    private const string RoomChatSender = "room";

    // tracks queued songs in the current room
    public ObservableCollection<QueueTrackViewModel> Queue { get; } = new();

    // holds messages shown in chat
    public ObservableCollection<ChatMessageViewModel> ChatMessages { get; } = new();

    // local audio playback over the queue
    public PlayerViewModel Player { get; }

    // live sync and transfer diagnostics shown on request
    public SyncDetailsViewModel SyncDetails { get; }

    // OS media transport controls and sleep inhibition
    private readonly OsMediaController _osMedia;

    internal bool IsOsMediaActive => _osMedia.IsActive;

    internal void AttachOsMediaWindow(nint windowHandle, Action? raiseWindow) =>
        _osMedia.AttachWindow(windowHandle, raiseWindow);

    public string WindowTitle => Player.CurrentTrack is null
        ? "playroom"
        : Player.IsPlaying
            ? $"{Player.CurrentTrack.DisplayTitle} - playroom"
            : $"{Player.CurrentTrack.DisplayTitle} (Paused) - playroom";

    // stores and applies the selected theme
    private ThemePreference _themePreference;

    public ThemePreference ThemePreference
    {
        get => _themePreference;
        set
        {
            if (!Enum.IsDefined(value) || !SetProperty(ref _themePreference, value))
            {
                return;
            }

            SaveSettings(_settings with { Theme = value });
            if (value == ThemePreference.Doki && _selectedDokiTheme is null && DokiThemes.Count > 0)
            {
                // first visit to Doki picks a theme so the window never shows an empty Doki state
                SelectedDokiTheme = DokiThemes[0];
            }

            if (value != ThemePreference.Doki && Background == BackgroundSource.DokiArtwork)
            {
                Background = BackgroundSource.None;
            }

            ApplyTheme(value);
            OnThemeChanged();
        }
    }

    // reads the app version from assembly metadata, stripping any +git-sha suffix
    public string AppVersionLabel { get; } = ReadAppVersionLabel();

    private static string ReadAppVersionLabel()
    {
        var assembly = typeof(MainWindowViewModel).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plusIndex = informational.IndexOf('+');
            var clean = (plusIndex >= 0 ? informational[..plusIndex] : informational).Trim();
            if (clean.Length > 0)
            {
                return clean.StartsWith('v') || clean.StartsWith('V') ? clean : $"v{clean}";
            }
        }

        var version = assembly.GetName().Version;
        if (version is not null)
        {
            var build = version.Build >= 0 ? version.Build : 0;
            return $"v{version.Major}.{version.Minor}.{build}";
        }

        return "v0.0.0";
    }

    // when enabled, runs a solo local room and hides room/chat UI
    private bool _isLocalMode;

    public bool IsLocalMode
    {
        get => _isLocalMode;
        set
        {
            if (value == _isLocalMode)
            {
                return;
            }

            SetPendingLocalMode(value);
        }
    }

    // macOS keeps its own title bar
    public bool CanDrawTitleBar { get; } = OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    public bool UseSystemTitleBar
    {
        get => _settings.SystemTitleBar;
        set
        {
            if (_settings.SystemTitleBar == value) return;
            SaveSettings(_settings with { SystemTitleBar = value });
            OnPropertyChanged();
        }
    }

    // shows technical media quality readout in the status bar
    private bool _showMediaQuality;

    public bool ShowMediaQuality
    {
        get => _showMediaQuality;
        set
        {
            if (SetProperty(ref _showMediaQuality, value))
            {
                SaveSettings(_settings with { ShowMediaQuality = value });
                OnPropertyChanged(nameof(ShowStatusMediaQuality));
            }
        }
    }

    public bool ShowStatusMediaQuality =>
        ShowMediaQuality && Player.HasCurrentTrack && !string.IsNullOrEmpty(Player.MediaQualityText);

    // local text-subtitle scale percentage applied to LibVLC (50% to 200%, default 100%)
    private int _subtitleScale = AppSettings.DefaultSubtitleScale;

    public double SubtitleScale
    {
        get => _subtitleScale;
        set
        {
            var clamped = Math.Clamp((int)Math.Round(value), AppSettings.MinSubtitleScale, AppSettings.MaxSubtitleScale);
            if (SetProperty(ref _subtitleScale, clamped))
            {
                Player.SetSubtitleScale(clamped);
                SaveSettings(_settings with { SubtitleScale = clamped });
                OnPropertyChanged(nameof(SubtitleScaleText));
                OnPropertyChanged(nameof(CanResetSubtitleScale));
                _resetSubtitleScaleCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string SubtitleScaleText => $"{_subtitleScale}%";

    public bool CanResetSubtitleScale => _subtitleScale != AppSettings.DefaultSubtitleScale;

    private RelayCommand _resetSubtitleScaleCommand = null!;
    public ICommand ResetSubtitleScaleCommand => _resetSubtitleScaleCommand;

    // the room this app is in, or null on the join screen
    private RoomViewModel? _currentRoom;

    public RoomViewModel? CurrentRoom
    {
        get => _currentRoom;
        private set
        {
            if (SetProperty(ref _currentRoom, value))
            {
                OnPropertyChanged(nameof(IsUserInRoom));
                NotifyLocalModePrompt();
                OnPropertyChanged(nameof(CacheDetails));
                OnPropertyChanged(nameof(CanOfferInternetCode));
                OnPropertyChanged(nameof(RoomSummary));
                OnPropertyChanged(nameof(ShownNameColor));
                OnPropertyChanged(nameof(IsInNetworkedRoom));
                OnPropertyChanged(nameof(IsConnectedToNetworkedRoom));
                OnPropertyChanged(nameof(IsReconnectingInRoom));
                OnPropertyChanged(nameof(CanControlPlayback));
                OnPropertyChanged(nameof(CanAddMedia));
                OnPropertyChanged(nameof(CanEditQueue));
                OnPropertyChanged(nameof(CanSeek));
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(HasQueueTracks));
                OnPropertyChanged(nameof(IsQueueEmptyInRoom));
                OnPropertyChanged(nameof(IsChatEmptyInRoom));
                _sendChatMessageCommand.NotifyCanExecuteChanged();
                _removeTrackCommand.NotifyCanExecuteChanged();
                _clearQueueCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool ShowVideoBufferingOverlay => Player.IsBuffering || IsWaitingForBuffer;
    public string VideoBufferingOverlayText => IsWaitingForBuffer ? WaitingForBufferText : "Buffering…";
    public bool ShowVideoPausedText => !Player.IsPlaying && !ShowVideoBufferingOverlay;

    // controls the room join screen
    public bool IsUserInRoom => CurrentRoom is not null;

    // true when connected to or hosting a room rather than playing locally
    public bool IsInNetworkedRoom => IsUserInRoom && !IsLocalMode;

    public bool IsConnectedToNetworkedRoom => IsInNetworkedRoom && !IsConnecting;

    public bool IsReconnectingInRoom => IsInNetworkedRoom && IsConnecting;

    // only owners and admins get working player controls
    public bool CanControlPlayback => CurrentRoom?.LocalMember?.Role.CanControlPlayback() ?? false;

    public bool CanAddMedia => CurrentRoom?.LocalMember?.Role.CanAddMedia() ?? false;

    public bool CanEditQueue => CurrentRoom?.LocalMember?.Role.CanEditQueue() ?? false;

    public bool CanSeek => CanControlPlayback && Player.HasCurrentTrack && Player.DurationSeconds > 0;

    public bool HasQueueTracks => IsUserInRoom && Queue.Count > 0;

    public bool IsQueueEmptyInRoom => IsUserInRoom && Queue.Count == 0;

    public string QueueCountText => Queue.Count == 1 ? "1 track" : $"{Queue.Count} tracks";

    public bool IsChatEmptyInRoom => IsUserInRoom && ChatMessages.Count == 0;

    private bool _isChatTabOpen;
    private bool _hasUnreadChatMessages;

    // tracks whether the user is currently viewing the chat tab
    public bool IsChatTabOpen
    {
        get => _isChatTabOpen;
        set
        {
            if (SetProperty(ref _isChatTabOpen, value) && value)
            {
                HasUnreadChatMessages = false;
            }
        }
    }

    // shown on the chat tab header when a non-system message arrives while chat is closed
    public bool HasUnreadChatMessages
    {
        get => _hasUnreadChatMessages;
        private set => SetProperty(ref _hasUnreadChatMessages, value);
    }

    public string StatusText => IsConnecting
        ? CurrentRoom is null ? "Joining room…" : $"Reconnecting to {CurrentRoom.Name}…"
        // an online host shares the invite code, so never show the local-only code next to it
        : CurrentRoom is { IsHost: true } hosted && IsSignaling
            ? HasInternetCode ? $"Hosting {hosted.Name} · {InternetCode}" : $"Hosting {hosted.Name} · Creating invite code…"
        : CurrentRoom?.StatusText ?? "Disconnected";

    // join and create form fields
    private string _joinCodeDraft = string.Empty;

    public string JoinCodeDraft
    {
        get => _joinCodeDraft;
        set => SetProperty(ref _joinCodeDraft, value);
    }

    private string _lanAddressDraft = string.Empty;

    public string LanAddressDraft
    {
        get => _lanAddressDraft;
        set => SetProperty(ref _lanAddressDraft, value);
    }

    private string _newRoomNameDraft = string.Empty;

    public string NewRoomNameDraft
    {
        get => _newRoomNameDraft;
        set => SetProperty(ref _newRoomNameDraft, value);
    }

    private string _newRoomPasswordDraft = string.Empty;

    public string NewRoomPasswordDraft
    {
        get => _newRoomPasswordDraft;
        set => SetProperty(ref _newRoomPasswordDraft, value);
    }

    // shown in the status bar when an action fails, cleared after a few seconds
    private static readonly TimeSpan StatusErrorDuration = TimeSpan.FromSeconds(6);
    private readonly DispatcherTimer _statusErrorTimer = new() { Interval = StatusErrorDuration };
    private string _statusError = string.Empty;

    public string StatusError
    {
        get => _statusError;
        private set
        {
            if (SetProperty(ref _statusError, value))
            {
                OnPropertyChanged(nameof(HasStatusError));
            }
        }
    }

    public bool HasStatusError => StatusError.Length > 0;

    // transient UI feedback timers for copy buttons and settings save
    private static readonly TimeSpan FeedbackDuration = TimeSpan.FromSeconds(1.8);
    private readonly DispatcherTimer _copyFeedbackTimer = new() { Interval = FeedbackDuration };
    private readonly DispatcherTimer _userNameSavedTimer = new() { Interval = FeedbackDuration };

    private bool _isJoinCodeCopied;

    public bool IsJoinCodeCopied
    {
        get => _isJoinCodeCopied;
        private set => SetProperty(ref _isJoinCodeCopied, value);
    }

    private bool _isLanAddressCopied;

    public bool IsLanAddressCopied
    {
        get => _isLanAddressCopied;
        private set => SetProperty(ref _isLanAddressCopied, value);
    }

    private bool _isUserNameSaved;

    public bool IsUserNameSaved
    {
        get => _isUserNameSaved;
        private set => SetProperty(ref _isUserNameSaved, value);
    }

    // holds the message currently being typed
    private string _chatDraft = string.Empty;

    public string ChatDraft
    {
        get => _chatDraft;
        set
        {
            if (SetProperty(ref _chatDraft, value))
            {
                _sendChatMessageCommand.NotifyCanExecuteChanged();
            }
        }
    }

    // stores the local display name
    private string _userName;

    public string UserName
    {
        get => _userName;
        set
        {
            var trimmedName = (value ?? string.Empty).Trim();

            if (SetProperty(ref _userName, trimmedName))
            {
                SaveSettings(_settings with { UserName = trimmedName });

                if (_session is not null)
                {
                    _session.Request(new(RoomAction.Rename, Text: trimmedName));
                }
                else if (CurrentRoom?.LocalMember is { } localMember)
                {
                    localMember.Name = trimmedName;
                }
            }
        }
    }

    // holds an unsaved username typed in settings
    private string _userNameDraft = string.Empty;

    public string UserNameDraft
    {
        get => _userNameDraft;
        set
        {
            if (SetProperty(ref _userNameDraft, value))
            {
                _saveUserNameCommand.NotifyCanExecuteChanged();

                if (value.Length > 0)
                {
                    ClearUserNameSaved();
                }
            }
        }
    }

    // commands used by the window
    private readonly RelayCommand _sendChatMessageCommand;
    private readonly RelayCommand _saveUserNameCommand;
    private readonly RelayCommand<QueueTrackViewModel> _removeTrackCommand;
    private readonly RelayCommand _clearQueueCommand;

    public ICommand ExitCommand { get; }

    public ICommand SendChatMessageCommand => _sendChatMessageCommand;

    public ICommand SaveUserNameCommand => _saveUserNameCommand;

    public ICommand CreateRoomCommand { get; }
    public ICommand CreateOnlineRoomCommand { get; }

    public ICommand JoinWithCodeCommand { get; }

    public ICommand JoinLocalCommand { get; }

    public ICommand RefreshNetworksCommand { get; }

    public ICommand LeaveRoomCommand { get; }

    public ICommand ToggleLocalModeCommand { get; }

    public ICommand PlayTrackCommand { get; }

    public ICommand ToggleSyncDetailsCommand { get; }

    public ICommand RemoveTrackCommand => _removeTrackCommand;

    public ICommand ClearQueueCommand => _clearQueueCommand;
    public ICommand ConfirmClearQueueCommand { get; }
    public ICommand CancelClearQueueCommand { get; }
    public ICommand ConfirmLocalModeCommand { get; }
    public ICommand CancelLocalModeCommand { get; }

    private bool _isClearQueuePending;
    public bool IsClearQueuePending
    {
        get => _isClearQueuePending;
        private set
        {
            if (SetProperty(ref _isClearQueuePending, value))
            {
                OnPropertyChanged(nameof(HasPendingConfirmation));
            }
        }
    }

    public string ClearQueueMessage =>
        $"Remove {(Queue.Count == 1 ? "1 track" : $"all {Queue.Count} tracks")}" +
        (IsInNetworkedRoom ? " and stop playback for everyone?" : " and stop playback?");

    private bool? _pendingLocalMode;
    public bool IsLocalModePending => _pendingLocalMode is not null;

    public bool HasPendingConfirmation => IsClearQueuePending || IsLocalModePending || IsRestartPending;

    private bool PendingSwitchesToLocal => _pendingLocalMode ?? !IsLocalMode;

    public string LocalModeTitle => PendingSwitchesToLocal
        ? "Switch to local mode?"
        : "Switch to online mode?";

    public string LocalModeConfirmLabel => PendingSwitchesToLocal
        ? "Switch to local mode"
        : "Switch to online mode";

    public bool IsLocalModeConfirmDanger => PendingSwitchesToLocal
        ? IsInNetworkedRoom || IsConnecting
        : HasQueueTracks || Player.HasCurrentTrack || IsImporting;

    public string LocalModeMessage => PendingSwitchesToLocal
        ? IsInNetworkedRoom
            ? CurrentRoom?.IsHost == true
                ? "Switching to local mode will close the current room and disconnect everyone."
                : "Switching to local mode will leave the current room and stop synced playback."
            : IsConnecting
                ? "Switching to local mode will cancel joining the room and start a solo local session."
                : "Switching to local mode starts a solo session and hides room and chat features."
        : HasQueueTracks || Player.HasCurrentTrack || IsImporting
            ? "Switching to online mode will stop local playback and clear the current queue."
            : "Switching to online mode ends your local session and opens room and chat features.";

    public MainWindowViewModel()
        : this(static () => { }, new NullMediaPlayer())
    {
    }

    // loads saved settings when the window starts
    public MainWindowViewModel(Action exitApp, IMediaPlayer? mediaPlayer = null)
        : this(exitApp, mediaPlayer, new JsonSettingsService())
    {
    }

    internal MainWindowViewModel(
        Action exitApp,
        IMediaPlayer? mediaPlayer,
        JsonSettingsService settingsService,
        IOsMediaBackend? osMediaBackend = null,
        ISleepInhibitor? sleepInhibitor = null,
        IUpdateInstaller? updateInstaller = null)
    {
        _updateInstaller = updateInstaller;
        _settingsService = settingsService;
        _settings = _settingsService.Load();
        _signalingUrlDraft = _settings.SignalingUrl ?? "";
        _isLocalHostingOpen = !HasSignalingService;
        _userName = string.IsNullOrWhiteSpace(_settings.UserName) ? "Guest" : _settings.UserName;
        _settings = _settings with { UserName = _userName };
        _themePreference = _settings.Theme;
        _accentMode = _settings.AccentMode;
        _customAccent = ThemeAccentResolver.NormalizeHex(_settings.CustomAccent);
        _customAccentDraft = _customAccent;
        _isLocalMode = _settings.LocalMode;
        _showMediaQuality = _settings.ShowMediaQuality;
        _subtitleScale = _settings.SubtitleScale;
        _resetSubtitleScaleCommand = new RelayCommand(
            () => SubtitleScale = AppSettings.DefaultSubtitleScale,
            () => CanResetSubtitleScale);
        InitializeStudio(mediaPlayer);
        InitializeDoki();
        InitializeUpdates();
        InitializeJellyfin();
        ApplyTheme(_themePreference);

        Player = new PlayerViewModel(Queue, mediaPlayer ?? new NullMediaPlayer());
        Player.SetSubtitleScale(_subtitleScale);
        Player.ErrorOccurred += ShowStatusError;
        Player.SoloActivity += OnSoloActivity;
        Player.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(PlayerViewModel.CurrentTrack))
            {
                SyncPlaybackActivityWithPlayer();
                if (!Player.HasVideo) VideoViewMode = VideoViewMode.Inline;
                OnPropertyChanged(nameof(ShowInlineVideo));
                OnPropertyChanged(nameof(CanChangeQuality));
                OnPropertyChanged(nameof(WindowTitle));
                _ = UpdateCoverAsync(Player.CurrentTrack);
            }
            if (args.PropertyName == nameof(PlayerViewModel.HasVideo))
            {
                if (!Player.HasVideo) VideoViewMode = VideoViewMode.Inline;
                OnPropertyChanged(nameof(ShowInlineVideo));
                NotifyPlaybackActivitySurfaces();
            }
            if (args.PropertyName == nameof(PlayerViewModel.IsPlaying))
            {
                SyncPlaybackActivityWithPlayer();
                OnPropertyChanged(nameof(WindowTitle));
                OnPropertyChanged(nameof(ShowVideoPausedText));
            }
            if (args.PropertyName == nameof(PlayerViewModel.IsBuffering))
            {
                OnPropertyChanged(nameof(ShowVideoBufferingOverlay));
                OnPropertyChanged(nameof(VideoBufferingOverlayText));
                OnPropertyChanged(nameof(ShowVideoPausedText));
                OnLocalBufferingChanged();
            }
            if (args.PropertyName is nameof(PlayerViewModel.HasCurrentTrack) or nameof(PlayerViewModel.DurationSeconds))
            {
                OnPropertyChanged(nameof(CanSeek));
            }
            if (args.PropertyName is nameof(PlayerViewModel.HasCurrentTrack) or nameof(PlayerViewModel.MediaQualityText))
            {
                OnPropertyChanged(nameof(ShowStatusMediaQuality));
            }
        };

        _osMedia = new OsMediaController(
            this,
            osMediaBackend ?? new NullOsMediaBackend(),
            sleepInhibitor ?? new NullSleepInhibitor());

        SyncDetails = new SyncDetailsViewModel(
            () => _session,
            () => CurrentRoom,
            Player,
            Queue,
            CanSyncTrack,
            SyncTrackNow);

        ExitCommand = new RelayCommand(exitApp);
        _sendChatMessageCommand = new RelayCommand(SendChatMessage,
            () => IsInNetworkedRoom && !IsConnecting && !string.IsNullOrWhiteSpace(ChatDraft));
        _saveUserNameCommand = new RelayCommand(SaveUserName, () => !string.IsNullOrWhiteSpace(UserNameDraft));
        _removeTrackCommand = new RelayCommand<QueueTrackViewModel>(RemoveTrack, track => track is not null && CanEditQueue);
        _clearQueueCommand = new RelayCommand(() =>
        {
            if (!CanEditQueue || !HasQueueTracks) return;
            OnPropertyChanged(nameof(ClearQueueMessage));
            IsClearQueuePending = true;
        }, () => CanEditQueue && HasQueueTracks);
        ConfirmClearQueueCommand = new RelayCommand(ConfirmClearQueue);
        CancelClearQueueCommand = new RelayCommand(() => IsClearQueuePending = false);
        ConfirmLocalModeCommand = new RelayCommand(ConfirmLocalMode);
        CancelLocalModeCommand = new RelayCommand(CancelLocalMode);
        CreateRoomCommand = new RelayCommand(CreateRoom);
        CreateOnlineRoomCommand = new AsyncRelayCommand(CreateOnlineRoomAsync);
        JoinWithCodeCommand = new AsyncRelayCommand(() => JoinByCodeAsync());
        JoinLocalCommand = new AsyncRelayCommand(JoinByAddressAsync);
        RefreshNetworksCommand = new RelayCommand(RefreshNetworks);
        SaveSignalingUrlCommand = new RelayCommand(SaveSignalingUrl);
        _resetSignalingUrlCommand = new RelayCommand(ResetSignalingUrl, () => CanResetSignalingUrl);
        StartSignalingCommand = new AsyncRelayCommand(StartSignalingAsync);
        StopSignalingCommand = new RelayCommand(StopSignaling);
        LeaveRoomCommand = new RelayCommand(LeaveRoom);
        ToggleLocalModeCommand = new RelayCommand(() => IsLocalMode = !IsLocalMode);
        PlayTrackCommand = new RelayCommand<QueueTrackViewModel>(PlayTrack);
        ToggleSyncDetailsCommand = new RelayCommand(() => SyncDetails.Toggle());
        InitializeAppearanceCommands();

        Queue.CollectionChanged += (_, _) =>
        {
            // only clear the queue that the user reviewed
            IsClearQueuePending = false;
            OnPropertyChanged(nameof(CacheDetails));
            OnPropertyChanged(nameof(HasQueueTracks));
            OnPropertyChanged(nameof(IsQueueEmptyInRoom));
            OnPropertyChanged(nameof(QueueCountText));
            if (IsLocalModePending) NotifyLocalModePrompt();
            _clearQueueCommand.NotifyCanExecuteChanged();
        };

        ChatMessages.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsChatEmptyInRoom));
        };

        _statusErrorTimer.Tick += (_, _) => ClearStatusError();
        _copyFeedbackTimer.Tick += (_, _) => ClearCopyFeedback();
        _userNameSavedTimer.Tick += (_, _) => ClearUserNameSaved();
        _bufferRecoveryTimer.Tick += (_, _) => CheckLocalBufferRecovery();
        _bufferReportRetryTimer.Tick += (_, _) => OnBufferReportRetryTick();

        if (_isLocalMode)
        {
            StartSoloPlayback();
        }
    }

    public async Task AddLocalFilesAsync(IReadOnlyList<string> filePaths)
    {
        if (!IsUserInRoom || !CanAddMedia || filePaths.Count == 0)
        {
            return;
        }

        var targetRoom = CurrentRoom;
        var addedBy = UserName;
        if (_session is not null && filePaths.Count > HostedRoom.MaxTracks - Queue.Count)
        {
            ShowStatusError($"Room queues can hold up to {HostedRoom.MaxTracks} tracks.");
            return;
        }

        var (loadedTracks, missingCount) = await Task.Run(() =>
        {
            var tracks = new List<LocalTrack>();
            var missing = 0;

            foreach (var path in filePaths)
            {
                if (string.IsNullOrWhiteSpace(path) ||
                    (targetRoom?.IsLocal == false && !AudioMetadataReader.IsRoomFilePath(path)) ||
                    !File.Exists(path))
                {
                    missing++;
                    continue;
                }

                try
                {
                    var info = new FileInfo(path);
                    var offer = new MediaOffer(Guid.NewGuid(), info.Length, info.Extension.ToLowerInvariant(),
                        AudioMetadataReader.Read(path));
                    if (targetRoom?.IsLocal == false && !AudioMetadataReader.IsValidOffer(offer))
                    {
                        missing++;
                        continue;
                    }

                    tracks.Add(new LocalTrack(path, offer, info.LastWriteTimeUtc));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    missing++;
                }
            }

            return (tracks, missing);
        });

        // ignore if the user left or switched rooms while metadata was loading
        if (!ReferenceEquals(CurrentRoom, targetRoom) || !CanAddMedia)
        {
            return;
        }

        if (_session is not null && loadedTracks.Count > 0)
        {
            _session.AddTracks(loadedTracks);
        }
        else
        {
            foreach (var track in loadedTracks)
            {
                Queue.Add(new QueueTrackViewModel(MediaSource.FromFile(track.Path), track.Offer.Metadata, addedBy));
            }
        }

        if (missingCount > 0)
        {
            ShowStatusError(missingCount == 1
                ? "1 file was missing or unsupported."
                : $"{missingCount} files were missing or unsupported.");
        }
    }

    public void Dispose()
    {
        SyncDetails.Dispose();
        Player.Stop();
        _osMedia.Dispose();
        CloseConnection();
        ClearSoloImports();
        _statusErrorTimer.Stop();
        _copyFeedbackTimer.Stop();
        _userNameSavedTimer.Stop();
        _cacheFeedbackTimer.Stop();
        _bufferRecoveryTimer.Stop();
        _bufferReportRetryTimer.Stop();
        Player.ErrorOccurred -= ShowStatusError;
        Player.Dispose();
        DisposeMatchItems();
        DisposeDoki();
        DisposeUpdates();
        _cover?.Dispose();
        _cover = null;
        _coverBytes = null;
        _coverMimeType = null;
        _coverVersion++;
    }

    public void ClearStatusError()
    {
        _statusErrorTimer.Stop();
        StatusError = string.Empty;
    }

    public void SeekBy(double deltaSeconds)
    {
        if (CanSeek)
        {
            Player.SeekBy(deltaSeconds);
        }
    }

    public void NotifyJoinCodeCopied()
    {
        CopyInternetCodeText = "Copy code";
        IsJoinCodeCopied = true;
        IsLanAddressCopied = false;
        _copyFeedbackTimer.Stop();
        _copyFeedbackTimer.Start();
    }

    public void NotifyLanAddressCopied()
    {
        CopyInternetCodeText = "Copy code";
        IsLanAddressCopied = true;
        IsJoinCodeCopied = false;
        _copyFeedbackTimer.Stop();
        _copyFeedbackTimer.Start();
    }

    private void ShowStatusError(string message)
    {
        StatusError = message;
        _statusErrorTimer.Stop();
        _statusErrorTimer.Start();
    }

    private void ClearCopyFeedback()
    {
        _copyFeedbackTimer.Stop();
        CopyInternetCodeText = "Copy code";
        IsJoinCodeCopied = false;
        IsLanAddressCopied = false;
    }

    private void ClearUserNameSaved()
    {
        _userNameSavedTimer.Stop();
        IsUserNameSaved = false;
    }

    private readonly JsonSettingsService _settingsService;
    private AppSettings _settings = new();
    private bool _settingsUnsaved;
    public bool SettingsUnsaved
    {
        get => _settingsUnsaved;
        private set => SetProperty(ref _settingsUnsaved, value);
    }

    // saves all local settings in one file
    private void SaveSettings(AppSettings settings)
    {
        _settings = settings;
        try
        {
            _settingsService.Save(settings);
            SettingsUnsaved = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SettingsUnsaved = true;
            ClearUserNameSaved();
            ShowStatusError("Changes apply to this session only. Check space and write access to your settings folder.");
        }
    }

    // switches avalonia between system, light, gray, and black themes
    private void ApplyTheme(ThemePreference preference)
    {
        if (Application.Current is null)
        {
            return;
        }

        if (preference == ThemePreference.Doki && _selectedDokiTheme is { } doki)
        {
            Application.Current.RequestedThemeVariant = doki.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
            return;
        }

        Application.Current.RequestedThemeVariant = preference switch
        {
            ThemePreference.Gray or ThemePreference.Black => ThemeVariant.Dark,
            ThemePreference.Light => ThemeVariant.Light,
            _ => ThemeVariant.Default,
        };
    }

    // saves the username currently typed in settings
    private void SaveUserName()
    {
        var userName = UserNameDraft.Trim();

        if (userName.Length == 0)
        {
            return;
        }

        if (userName == UserName && SettingsUnsaved) SaveSettings(_settings);
        else UserName = userName;
        if (SettingsUnsaved) return;
        UserNameDraft = string.Empty;
        IsUserNameSaved = true;
        _userNameSavedTimer.Stop();
        _userNameSavedTimer.Start();
    }

    private void PlayTrack(QueueTrackViewModel? track)
    {
        if (track is null || !CanControlPlayback)
        {
            return;
        }

        if (!Player.PlayTrack(track))
        {
            ShowStatusError("Track is still downloading.");
        }
    }

    public void MoveTrack(QueueTrackViewModel track, bool up)
    {
        if (!CanEditQueue)
        {
            return;
        }

        var index = Queue.IndexOf(track);
        var target = index + (up ? -1 : 1);
        if (index >= 0 && target >= 0 && target < Queue.Count)
        {
            if (_session is null)
            {
                Queue.Move(index, target);
                return;
            }

            _session.Request(new(up ? RoomAction.MoveUp : RoomAction.MoveDown, track.Id));
        }
    }

    // checks whether local download or timeline realignment would do anything for this item
    public bool CanSyncTrack(QueueTrackViewModel? track)
    {
        if (track is null || _session is not { } session || !IsInNetworkedRoom)
        {
            return false;
        }

        return ReferenceEquals(track, Player.CurrentTrack) ||
               (track.IsRemote && session.Media.CanSync(track.FileId));
    }

    // starts caching a remote item locally and/or realigns the local player with the host timeline
    public void SyncTrackNow(QueueTrackViewModel? track)
    {
        if (track is null || _session is not { } session || !IsInNetworkedRoom)
        {
            return;
        }

        if (ReferenceEquals(track, Player.CurrentTrack))
        {
            Player.SyncNow();
        }

        if (track.IsRemote)
        {
            session.Media.SyncNow(track.FileId);
        }
    }

    public void OpenSyncDetails(QueueTrackViewModel? track) => SyncDetails.Open(track);

    private void RemoveTrack(QueueTrackViewModel? track)
    {
        if (track is null || !CanEditQueue)
        {
            return;
        }

        if (_session is not null)
        {
            _session.Request(new(RoomAction.Remove, track.Id));
            return;
        }

        Player.OnTrackRemoved(track);
        Queue.Remove(track);
        if (_soloImports.Remove(track, out var import)) LinkImport.Discard(import.Import);
    }

    private void ConfirmClearQueue()
    {
        if (!IsClearQueuePending) return;
        IsClearQueuePending = false;
        if (!CanEditQueue || Queue.Count == 0)
        {
            return;
        }

        if (_session is not null)
        {
            _session.Request(new(RoomAction.Clear));
            return;
        }

        Player.Stop();
        Queue.Clear();
        ClearSoloImports();
    }

    private void ClearRoomForms()
    {
        LinkDraft = "";
        JoinCodeDraft = string.Empty;
        InternetJoinDraft = string.Empty;
        LanAddressDraft = string.Empty;
        JoinPasswordDraft = string.Empty;
        NewRoomNameDraft = string.Empty;
        NewRoomPasswordDraft = string.Empty;
        ClearStatusError();
        ClearCopyFeedback();
    }

    private void SetPendingLocalMode(bool? target)
    {
        var wasPending = IsLocalModePending;
        if (_pendingLocalMode == target)
        {
            if (target is not null)
            {
                NotifyLocalModePrompt();
            }

            return;
        }

        _pendingLocalMode = target;
        if (IsLocalModePending != wasPending)
        {
            OnPropertyChanged(nameof(IsLocalModePending));
            OnPropertyChanged(nameof(HasPendingConfirmation));
        }

        NotifyLocalModePrompt();
    }

    private void NotifyLocalModePrompt()
    {
        OnPropertyChanged(nameof(LocalModeTitle));
        OnPropertyChanged(nameof(LocalModeMessage));
        OnPropertyChanged(nameof(LocalModeConfirmLabel));
        OnPropertyChanged(nameof(IsLocalModeConfirmDanger));
    }

    internal void SetLocalMode(bool value)
    {
        SetPendingLocalMode(null);
        if (SetProperty(ref _isLocalMode, value, nameof(IsLocalMode)))
        {
            SaveSettings(_settings with { LocalMode = value });
            ApplyLocalMode(value);
            OnPropertyChanged(nameof(IsInNetworkedRoom));
            OnPropertyChanged(nameof(IsConnectedToNetworkedRoom));
            OnPropertyChanged(nameof(IsReconnectingInRoom));
            OnPropertyChanged(nameof(ImportLabel));
            _sendChatMessageCommand.NotifyCanExecuteChanged();
        }
    }

    private void ConfirmLocalMode()
    {
        if (_pendingLocalMode is not { } target) return;
        SetLocalMode(target);
    }

    private void CancelLocalMode()
    {
        if (_pendingLocalMode is null) return;
        SetPendingLocalMode(null);
        OnPropertyChanged(nameof(IsLocalMode));
    }

    private void ApplyLocalMode(bool enabled)
    {
        if (enabled)
        {
            LeaveRoom();
            StartSoloPlayback();
        }
        else if (CurrentRoom?.IsLocal == true)
        {
            LeaveRoom();
        }
    }

    private void LeaveRoom()
    {
        VideoViewMode = VideoViewMode.Inline;
        SyncDetails.Close();
        Player.Stop();
        CloseConnection();
        ClearDiscovery();
        Queue.Clear();
        ClearSoloImports();
        ChatMessages.Clear();
        ChatDraft = string.Empty;
        HasUnreadChatMessages = false;
        ClearStatusError();
        ClearCopyFeedback();
        CurrentRoom = null;
    }

    // wait for the host's echo before showing the message
    private void SendChatMessage()
    {
        if (!IsUserInRoom || IsLocalMode)
        {
            return;
        }

        var message = ChatDraft.Trim();

        if (message.Length == 0)
        {
            return;
        }

        _session?.Request(new(RoomAction.Chat, Text: message));
        ChatDraft = string.Empty;
    }

    private void AddRoomChatMessage(string message)
    {
        ChatMessages.Add(new ChatMessageViewModel(RoomChatSender, message, DateTime.Now.ToShortTimeString(), isSystem: true));
    }
}

public sealed class ChatMessageViewModel : ViewModelBase
{
    // stores display data for one chat message
    public ChatMessageViewModel(string senderName, string body, string sentAtText, bool isSystem = false,
        NameColor color = NameColor.Auto)
    {
        SenderName = senderName;
        Body = body;
        SentAtText = sentAtText;
        IsSystem = isSystem;
        Color = color;
    }

    public string SenderName { get; }

    public string Body { get; }

    public string SentAtText { get; }

    public bool IsSystem { get; }

    // the sender's color when the message was sent
    public NameColor Color { get; }
}
