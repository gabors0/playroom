using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>Display state for one YouTube search result row, including its thumbnail.</summary>
public sealed class VideoMatchViewModel : ViewModelBase, IDisposable
{
    private Bitmap? _thumbnail;
    private bool _isAdding;
    private bool _isAdded;
    private bool _disposed;

    public VideoMatchViewModel(VideoMatch match)
    {
        Match = match;
    }

    public VideoMatch Match { get; }
    public string Url => Match.Url;
    public string Title => Match.Title;
    public string Channel => Match.Channel;
    public string DurationText => Match.DurationText;
    public bool HasDuration => DurationText.Length > 0;
    public string ViewsText => Match.ViewsText;
    public bool HasViews => ViewsText.Length > 0;
    public string MetaLine => string.Join("  ·  ", new[] { Channel, ViewsText }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public Bitmap? Thumbnail
    {
        get => _thumbnail;
        private set
        {
            if (SetProperty(ref _thumbnail, value))
                OnPropertyChanged(nameof(HasThumbnail));
        }
    }

    public bool HasThumbnail => _thumbnail != null;

    public bool IsAdding
    {
        get => _isAdding;
        set
        {
            if (SetProperty(ref _isAdding, value))
                OnPropertyChanged(nameof(IsIdle));
        }
    }

    public bool IsAdded
    {
        get => _isAdded;
        set
        {
            if (SetProperty(ref _isAdded, value))
                OnPropertyChanged(nameof(IsIdle));
        }
    }

    public bool IsIdle => !IsAdding && !IsAdded;

    internal void SetThumbnail(Bitmap? bitmap)
    {
        if (_disposed)
        {
            bitmap?.Dispose();
            return;
        }

        var old = _thumbnail;
        Thumbnail = bitmap;
        old?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var old = _thumbnail;
        _thumbnail = null;
        old?.Dispose();
    }
}

/// <summary>Room Spotify links and review of YouTube search results before adding a queue item.</summary>
public partial class MainWindowViewModel
{
    private const string DefaultSearchHint = "Search by song, artist, or paste a link to find tracks on YouTube.";
    private bool _discoverOpen;
    private bool _spotifyTab;
    private string _searchText = "";
    private string _spotifyLinkDraft = "";
    private string _searchHint = DefaultSearchHint;
    private bool _isSearching;
    private bool _searchError;
    private VideoMatch[] _matches = [];
    private CancellationTokenSource? _thumbnails;

    public ObservableCollection<SpotifyShare> SpotifyLinks { get; } = new();
    public ObservableCollection<VideoMatchViewModel> MatchItems { get; } = new();
    public string SpotifyLabel => SpotifyLinks.Count == 0 ? "Spotify" : $"Spotify · {SpotifyLinks.Count}";
    public string SpotifyActionLabel => IsLocalMode ? "Save link" : "Share link";
    public bool HasSpotify => SpotifyLinks.Count > 0;
    public string SearchLabel => NeedsTool ? "Set up & search" : "Search";
    public bool SpotifyDraft => SpotifyShare.Parse(LinkDraft) != null;
    public bool HasValidSpotifyDraft => SpotifyShare.Parse(SpotifyLinkDraft) != null;
    public bool HasSearchText => !string.IsNullOrEmpty(SearchText);
    public bool HasMatches => MatchItems.Count > 0;
    public bool ShowSearchEmpty => !IsSearching && !HasMatches;
    public bool IsDownloading => IsImporting && !IsSearching;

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
        set
        {
            if (SetProperty(ref _searchText, value))
                OnPropertyChanged(nameof(HasSearchText));
        }
    }

    public string SpotifyLinkDraft
    {
        get => _spotifyLinkDraft;
        set
        {
            if (SetProperty(ref _spotifyLinkDraft, value))
                OnPropertyChanged(nameof(HasValidSpotifyDraft));
        }
    }

    public string SearchHint
    {
        get => _searchHint;
        private set => SetProperty(ref _searchHint, value);
    }

    public bool IsSearching
    {
        get => _isSearching;
        private set
        {
            if (SetProperty(ref _isSearching, value))
            {
                OnPropertyChanged(nameof(ShowSearchEmpty));
                OnPropertyChanged(nameof(IsDownloading));
            }
        }
    }

    public bool SearchError
    {
        get => _searchError;
        private set => SetProperty(ref _searchError, value);
    }

    public VideoMatch[] Matches
    {
        get => _matches;
        private set => SetProperty(ref _matches, value);
    }

