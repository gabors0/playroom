using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>Connects the room's authoritative updates to the existing player and window.</summary>
public partial class MainWindowViewModel
{
    private RoomSession? _session;
    private CancellationTokenSource? _joining;
    private string _joinPasswordDraft = string.Empty;
    private string _hostAddress = RoomAddress.ThisComputer;
    private bool _isLocalHostingOpen;
    private bool _isConnectionDetailsOpen;
    private const int LocalBufferReportCooldownMs = 3000;
    private const int BufferReportRetryIntervalMs = 1500;

    private string _hostPort = RoomAddress.DefaultPort.ToString();
    private readonly Dictionary<Guid, RoomMemberViewModel> _members = new();
    private readonly DispatcherTimer _bufferRecoveryTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _bufferReportRetryTimer = new() { Interval = TimeSpan.FromMilliseconds(BufferReportRetryIntervalMs) };
    private bool _pauseOnBuffer;
    private bool _isWaitingForBuffer;
    private Guid[] _waitingBufferMemberIds = [];
    private Guid _reportedBufferingTrackId;
    private long _localBufferReportBlockedUntilMs;

    // room-wide toggle; only members who CanControlPlayback can change it, everyone sees it
    public bool PauseOnBuffer
    {
        get => _pauseOnBuffer;
        set
        {
            if (_session is not null && CanControlPlayback && value != _pauseOnBuffer)
            {
                _session.Request(new(RoomAction.SetPauseOnBuffer, Flag: value));
            }

            OnPropertyChanged(nameof(PauseOnBuffer));
        }
    }

    public RoomRole[] NewMemberRoles { get; } = RoomRoleExtensions.Assignable;

    // what people joining this host's rooms can do; remembered for the next room
    public RoomRole? NewMemberRole
    {
        get => _settings.NewMemberRole;
        set
        {
            if (value is not { } role || !role.CanBeAssigned() || role == _settings.NewMemberRole) return;
            SaveSettings(_settings with { NewMemberRole = role });
            _session?.SetNewMemberRole(role);
            OnPropertyChanged(nameof(NewMemberRole));
        }
    }

    public bool IsWaitingForBuffer => _isWaitingForBuffer;

    public string WaitingForBufferText
    {
        get
        {
            if (!_isWaitingForBuffer)
            {
                return string.Empty;
            }

            var names = _waitingBufferMemberIds
                .Select(id => _members.TryGetValue(id, out var member) ? member.Name : null)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToArray();
            return names.Length > 0
                ? $"Waiting for {string.Join(", ", names)}…"
                : "Waiting for buffering…";
        }
    }

    public string JoinPasswordDraft
    {
        get => _joinPasswordDraft;
        set => SetProperty(ref _joinPasswordDraft, value);
    }

    public bool IsConnecting => _joining is not null;

    public string[] HostAddresses { get; private set; } = RoomAddress.HostChoices();

    public string HostAddress
    {
        get => _hostAddress;
        set
        {
            if (SetProperty(ref _hostAddress, value ?? RoomAddress.ThisComputer))
            {
                OnPropertyChanged(nameof(IsLanHosting));
            }
        }
    }

    public bool IsLanHosting => HostAddress != RoomAddress.ThisComputer;

    public string HostPort
    {
        get => _hostPort;
        set => SetProperty(ref _hostPort, value);
    }

    // the join screen's LAN and same-computer options; folded away while online rooms are available
    public bool IsLocalHostingOpen
    {
        get => _isLocalHostingOpen;
        set => SetProperty(ref _isLocalHostingOpen, value);
    }

    // local code, address and password of the current room
    public bool IsConnectionDetailsOpen
    {
        get => _isConnectionDetailsOpen;
        set => SetProperty(ref _isConnectionDetailsOpen, value);
    }

    public string RoomSummary => CurrentRoom is { IsHost: true } room && HasInternetCode
        ? room.ConnectionKind == RoomConnectionKind.HostingOnLan ? "Hosting online and on LAN" : "Hosting online"
        : CurrentRoom?.ConnectionSummary ?? "";

