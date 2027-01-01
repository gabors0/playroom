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
    internal const long AutoPauseCooldownMs = 3000;
    internal const long ManualOverrideCooldownMs = 5000;

    private readonly Dictionary<Guid, RoomMember> _members = new();
    private readonly Dictionary<Guid, Guid> _tokens = new();
    private readonly Dictionary<Guid, (RoomRole Role, NameColor Color, long Expires)> _returning = new();
    private readonly List<RoomTrack> _queue = new();
    private readonly HashSet<Guid> _buffering = new();
    private readonly Func<long> _clock;
    private readonly string _password;
    private readonly string _name;
    private Playback _playback = Playback.Stopped;
    private bool _pauseOnBuffer;
    private bool _pausedForBuffer;
    private long _autoPauseBlockedUntilMs;

    // role for people who join from now on; anyone already here or reconnecting keeps theirs
    public RoomRole NewMemberRole { get; set; } = RoomRole.Guest;

    public Guid OwnerId { get; } = Guid.NewGuid();
    public string Code { get; }

    public HostedRoom(string ownerName, string roomName, string password, Func<long>? clock = null,
        NameColor ownerColor = NameColor.Auto)
    {
        if (!ValidName(ownerName) || roomName.Length > 80 || password.Length > 128)
        {
            throw new InvalidDataException("Use a display name up to 48 characters, room name up to 80 and password up to 128.");
        }

        _clock = clock ?? (() => Environment.TickCount64);
        _name = string.IsNullOrWhiteSpace(roomName) ? $"{ownerName}'s room" : roomName.Trim();
        _password = password;
        Code = RandomNumberGenerator.GetString(Alphabet, 7).Insert(4, "-");
        _members.Add(OwnerId, new RoomMember(OwnerId, ownerName.Trim(), RoomRole.Owner,
            NameColors.Resolve(ownerColor, [])));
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
        [.. _members.Values], [.. _queue], _playback, Buffering: CurrentBuffering());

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

        var role = NewMemberRole.CanBeAssigned() ? NewMemberRole : RoomRole.Guest;
        var color = request.Color;
        if (request.ReconnectToken is { } ticket)
        {
            if (!_returning.Remove(ticket, out var previous) || previous.Expires <= _clock())
            {
                return new(Error: "The previous connection cannot be resumed.");
            }

            role = previous.Role;
            if (color == NameColor.Auto) color = previous.Color;
        }
        else if (request.Password != _password)
        {
            return new(Error: "Incorrect room password.");
        }

        var name = request.Name.Trim();
        _members.Add(id, new RoomMember(id, name, role,
            NameColors.Resolve(color, _members.Values.Select(m => m.Color))));
        _tokens.Add(id, Guid.NewGuid());
        return MembershipChanged(request.ReconnectToken is null ? $"{name} joined the room." : $"{name} reconnected.");
    }

    public RoomUpdate Leave(Guid id, Func<Guid, bool> cached, bool interrupted = false, bool kicked = false)
    {
        var member = _members[id];
        _members.Remove(id);
        if (_tokens.Remove(id, out var token) && interrupted && !kicked)
        {
            var now = _clock();
            foreach (var expired in _returning.Where(pair => pair.Value.Expires <= now).Select(p => p.Key).ToArray())
            {
                _returning.Remove(expired);
            }

            if (_returning.Count >= 64)
            {
                _returning.Remove(_returning.MinBy(pair => pair.Value.Expires).Key);
            }

            _returning[token] = (member.Role, member.Color, now + 30_000);
        }

        var update = MembershipChanged(kicked ? $"{member.Name} was removed by the owner." :
            $"{member.Name} left the room.");
        var removed = _queue.RemoveAll(t => t.UploaderId == id && !cached(t.File.FileId));
        if (removed > 0 && _queue.All(t => t.Id != _playback.TrackId))
        {
            var cleared = ClearBufferingState();
            _autoPauseBlockedUntilMs = 0;
            _playback = Playback.Stopped;
            return update with
            {
                Queue = [.. _queue],
                Playback = _playback,
                Buffering = cleared ? CurrentBuffering() : null,
            };
        }

        if (removed > 0)
        {
            update = update with { Queue = [.. _queue] };
        }

        if (_buffering.Remove(id))
        {
            if (_pausedForBuffer && _buffering.Count == 0)
            {
                _pausedForBuffer = false;
                var now = _clock();
                _autoPauseBlockedUntilMs = now + AutoPauseCooldownMs;
                var currentIndex = _queue.FindIndex(t => t.Id == _playback.TrackId);
                if (currentIndex >= 0)
                {
                    var resumed = Select(currentIndex, true, _playback.PositionAt(now));
                    return update with { Playback = resumed.Playback, Buffering = CurrentBuffering() };
                }
            }

            return update with { Buffering = CurrentBuffering() };
        }

        return update;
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

                return new(Message: new(member.Name, command.Text.Trim(), DateTimeOffset.UtcNow, Color: member.Color));

            case RoomAction.Rename:
                if (command.Text is null || !ValidName(command.Text))
                {
                    return new(Error: "Use a display name between 1 and 48 characters.");
                }

                _members[sender] = member with { Name = command.Text.Trim() };
                return MembershipChanged($"{member.Name} is now {_members[sender].Name}.");

            case RoomAction.SetColor:
                _members[sender] = member with
                {
                    Color = NameColors.Resolve(command.Color ?? NameColor.Auto,
                        _members.Values.Where(m => m.Id != sender).Select(m => m.Color))
                };
                return new(Members: [.. _members.Values]);

            case RoomAction.SetRole when role.CanManageMembers():
                if (!_members.TryGetValue(command.Target, out var target) || target.Role.CanManageMembers() ||
                    command.Role?.CanBeAssigned() != true)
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

            case RoomAction.SetBuffering:
                return HandleBuffering(sender, command.Target, command.Flag == true);

            case RoomAction.ReplaceVideo when role.CanEditQueue():
                var active = _queue.FindIndex(t => t.Id == command.Target && t.UploaderId == sender);
                if (active < 0 || _playback.TrackId != command.Target ||
                    !MediaSource.VideoExtension(_queue[active].File.Extension) ||
                    command.Tracks is not [var replacement] || !AudioMetadataReader.IsValidOffer(replacement) ||
                    !MediaSource.VideoExtension(replacement.Extension) ||
                    _queue.Any(t => t.File.FileId == replacement.FileId))
                    return new(Error: "The video changed before the new quality was ready.");
                _queue[active] = new RoomTrack(Guid.NewGuid(), replacement, sender, member.Name);
                var shouldPlayOnReplace = _playback.Playing || _pausedForBuffer;
                var clearedOnReplace = ClearBufferingState();
                _autoPauseBlockedUntilMs = 0;
                return Select(active, shouldPlayOnReplace, _playback.PositionAt(_clock()))
                    with { Queue = [.. _queue], Buffering = clearedOnReplace ? CurrentBuffering() : null };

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
                    var clearedOnRemove = ClearBufferingState();
                    _autoPauseBlockedUntilMs = 0;
                    _playback = Playback.Stopped;
                    return new(Queue: [.. _queue], Playback: _playback,
                        Buffering: clearedOnRemove ? CurrentBuffering() : null);
                }

                return new(Queue: [.. _queue]);

            case RoomAction.Clear when role.CanEditQueue():
                _queue.Clear();
                var clearedOnClear = ClearBufferingState();
                _autoPauseBlockedUntilMs = 0;
                return new(Queue: [], Playback: _playback = Playback.Stopped,
                    Buffering: clearedOnClear ? CurrentBuffering() : null);
        }

        if (!role.CanControlPlayback())
        {
            return Denied(command.Action);
        }

        var index = _queue.FindIndex(track => track.Id == _playback.TrackId);
        switch (command.Action)
        {
            case RoomAction.SetPauseOnBuffer:
                var enabled = command.Flag == true;
                if (_pauseOnBuffer == enabled)
                {
                    return new(Buffering: CurrentBuffering());
                }

                _pauseOnBuffer = enabled;
                if (!enabled && HasActiveBufferingState())
                {
                    var wasAutoPaused = _pausedForBuffer;
                    ClearBufferingState();
                    _autoPauseBlockedUntilMs = 0;
                    if (wasAutoPaused && index >= 0)
                    {
                        return Select(index, true, _playback.PositionAt(_clock())) with
                        {
                            Buffering = CurrentBuffering()
                        };
                    }
                }

                return new(Buffering: CurrentBuffering());
            case RoomAction.Play:
                var requested = _queue.FindIndex(track => track.Id == command.Target);
                if (requested == -1)
                {
                    return new(Error: "That track is no longer queued.");
                }

                var sameTrack = _queue[requested].Id == _playback.TrackId;
                var clearedOnPlay = ClearBufferingState();
                _autoPauseBlockedUntilMs = sameTrack && clearedOnPlay ? _clock() + ManualOverrideCooldownMs : 0;
                var started = Select(requested, true) with { Buffering = clearedOnPlay ? CurrentBuffering() : null };
                return WithActivity(started, member, PlaybackActivityKind.Play);
            case RoomAction.Resume:
                var wasPlaying = _playback.Playing;
                var clearedOnResume = ClearBufferingState();
                if (clearedOnResume)
                {
                    _autoPauseBlockedUntilMs = _clock() + ManualOverrideCooldownMs;
                }

                var resumed = index == -1 ? Select(0, true) : Select(index, true, _playback.PositionAt(_clock()));
                if (clearedOnResume) resumed = resumed with { Buffering = CurrentBuffering() };
                // an empty queue stays stopped, so nothing was started
                return wasPlaying || !resumed.Playback!.Playing ? resumed :
                    WithActivity(resumed, member, index == -1 ? PlaybackActivityKind.Play : PlaybackActivityKind.Resume);
            case RoomAction.Pause when index >= 0:
                var shouldAnnouncePause = _playback.Playing || _pausedForBuffer;
                var clearedOnPause = ClearBufferingState();
                _autoPauseBlockedUntilMs = 0;
                var paused = Select(index, false, _playback.PositionAt(_clock()));
                if (clearedOnPause) paused = paused with { Buffering = CurrentBuffering() };
                return shouldAnnouncePause ? WithActivity(paused, member, PlaybackActivityKind.Pause) : paused;
            case RoomAction.Seek when index >= 0 && command.Target == _playback.TrackId:
                var shouldPlayOnSeek = _playback.Playing || _pausedForBuffer;
                var direction = command.PositionMs >= _playback.PositionAt(_clock())
                    ? PlaybackActivityKind.SeekForward : PlaybackActivityKind.SeekBackward;
                var clearedOnSeek = ClearBufferingState();
                if (clearedOnSeek)
                {
                    _autoPauseBlockedUntilMs = 0;
                }

                var sought = Select(index, shouldPlayOnSeek, command.PositionMs);
                if (clearedOnSeek) sought = sought with { Buffering = CurrentBuffering() };
                return WithActivity(sought, member, direction);
            case RoomAction.Previous when index >= 0:
                var prevIndex = index == 0 || _playback.PositionAt(_clock()) > 3000 ? index : index - 1;
                var shouldPlayOnPrev = _playback.Playing || _pausedForBuffer;
                var beforePrev = _playback;
                var clearedOnPrev = ClearBufferingState();
                if (clearedOnPrev || prevIndex != index)
                {
                    _autoPauseBlockedUntilMs = 0;
                }

                var prev = Select(prevIndex, shouldPlayOnPrev);
                if (clearedOnPrev) prev = prev with { Buffering = CurrentBuffering() };
                return Unmoved(beforePrev, prev.Playback!) ? prev :
                    WithActivity(prev, member, PlaybackActivityKind.Previous);
            case RoomAction.Next:
                var shouldPlayOnNext = _playback.Playing || _pausedForBuffer;
                var beforeNext = _playback;
                var clearedOnNext = ClearBufferingState();
                _autoPauseBlockedUntilMs = 0;
                var next = Select(index + 1, shouldPlayOnNext);
                if (clearedOnNext) next = next with { Buffering = CurrentBuffering() };
                return Unmoved(beforeNext, next.Playback!) ? next :
                    WithActivity(next, member, PlaybackActivityKind.Next);
            case RoomAction.Ended when sender == OwnerId && command.Target == _playback.TrackId &&
                                       _playback.Playing:
                var clearedOnEnd = ClearBufferingState();
                _autoPauseBlockedUntilMs = 0;
                var ended = Select(index + 1, true);
                return clearedOnEnd ? ended with { Buffering = CurrentBuffering() } : ended;
            case RoomAction.Failed when sender == OwnerId && command.Target == _playback.TrackId:
                var clearedOnFail = ClearBufferingState();
                _autoPauseBlockedUntilMs = 0;
                return new(Playback: _playback = Playback.Stopped,
                    Buffering: clearedOnFail ? CurrentBuffering() : null);
            case RoomAction.Previous or RoomAction.Pause or RoomAction.Seek:
                return new(Playback: _playback);
            default:
                return Denied(command.Action);
        }
    }

    // tells the others who changed playback; the position is the one the host settled on
    private static RoomUpdate WithActivity(RoomUpdate update, RoomMember member, PlaybackActivityKind kind) =>
        update with { Activity = new(member.Id, member.Name, kind, update.Playback!.PositionMs) };

    // paused on the same spot before and after, so there is nothing to announce
    private static bool Unmoved(Playback before, Playback after) =>
        !before.Playing && !after.Playing && before.TrackId == after.TrackId && before.PositionMs == after.PositionMs;

    private RoomUpdate HandleBuffering(Guid sender, Guid targetTrackId, bool isBuffering)
    {
        if (!_pauseOnBuffer || targetTrackId == Guid.Empty || targetTrackId != _playback.TrackId ||
            !CurrentTrackIsVideo())
        {
            return new();
        }

        var index = _queue.FindIndex(t => t.Id == _playback.TrackId);
        if (index < 0)
        {
            return new();
        }

        var now = _clock();
        if (isBuffering)
        {
            if (_pausedForBuffer)
            {
                return _buffering.Add(sender) ? new(Buffering: CurrentBuffering()) : new();
            }

            if (!_playback.Playing || now < _autoPauseBlockedUntilMs)
            {
                return new();
            }

            _buffering.Add(sender);
            _pausedForBuffer = true;
            return Select(index, false, _playback.PositionAt(now)) with { Buffering = CurrentBuffering() };
        }

        if (!_buffering.Remove(sender))
        {
            return new();
        }

        if (_pausedForBuffer && _buffering.Count == 0)
        {
            _pausedForBuffer = false;
            _autoPauseBlockedUntilMs = now + AutoPauseCooldownMs;
            return Select(index, true, _playback.PositionAt(now)) with { Buffering = CurrentBuffering() };
        }

        return new(Buffering: CurrentBuffering());
    }

    private RoomBuffering CurrentBuffering() => new(_pauseOnBuffer, _pausedForBuffer, [.. _buffering]);

    private bool HasActiveBufferingState() => _pausedForBuffer || _buffering.Count > 0;

    private bool ClearBufferingState()
    {
        var changed = _pausedForBuffer || _buffering.Count > 0;
        _pausedForBuffer = false;
        _buffering.Clear();
        return changed;
    }

    private bool CurrentTrackIsVideo()
    {
        var current = _queue.Find(t => t.Id == _playback.TrackId);
        return current is not null && MediaSource.VideoExtension(current.File.Extension);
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
            RoomAction.Play or RoomAction.Resume or RoomAction.Pause or RoomAction.Seek or RoomAction.Previous or RoomAction.Next or RoomAction.SetPauseOnBuffer =>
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
        var maxMs = (long)AudioMetadataReader.MaxTrackDuration.TotalMilliseconds;
        var duration = (long)track.File.Metadata.Duration.TotalMilliseconds;
        var limit = duration > 0 ? Math.Min(duration, maxMs) : maxMs;
        position = Math.Clamp(position, 0, limit);
        var start = _clock() + (playing ? PlaybackSync.StartLeadMs : 0);
        _playback = new Playback(track.Id, playing, position, start);
        return new(Playback: _playback);
    }
}
