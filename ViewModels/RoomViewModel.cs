using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;

namespace playroom.ViewModels;

/// <summary>Connection details and the live member list for one window.</summary>
public sealed class RoomViewModel : ViewModelBase
{
    private RoomMemberViewModel? _observedLocalMember;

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

        Members.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(MemberCountText));
            SyncObservedLocalMember();
        };
    }

    private void SyncObservedLocalMember()
    {
        var next = LocalMember;
        if (ReferenceEquals(_observedLocalMember, next))
        {
            return;
        }

        if (_observedLocalMember is not null)
        {
            _observedLocalMember.PropertyChanged -= OnLocalMemberPropertyChanged;
        }

        _observedLocalMember = next;
        if (_observedLocalMember is not null)
        {
            _observedLocalMember.PropertyChanged += OnLocalMemberPropertyChanged;
        }

        NotifyLocalRoleChanged();
    }

    private void OnLocalMemberPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RoomMemberViewModel.Role) or nameof(RoomMemberViewModel.RolePermissions))
        {
            NotifyLocalRoleChanged();
        }
    }

    private void NotifyLocalRoleChanged()
    {
        OnPropertyChanged(nameof(LocalMember));
        OnPropertyChanged(nameof(HasLocalMember));
        OnPropertyChanged(nameof(ShowLocalRole));
        OnPropertyChanged(nameof(LocalRoleText));
        OnPropertyChanged(nameof(LocalRolePermissions));
        OnPropertyChanged(nameof(LocalRoleSummary));
    }

    public string Name { get; }

    public RoomConnectionKind ConnectionKind { get; }

    public string JoinCode { get; }

    public string LanAddress { get; }

    public bool HasPassword { get; }

    public bool IsHost => ConnectionKind is RoomConnectionKind.Hosting or RoomConnectionKind.HostingOnLan;

    public bool IsLocal => ConnectionKind == RoomConnectionKind.Local;

    public ObservableCollection<RoomMemberViewModel> Members { get; } = new();

    // the member that represents this app instance
    public RoomMemberViewModel? LocalMember => Members.FirstOrDefault(member => member.IsLocal);

    public bool HasLocalMember => LocalMember is not null;

    public string LocalRoleText => LocalMember?.RoleText ?? "";

    public string LocalRolePermissions => LocalMember?.RolePermissions ?? "";

    public string LocalRoleSummary => LocalMember is { } local
        ? $"Your role: {local.RoleText} · {local.RolePermissions}"
        : "";

    // the owner can do everything, so only other members need their permissions spelled out
    public bool ShowLocalRole => HasLocalMember && !IsHost;

    public bool HasConnectionDetails => IsHost || HasJoinCode || HasLanAddress;

    public bool HasJoinCode => JoinCode.Length > 0;

    public bool HasLanAddress => LanAddress.Length > 0;

    public string JoinCodeText => HasJoinCode ? JoinCode : "-";

    public string LanAddressText => HasLanAddress ? LanAddress : "-";

    public string PasswordText => HasPassword ? "Required" : "None";

    public string ConnectionSummary => ConnectionKind switch
    {
        RoomConnectionKind.Local => "Local playback only",
        RoomConnectionKind.HostingOnLan => "Hosting on LAN",
        RoomConnectionKind.JoinedOnLan => "Connected over LAN · Encrypted",
        RoomConnectionKind.JoinedOverWebRtc => "Connected directly to the host · WebRTC",
        RoomConnectionKind.Hosting => "Hosting on this computer",
        RoomConnectionKind.JoinedWithCode => "Connected by code on this computer",
        _ => "Connected on this computer",
    };

    public string MemberCountText => Members.Count == 1 ? "1 person here" : $"{Members.Count} people here";

    // short text for the status bar
    public string StatusText => ConnectionKind switch
    {
        RoomConnectionKind.Local => "Local mode",
        RoomConnectionKind.HostingOnLan => $"Hosting {Name} · {LanAddress}",
        RoomConnectionKind.JoinedOnLan => $"Connected to {Name} · LAN",
        RoomConnectionKind.JoinedOverWebRtc => $"Connected to {Name} · WebRTC",
        RoomConnectionKind.Hosting => $"Hosting {Name} · This computer only",
        _ => $"Connected to {Name}",
    };

    public void AddMember(RoomMemberViewModel member)
    {
        Members.Add(member);
    }
}

/// <summary>A member and, for the owner, a way to request a role change.</summary>
public sealed class RoomMemberViewModel : ViewModelBase
{
    private readonly Action<RoomRole>? _requestRole;

    // stores display data for one person in the room
    public RoomMemberViewModel(string name, RoomRole role, bool isLocal,
        Action<RoomRole>? requestRole = null, Action? remove = null)
    {
        _name = name;
        _role = role;
        IsLocal = isLocal;
        _requestRole = requestRole;
        RemoveCommand = remove is null ? null : new RelayCommand(remove);
    }

    public bool CanChangeRole => _requestRole is not null;

    public ICommand? RemoveCommand { get; }

    public RoomRole[] AvailableRoles { get; } = RoomRoleExtensions.Assignable;

    public RoomRole? SelectedRole
    {
        get => Role;
        set
        {
            if (value is { } role && role != Role)
            {
                _requestRole?.Invoke(role);
            }
        }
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
                OnPropertyChanged(nameof(Initial));
            }
        }
    }

    private NameColor _color;

    public NameColor Color
    {
        get => _color;
        set => SetProperty(ref _color, value);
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
                OnPropertyChanged(nameof(RolePermissions));
                OnPropertyChanged(nameof(RoleTooltip));
                OnPropertyChanged(nameof(SelectedRole));
            }
        }
    }

    public bool IsLocal { get; }

    public string DisplayName => IsLocal ? $"{Name} (you)" : Name;
    public string Initial => string.IsNullOrEmpty(Name) ? "?" :
        System.Globalization.StringInfo.GetNextTextElement(Name).ToUpperInvariant();

    public string RoleText => Role.ToString();

    public string RolePermissions => Role.PermissionsSummary();

    public string RoleTooltip => $"{RoleText}: {RolePermissions}";
}
