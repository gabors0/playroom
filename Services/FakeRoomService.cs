using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using playroom.Models;
using playroom.ViewModels;

namespace playroom.Services;

/// <summary>
/// A room plus the queue the app should show after entering it.
/// </summary>
public sealed record RoomSession(RoomViewModel Room, IReadOnlyList<QueueTrackViewModel> Queue);

/// <summary>
/// Builds rooms locally so the UI can be used before real networking exists.
/// Every room it returns is fake: other members and queued tracks are made up.
/// </summary>
public sealed class FakeRoomService
{
    public const int DefaultPort = 48392;

    // no I, L, O, 0 or 1, so codes are easy to read out loud
    private const string CodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private const int CodeLength = 7;
    private const int CodeSplitAt = 4;

    public RoomSession CreateRoom(string userName, string roomName, string password)
    {
        var name = string.IsNullOrWhiteSpace(roomName) ? $"{userName}'s room" : roomName.Trim();
        var room = new RoomViewModel(
            name,
            RoomConnectionKind.Hosting,
            CreateCode(),
            $"{GetLanAddress()}:{DefaultPort}",
            hasPassword: password.Length > 0);

        room.AddMember(new RoomMemberViewModel(userName, RoomRole.Owner, isLocal: true));
        room.AddMember(new RoomMemberViewModel("mira", RoomRole.DJ, isLocal: false));
        room.AddMember(new RoomMemberViewModel("toby", RoomRole.Listener, isLocal: false));

        return new RoomSession(room, CreateDemoQueue(userName, "mira"));
    }

    public bool TryJoinWithCode(string userName, string input, out RoomSession? session, out string error)
    {
        session = null;

        if (!TryNormalizeCode(input, out var code))
        {
            error = "Room codes look like J7K2-MP9.";
            return false;
        }

        var room = new RoomViewModel(
            $"Room {code}",
            RoomConnectionKind.JoinedWithCode,
            code,
            lanAddress: string.Empty,
            hasPassword: false);

        AddJoinedMembers(room, userName);
        session = new RoomSession(room, CreateDemoQueue("sam", userName));
        error = string.Empty;
        return true;
    }

    public bool TryJoinLocal(string userName, string input, out RoomSession? session, out string error)
    {
        session = null;

        if (!TryNormalizeAddress(input, out var address))
        {
            error = "Enter an address like 192.168.1.24:48392.";
            return false;
        }

        var room = new RoomViewModel(
            $"Room at {address}",
            RoomConnectionKind.JoinedOnLocalNetwork,
            joinCode: string.Empty,
            address,
            hasPassword: false);

        AddJoinedMembers(room, userName);
        session = new RoomSession(room, CreateDemoQueue("sam", userName));
        error = string.Empty;
        return true;
    }

    // accepts any casing, spaces or dashes, and returns XXXX-XXX
    public static bool TryNormalizeCode(string input, out string code)
    {
        var characters = input
            .Where(character => !char.IsWhiteSpace(character) && character != '-')
            .Select(char.ToUpperInvariant)
            .ToArray();

        if (characters.Length != CodeLength || characters.Any(character => !CodeAlphabet.Contains(character)))
        {
            code = string.Empty;
            return false;
        }

        var raw = new string(characters);
        code = $"{raw[..CodeSplitAt]}-{raw[CodeSplitAt..]}";
        return true;
    }

    // accepts host or host:port; the default port is filled in when missing
    public static bool TryNormalizeAddress(string input, out string address)
    {
        address = string.Empty;
        var trimmed = input.Trim();

        if (trimmed.Length == 0 || trimmed.Any(char.IsWhiteSpace))
        {
            return false;
        }

        var colon = trimmed.LastIndexOf(':');

        if (colon < 0)
        {
            address = $"{trimmed}:{DefaultPort}";
            return true;
        }

        var host = trimmed[..colon];
        var portText = trimmed[(colon + 1)..];

        if (host.Length == 0 || !int.TryParse(portText, out var port) || port is < 1 or > 65535)
        {
            return false;
        }

        address = $"{host}:{port}";
        return true;
    }

    private static void AddJoinedMembers(RoomViewModel room, string userName)
    {
        room.AddMember(new RoomMemberViewModel("sam", RoomRole.Owner, isLocal: false));
        room.AddMember(new RoomMemberViewModel("mira", RoomRole.Listener, isLocal: false));
        room.AddMember(new RoomMemberViewModel(userName, RoomRole.DJ, isLocal: true));
    }

    private static List<QueueTrackViewModel> CreateDemoQueue(string firstUploader, string secondUploader) =>
    [
        new("song1.flac", firstUploader, TimeSpan.FromSeconds(157), isReady: true),
        new("late night drive.mp3", secondUploader, TimeSpan.FromSeconds(204), isReady: true),
        new("very_long_filename_until_metadata_is_implemented_and_this_should_scroll_or_trim.mp3",
            secondUploader, TimeSpan.FromSeconds(318), isReady: false),
        new("closing track.ogg", firstUploader, TimeSpan.FromSeconds(252), isReady: true),
    ];

    private static string CreateCode()
    {
        var characters = new char[CodeLength];

        for (var index = 0; index < CodeLength; index++)
        {
            characters[index] = CodeAlphabet[Random.Shared.Next(CodeAlphabet.Length)];
        }

        var raw = new string(characters);
        return $"{raw[..CodeSplitAt]}-{raw[CodeSplitAt..]}";
    }

    // first IPv4 address on an active, non-loopback network adapter
    private static string GetLanAddress()
    {
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        return unicast.Address.ToString();
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            // fall through to localhost
        }

        return "127.0.0.1";
    }
}
