using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>Room Spotify links and review of YouTube search results before adding a queue item.</summary>
public partial class MainWindowViewModel
{
    private bool _discoverOpen;
    private bool _spotifyTab;
    private string _searchText = "";
    private string _searchHint = "Enter a song and artist to find versions on YouTube.";
    private VideoMatch[] _matches = [];
    public ObservableCollection<SpotifyShare> SpotifyLinks { get; } = new();
    public string SpotifyLabel => SpotifyLinks.Count == 0 ? "Spotify" : $"Spotify · {SpotifyLinks.Count}";
    public bool HasSpotify => SpotifyLinks.Count > 0;
    public string SearchLabel => NeedsTool ? "Set up & search" : "Search";
    public bool SpotifyDraft => SpotifyShare.Parse(LinkDraft) != null;

    public bool DiscoverOpen
    {
        get => _discoverOpen;
        set => SetProperty(ref _discoverOpen, value);
    }

    public bool SpotifyTab
    {
        get => _spotifyTab;
        set => SetProperty(ref _spotifyTab, value);
    }

    public string SearchText
    {
        get => _searchText;
        set => SetProperty(ref _searchText, value);
    }

    public string SearchHint
    {
        get => _searchHint;
        private set => SetProperty(ref _searchHint, value);
    }

    public VideoMatch[] Matches
    {
        get => _matches;
        private set => SetProperty(ref _matches, value);
    }

    public ICommand SearchCommand { get; private set; } = null!;
    public ICommand AddMatchCommand { get; private set; } = null!;
    public ICommand RemoveSpotifyCommand { get; private set; } = null!;
    public ICommand OpenDiscoveryCommand { get; private set; } = null!;
    public ICommand CloseDiscoveryCommand { get; private set; } = null!;

    private void InitializeDiscovery()
    {
        SpotifyLinks.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(SpotifyLabel));
            OnPropertyChanged(nameof(HasSpotify));
        };
        OpenDiscoveryCommand = new RelayCommand<string>(tab =>
        {
            SpotifyTab = tab == "spotify" || !CanAddMedia;
            DiscoverOpen = true;
        });
        CloseDiscoveryCommand = new RelayCommand(() => DiscoverOpen = false);
        RemoveSpotifyCommand = new RelayCommand<SpotifyShare>(share =>
        {
            if (share == null || !CanEditQueue) return;
            if (_session is { } session) session.Request(new(RoomAction.RemoveSpotify, share.Id));
            else SpotifyLinks.Remove(share);
        });
        SearchCommand = new AsyncRelayCommand(SearchAsync);
        AddMatchCommand = new AsyncRelayCommand<VideoMatch>(async match =>
        {
            if (!CanAddMedia || IsImporting || match == null || !Matches.Contains(match)) return;
            LinkDraft = match.Url;
            DiscoverOpen = false;
            await ImportAsync();
        });
    }

    private void ClearDiscovery()
    {
        SpotifyLinks.Clear();
        DiscoverOpen = false;
        SearchText = "";
        SearchHint = "Enter a song and artist to find versions on YouTube.";
        Matches = [];
        LinkDraft = "";
    }

    private async Task ShareSpotifyAsync(string url, CancellationToken token)
    {
        if (SpotifyLinks.Any(s => s.Url == url)) throw new InvalidDataException("This Spotify link is already shared.");
        if (SpotifyLinks.Count >= SpotifyShare.Maximum) throw new InvalidDataException("Remove a Spotify link to make space.");
        LinkStatus = "Getting the Spotify link title…";
        var title = await LinkImport.SpotifyTitleAsync(url, token);
        if (!CanAddMedia || token.IsCancellationRequested) return;
        if (_session is { } session)
            session.Request(new(RoomAction.ShareSpotify, Text: url, DisplayTitle: title));
        else SpotifyLinks.Insert(0, new SpotifyShare(Guid.NewGuid(), url, title, UserName));
        LinkDraft = "";
        SpotifyTab = true;
        DiscoverOpen = true;
    }

    private async Task SetupAsync(CancellationToken token)
    {
        LinkStatus = "Setting up verified link tools…";
        await LinkImport.InstallAsync(token);
        RefreshLinkTools();
    }

    private void RefreshLinkTools()
    {
        _needsTool = null;
        OnPropertyChanged(nameof(NeedsTool));
        OnPropertyChanged(nameof(ImportLabel));
        OnPropertyChanged(nameof(SearchLabel));
    }

    private async Task SearchAsync()
    {
        if (!CanAddMedia || IsImporting || string.IsNullOrWhiteSpace(SearchText)) return;
        var query = SearchText.Trim();
        if (query.Contains("://") || query.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase))
        {
            SearchHint = "Use the queue’s link box for URLs. Search here with a song and artist.";
            return;
        }
        using var import = new CancellationTokenSource();
        _import = import;
        OnPropertyChanged(nameof(IsImporting));
        Matches = [];
        SearchHint = "";
        try
        {
            if (NeedsTool) await SetupAsync(import.Token);
            LinkStatus = "Searching YouTube…";
            var results = await LinkImport.SearchAsync(query, import.Token);
            if (!CanAddMedia || import.IsCancellationRequested) return;
            Matches = results;
            SearchHint = results.Length == 0 ? "No matches. Try a different artist or title." :
                "Check the title, channel and duration before adding a version.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or Win32Exception or
            UnauthorizedAccessException or JsonException or OperationCanceledException or System.Net.Http.HttpRequestException)
        {
            RefreshLinkTools();
            if (!import.IsCancellationRequested)
                SearchHint = ex is InvalidDataException ? ex.Message : "Search unavailable. Try again or paste a direct link.";
        }
        finally
        {
            _import = null;
            LinkStatus = "";
            OnPropertyChanged(nameof(IsImporting));
        }
    }
}
