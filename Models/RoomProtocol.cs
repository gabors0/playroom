using System;

namespace playroom.Models;

/// <summary>First message on a new connection. Passwords never appear in room state.</summary>
internal sealed record JoinRequest(string Name, string Password, string? Code, int Protocol = 0,
    Guid? ReconnectToken = null, NameColor Color = NameColor.Auto);

/// <summary>Actions a member can request. The connection determines the sender.</summary>
internal enum RoomAction
{
    Chat, Rename, SetRole, Add, Remove, Clear, Play, Pause, Resume, Previous, Next, Seek, Ended, Failed,
    MoveUp, MoveDown, Kick, ReplaceVideo, SetPauseOnBuffer, SetBuffering, SetColor
}

/// <summary>One request to the host. Target identifies a member or queue entry.</summary>
internal sealed record RoomCommand(RoomAction Action, Guid Target = default, string? Text = null,
    long PositionMs = 0, RoomRole? Role = null, MediaOffer[]? Tracks = null, string? DisplayTitle = null,
    bool? Flag = null, NameColor? Color = null);

/// <summary>Non-secret Jellyfin identity shared in a room so matching clients can stream directly.</summary>
internal sealed record JellyfinRef(string ServerId, string ItemId, string? MediaSourceId = null,
    string? AudioTrackLabels = null, string? SubtitleTrackLabels = null);

/// <summary>A shared file descriptor. Only the uploader knows its filesystem path.</summary>
internal sealed record MediaOffer(Guid FileId, long Size, string Extension, TrackMetadata Metadata,
    int ChunkSize = MediaOffer.BlockSize, JellyfinRef? Jellyfin = null)
{
    public const int BlockSize = 128 * 1024;
    public int ChunkCount => (int)((Size - 1) / ChunkSize + 1);
    public int LengthOf(int index) => index >= 0 && index < ChunkCount
        ? (int)Math.Min(ChunkSize, Size - (long)index * ChunkSize) : 0;
}

/// <summary>Requests one aligned chunk, including a possibly shorter last chunk.</summary>
internal sealed record ChunkRequest(Guid RequestId, Guid FileId, int Index);

/// <summary>Replies to exactly one request. A missing payload means the chunk is unavailable.</summary>
internal sealed record ChunkData(Guid RequestId, byte[]? Bytes);

/// <summary>Reports a playable prefix or a complete cached file to the host.</summary>
internal sealed record BufferState(Guid FileId, bool Complete);

/// <summary>Host monotonic timestamps bracketing the handling of a join or clock probe.</summary>
internal sealed record ClockStamp(long ReceivedMs, long SentMs);

/// <summary>Room traffic shared by all transports. Chunk replies are matched by request ID.</summary>
internal sealed record RoomPacket(RoomCommand? Command = null, RoomUpdate? Update = null,
    ChunkRequest? Request = null, ChunkData? Data = null, BufferState? Buffer = null, string? Closed = null,
    long? ProbeMs = null, ClockStamp? Stamp = null);

/// <summary>Each addition has its own identity, even when a file is repeated.</summary>
internal sealed record RoomTrack(Guid Id, MediaOffer File, Guid UploaderId, string AddedBy);

/// <summary>Identity and permissions assigned by the host.</summary>
internal sealed record RoomMember(Guid Id, string Name, RoomRole Role, NameColor Color = NameColor.Auto);

/// <summary>Queue item and position to play at a specific time on the host's monotonic clock.</summary>
internal sealed record Playback(Guid TrackId, bool Playing, long PositionMs, long AtMs)
{
    public static Playback Stopped { get; } = new(Guid.Empty, false, 0, 0);

    public long PositionAt(long hostMs) => PositionMs + (Playing ? Math.Max(0, hostMs - AtMs) : 0);
}

/// <summary>Host-stamped chat or membership event.</summary>
internal sealed record RoomMessage(string Sender, string Body, DateTimeOffset SentAt, bool System = false,
    NameColor Color = NameColor.Auto);

/// <summary>Connection details returned only on successful admission.</summary>
internal sealed record Welcome(Guid MemberId, string RoomName, string Code, bool HasPassword, int Protocol = 0,
    Guid? ReconnectToken = null, ClockStamp? Stamp = null);

/// <summary>Room-wide auto-pause-on-buffer setting and members currently holding video playback.</summary>
internal sealed record RoomBuffering(bool PauseOnBuffer, bool Waiting, Guid[] WaitingMembers);

/// <summary>Kinds of playback change a member can make that others see as a short on-screen label.</summary>
internal enum PlaybackActivityKind
{
    Play, Pause, Resume, SeekForward, SeekBackward, Previous, Next
}

/// <summary>Host-stamped record of who changed playback, sent alongside the resulting playback state.</summary>
internal sealed record PlaybackActivity(Guid MemberId, string Name, PlaybackActivityKind Kind, long PositionMs = 0);

/// <summary>The first update is complete. Subsequent updates contain only changed sections.</summary>
internal sealed record RoomUpdate(Welcome? Welcome = null, RoomMember[]? Members = null,
    RoomTrack[]? Queue = null, Playback? Playback = null, RoomMessage? Message = null, string? Error = null,
    Guid[]? RejectedFiles = null, RoomBuffering? Buffering = null, PlaybackActivity? Activity = null);
