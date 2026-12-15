using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>Connects the room's authoritative updates to the existing player and window.</summary>
public partial class MainWindowViewModel
{
    private RoomSession? _session;
    private CancellationTokenSource? _joining;
    private string _joinPasswordDraft = string.Empty;
    private readonly Dictionary<Guid, RoomMemberViewModel> _members = new();

    public string JoinPasswordDraft
    {
        get => _joinPasswordDraft;
        set => SetProperty(ref _joinPasswordDraft, value);
    }

    public bool IsConnecting => _joining is not null;

    private void StartSoloPlayback()
    {
        var room = new RoomViewModel("Local session", RoomConnectionKind.Local, "", "", false);
        room.AddMember(new RoomMemberViewModel(UserName, RoomRole.Owner, isLocal: true));
        CurrentRoom = room;
        ClearRoomForms();
    }

    private void CreateRoom()
    {
        if (IsUserInRoom || IsConnecting)
        {
            return;
        }

        try
        {
            EnterRoom(RoomSession.Create(UserName, NewRoomNameDraft, NewRoomPasswordDraft));
        }
        catch (SocketException)
        {
            ShowStatusError($"Cannot host on port {LocalhostTransport.DefaultPort}. Is another room open?");
        }
        catch (InvalidDataException ex)
        {
            ShowStatusError(ex.Message);
        }
    }

    private async Task JoinAsync(bool withCode)
    {
        if (IsUserInRoom || IsConnecting)
        {
            return;
        }

        using var joining = new CancellationTokenSource();
        _joining = joining;
        OnPropertyChanged(nameof(IsConnecting));
        OnPropertyChanged(nameof(StatusText));
        ClearStatusError();
        try
        {
            var code = withCode ? HostedRoom.NormalizeCode(JoinCodeDraft) : null;
            var port = withCode ? LocalhostTransport.DefaultPort : LocalhostTransport.ParsePort(LanAddressDraft);
            var session = await RoomSession.JoinAsync(UserName, JoinPasswordDraft, code, port, joining.Token);
            if (joining.IsCancellationRequested)
            {
                session.Dispose();
                return;
            }

            EnterRoom(session);
        }
        catch (Exception ex) when (RoomSession.IsConnectionError(ex))
        {
            if (!joining.IsCancellationRequested)
            {
                ShowStatusError(ex is InvalidDataException ? ex.Message :
                    "Could not join. Check that the host is running on this computer.");
            }
        }
        finally
        {
            _joining = null;
            OnPropertyChanged(nameof(IsConnecting));
            OnPropertyChanged(nameof(StatusText));
        }
    }

    private void EnterRoom(RoomSession session)
    {
        _session = session;
        Player.Session = session;
        var welcome = session.Welcome;
        CurrentRoom = new RoomViewModel(welcome.RoomName, session.Kind, welcome.Code,
            $"127.0.0.1:{session.Port}", welcome.HasPassword);

        ClearRoomForms();
        AddRoomChatMessage(CurrentRoom.IsHost
            ? $"You created {CurrentRoom.Name}."
            : $"You joined {CurrentRoom.Name}.");
        session.Updated += ApplyUpdate;
        session.Disconnected += OnDisconnected;
        session.Media.Progress += OnCacheProgress;
        session.Media.Error += ShowStatusError;
        session.MemberBuffered += OnMemberBuffered;
        session.Start();
    }

    private void OnCacheProgress(Guid fileId, int percent, bool report)
    {
        var item = Queue.FirstOrDefault(t => t.FileId == fileId);
        if (item is not null)
        {
            item.CachedPercent = percent;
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

            foreach (var track in update.Queue.Skip(Queue.Count))
            {
                Queue.Add(new QueueTrackViewModel(_session!.Media.Source(track.File.FileId),
                    track.File.Metadata, track.AddedBy, id: track.Id, fileId: track.File.FileId));
            }
        }

        if (update.Playback is not null)
        {
            Player.ApplyPlayback(update.Playback);
        }

        if (update.Message is { } message)
        {
            ChatMessages.Add(new ChatMessageViewModel(message.Sender, message.Body,
                message.SentAt.LocalDateTime.ToShortTimeString(), message.System));
            if (ChatMessages.Count > 500)
            {
                ChatMessages.RemoveAt(0);
            }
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
                continue;
            }

            var local = member.Id == session.Welcome.MemberId;
            var view = new RoomMemberViewModel(member.Name, member.Role, local,
                room.IsHost && !local
                    ? role => session.Request(new(RoomAction.SetRole, member.Id, Role: role))
                    : null);
            _members.Add(member.Id, view);
            room.AddMember(view);
        }

        OnPropertyChanged(nameof(CanControlPlayback));
        OnPropertyChanged(nameof(CanAddMedia));
        OnPropertyChanged(nameof(CanEditQueue));
        OnPropertyChanged(nameof(CanSeek));
        _removeTrackCommand.NotifyCanExecuteChanged();
        _clearQueueCommand.NotifyCanExecuteChanged();
    }

    private void OnDisconnected(string reason)
    {
        LeaveRoom();
        ShowStatusError(reason);
    }

    private void CloseConnection()
    {
        _joining?.Cancel();
        _members.Clear();
        Player.Session = null;
        if (_session is not null)
        {
            _session.Updated -= ApplyUpdate;
            _session.Disconnected -= OnDisconnected;
            _session.Media.Progress -= OnCacheProgress;
            _session.Media.Error -= ShowStatusError;
            _session.MemberBuffered -= OnMemberBuffered;
            _session.Dispose();
            _session = null;
        }
    }
}