    public ICommand SearchCommand { get; private set; } = null!;
    public ICommand ClearSearchCommand { get; private set; } = null!;
    public ICommand RetrySearchCommand { get; private set; } = null!;
    public ICommand AddMatchCommand { get; private set; } = null!;
    public ICommand AddMatchAsAudioCommand { get; private set; } = null!;
    public ICommand AddMatchAsVideoCommand { get; private set; } = null!;
    public ICommand AddMatchQuickAltCommand { get; private set; } = null!;
    public ICommand AddSpotifyDraftCommand { get; private set; } = null!;
    public ICommand FindSpotifyOnYouTubeCommand { get; private set; } = null!;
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
        RetrySearchCommand = new AsyncRelayCommand(SearchAsync);
        ClearSearchCommand = new RelayCommand(() =>
        {
            SearchText = "";
            SearchError = false;
            Matches = [];
            DisposeMatchItems();
            SearchHint = DefaultSearchHint;
        });
        AddMatchCommand = new AsyncRelayCommand<VideoMatch>(match => AddMatchCoreAsync(match, audioOnlyOverride: null));
        AddMatchAsAudioCommand = new AsyncRelayCommand<VideoMatch>(match => AddMatchCoreAsync(match, audioOnlyOverride: true));
        AddMatchAsVideoCommand = new AsyncRelayCommand<VideoMatch>(match => AddMatchCoreAsync(match, audioOnlyOverride: false));
        AddMatchQuickAltCommand = new AsyncRelayCommand<VideoMatch>(match => AddMatchCoreAsync(match, audioOnlyOverride: !AudioOnly));
        AddSpotifyDraftCommand = new AsyncRelayCommand(AddSpotifyDraftAsync);
        FindSpotifyOnYouTubeCommand = new AsyncRelayCommand<SpotifyShare>(FindSpotifyOnYouTubeAsync);
    }

    private void ClearDiscovery()
    {
        SpotifyLinks.Clear();
        DiscoverOpen = false;
        SearchText = "";
        SpotifyLinkDraft = "";
        SearchError = false;
        SearchHint = DefaultSearchHint;
        Matches = [];
        DisposeMatchItems();
        LinkDraft = "";
    }

    private void DisposeMatchItems()
    {
        var previous = _thumbnails;
        _thumbnails = null;
        if (previous != null)
        {
            previous.Cancel();
            previous.Dispose();
        }

        foreach (var item in MatchItems) item.Dispose();
        MatchItems.Clear();
        OnPropertyChanged(nameof(HasMatches));
        OnPropertyChanged(nameof(ShowSearchEmpty));
    }

    private async Task AddMatchCoreAsync(VideoMatch? match, bool? audioOnlyOverride)
    {
        if (!CanAddMedia || IsImporting || match == null || !Matches.Contains(match)) return;
        var item = MatchItems.FirstOrDefault(m => m.Match == match);
        if (item != null) item.IsAdding = true;
        try
        {
            var added = await ImportAsync(urlOverride: match.Url, audioOnlyOverride: audioOnlyOverride);
            if (item != null && added) item.IsAdded = true;
        }
        finally
        {
            if (item != null) item.IsAdding = false;
        }
    }

    private async Task FindSpotifyOnYouTubeAsync(SpotifyShare? share)
    {
        if (share == null || !CanAddMedia || IsImporting) return;
        SearchText = share.Title;
        SpotifyTab = false;
        DiscoverOpen = true;
        await SearchAsync();
    }

    private async Task AddSpotifyDraftAsync()
    {
        if (IsImporting || !CanAddMedia || CurrentRoom == null) return;
        var draft = SpotifyLinkDraft;
        if (SpotifyShare.Parse(draft) is not { } url) return;
        using var import = new CancellationTokenSource();
        _import = import;
        OnPropertyChanged(nameof(IsImporting));
        OnPropertyChanged(nameof(IsDownloading));
        ClearStatusError();
        try
        {
            await ShareSpotifyAsync(url, import.Token, clearLinkDraft: false);
            if (SpotifyLinkDraft == draft) SpotifyLinkDraft = "";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Net.Http.HttpRequestException or
            UnauthorizedAccessException or OperationCanceledException or JsonException)
        {
            if (!import.IsCancellationRequested)
                ShowStatusError(ex is InvalidDataException ? ex.Message : "Could not share this Spotify link.");
        }
        finally
        {
            _import = null;
            LinkStatus = "";
            OnPropertyChanged(nameof(IsImporting));
            OnPropertyChanged(nameof(IsDownloading));
        }
    }

    private async Task ShareSpotifyAsync(string url, CancellationToken token, bool clearLinkDraft = true)
    {
        if (SpotifyLinks.Any(s => s.Url == url)) throw new InvalidDataException("This Spotify link is already shared.");
        if (SpotifyLinks.Count >= SpotifyShare.Maximum) throw new InvalidDataException("Remove a Spotify link to make space.");
        LinkStatus = "Getting the Spotify link title…";
        var title = await LinkImport.SpotifyTitleAsync(url, token);
        if (!CanAddMedia || token.IsCancellationRequested) return;
        if (_session is { } session)
            session.Request(new(RoomAction.ShareSpotify, Text: url, DisplayTitle: title));
        else SpotifyLinks.Insert(0, new SpotifyShare(Guid.NewGuid(), url, title, UserName));
        if (clearLinkDraft) LinkDraft = "";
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
        if (SpotifyShare.Parse(query) is { } spotifyUrl)
        {
            SearchText = "";
            SpotifyLinkDraft = spotifyUrl;
            SpotifyTab = true;
            await AddSpotifyDraftAsync();
            return;
        }
        if (query.Contains("://", StringComparison.Ordinal))
        {
            try
            {
                MediaLink.Parse(query);
            }
            catch (InvalidDataException ex)
            {
                SearchError = true;
                SearchHint = ex.Message;
                return;
            }
            SearchError = false;
            var added = await ImportAsync(urlOverride: query);
            if (added && SearchText.Trim() == query) SearchText = "";
            return;
        }

        using var import = new CancellationTokenSource();
        _import = import;
        IsSearching = true;
        SearchError = false;
        OnPropertyChanged(nameof(IsImporting));
        OnPropertyChanged(nameof(IsDownloading));
        Matches = [];
        DisposeMatchItems();
        SearchHint = "";
        try
        {
            if (NeedsTool) await SetupAsync(import.Token);
            LinkStatus = "Searching YouTube…";
            var results = await LinkImport.SearchAsync(query, import.Token);
            if (!CanAddMedia || import.IsCancellationRequested) return;
            Matches = results;
            var items = new List<VideoMatchViewModel>(results.Length);
            foreach (var match in results)
            {
                var item = new VideoMatchViewModel(match);
                items.Add(item);
                MatchItems.Add(item);
            }
            OnPropertyChanged(nameof(HasMatches));
            OnPropertyChanged(nameof(ShowSearchEmpty));
            SearchHint = results.Length == 0 ? "No matches found. Try a different artist or song title." : "";
            if (items.Count > 0)
            {
                var cts = new CancellationTokenSource();
                _thumbnails = cts;
                _ = LoadMatchThumbnailsAsync(items, cts.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or Win32Exception or
            UnauthorizedAccessException or JsonException or OperationCanceledException or System.Net.Http.HttpRequestException)
        {
            RefreshLinkTools();
            if (!import.IsCancellationRequested)
            {
                SearchError = true;
                SearchHint = ex is InvalidDataException ? ex.Message : "Search unavailable. Try again or paste a direct link.";
            }
        }
        finally
        {
            _import = null;
            LinkStatus = "";
            IsSearching = false;
            OnPropertyChanged(nameof(IsImporting));
            OnPropertyChanged(nameof(IsDownloading));
        }
    }

    private static async Task LoadMatchThumbnailsAsync(IReadOnlyList<VideoMatchViewModel> items, CancellationToken token)
    {
        if (Application.Current is null) return;
        using var gate = new SemaphoreSlim(4);
        var tasks = items.Select(async item =>
        {
            if (string.IsNullOrEmpty(item.Match.ThumbnailUrl)) return;
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var bytes = await LinkImport.LoadThumbnailBytesAsync(item.Match.ThumbnailUrl, token).ConfigureAwait(false);
                if (bytes is not { Length: > 0 } || token.IsCancellationRequested) return;
                var bitmap = await Task.Run(() =>
                {
                    try
                    {
                        using var stream = new MemoryStream(bytes, writable: false);
                        return Bitmap.DecodeToWidth(stream, 224);
                    }
                    catch (Exception)
                    {
                        return null;
                    }
                }, token).ConfigureAwait(false);
                if (bitmap is null) return;
                if (token.IsCancellationRequested)
                {
                    bitmap.Dispose();
                    return;
                }
                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested) bitmap.Dispose();
                    else item.SetThumbnail(bitmap);
                }, DispatcherPriority.Background);
            }
            catch (OperationCanceledException) { }
            finally
            {
                gate.Release();
            }
        });
        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }
}