    private void RefreshNetworks()
    {
        ClearStatusError();
        var previous = HostAddress;
        HostAddresses = RoomAddress.HostChoices();
        OnPropertyChanged(nameof(HostAddresses));
        HostAddress = HostAddresses.Contains(previous) ? previous : RoomAddress.ThisComputer;
        OnPropertyChanged(nameof(HostAddress));
        if (HostAddresses.Length == 1)
        {
            ShowStatusError("No private IPv4 address found. Connect to a LAN and refresh.");
        }
    }

    private void StartSoloPlayback()
    {
        var room = new RoomViewModel("Local session", RoomConnectionKind.Local, "", "", false);
        room.AddMember(new RoomMemberViewModel(UserName, RoomRole.Owner, isLocal: true) { Color = NameColor });
        CurrentRoom = room;
        ClearRoomForms();
    }

    // the common path: open a room and its invite code in one step
    private async Task CreateOnlineRoomAsync()
    {
        if (IsUserInRoom || IsConnecting)
        {
            return;
        }

        if (HasSignalingService) HostAddress = RoomAddress.ThisComputer;
        CreateRoom();
        if (!CanOfferInternetCode) return;

        // the invite code is what guests need, so keep the local details out of the way
        IsConnectionDetailsOpen = false;
        await StartSignalingAsync();
    }

    private void CreateRoom()
    {
        if (IsUserInRoom || IsConnecting)
        {
            return;
        }

        try
        {
            var endpoint = IsLanHosting ? RoomAddress.Parse($"{HostAddress}:{HostPort.Trim()}") :
                new IPEndPoint(IPAddress.Loopback, RoomAddress.DefaultPort);
            var session = RoomSession.Create(UserName, NewRoomNameDraft, NewRoomPasswordDraft,
                endpoint.Port, endpoint.Address, NameColor);
            session.SetNewMemberRole(_settings.NewMemberRole);
            EnterRoom(session);
        }
        catch (SocketException)
        {
            ShowStatusError(IsLanHosting ? "Cannot host here. Refresh the network list or try a different port." :
                $"Cannot host on port {RoomAddress.DefaultPort}. Is another room open?");
        }
        catch (CryptographicException)
        {
            ShowStatusError("Could not create an encrypted LAN room.");
        }
        catch (InvalidDataException ex)
        {
            ShowStatusError(ex.Message);
        }
    }

    private void SetJoining(CancellationTokenSource? joining)
    {
        _joining = joining;
        OnPropertyChanged(nameof(IsConnecting));
        OnPropertyChanged(nameof(IsConnectedToNetworkedRoom));
        OnPropertyChanged(nameof(IsReconnectingInRoom));
        OnPropertyChanged(nameof(StatusText));
        if (IsLocalModePending) NotifyLocalModePrompt();
        _sendChatMessageCommand.NotifyCanExecuteChanged();
    }

    private async Task JoinByCodeAsync(bool allowOnline = true)
    {
        if (IsUserInRoom || IsConnecting || IsSignaling)
        {
            return;
        }

        string code;
        try
        {
            code = HostedRoom.NormalizeCode(JoinCodeDraft);
        }
        catch (InvalidDataException ex)
        {
            ShowStatusError(ex.Message);
            return;
        }

        using var joining = new CancellationTokenSource();
        SetJoining(joining);
        ClearStatusError();
        string? localError = null;
        try
        {
            try
            {
                var endpoint = new IPEndPoint(IPAddress.Loopback, RoomAddress.DefaultPort);
                var session = await RoomSession.JoinAsync(UserName, JoinPasswordDraft, code, endpoint, joining.Token, color: NameColor);
                if (joining.IsCancellationRequested)
                {
                    session.Dispose();
                    return;
                }

                SetJoining(null);
                EnterRoom(session);
                return;
            }
            catch (InvalidDataException ex) when (ex.Message == HostedRoom.CodeMismatchError)
            {
                // another room is hosted locally, so let the online signaling server check the code
                localError = ex.Message;
            }
            catch (Exception ex) when (ex is not InvalidDataException && RoomSession.IsConnectionError(ex))
            {
                // no local room is listening on this computer; fall through to online invite
            }
            catch (Exception ex) when (RoomSession.IsConnectionError(ex))
            {
                if (!joining.IsCancellationRequested)
                {
                    ShowStatusError(ex.Message);
                }

                return;
            }

            if (joining.IsCancellationRequested)
            {
                return;
            }

            if (!allowOnline || !HasSignalingService || IsLocalMode)
            {
                ShowStatusError(localError ?? "Could not join. Check the room code and host.");
                return;
            }

            _openingSignal = joining;
            SignalingStatus = "Connecting directly to the host…";
            NotifySignalingState();
            try
            {
                await Task.Run(WebRtcRoomTransport.EnsureAvailable, joining.Token);
                if (joining.IsCancellationRequested) return;
                var room = await RoomSession.JoinInternetAsync(UserName, JoinPasswordDraft, _settings.SignalingUrl,
                    code, joining.Token, color: NameColor);
                if (joining.IsCancellationRequested)
                {
                    room.Dispose();
                    return;
                }

                SetJoining(null);
                _openingSignal = null;
                EnterRoom(room);
            }
            catch (Exception ex) when (SignalingClient.IsConnectionError(ex))
            {
                if (!joining.IsCancellationRequested)
                {
                    SignalingStatus = "";
                    ShowStatusError(ex is InvalidDataException ? ex.Message :
                        localError ?? "Could not connect. Check the signaling server address and room capacity.");
                }
            }
        }
        finally
        {
            if (_joining == joining)
            {
                SetJoining(null);
            }

            if (_openingSignal == joining)
            {
                _openingSignal = null;
                SignalingStatus = "";
                NotifySignalingState();
            }
        }
    }

