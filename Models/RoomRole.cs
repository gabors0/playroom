namespace playroom.Models;

/// <summary>
/// What a member is allowed to do in a room. Order goes from most to least trusted.
/// </summary>
public enum RoomRole
{
    Owner,
    DJ,
    Uploader,
    Listener,
}

/// <summary>
/// How this app instance is attached to its current room.
/// </summary>
public enum RoomConnectionKind
{
    Hosting,
    JoinedWithCode,
    JoinedOnLocalNetwork,
    Local,
}

public static class RoomRoleExtensions
{
    // owner and dj can play, pause, seek and skip
    public static bool CanControlPlayback(this RoomRole role) =>
        role is RoomRole.Owner or RoomRole.DJ;

    // owner, dj and uploader can add tracks to the queue
    public static bool CanAddMedia(this RoomRole role) =>
        role is RoomRole.Owner or RoomRole.DJ or RoomRole.Uploader;

    // owner and dj can remove or clear queued tracks
    public static bool CanEditQueue(this RoomRole role) =>
        role is RoomRole.Owner or RoomRole.DJ;
}
