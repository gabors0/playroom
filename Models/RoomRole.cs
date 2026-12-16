namespace playroom.Models;

/// <summary>
/// What a member is allowed to do in a room. Order goes from most to least trusted.
/// </summary>
public enum RoomRole
{
    Owner,
    Admin,
    Member,
    Guest,
}

/// <summary>
/// How this app instance is attached to its current room.
/// </summary>
public enum RoomConnectionKind
{
    Hosting,
    JoinedWithCode,
    JoinedOnLocalhost,
    HostingOnLan,
    JoinedOnLan,
    JoinedOverWebRtc,
    Local,
}

public static class RoomRoleExtensions
{
    // only the owner can assign member roles
    public static bool CanManageMembers(this RoomRole role) => role is RoomRole.Owner;

    // owner and admin can play, pause, seek and skip
    public static bool CanControlPlayback(this RoomRole role) =>
        role is RoomRole.Owner or RoomRole.Admin;

    // owner, admin and member can add tracks to the queue
    public static bool CanAddMedia(this RoomRole role) =>
        role is RoomRole.Owner or RoomRole.Admin or RoomRole.Member;

    // owner and admin can move, remove or clear queued tracks
    public static bool CanEditQueue(this RoomRole role) =>
        role is RoomRole.Owner or RoomRole.Admin;
}
