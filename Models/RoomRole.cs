using System;
using System.Collections.Generic;
using System.Linq;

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
    private static readonly RoomRole[] AllRoles = Enum.GetValues<RoomRole>();

    // roles the owner can hand out, from least to most trusted
    public static readonly RoomRole[] Assignable = [RoomRole.Guest, RoomRole.Member, RoomRole.Admin];

    public static bool CanBeAssigned(this RoomRole role) => Array.IndexOf(Assignable, role) >= 0;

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

    // concise summary derived from the permission checks so UI text cannot drift
    public static string PermissionsSummary(this RoomRole role)
    {
        var capabilities = new List<string>(4);
        if (role.CanControlPlayback()) capabilities.Add("control playback");
        if (role.CanEditQueue()) capabilities.Add("edit queue");
        if (role.CanAddMedia()) capabilities.Add("add tracks");
        if (role.CanManageMembers()) capabilities.Add("manage members");
        if (capabilities.Count == 0)
        {
            return "Listen and chat only";
        }

        var joined = capabilities.Count switch
        {
            1 => capabilities[0],
            2 => $"{capabilities[0]} and {capabilities[1]}",
            _ => $"{string.Join(", ", capabilities[..^1])} and {capabilities[^1]}",
        };
        return char.ToUpperInvariant(joined[0]) + joined[1..];
    }

    // names the roles that pass a permission check, e.g. "Owner or Admin"
    public static string AllowedRolesText(Func<RoomRole, bool> check)
    {
        var allowed = AllRoles.Where(check).Select(role => role.ToString()).ToArray();
        return allowed.Length switch
        {
            0 => "no role",
            1 => allowed[0],
            2 => $"{allowed[0]} or {allowed[1]}",
            _ => $"{string.Join(", ", allowed[..^1])} or {allowed[^1]}",
        };
    }
}
