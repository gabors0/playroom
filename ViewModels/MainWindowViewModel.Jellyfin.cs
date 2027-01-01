using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>Display row for one saved Jellyfin server in Settings.</summary>
public sealed class JellyfinServerItemViewModel : ViewModelBase
{
    public JellyfinServerItemViewModel(JellyfinServerProfile profile, Action<string> remove)
    {
        ServerId = profile.ServerId;
        ServerName = profile.ServerName;
        BaseUrl = profile.BaseUrl;
        UserName = profile.UserName;
        RemoveCommand = new RelayCommand(() => remove(ServerId));
    }

    public string ServerId { get; }
    public string ServerName { get; }
    public string BaseUrl { get; }
    public string UserName { get; }
    // plain http stays visible because it is worth noticing
    public string Subtitle => $"{UserName} · {(BaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? BaseUrl[8..] : BaseUrl)}";
    public ICommand RemoveCommand { get; }
}

/// <summary>Local Jellyfin server profiles, password sign-in and link resolution.</summary>
public partial class MainWindowViewModel
{
    private JellyfinServerProfile[] _jellyfinSnapshot = [];
    private string _jellyfinUrlDraft = "";
    private string _jellyfinUsernameDraft = "";
    private string _jellyfinPasswordDraft = "";
    private string _jellyfinFeedback = "";
    private bool _isSigningInJellyfin;
    private bool _isAddingJellyfinServer;

    public ObservableCollection<JellyfinServerItemViewModel> JellyfinServers { get; } = new();

    public bool HasJellyfinServers => JellyfinServers.Count > 0;

    // one server is enough for most people, so the form folds away once it is saved
    public bool IsAddingJellyfinServer
    {
        get => _isAddingJellyfinServer;
        set
        {
            if (SetProperty(ref _isAddingJellyfinServer, value))
            {
                OnPropertyChanged(nameof(ShowJellyfinSignIn));
            }
        }
    }

    public bool ShowJellyfinSignIn => !HasJellyfinServers || IsAddingJellyfinServer;

