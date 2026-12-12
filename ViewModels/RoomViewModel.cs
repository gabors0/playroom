using System.Collections.ObjectModel;
using System.Linq;
using playroom.Models;

namespace playroom.ViewModels;

public sealed class RoomViewModel : ViewModelBase
{
    // stores everything the room tab shows about the current room
    public RoomViewModel(
        string name,
        RoomConnectionKind connectionKind,
        string joinCode,
        string lanAddress,
        bool hasPassword)
    {
        Name = name;
        ConnectionKind = connectionKind;
        JoinCode = joinCode;
        LanAddress = lanAddress;
        HasPassword = hasPassword;

        Members.CollectionChanged += (_, _) => OnPropertyChanged(nameof(MemberCountText));
    }

    public string Name { get; }

    public RoomConnectionKind ConnectionKind { get; }

    public string JoinCode { get; }

    public string LanAddress { get; }

    public bool HasPassword { get; }

    public bool IsHost => ConnectionKind == RoomConnectionKind.Hosting;

    public bool IsLocal => ConnectionKind == RoomConnectionKind.Local;

    public ObservableCollection<RoomMemberViewModel> Members { get; } = new();

    // the member that represents this app instance
    public RoomMemberViewModel? LocalMember => Members.FirstOrDefault(member => member.IsLocal);

    public bool HasJoinCode => JoinCode.Length > 0;

    public bool HasLanAddress => LanAddress.Length > 0;

    public string JoinCodeText => HasJoinCode ? JoinCode : "—";

    public string LanAddressText => HasLanAddress ? LanAddress : "—";

    public string PasswordText => HasPassword ? "Required" : "None";

    public string ConnectionSummary => ConnectionKind switch
    {
        RoomConnectionKind.Local => "Local playback only",
        RoomConnectionKind.Hosting => "You're hosting this room",
        RoomConnectionKind.JoinedWithCode => "Joined with a room code",
        _ => "Joined on your local network",
    };

    public string MemberCountText => Members.Count == 1 ? "1 person here" : $"{Members.Count} people here";

    // short text for the status bar
    public string StatusText => ConnectionKind switch
    {
        RoomConnectionKind.Local => "Local mode",
        RoomConnectionKind.Hosting => $"Hosting {Name} · {JoinCode}",
        _ => $"Connected to {Name}",
    };

    public void AddMember(RoomMemberViewModel member)
    {
        Members.Add(member);
    }
}

public sealed class RoomMemberViewModel : ViewModelBase
{
    // stores display data for one person in the room
    public RoomMemberViewModel(string name, RoomRole role, bool isLocal)
    {
        _name = name;
        _role = role;
        IsLocal = isLocal;
    }

    private string _name;

    public string Name
    {
        get => _name;
        set
        {
            if (SetProperty(ref _name, value))
            {
                OnPropertyChanged(nameof(DisplayName));
            }
        }
    }

    private RoomRole _role;

    public RoomRole Role
    {
        get => _role;
        set
        {
            if (SetProperty(ref _role, value))
            {
                OnPropertyChanged(nameof(RoleText));
            }
        }
    }

    public bool IsLocal { get; }

    public string DisplayName => IsLocal ? $"{Name} (you)" : Name;

    public string RoleText => Role.ToString();
}
