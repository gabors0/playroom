using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>Optional internet setup, independent of room membership and local playback.</summary>
public partial class MainWindowViewModel
{
    private CancellationTokenSource? _openingSignal;
    private SignalingClient? _signal;
    private string _signalingUrlDraft;
    private string _internetJoinDraft = "";
    private string _signalingStatus = "";
    private string _serviceFeedback = "";
    private string _copyInternetCodeText = "Copy code";

    public ICommand SaveSignalingUrlCommand { get; }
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
                SaveSettings(_settings with { SignalingUrl = url });
            }

            SignalingUrlDraft = url;
            ServiceFeedback = url.Length == 0 ? "Internet codes disabled." : "Service address saved.";
            OnPropertyChanged(nameof(HasSignalingService));
            OnPropertyChanged(nameof(CanOfferInternetCode));
        }
        catch (InvalidDataException ex)
        {
            ServiceFeedback = ex.Message;
        }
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
        SignalingStatus = CanOfferInternetCode ? "Creating internet code…" : "Looking up internet code…";
        NotifySignalingState();
        try
        {
            var connection = await SignalingClient.OpenAsync(_settings.SignalingUrl,
                CanOfferInternetCode ? null : InternetJoinDraft, opening.Token);
            if (opening.IsCancellationRequested)
            {
                await connection.DisposeAsync();
                return;
            }

            _signal = connection;
            InternetJoinDraft = "";
            _ = MonitorSignalingAsync(connection);
        }
        catch (Exception ex) when (SignalingClient.IsConnectionError(ex))
        {
            if (!opening.IsCancellationRequested)
            {
                SignalingStatus = "";
                ShowStatusError(ex is InvalidDataException ? ex.Message :
                    "Could not connect. Check the signaling service address and room capacity.");
            }
        }
        finally
        {
            if (_openingSignal == opening)
            {
                _openingSignal = null;
                NotifySignalingState();
            }
        }
    }

    private async Task MonitorSignalingAsync(SignalingClient connection)
    {
        var peers = new HashSet<Guid>();
        var expires = connection.ExpiresAt.LocalDateTime.ToShortTimeString();
        SignalingStatus = connection.IsHost ? $"Expires at {expires} · Waiting for joiners" :
            "Waiting for the host to connect…";
        var ended = connection.IsHost ? "The internet code expired." : "The internet code closed or expired.";
        try
        {
            while (await connection.ReceiveAsync(CancellationToken.None) is { } message &&
                   ReferenceEquals(connection, _signal))
            {
                // signaling peers are not admitted room members
                if (connection.IsHost && Guid.TryParseExact(message.PeerId, "D", out var id))
                {
                    if (message.Type == "peerJoined") peers.Add(id);
                    if (message.Type == "peerLeft") peers.Remove(id);
                    SignalingStatus = $"Expires at {expires} · {peers.Count} waiting";
                }
                else if (!connection.IsHost && message.Type == "hostReady")
                {
                    SignalingStatus = $"Connected to host for setup · Expires at {expires}";
                }
            }
        }
        catch (Exception ex) when (SignalingClient.IsConnectionError(ex))
        {
            ended = "Signaling connection lost. Connect again to retry.";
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
    }
}
