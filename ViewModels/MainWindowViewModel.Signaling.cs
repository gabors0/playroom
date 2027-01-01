using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>Hosts temporary invites and joins internet rooms over direct WebRTC channels.</summary>
public partial class MainWindowViewModel
{
    private CancellationTokenSource? _openingSignal;
    private SignalingClient? _signal;
    private WebRtcInvites? _invites;
    private string _signalingUrlDraft;
    private string _internetJoinDraft = "";
    private string _signalingStatus = "";
    private string _serviceFeedback = "";
    private string _copyInternetCodeText = "Copy code";

    private readonly RelayCommand _resetSignalingUrlCommand;

    public ICommand SaveSignalingUrlCommand { get; }
    public ICommand ResetSignalingUrlCommand => _resetSignalingUrlCommand;
    public ICommand StartSignalingCommand { get; }
    public ICommand StopSignalingCommand { get; }

    public string SignalingUrlDraft
    {
        get => _signalingUrlDraft;
        set
        {
            if (SetProperty(ref _signalingUrlDraft, value))
            {
                ServiceFeedback = "";
                _resetSignalingUrlCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string ServiceFeedback
    {
        get => _serviceFeedback;
        private set => SetProperty(ref _serviceFeedback, value);
    }

    public string InternetJoinDraft
    {
        get => _internetJoinDraft;
        set => SetProperty(ref _internetJoinDraft, value);
    }

    public string SignalingStatus
    {
        get => _signalingStatus;
        private set => SetProperty(ref _signalingStatus, value);
    }

    public bool HasSignalingService => !string.IsNullOrWhiteSpace(_settings.SignalingUrl);
    private bool CanResetSignalingUrl =>
        !string.Equals(SignalingUrlDraft, AppSettings.DefaultSignalingUrl, StringComparison.Ordinal) ||
        !string.Equals(_settings.SignalingUrl, AppSettings.DefaultSignalingUrl, StringComparison.Ordinal) ||
        _settings.SignalingDisabled;
    public bool CanOfferInternetCode => HasSignalingService && CurrentRoom?.IsHost == true;
    public bool IsSignaling => _openingSignal is not null || _signal is not null;
    public string InternetCode => _signal?.Code ?? "";
    public bool HasInternetCode => _signal?.IsHost == true;

    public string CopyInternetCodeText
    {
        get => _copyInternetCodeText;
        private set => SetProperty(ref _copyInternetCodeText, value);
    }

    public void NotifyInternetCodeCopied()
    {
        ClearCopyFeedback();
        CopyInternetCodeText = "Copied";
        _copyFeedbackTimer.Start();
    }

    private void SaveSignalingUrl()
    {
        try
        {
            var url = string.IsNullOrWhiteSpace(SignalingUrlDraft)
                ? "" : SignalingClient.ServiceUri(SignalingUrlDraft).GetLeftPart(UriPartial.Authority);
            if (_settings.SignalingUrl != url)
            {
                StopSignaling();
                SaveSettings(_settings with { SignalingUrl = url, SignalingDisabled = url.Length == 0 });
            }
            else if (SettingsUnsaved) SaveSettings(_settings);

            SignalingUrlDraft = url;
            ServiceFeedback = SettingsUnsaved ? "Changed for this session only." :
                url.Length == 0 ? "Online invites disabled." : "Signaling server saved.";
            NotifySignalingService();
        }
        catch (InvalidDataException ex)
        {
            ServiceFeedback = ex.Message;
        }
    }

    // restores the built-in signaling server and saves the preference
    private void ResetSignalingUrl()
    {
        var url = AppSettings.DefaultSignalingUrl;
        if (_settings.SignalingUrl != url || _settings.SignalingDisabled)
        {
            StopSignaling();
            SaveSettings(_settings with { SignalingUrl = url, SignalingDisabled = false });
        }
        else if (SettingsUnsaved) SaveSettings(_settings);

        SignalingUrlDraft = url;
        ServiceFeedback = SettingsUnsaved ? "Changed for this session only." : "Default signaling server restored.";
        NotifySignalingService();
    }

    private void NotifySignalingService()
    {
        // without a server the local options are the only way to host
        IsLocalHostingOpen = !HasSignalingService;
        OnPropertyChanged(nameof(HasSignalingService));
        OnPropertyChanged(nameof(CanOfferInternetCode));
        _resetSignalingUrlCommand.NotifyCanExecuteChanged();
    }

    private async Task StartSignalingAsync()
    {
        if (!HasSignalingService || IsConnecting || IsSignaling || IsLocalMode ||
            IsUserInRoom && !CanOfferInternetCode)
        {
            return;
        }

        using var opening = new CancellationTokenSource();
        _openingSignal = opening;
        ClearStatusError();
        SignalingStatus = CanOfferInternetCode ? "Creating invite code…" : "Connecting directly to the host…";
        NotifySignalingState();
        try
        {
            var hosting = CanOfferInternetCode;
            if (!hosting) SetJoining(opening);
            await Task.Run(WebRtcRoomTransport.EnsureAvailable, opening.Token);
            if (opening.IsCancellationRequested) return;
            if (!hosting)
            {
                var room = await RoomSession.JoinInternetAsync(UserName, JoinPasswordDraft, _settings.SignalingUrl,
                    InternetJoinDraft, opening.Token, color: NameColor);
                if (opening.IsCancellationRequested)
                {
                    room.Dispose();
                    return;
                }

                SetJoining(null);
                _openingSignal = null;
                EnterRoom(room);
                return;
            }

            var connection = await SignalingClient.OpenAsync(_settings.SignalingUrl, null, opening.Token);
            if (opening.IsCancellationRequested)
            {
                await connection.DisposeAsync();
                return;
            }

            _signal = connection;
            _ = MonitorSignalingAsync(connection);
        }
        catch (Exception ex) when (SignalingClient.IsConnectionError(ex))
        {
            if (!opening.IsCancellationRequested)
            {
                SignalingStatus = "";
                ShowStatusError(ex is InvalidDataException ? ex.Message : CanOfferInternetCode
                    ? "Could not create an invite code. Check your connection and try again."
                    : "Could not connect. Check the signaling server address and room capacity.");
            }
        }
        finally
        {
            if (_joining == opening) SetJoining(null);
            if (_openingSignal == opening)
            {
                _openingSignal = null;
                NotifySignalingState();
            }
        }
    }

    private async Task MonitorSignalingAsync(SignalingClient connection)
    {
        var expires = connection.ExpiresAt.LocalDateTime.ToShortTimeString();
        SignalingStatus = $"Accepting guests · Expires at {expires}";
        var ended = "The invite code expired. Create another to invite more people.";
        _invites = new WebRtcInvites(connection, _session!);
        try
        {
            await _invites.ListenAsync(count =>
            {
                SignalingStatus = count == 0 ? $"Accepting guests · Expires at {expires}" :
                    $"{count} connecting · Expires at {expires}";
            }, ShowStatusError);
        }
        catch (Exception ex) when (SignalingClient.IsConnectionError(ex))
        {
            ended = "The invite code stopped working. Create another to invite more people.";
        }
        finally
        {
            if (ReferenceEquals(connection, _signal))
            {
                StopSignaling();
                ShowStatusError(ended);
            }
        }
    }

    private void StopSignaling()
    {
        var opening = _openingSignal;
        var connection = _signal;
        _openingSignal = null;
        _signal = null;
        _invites?.Stop();
        _invites = null;
        opening?.Cancel();
        if (connection is not null)
        {
            _ = connection.DisposeAsync();
        }

        SignalingStatus = "";
        CopyInternetCodeText = "Copy code";
        NotifySignalingState();
    }

    private void NotifySignalingState()
    {
        OnPropertyChanged(nameof(IsSignaling));
        OnPropertyChanged(nameof(InternetCode));
        OnPropertyChanged(nameof(HasInternetCode));
        OnPropertyChanged(nameof(RoomSummary));
        OnPropertyChanged(nameof(StatusText));
    }
}
