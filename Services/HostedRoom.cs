using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using playroom.Models;

namespace playroom.Services;

/// <summary>Single source of truth for membership, queue order and playback decisions.</summary>
internal sealed class HostedRoom
{
    internal const string CodeMismatchError = "That room code does not match the host.";
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    internal const int MaxTracks = 250;
    private readonly Dictionary<Guid, RoomMember> _members = new();
    private readonly Dictionary<Guid, Guid> _tokens = new();
    private readonly Dictionary<Guid, (RoomRole Role, long Expires)> _returning = new();
    private readonly List<RoomTrack> _queue = new();
    private readonly string _password;
    private readonly string _name;
    private Playback _playback = Playback.Stopped;

    public Guid OwnerId { get; } = Guid.NewGuid();
    public string Code { get; }

    public HostedRoom(string ownerName, string roomName, string password)
    {
        if (!ValidName(ownerName) || roomName.Length > 80 || password.Length > 128)
        {
            throw new InvalidDataException("Use a display name up to 48 characters, room name up to 80 and password up to 128.");
        }

        _name = string.IsNullOrWhiteSpace(roomName) ? $"{ownerName}'s room" : roomName.Trim();
        _password = password;
        Code = RandomNumberGenerator.GetString(Alphabet, 7).Insert(4, "-");
        _members.Add(OwnerId, new RoomMember(OwnerId, ownerName.Trim(), RoomRole.Owner));
    }

    private static bool ValidName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 48 && !name.Any(char.IsControl);

    public static string NormalizeCode(string input)
    {
        var raw = string.Concat(input.Where(c => c != '-' && !char.IsWhiteSpace(c))).ToUpperInvariant();
        if (raw.Length != 7 || raw.Any(c => !Alphabet.Contains(c)))
        {
            throw new InvalidDataException("Room codes look like J7K2-MP9.");
        }

        return raw.Insert(4, "-");
    }

    public RoomUpdate Snapshot(Guid id) => new(
        new Welcome(id, _name, Code, _password.Length != 0, RoomSession.Protocol,
            _tokens.TryGetValue(id, out var token) ? token : null),
        [.. _members.Values], [.. _queue], _playback);

    public RoomUpdate Join(Guid id, JoinRequest request)
    {
        if (request.Protocol != RoomSession.Protocol)
        {
            return new(Error: "Use the same playroom version as the host.");
        }

        if (request.Code is not null && request.Code != Code)
        {
            return new(Error: CodeMismatchError);
        }

        if (!ValidName(request.Name))
        {
            return new(Error: "Use a display name between 1 and 48 characters.");
        }

        var role = RoomRole.Guest;
        if (request.ReconnectToken is { } ticket)
        {
            if (!_returning.Remove(ticket, out var previous) || previous.Expires <= Environment.TickCount64)
            {
                return new(Error: "The previous connection cannot be resumed.");
            }

            role = previous.Role;
        }
        else if (request.Password != _password)
        {
            return new(Error: "Incorrect room password.");
        }

        var name = request.Name.Trim();
        _members.Add(id, new RoomMember(id, name, role));
        _tokens.Add(id, Guid.NewGuid());
        return MembershipChanged(request.ReconnectToken is null ? $"{name} joined the room." : $"{name} reconnected.");
    }

    public RoomUpdate Leave(Guid id, Func<Guid, bool> cached, bool interrupted = false, bool kicked = false)
    {
        var member = _members[id];
        _members.Remove(id);
        if (_tokens.Remove(id, out var token) && interrupted && !kicked)
        {
            var now = Environment.TickCount64;
            foreach (var expired in _returning.Where(pair => pair.Value.Expires <= now).Select(p => p.Key).ToArray())
            {
                _returning.Remove(expired);
            }

            if (_returning.Count >= 64)
            {
                _returning.Remove(_returning.MinBy(pair => pair.Value.Expires).Key);
            }

            _returning[token] = (member.Role, now + 30_000);
        }

        var update = MembershipChanged(kicked ? $"{member.Name} was removed by the owner." :
            $"{member.Name} left the room.");
        var removed = _queue.RemoveAll(t => t.UploaderId == id && !cached(t.File.FileId));
        if (removed == 0)
        {
            return update;
        }

        if (_queue.All(t => t.Id != _playback.TrackId))
        {
            _playback = Playback.Stopped;
            return update with { Queue = [.. _queue], Playback = _playback };
        }

        return update with { Queue = [.. _queue] };
    }