    public string JellyfinUrlDraft
    {
        get => _jellyfinUrlDraft;
        set
        {
            if (SetProperty(ref _jellyfinUrlDraft, value))
            {
                _signInJellyfinCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string JellyfinUsernameDraft
    {
        get => _jellyfinUsernameDraft;
        set
        {
            if (SetProperty(ref _jellyfinUsernameDraft, value))
            {
                _signInJellyfinCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string JellyfinPasswordDraft
    {
        get => _jellyfinPasswordDraft;
        set
        {
            if (SetProperty(ref _jellyfinPasswordDraft, value))
            {
                _signInJellyfinCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsSigningInJellyfin
    {
        get => _isSigningInJellyfin;
        private set
        {
            if (SetProperty(ref _isSigningInJellyfin, value))
            {
                OnPropertyChanged(nameof(JellyfinSignInLabel));
                _signInJellyfinCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string JellyfinSignInLabel => IsSigningInJellyfin ? "Signing in…" : "Sign in";

    public string JellyfinFeedback
    {
        get => _jellyfinFeedback;
        private set
        {
            if (SetProperty(ref _jellyfinFeedback, value))
            {
                OnPropertyChanged(nameof(HasJellyfinFeedback));
            }
        }
    }

    public bool HasJellyfinFeedback => !string.IsNullOrEmpty(JellyfinFeedback);

    private AsyncRelayCommand _signInJellyfinCommand = null!;
    public ICommand SignInJellyfinCommand => _signInJellyfinCommand;

    private void InitializeJellyfin()
    {
        _signInJellyfinCommand = new AsyncRelayCommand(SignInJellyfinAsync,
            () => !IsSigningInJellyfin &&
                  !string.IsNullOrWhiteSpace(JellyfinUrlDraft) &&
                  !string.IsNullOrWhiteSpace(JellyfinUsernameDraft) &&
                  !string.IsNullOrEmpty(JellyfinPasswordDraft));
        SyncJellyfinServersFromSettings();
    }

    private void SyncJellyfinServersFromSettings()
    {
        var saved = _settings.JellyfinServers ?? [];
        Volatile.Write(ref _jellyfinSnapshot, saved);
        JellyfinServers.Clear();
        foreach (var profile in saved)
        {
            JellyfinServers.Add(new JellyfinServerItemViewModel(profile, RemoveJellyfinServer));
        }

        // the fold starts closed again after every sign-in or removal
        IsAddingJellyfinServer = false;
        OnPropertyChanged(nameof(HasJellyfinServers));
        OnPropertyChanged(nameof(ShowJellyfinSignIn));
        OnPropertyChanged(nameof(ShowImportFormat));
        OnPropertyChanged(nameof(ImportLabel));
    }

    // thread-safe lookup used by RoomMedia when new Jellyfin tracks arrive
    internal JellyfinServerProfile? ResolveJellyfinServer(string serverId)
    {
        var snapshot = Volatile.Read(ref _jellyfinSnapshot);
        foreach (var profile in snapshot)
        {
            if (string.Equals(profile.ServerId, serverId, StringComparison.OrdinalIgnoreCase))
            {
                return profile;
            }
        }

        return null;
    }

    private string CurrentJellyfinDeviceId() =>
        !string.IsNullOrEmpty(_settings.JellyfinDeviceId) ? _settings.JellyfinDeviceId : "playroom";

    private string NextJellyfinDeviceId() =>
        !string.IsNullOrEmpty(_settings.JellyfinDeviceId) ? _settings.JellyfinDeviceId : Guid.NewGuid().ToString("N");

    private async Task SignInJellyfinAsync()
    {
        if (IsSigningInJellyfin)
        {
            return;
        }

        IsSigningInJellyfin = true;
        JellyfinFeedback = "";
        try
        {
            var deviceId = NextJellyfinDeviceId();
            var profile = await JellyfinClient.AuthenticateAsync(
                JellyfinUrlDraft,
                JellyfinUsernameDraft,
                JellyfinPasswordDraft,
                deviceId,
                CancellationToken.None);

            var existing = (_settings.JellyfinServers ?? [])
                .Where(s => !string.Equals(s.ServerId, profile.ServerId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            existing.Add(profile);

            SaveSettings(_settings with
            {
                JellyfinServers = existing.ToArray(),
                JellyfinDeviceId = deviceId,
            });
            SyncJellyfinServersFromSettings();
            _session?.Media.ConfigureJellyfin(ResolveJellyfinServer, deviceId);

            JellyfinUrlDraft = "";
            JellyfinUsernameDraft = "";
            JellyfinPasswordDraft = "";
            JellyfinFeedback = $"Signed in to {profile.ServerName} as {profile.UserName}.";
        }
        catch (InvalidDataException ex)
        {
            JellyfinFeedback = ex.Message;
        }
        finally
        {
            IsSigningInJellyfin = false;
        }
    }

    private void RemoveJellyfinServer(string serverId)
    {
        var remaining = (_settings.JellyfinServers ?? [])
            .Where(s => !string.Equals(s.ServerId, serverId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        SaveSettings(_settings with
        {
            JellyfinServers = remaining.Length > 0 ? remaining : null,
        });
        SyncJellyfinServersFromSettings();
        JellyfinFeedback = "Removed saved Jellyfin server.";
    }

    private bool IsJellyfinDraft => JellyfinLink.TryParse(LinkDraft, _settings.JellyfinServers, out _);

    // returns null if input is not a Jellyfin link, true if queued, false if cancelled/dropped
    private async Task<bool?> TryImportJellyfinAsync(string draft, RoomViewModel room, CancellationToken token)
    {
        if (!JellyfinLink.TryParse(draft, _settings.JellyfinServers, out var link) || link is null)
        {
            return null;
        }

        if (_session is not { } session)
        {
            throw new InvalidDataException("Jellyfin links are only supported in rooms. Create or join a room first.");
        }

        var profile = JellyfinLink.MatchProfile(_settings.JellyfinServers, link.BaseUrl, link.ServerId)
            ?? throw new InvalidDataException("Sign in to this Jellyfin server in Settings before adding links from it.");

        var remaining = HostedRoom.MaxTracks - Queue.Count;
        if (remaining <= 0)
        {
            throw new InvalidDataException($"Room queues can hold up to {HostedRoom.MaxTracks} tracks.");
        }

        LinkStatus = $"Loading from {profile.ServerName}…";
        var offers = await JellyfinClient.ResolveLinkAsync(profile, link, CurrentJellyfinDeviceId(), remaining, token);
        if (token.IsCancellationRequested || !ReferenceEquals(CurrentRoom, room) || !CanAddMedia || !ReferenceEquals(_session, session))
        {
            return false;
        }

        session.AddJellyfinTracks(offers);
        return true;
    }
}
