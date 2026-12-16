using System;

namespace playroom.Models;

/// <summary>First message on a new connection. Passwords never appear in room state.</summary>
internal sealed record JoinRequest(string Name, string Password, string? Code);

/// <summary>Actions a member can request. The connection determines the sender.</summary>
internal enum RoomAction
{
    Chat, Rename, SetRole, Add, Remove, Clear, Play, Pause, Resume, Previous, Next, Seek, Ended, Failed
}

/// <summary>One request to the host. Target identifies a member or queue entry.</summary>
internal sealed record RoomCommand(RoomAction Action, Guid Target = default, string? Text = null,
    long PositionMs = 0, RoomRole? Role = null, TrackOffer[]? Tracks = null);

/// <summary>Phase 3 shares file paths between processes on the same machine only.</summary>
internal sealed record TrackOffer(string Path, TrackMetadata Metadata);

/// <summary>Each addition has its own identity, even when a file is repeated.</summary>
internal sealed record RoomTrack(Guid Id, TrackOffer File, string AddedBy);

/// <summary>Identity and permissions assigned by the host.</summary>
internal sealed record RoomMember(Guid Id, string Name, RoomRole Role);

/// <summary>Position anchored to the shared machine's monotonic clock.</summary>
internal sealed record Playback(Guid TrackId, bool Playing, long PositionMs, long AtMs)
{
    public static Playback Stopped { get; } = new(Guid.Empty, false, 0, 0);

    public long PositionNow() => PositionMs + (Playing ? Math.Max(0, Environment.TickCount64 - AtMs) : 0);
}

/// <summary>Host-stamped chat or membership event.</summary>
internal sealed record RoomMessage(string Sender, string Body, DateTimeOffset SentAt, bool System = false);

/// <summary>Connection details returned only on successful admission.</summary>
internal sealed record Welcome(Guid MemberId, string RoomName, string Code, bool HasPassword);

/// <summary>The first update is complete. Subsequent updates contain only changed sections.</summary>
internal sealed record RoomUpdate(Welcome? Welcome = null, RoomMember[]? Members = null,
    RoomTrack[]? Queue = null, Playback? Playback = null, RoomMessage? Message = null, string? Error = null);