    private RoomUpdate MembershipChanged(string message) =>
        new(Members: [.. _members.Values], Message: new("room", message, DateTimeOffset.UtcNow, true));

    public RoomUpdate Apply(Guid sender, RoomCommand command, Func<Guid, bool> cached)
    {
        var member = _members[sender];
        var role = member.Role;
        switch (command.Action)
        {
            case RoomAction.Chat:
                if (string.IsNullOrWhiteSpace(command.Text) || command.Text.Length > 2000)
                {
                    return new(Error: "Messages must contain between 1 and 2000 characters.");
                }

                return new(Message: new(member.Name, command.Text.Trim(), DateTimeOffset.UtcNow));

            case RoomAction.Rename:
                if (command.Text is null || !ValidName(command.Text))
                {
                    return new(Error: "Use a display name between 1 and 48 characters.");
                }

                _members[sender] = member with { Name = command.Text.Trim() };
                return MembershipChanged($"{member.Name} is now {_members[sender].Name}.");

            case RoomAction.SetRole when role.CanManageMembers():
                if (!_members.TryGetValue(command.Target, out var target) || target.Role.CanManageMembers() ||
                    command.Role is not (RoomRole.Guest or RoomRole.Member or RoomRole.Admin))
                {
                    return new(Error: "That role cannot be assigned.");
                }

                _members[target.Id] = target with { Role = command.Role.Value };
                return MembershipChanged($"{target.Name} is now {command.Role}.");

            case RoomAction.Kick when role.CanManageMembers():
                if (!_members.TryGetValue(command.Target, out var removed) || removed.Role.CanManageMembers())
                {
                    return new(Error: "That member cannot be removed.");
                }

                return Leave(command.Target, cached, kicked: true);

            case RoomAction.ReplaceVideo when role.CanEditQueue():
                var active = _queue.FindIndex(t => t.Id == command.Target && t.UploaderId == sender);
                if (active < 0 || _playback.TrackId != command.Target ||
                    !MediaSource.VideoExtension(_queue[active].File.Extension) ||
                    command.Tracks is not [var replacement] || !AudioMetadataReader.IsValidOffer(replacement) ||
                    !MediaSource.VideoExtension(replacement.Extension) ||
                    _queue.Any(t => t.File.FileId == replacement.FileId))
                    return new(Error: "The video changed before the new quality was ready.");
                _queue[active] = new RoomTrack(Guid.NewGuid(), replacement, sender, member.Name);
                return Select(active, _playback.Playing, _playback.PositionAt(Environment.TickCount64))
                    with { Queue = [.. _queue] };

            case RoomAction.Add when role.CanAddMedia():
                if (command.Tracks is not { Length: > 0 } tracks || tracks.Length > MaxTracks - _queue.Count)
                {
                    return new(Error: $"Room queues can hold up to {MaxTracks} tracks.");
                }

                var ids = _queue.Select(t => t.File.FileId).ToHashSet();
                if (tracks.Any(t => !AudioMetadataReader.IsValidOffer(t) || !ids.Add(t.FileId)))
                {
                    return new(Error: "Select readable audio or video files on this computer.");
                }

                foreach (var file in tracks)
                {
                    _queue.Add(new RoomTrack(Guid.NewGuid(), file, sender, member.Name));
                }

                return new(Queue: [.. _queue]);

            case RoomAction.MoveUp or RoomAction.MoveDown when role.CanEditQueue():
                var from = _queue.FindIndex(track => track.Id == command.Target);
                var to = from + (command.Action == RoomAction.MoveUp ? -1 : 1);
                if (from < 0 || to < 0 || to >= _queue.Count)
                {
                    return new(Error: "That track cannot move any further.");
                }

                (_queue[from], _queue[to]) = (_queue[to], _queue[from]);
                return new(Queue: [.. _queue]);

            case RoomAction.Remove when role.CanEditQueue():
                if (_queue.RemoveAll(track => track.Id == command.Target) == 0)
                {
                    return new(Error: "That track has already been removed.");
                }

                if (command.Target == _playback.TrackId)
                {
                    _playback = Playback.Stopped;
                    return new(Queue: [.. _queue], Playback: _playback);
                }

                return new(Queue: [.. _queue]);

            case RoomAction.Clear when role.CanEditQueue():
                _queue.Clear();
                return new(Queue: [], Playback: _playback = Playback.Stopped);
        }

        if (!role.CanControlPlayback())
        {
            return Denied(command.Action);
        }

        var index = _queue.FindIndex(track => track.Id == _playback.TrackId);
        switch (command.Action)
        {
            case RoomAction.Play:
                var requested = _queue.FindIndex(track => track.Id == command.Target);
                return requested == -1 ? new(Error: "That track is no longer queued.") : Select(requested, true);
            case RoomAction.Resume:
                return index == -1 ? Select(0, true) : Select(index, true, _playback.PositionAt(Environment.TickCount64));
            case RoomAction.Pause when index >= 0:
                return Select(index, false, _playback.PositionAt(Environment.TickCount64));
            case RoomAction.Seek when index >= 0 && command.Target == _playback.TrackId:
                return Select(index, _playback.Playing, command.PositionMs);
            case RoomAction.Previous when index >= 0:
                return Select(index == 0 || _playback.PositionAt(Environment.TickCount64) > 3000 ? index : index - 1,
                    _playback.Playing);
            case RoomAction.Next:
                return Select(index + 1, _playback.Playing);
            case RoomAction.Ended when sender == OwnerId && command.Target == _playback.TrackId &&
                                       _playback.Playing:
                return Select(index + 1, true);
            case RoomAction.Failed when sender == OwnerId && command.Target == _playback.TrackId:
                return new(Playback: _playback = Playback.Stopped);
            case RoomAction.Previous or RoomAction.Pause or RoomAction.Seek:
                return new(Playback: _playback);
            default:
                return Denied(command.Action);
        }
    }

