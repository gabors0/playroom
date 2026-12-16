using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>Media imports, invites and the active room's cache controls.</summary>
public partial class MainWindowViewModel
{
    private readonly Dictionary<QueueTrackViewModel, LocalTrack> _soloImports = new();
    private CancellationTokenSource? _import;
    private string _linkDraft = "";
    private string _linkStatus = "";
    private string _joinInput = "";
    private bool _joinForm;
    private bool _internetJoin;
    private bool _showVideoLarge;
    private Bitmap? _cover;
    private int _coverVersion;
    public Bitmap? Cover => _cover;
    public bool HasCover => _cover != null;

    private async Task UpdateCoverAsync(QueueTrackViewModel? track)
    {
        var version = ++_coverVersion;
        var old = _cover;
        _cover = null;
        OnPropertyChanged(nameof(Cover));
        OnPropertyChanged(nameof(HasCover));
        old?.Dispose();
        if (track?.Source is not { IsLocalFile: true, IsVideo: false } source) return;
        var cover = await Task.Run(() =>
        {
            try
            {
                using var media = TagLib.File.Create(source.Location);
                var art = media.Tag.Pictures.FirstOrDefault();
                if (art?.Data.Count is not (> 0 and <= 4194304)) return null;
                using var bytes = new MemoryStream(art.Data.Data, writable: false);
                return Bitmap.DecodeToWidth(bytes, 224);
            }
            catch (Exception)
            {
                // a missing or damaged cover must never interrupt playback
                return null;
            }
        });
        if (version != _coverVersion)
        {
            cover?.Dispose();
            return;
        }
        _cover = cover;
        OnPropertyChanged(nameof(Cover));
        OnPropertyChanged(nameof(HasCover));
    }

    public ICommand ImportCommand { get; private set; } = null!;
    public ICommand ChangeQualityCommand { get; private set; } = null!;
    public ICommand CancelImportCommand { get; private set; } = null!;
    public ICommand ClearCacheCommand { get; private set; } = null!;
    public ICommand SwitchFormCommand { get; private set; } = null!;
    public ICommand JoinInputCommand { get; private set; } = null!;
    public ICommand CancelJoinCommand { get; private set; } = null!;
    public ICommand TheaterCommand { get; private set; } = null!;
    internal VideoFrames? Frames { get; private set; }