    private async Task JoinByAddressAsync()
    {
        if (IsUserInRoom || IsConnecting)
        {
            return;
        }

        using var joining = new CancellationTokenSource();
        SetJoining(joining);
        ClearStatusError();
        try
        {
            var endpoint = RoomAddress.Parse(LanAddressDraft);
            var session = await RoomSession.JoinAsync(UserName, JoinPasswordDraft, null, endpoint, joining.Token, color: NameColor);
            if (joining.IsCancellationRequested)
            {
                session.Dispose();
                return;
            }

            SetJoining(null);
            EnterRoom(session);
        }
        catch (Exception ex) when (RoomSession.IsConnectionError(ex))
        {
            if (!joining.IsCancellationRequested)
            {
                ShowStatusError(ex is InvalidDataException ? ex.Message :
                    "Could not join. Check the address, network and host.");
            }
        }
        finally
        {
            if (_joining == joining)
            {
                SetJoining(null);
            }
        }
    }

    internal void EnterRoom(RoomSession session, bool reconnected = false)
    {
        StopSignaling();
        _session = session;
        Player.Session = session;
        var welcome = session.Welcome;
        var joinCode = session.Kind is RoomConnectionKind.HostingOnLan or RoomConnectionKind.JoinedOnLan
            or RoomConnectionKind.JoinedOverWebRtc
            ? ""
            : welcome.Code;
        CurrentRoom = new RoomViewModel(welcome.RoomName, session.Kind, joinCode,
            session.Endpoint?.ToString() ?? "", welcome.HasPassword);

        IsConnectionDetailsOpen = CurrentRoom.IsHost;
        ClearRoomForms();
        HostAddress = RoomAddress.ThisComputer;
        AddRoomChatMessage(reconnected ? $"Reconnected to {CurrentRoom.Name}." : CurrentRoom.IsHost
            ? $"You created {CurrentRoom.Name}."
            : $"You joined {CurrentRoom.Name}.");
        SyncDetails.StartHistory();
        session.Media.ConfigureJellyfin(ResolveJellyfinServer, CurrentJellyfinDeviceId());
        session.Updated += ApplyUpdate;
        session.Disconnected += OnDisconnected;
        session.Media.Progress += OnCacheProgress;
        session.Media.ActiveCacheChanged += OnActiveCacheChanged;
        session.Media.Error += ShowStatusError;
        session.MemberBuffered += OnMemberBuffered;
        session.Start();
    }

    private void OnCacheProgress(Guid fileId, int percent, bool report)
    {
        OnPropertyChanged(nameof(CacheDetails));
        var item = Queue.FirstOrDefault(t => t.FileId == fileId);
        if (item is not null)
        {
            var wasComplete = item.CachedPercent >= 100;
            item.CachedPercent = percent;
            if (!wasComplete && percent >= 100 && ReferenceEquals(item, Player.CurrentTrack) && _coverBytes is null)
            {
                _ = UpdateCoverAsync(item);
            }
        }
        if (Player.CurrentTrack?.FileId == fileId)
        {
            Player.RefreshBufferedPosition(force: percent >= 100);
            if (_isWaitingForBuffer)
            {
                CheckLocalBufferRecovery();
            }
        }
    }