    // names the roles and permission needed, derived directly from RoomRoleExtensions
    private static RoomUpdate Denied(RoomAction action)
    {
        var message = action switch
        {
            RoomAction.SetRole or RoomAction.Kick =>
                $"Only the {RoomRoleExtensions.AllowedRolesText(r => r.CanManageMembers())} role can manage members.",
            RoomAction.Add =>
                $"Requires the {RoomRoleExtensions.AllowedRolesText(r => r.CanAddMedia())} role to add tracks.",
            RoomAction.MoveUp or RoomAction.MoveDown or RoomAction.Remove or RoomAction.Clear or RoomAction.ReplaceVideo =>
                $"Requires the {RoomRoleExtensions.AllowedRolesText(r => r.CanEditQueue())} role to edit the queue.",
            RoomAction.Play or RoomAction.Resume or RoomAction.Pause or RoomAction.Seek or RoomAction.Previous or RoomAction.Next =>
                $"Requires the {RoomRoleExtensions.AllowedRolesText(r => r.CanControlPlayback())} role to control playback.",
            _ => "Your role cannot perform this action.",
        };
        return new(Error: message);
    }

    private RoomUpdate Select(int index, bool playing, long position = 0)
    {
        if (index >= _queue.Count)
        {
            return new(Playback: _playback = Playback.Stopped);
        }

        var track = _queue[index];
        var duration = (long)track.File.Metadata.Duration.TotalMilliseconds;
        position = Math.Clamp(position, 0, duration > 0 ? duration : (long)TimeSpan.FromDays(7).TotalMilliseconds);
        var start = Environment.TickCount64 + (playing ? PlaybackSync.StartLeadMs : 0);
        _playback = new Playback(track.Id, playing, position, start);
        return new(Playback: _playback);
    }
}
