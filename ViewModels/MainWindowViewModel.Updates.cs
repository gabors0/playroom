using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>Finds newer GitHub releases (including prereleases) and installs them where the platform allows it.</summary>
public partial class MainWindowViewModel
{
    private enum UpdateStage { Found, Downloading, Ready }

    private readonly IUpdateInstaller? _updateInstaller;
    private UpdateInfo? _availableUpdate;
    // the file this install can update itself with; null falls back to the release page
    private UpdateAsset? _updateAsset;
    private UpdateStage _updateStage;
    private double _updatePercent;
    // automatic downloads stay out of the status bar until they are ready
    private bool _isBackgroundDownload;
    private bool _isUpdateDismissed;
    private bool _isCheckingForUpdates;
    private bool _startupUpdateChecked;
    private bool _updateDisposed;
    private bool _isRestartPending;
    private string _updateCheckStatus = "";
    private CancellationTokenSource? _updateCheck;
    private CancellationTokenSource? _updateDownload;

    public ICommand CheckForUpdatesCommand { get; private set; } = null!;
    public ICommand DismissUpdateCommand { get; private set; } = null!;
    public ICommand UpdateActionCommand { get; private set; } = null!;
    public ICommand ConfirmRestartCommand { get; private set; } = null!;
    public ICommand CancelRestartCommand { get; private set; } = null!;

    internal Func<string, CancellationToken, Task<UpdateInfo?>> UpdateFetcher { get; set; } = UpdateChecker.CheckAsync;

    private void InitializeUpdates()
    {
        CheckForUpdatesCommand = new AsyncRelayCommand(() => CheckForUpdatesAsync(userInitiated: true));
        DismissUpdateCommand = new RelayCommand(DismissUpdate);
        UpdateActionCommand = new RelayCommand(RunUpdateAction);
        ConfirmRestartCommand = new RelayCommand(() =>
        {
            if (!IsRestartPending) return;
            IsRestartPending = false;
            RestartToUpdate();
        });
        CancelRestartCommand = new RelayCommand(() => IsRestartPending = false);
    }

    // only some installs can replace themselves, and the setting means nothing for the rest
    public bool CanSelfUpdate => _updateInstaller is not null;

    public bool UpdateAutomatically
    {
        get => _settings.UpdateAutomatically;
        set
        {
            if (_settings.UpdateAutomatically == value) return;
            SaveSettings(_settings with { UpdateAutomatically = value });
            OnPropertyChanged();
            if (value) StartAutomaticDownload();
            else if (_isBackgroundDownload) _updateDownload?.Cancel();
        }
    }

    public bool HasUpdateAvailable => _availableUpdate is not null;

    public bool ShowStatusBarUpdate => HasUpdateAvailable && !_isUpdateDismissed &&
        !(IsUpdateDownloading && _isBackgroundDownload);

    public bool IsUpdateDownloading => _updateStage == UpdateStage.Downloading;

    public bool IsUpdateReady => _updateStage == UpdateStage.Ready;

    public bool UpdateOpensLink => _updateAsset is null;

    public bool IsCheckingForUpdates
    {
        get => _isCheckingForUpdates;
        private set => SetProperty(ref _isCheckingForUpdates, value);
    }

    public string UpdateReleaseUrl => _availableUpdate?.ReleaseUrl ?? UpdateChecker.ReleasesPageUrl;

    public string UpdateLabel => this switch
    {
        { IsUpdateReady: true } => "Restart to update",
        { IsUpdateDownloading: true } => "Downloading update…",
        { UpdateOpensLink: false } => $"Update to {_availableUpdate?.TagName}",
        _ => _availableUpdate?.IsPrerelease == false ? "New release available" : "New prerelease available"
    };

    public string UpdateAboutLabel => _availableUpdate is not { } info ? "" : this switch
    {
        { IsUpdateDownloading: true } => $"Downloading {info.TagName} ({_updatePercent:0}%)",
        { IsUpdateReady: false, UpdateOpensLink: false } => UpdateLabel,
        _ => $"{UpdateLabel} ({info.TagName})"
    };