    private void OnActiveCacheChanged(Guid fileId)
    {
        if (Player.CurrentTrack?.FileId == fileId)
        {
            Player.RefreshBufferedPosition(force: false);
            if (_isWaitingForBuffer)
            {
                CheckLocalBufferRecovery();
            }
        }
    }

    private void OnMemberBuffered(Guid memberId, BufferState state)
    {
        Queue.FirstOrDefault(t => t.FileId == state.FileId)?.SetBufferState(memberId, state.Complete);
    }

    private void ApplyUpdate(RoomUpdate update)
    {
        if (update.Error is not null)
        {
            ShowStatusError(update.Error);
            return;
        }

        if (update.Members is not null)
        {
            ApplyMembers(update.Members);
        }

        if (update.Queue is not null)
        {
            // preserve existing track objects so edits do not interrupt the active track
            var remaining = update.Queue.Select(track => track.Id).ToHashSet();
            for (var index = Queue.Count - 1; index >= 0; index--)
            {
                if (!remaining.Contains(Queue[index].Id))
                {
                    Queue.RemoveAt(index);
                }
            }

            for (var index = 0; index < update.Queue.Length; index++)
            {
                var track = update.Queue[index];
                if (index < Queue.Count && Queue[index].Id == track.Id)
                {
                    continue;
                }

                var existing = Queue.FirstOrDefault(item => item.Id == track.Id);
                if (existing is null)
                {
                    Queue.Insert(index, new QueueTrackViewModel(_session!.Media.Source(track.File.FileId),
                        track.File.Metadata, track.AddedBy, id: track.Id, fileId: track.File.FileId,
                        audioTrackHints: JellyfinClient.SplitTrackLabels(track.File.Jellyfin?.AudioTrackLabels),
                        subtitleTrackHints: JellyfinClient.SplitTrackLabels(track.File.Jellyfin?.SubtitleTrackLabels)));
                }
                else
                {
                    Queue.Move(Queue.IndexOf(existing), index);
                }
            }
        }

        var wasWaiting = _isWaitingForBuffer;
        if (update.Buffering is { } buffering)
        {
            // apply room buffering state before playback so pause does not look like local recovery
            _pauseOnBuffer = buffering.PauseOnBuffer;
            _isWaitingForBuffer = buffering.Waiting;
            _waitingBufferMemberIds = buffering.WaitingMembers;
            if (!_isWaitingForBuffer)
            {
                _reportedBufferingTrackId = Guid.Empty;
            }
        }

        if (update.Playback is not null)
        {
            Player.ApplyPlayback(update.Playback);
        }

        ApplyPlaybackActivity(update);

        if (update.Buffering is not null)
        {
            FinishBufferingUpdate(wasWaiting);
        }

        if (update.Message is { } message)
        {
            ApplyChatMessage(message);
        }
    }

    internal void ApplyChatMessage(RoomMessage message)
    {
        ChatMessages.Add(new ChatMessageViewModel(message.Sender, message.Body,
            message.SentAt.LocalDateTime.ToShortTimeString(), message.System, message.Color));
        if (ChatMessages.Count > 500)
        {
            ChatMessages.RemoveAt(0);
        }

        if (!message.System && !IsChatTabOpen)
        {
            HasUnreadChatMessages = true;
        }
    }