    private void InitializeStudio(IMediaPlayer? player)
    {
        InitializeDiscovery();
        Frames = (player as LibVlcMediaPlayer)?.Frames;
        _preset = Presets.FirstOrDefault(p => p.Name == _settings.Preset) ?? Presets[0];
        ImportCommand = new AsyncRelayCommand(() => ImportAsync());
        ChangeQualityCommand = new AsyncRelayCommand(() => CanChangeQuality
            ? ImportAsync(Player.CurrentTrack) : Task.CompletedTask);
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CanEditQueue)) OnPropertyChanged(nameof(CanChangeQuality));
        };
        CancelImportCommand = new RelayCommand(CancelImport);
        ClearCacheCommand = new RelayCommand(() =>
        {
            _session?.Media.ClearIdleCache();
            OnPropertyChanged(nameof(CacheDetails));
        });
        SwitchFormCommand = new RelayCommand(() => JoinForm = !JoinForm);
        JoinInputCommand = new AsyncRelayCommand(JoinInputAsync);
        CancelJoinCommand = new RelayCommand(() => _joining?.Cancel());
        TheaterCommand = new RelayCommand(() => ShowVideoLarge = !ShowVideoLarge);
    }

    public bool ShowVideoLarge
    {
        get => _showVideoLarge;
        set
        {
            if (SetProperty(ref _showVideoLarge, value))
            {
                OnPropertyChanged(nameof(ShowInlineVideo));
            }
        }
    }

    public bool ShowInlineVideo => Player.HasVideo && !ShowVideoLarge;

    public string CacheDetails => _session is { } room
        ? $"{room.Media.CachedBytes / 1048576d:0.0} MiB on disk  /  512 MiB"
        : "No shared media cached";

    public string InviteLink => CurrentRoom switch
    {
        { IsHost: true } when HasInternetCode => $"playroom://join/internet/{InternetCode}",
        { ConnectionKind: RoomConnectionKind.HostingOnLan } room => $"playroom://join/lan/{room.LanAddress}",
        { IsHost: true } room => $"playroom://join/local/{room.JoinCode}",
        _ => ""
    };

    public bool JoinForm
    {
        get => _joinForm;
        set => SetProperty(ref _joinForm, value);
    }

    public bool InternetJoin
    {
        get => _internetJoin;
        set => SetProperty(ref _internetJoin, value);
    }

    public string JoinInput
    {
        get => _joinInput;
        set
        {
            if (SetProperty(ref _joinInput, value))
            {
                if (value.StartsWith("playroom://join/", StringComparison.OrdinalIgnoreCase))
                    InternetJoin = value.StartsWith("playroom://join/internet/", StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private async Task JoinInputAsync()
    {
        if (IsConnecting || IsUserInRoom) return;
        var input = JoinInput.Trim();
        var explicitLocal = false;
        var internet = InternetJoin;
        if (input.StartsWith("playroom:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(input, UriKind.Absolute, out var invite) || invite.Host != "join" ||
                invite.Segments.Length != 3 || invite.UserInfo.Length != 0 || invite.Query.Length != 0 ||
                invite.Fragment.Length != 0 || invite.Port != -1 ||
                invite.Segments[1] is not ("local/" or "lan/" or "internet/"))
            {
                ShowStatusError("This invite is incomplete. Ask the host for a new link.");
                return;
            }
            internet = invite.Segments[1] == "internet/";
            explicitLocal = invite.Segments[1] == "local/";
            input = invite.Segments[2];
        }

        if (internet)
        {
            if (!HasSignalingService)
            {
                ShowStatusError("Save the host’s signaling server in Settings before joining.");
                return;
            }

            InternetJoinDraft = input;
            await StartSignalingAsync();
        }
        else if (input.Contains('.') || input.Contains(':') ||
            input.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            LanAddressDraft = input;
            await JoinByAddressAsync();
        }
        else
        {
            JoinCodeDraft = input;
            await JoinByCodeAsync(allowOnline: !explicitLocal);
        }
    }

    public string LinkDraft
    {
        get => _linkDraft;
        set
        {
            if (!SetProperty(ref _linkDraft, value)) return;
            OnPropertyChanged(nameof(SpotifyDraft));
            OnPropertyChanged(nameof(IsSearchQueryDraft));
            OnPropertyChanged(nameof(ShowVideoQualityPicker));
            OnPropertyChanged(nameof(ShowAudioOnlyToggle));
            OnPropertyChanged(nameof(ImportLabel));
        }
    }

    public static bool IsSearchQuery(string? text)
    {
        var trimmed = text?.Trim();
        return !string.IsNullOrEmpty(trimmed) &&
            !trimmed.Contains("://", StringComparison.Ordinal) &&
            !trimmed.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsSearchQueryDraft => IsSearchQuery(LinkDraft);

    public bool AudioOnly
    {
        get => _settings.AudioOnly;
        set
        {
            if (_settings.AudioOnly == value) return;
            SaveSettings(_settings with { AudioOnly = value });
            OnPropertyChanged();
            OnPropertyChanged(nameof(ImportLabel));
            OnPropertyChanged(nameof(ShowVideoQualityPicker));
            OnPropertyChanged(nameof(AddMatchButtonLabel));
            OnPropertyChanged(nameof(QuickAltMatchButtonLabel));
        }
    }

    public bool ShowAudioOnlyToggle => !SpotifyDraft && !IsSearchQueryDraft;
    public bool ShowVideoQualityPicker => !SpotifyDraft && !AudioOnly && !IsSearchQueryDraft;
    public string AddMatchButtonLabel => AudioOnly ? "+ Audio" : "+ Video";
    public string QuickAltMatchButtonLabel => AudioOnly ? "Video" : "Audio";

    public string LinkStatus
    {
        get => _linkStatus;
        private set => SetProperty(ref _linkStatus, value);
    }

    public bool IsImporting => _import != null;
    public string[] VideoQualities { get; } = LinkImport.Qualities.Select(q => $"{q}p").ToArray();
    public string VideoQuality
    {
        get => LinkImport.Qualities.Contains(_settings.VideoQuality) ? $"{_settings.VideoQuality}p" : "1080p";
        set
        {
            var index = Array.IndexOf(VideoQualities, value);
            if (index < 0 || VideoQuality == value) return;
            SaveSettings(_settings with { VideoQuality = LinkImport.Qualities[index] });
            OnPropertyChanged();
        }
    }

    private MediaLink? OriginalLink(QueueTrackViewModel track) =>
        _session?.Media.OriginalLink(track.FileId) ?? _soloImports.GetValueOrDefault(track)?.Link;
    public bool CanChangeQuality => CanEditQueue && Player.CurrentTrack is { Source.IsVideo: true } track &&
        OriginalLink(track) != null;
    private bool? _needsTool;
    public bool NeedsTool => _needsTool ??= LinkImport.NeedsSetup;
    public string ImportLabel => SpotifyDraft
        ? (IsLocalMode ? "Save Spotify" : "Share Spotify")
        : IsSearchQueryDraft ? "Search"
        : NeedsTool ? "Set up links"
        : AudioOnly ? "Add audio"
        : "Add link";

    private void ClearSoloImports()
    {
        foreach (var item in _soloImports.Values) LinkImport.Discard(item.Import);
        _soloImports.Clear();
    }

    private void CancelImport() => _import?.Cancel();

    private async Task<bool> ImportAsync(QueueTrackViewModel? replace = null, string? urlOverride = null,
        bool? audioOnlyOverride = null)
    {
        if (IsImporting || !CanAddMedia || CurrentRoom == null) return false;
        if (replace == null && urlOverride == null && IsSearchQueryDraft)
        {
            var query = LinkDraft.Trim();
            LinkDraft = "";
            SearchText = query;
            SpotifyTab = false;
            DiscoverOpen = true;
            await SearchAsync();
            return false;
        }
        var room = CurrentRoom;
        using var import = new CancellationTokenSource();
        _import = import;
        OnPropertyChanged(nameof(IsImporting));
        OnPropertyChanged(nameof(IsDownloading));
        ClearStatusError();
        LocalTrack? track = null;
        try
        {
            var link = replace != null ? OriginalLink(replace) : null;
            var draft = urlOverride ?? LinkDraft;
            if (replace == null && SpotifyShare.Parse(draft) is { } spotify)
            {
                await ShareSpotifyAsync(spotify, import.Token, clearLinkDraft: urlOverride == null);
                return false;
            }
            var quality = LinkImport.Qualities[Array.IndexOf(VideoQualities, VideoQuality)];
            if (replace == null && !string.IsNullOrWhiteSpace(draft)) link = MediaLink.Parse(draft);
            if (NeedsTool) await SetupAsync(import.Token);
            if (link == null) return false;
            var useAudioOnly = replace == null && (audioOnlyOverride ?? AudioOnly);
            LinkStatus = useAudioOnly ? $"Preparing {link.Provider} audio…" : $"Preparing {link.Provider}…";
            track = await LinkImport.PrepareAsync(link, quality, new Progress<string>(message =>
            {
                if (_import == import) LinkStatus = message;
            }), import.Token, audioOnly: useAudioOnly);
            if (import.IsCancellationRequested || !ReferenceEquals(CurrentRoom, room) || !CanAddMedia) return false;
            if (replace != null && (!CanChangeQuality || !ReferenceEquals(replace, Player.CurrentTrack))) return false;

            if (_session is { } session)
            {
                session.AddTracks([track], replace?.Id ?? Guid.Empty);
            }
            else
            {
                var item = new QueueTrackViewModel(MediaSource.FromFile(track.Path), track.Offer.Metadata, UserName);
                _soloImports.Add(item, track);
                if (replace == null) Queue.Add(item);
                else
                {
                    Queue[Queue.IndexOf(replace)] = item;
                    Player.ReplaceLocalVideo(item);
                    if (_soloImports.Remove(replace, out var previous)) LinkImport.Discard(previous.Import);
                }
            }
            track = null;
            if (replace == null && urlOverride == null && LinkDraft == draft) LinkDraft = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or
            UnauthorizedAccessException or OperationCanceledException or JsonException or Win32Exception)
        {
            RefreshLinkTools();
            if (!import.IsCancellationRequested)
                ShowStatusError(ex is InvalidDataException ? ex.Message :
                    "Could not prepare this link. Check your connection, yt-dlp installation and available disk space.");
            return false;
        }
        finally
        {
            LinkImport.Discard(track?.Import);
            _import = null;
            LinkStatus = "";
            OnPropertyChanged(nameof(IsImporting));
            OnPropertyChanged(nameof(IsDownloading));
        }
    }
}