    public string UpdateTooltip => _availableUpdate is not { } info ? "" : this switch
    {
        { IsUpdateReady: true } => $"playroom {info.TagName} is ready. Restart to use it",
        { IsUpdateDownloading: true } => UpdateAboutLabel,
        { UpdateOpensLink: false } => $"Download and install playroom {info.TagName}",
        _ => $"playroom {info.TagName} - open release on GitHub"
    };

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

    public bool IsRestartPending
    {
        get => _isRestartPending;
        private set
        {
            if (SetProperty(ref _isRestartPending, value))
                OnPropertyChanged(nameof(HasPendingConfirmation));
        }
    }

    public string RestartMessage => IsInNetworkedRoom
        ? CurrentRoom?.IsHost == true
            ? "Restarting will close the current room and disconnect everyone."
            : "Restarting will leave the current room."
        : IsConnecting
            ? "Restarting will cancel joining the room."
            : "Restarting will stop playback and clear the queue.";

    internal void CheckForUpdatesOnStartup()
    {
        if (_startupUpdateChecked || _updateDisposed) return;
        _startupUpdateChecked = true;
        _ = CheckForUpdatesAsync(userInitiated: false);
    }

    internal async Task CheckForUpdatesAsync(bool userInitiated = false)
    {
        // a finished or running download already settled which release comes next
        if (_updateDisposed || _isCheckingForUpdates || _updateStage != UpdateStage.Found) return;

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
            _updateAsset = result is null ? null : _updateInstaller?.FindAsset(result);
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
            StartAutomaticDownload();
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

    private void StartAutomaticDownload()
    {
        if (UpdateAutomatically) _ = DownloadUpdateAsync(inBackground: true);
    }

    private void RunUpdateAction()
    {
        if (_updateStage == UpdateStage.Found)
        {
            _ = DownloadUpdateAsync(inBackground: false);
        }
        else if (IsUpdateReady)
        {
            if (IsInNetworkedRoom || IsConnecting || HasQueueTracks || IsImporting)
            {
                OnPropertyChanged(nameof(RestartMessage));
                IsRestartPending = true;
            }
            else
            {
                RestartToUpdate();
            }
        }
    }

    private async Task DownloadUpdateAsync(bool inBackground)
    {
        if (_updateDisposed || _updateStage != UpdateStage.Found || _updateAsset is not { } asset) return;

        using var cts = new CancellationTokenSource();
        _updateDownload = cts;
        _isBackgroundDownload = inBackground;
        _updatePercent = 0;
        if (!inBackground) _isUpdateDismissed = false;
        UpdateCheckStatus = "";
        SetUpdateStage(UpdateStage.Downloading);
        var next = UpdateStage.Found;
        try
        {
            var progress = new Progress<double>(percent =>
            {
                if (!IsUpdateDownloading || _updateDisposed) return;
                _updatePercent = percent;
                OnPropertyChanged(nameof(UpdateAboutLabel));
                OnPropertyChanged(nameof(UpdateTooltip));
            });
            await _updateInstaller!.InstallAsync(asset, progress, cts.Token);
            next = UpdateStage.Ready;
        }
        catch (OperationCanceledException)
        {
            // closing playroom or turning automatic updates off
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _updateAsset = null;
            if (!_updateDisposed) UpdateCheckStatus = "Could not download the update.";
        }
        finally
        {
            _updateDownload = null;
            if (!_updateDisposed) SetUpdateStage(next);
        }
    }

    private void RestartToUpdate()
    {
        if (_updateInstaller?.RequestRestart() == true) ExitCommand.Execute(null);
        else ShowStatusError("The update was moved or deleted. Close playroom and open it again.");
    }

    private void SetUpdateStage(UpdateStage stage)
    {
        _updateStage = stage;
        NotifyUpdateProperties();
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
        OnPropertyChanged(nameof(IsUpdateDownloading));
        OnPropertyChanged(nameof(IsUpdateReady));
        OnPropertyChanged(nameof(UpdateOpensLink));
        OnPropertyChanged(nameof(UpdateReleaseUrl));
        OnPropertyChanged(nameof(UpdateLabel));
        OnPropertyChanged(nameof(UpdateAboutLabel));
        OnPropertyChanged(nameof(UpdateTooltip));
    }

    private void DisposeUpdates()
    {
        _updateDisposed = true;
        _updateDownload?.Cancel();
        var cts = _updateCheck;
        _updateCheck = null;
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
    }
}