    private void ApplyMembers(RoomMember[] members)
    {
        var room = CurrentRoom!;
        var session = _session!;
        foreach (var id in _members.Keys.Where(id => members.All(m => m.Id != id)).ToArray())
        {
            room.Members.Remove(_members[id]);
            _members.Remove(id);
            foreach (var item in Queue)
            {
                item.SetBufferState(id, null);
            }
        }

        foreach (var member in members)
        {
            if (_members.TryGetValue(member.Id, out var existing))
            {
                existing.Name = member.Name;
                existing.Role = member.Role;
                existing.Color = member.Color;
                continue;
            }

            var local = member.Id == session.Welcome.MemberId;
            var view = new RoomMemberViewModel(member.Name, member.Role, local,
                room.IsHost && !local
                    ? role => session.Request(new(RoomAction.SetRole, member.Id, Role: role))
                    : null,
                room.IsHost && !local ? () => session.Request(new(RoomAction.Kick, member.Id)) : null) { Color = member.Color };
            _members.Add(member.Id, view);
            room.AddMember(view);
        }

        OnPropertyChanged(nameof(ShownNameColor));
        OnPropertyChanged(nameof(CanControlPlayback));
        OnPropertyChanged(nameof(CanAddMedia));
        OnPropertyChanged(nameof(CanEditQueue));
        if (!CanAddMedia)
        {
            DiscoverOpen = false;
            CancelImport();
        }
        if (!CanEditQueue) IsClearQueuePending = false;
        OnPropertyChanged(nameof(CanSeek));
        _removeTrackCommand.NotifyCanExecuteChanged();
        _clearQueueCommand.NotifyCanExecuteChanged();
        if (_isWaitingForBuffer)
        {
            NotifyRoomBufferingProperties();
        }
    }

    private void FinishBufferingUpdate(bool wasWaiting)
    {
        NotifyRoomBufferingProperties();

        if (_session is null)
        {
            _bufferRecoveryTimer.Stop();
            _bufferReportRetryTimer.Stop();
            return;
        }

        var localWaiting = _isWaitingForBuffer && _waitingBufferMemberIds.Contains(_session.Welcome.MemberId);
        if (localWaiting)
        {
            _bufferReportRetryTimer.Stop();
            if (Player.CurrentTrack is { IsRemote: true } track)
            {
                // preserve a confirmed VBR player read anchor; seed linearly only if the player hasn't read yet
                _session.Media.SetPositionHint(track.FileId, TimeSpan.FromSeconds(Player.Position), track.Duration,
                    onlyIfUnanchored: true);
            }

            if (!_bufferRecoveryTimer.IsEnabled)
            {
                _bufferRecoveryTimer.Start();
            }

            CheckLocalBufferRecovery();
        }
        else
        {
            _bufferRecoveryTimer.Stop();
            if (!_pauseOnBuffer)
            {
                _bufferReportRetryTimer.Stop();
            }

            if (!_isWaitingForBuffer && wasWaiting && Player.IsPlaying)
            {
                // brief local cooldown after auto-resume or manual override to avoid rapid pause loops
                _localBufferReportBlockedUntilMs = Environment.TickCount64 + LocalBufferReportCooldownMs;
            }

            if (_pauseOnBuffer && !_isWaitingForBuffer && Player.IsBuffering && Player.IsPlaying)
            {
                TryReportLocalBuffering(fromRetry: false);
            }
        }
    }

    private void OnLocalBufferingChanged() => TryReportLocalBuffering(fromRetry: false);

    private void OnBufferReportRetryTick()
    {
        _bufferReportRetryTimer.Stop();
        TryReportLocalBuffering(fromRetry: true);
    }

    private void TryReportLocalBuffering(bool fromRetry)
    {
        if (_session is null || !_pauseOnBuffer || Player.CurrentTrack is not { } track || !track.Source.IsVideo)
        {
            _bufferReportRetryTimer.Stop();
            return;
        }

        if (Player.IsBuffering)
        {
            if (!Player.IsPlaying || !track.IsRemote ||
                (_isWaitingForBuffer && _waitingBufferMemberIds.Contains(_session.Welcome.MemberId)))
            {
                _bufferReportRetryTimer.Stop();
                return;
            }

            var now = Environment.TickCount64;
            if (now < _localBufferReportBlockedUntilMs)
            {
                // stall began during local cooldown; recheck once when the cooldown expires
                ScheduleBufferReportRetry(_localBufferReportBlockedUntilMs - now + 25);
                return;
            }

            // do not trigger a room-wide pause if 5 s ahead (or EOF) is already cached locally
            if (_session.Media.HasBufferedAhead(track.FileId, TimeSpan.FromSeconds(Player.Position),
                    track.Duration, requiredSeconds: 5.0))
            {
                _bufferReportRetryTimer.Stop();
                return;
            }

            if (!fromRetry && _reportedBufferingTrackId == track.Id && _bufferReportRetryTimer.IsEnabled)
            {
                return;
            }

            _reportedBufferingTrackId = track.Id;
            _session.Request(new(RoomAction.SetBuffering, track.Id, Flag: true));
            // if the host dropped this during its own cooldown, retry at low frequency while the stall lasts
            ScheduleBufferReportRetry(BufferReportRetryIntervalMs);
        }
        else
        {
            _bufferReportRetryTimer.Stop();
            if (_reportedBufferingTrackId == track.Id && !_isWaitingForBuffer)
            {
                _reportedBufferingTrackId = Guid.Empty;
                _session.Request(new(RoomAction.SetBuffering, track.Id, Flag: false));
            }
        }
    }

    private void ScheduleBufferReportRetry(long delayMs)
    {
        _bufferReportRetryTimer.Stop();
        _bufferReportRetryTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(50, delayMs));
        _bufferReportRetryTimer.Start();
    }

    private void CheckLocalBufferRecovery()
    {
        if (_session is null || !_isWaitingForBuffer || !_waitingBufferMemberIds.Contains(_session.Welcome.MemberId))
        {
            _bufferRecoveryTimer.Stop();
            return;
        }

        if (Player.CurrentTrack is not { } track)
        {
            _bufferRecoveryTimer.Stop();
            return;
        }

        // recover strictly from data cached ahead of the paused playhead (capped inside read-ahead, or EOF)
        if (_session.Media.HasBufferedAhead(track.FileId, TimeSpan.FromSeconds(Player.Position),
                track.Duration, requiredSeconds: 5.0))
        {
            _bufferRecoveryTimer.Stop();
            _reportedBufferingTrackId = Guid.Empty;
            _session.Request(new(RoomAction.SetBuffering, track.Id, Flag: false));
        }
    }

    private void NotifyRoomBufferingProperties()
    {
        Player.RoomWaitingText = WaitingForBufferText;
        OnPropertyChanged(nameof(PauseOnBuffer));
        OnPropertyChanged(nameof(IsWaitingForBuffer));
        OnPropertyChanged(nameof(WaitingForBufferText));
        OnPropertyChanged(nameof(ShowVideoBufferingOverlay));
        OnPropertyChanged(nameof(VideoBufferingOverlayText));
        OnPropertyChanged(nameof(ShowVideoPausedText));
    }

    private void ResetRoomBufferingState()
    {
        _bufferRecoveryTimer.Stop();
        _bufferReportRetryTimer.Stop();
        _pauseOnBuffer = false;
        _isWaitingForBuffer = false;
        _waitingBufferMemberIds = [];
        _reportedBufferingTrackId = Guid.Empty;
        _localBufferReportBlockedUntilMs = 0;
        NotifyRoomBufferingProperties();
    }

    private async void OnDisconnected(string reason, bool retry)
    {
        if (!retry || _session is not { } previous)
        {
            LeaveRoom();
            ShowStatusError(reason);
            return;
        }

        using var joining = new CancellationTokenSource();
        SetJoining(joining);
        Player.Stop();
        Queue.Clear();
        ApplyMembers([]);
        DetachSession();
        ClearStatusError();
        AddRoomChatMessage("Connection lost. Reconnecting…");
        RoomSession? next;
        try
        {
            next = await previous.ReconnectAsync(UserName, joining.Token, NameColor);
        }
        finally
        {
            if (_joining == joining)
            {
                SetJoining(null);
            }
        }

        if (joining.IsCancellationRequested)
        {
            next?.Dispose();
            return;
        }

        if (next is null)
        {
            LeaveRoom();
            ShowStatusError("Could not reconnect to the host. Join again to retry.");
            return;
        }

        EnterRoom(next, reconnected: true);
    }

    private void CloseConnection()
    {
        StopSignaling();
        _joining?.Cancel();
        DetachSession();
    }

    private void DetachSession()
    {
        CancelImport();
        ResetRoomBufferingState();
        ClearPlaybackActivity();
        _members.Clear();
        Player.Session = null;
        SyncDetails.StopHistory();
        if (_session is not null)
        {
            _session.Updated -= ApplyUpdate;
            _session.Disconnected -= OnDisconnected;
            _session.Media.Progress -= OnCacheProgress;
            _session.Media.ActiveCacheChanged -= OnActiveCacheChanged;
            _session.Media.Error -= ShowStatusError;
            _session.MemberBuffered -= OnMemberBuffered;
            _session.Dispose();
            _session = null;
        }
    }
}
