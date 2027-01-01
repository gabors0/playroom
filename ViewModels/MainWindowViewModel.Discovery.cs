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
    // songs always come as audio, since their video is only a still cover
    public bool ShowAddVideo => !Match.IsSong && !IsAdding;
    public string MetaLine => string.Join("  ·  ", new[] { Channel, Match.Album, ViewsText }.Where(s => !string.IsNullOrWhiteSpace(s)));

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
            if (SetProperty(ref _isAdding, value)) OnPropertyChanged(nameof(ShowAddVideo));
        }
    }

    public bool IsAdded
    {
        get => _isAdded;
        set
        {
            SetProperty(ref _isAdded, value);
        }
    }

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

/// <summary>Review of YouTube search results before adding a queue item.</summary>
public partial class MainWindowViewModel
{
    private const string DefaultSearchHint = "Search by song, artist, or paste a link to find tracks on YouTube.";
    private bool _discoverOpen;
    private string _searchText = "";
    private string _searchHint = DefaultSearchHint;
    private bool _isSearching;
    private bool _searchError;
    private bool _searchSongs = true;
    private VideoMatch[] _matches = [];
    private CancellationTokenSource? _thumbnails;

    public ObservableCollection<VideoMatchViewModel> MatchItems { get; } = new();
    public string SearchLabel => NeedsTool ? "Set up & search" : "Search";
    public bool HasSearchText => !string.IsNullOrEmpty(SearchText);
    public bool HasMatches => MatchItems.Count > 0;
    public bool ShowSearchEmpty => !IsSearching && !HasMatches;
    public bool IsDownloading => IsImporting && !IsSearching;

    public bool DiscoverOpen
    {
        get => _discoverOpen;
        set => SetProperty(ref _discoverOpen, value);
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

    // songs come from YouTube Music, videos from the regular YouTube search
    public bool SearchSongs
    {
        get => _searchSongs;
        set
        {
            if (_searchSongs == value) return;
            SetSearchSongs(value);
            // show the same search in the other category, but never import a pasted link by switching
            var searched = HasMatches || SearchError || SearchHint != DefaultSearchHint;
            if (DiscoverOpen && searched && !SearchText.Contains("://", StringComparison.Ordinal)) _ = SearchAsync();
        }
    }

    public bool SearchVideos
    {
        get => !_searchSongs;
        set => SearchSongs = !value;
    }

    private void SetSearchSongs(bool value)
    {
        if (!SetProperty(ref _searchSongs, value, nameof(SearchSongs))) return;
        OnPropertyChanged(nameof(SearchVideos));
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
    public ICommand AddMatchAsAudioCommand { get; private set; } = null!;
    public ICommand AddMatchAsVideoCommand { get; private set; } = null!;
    public ICommand CloseDiscoveryCommand { get; private set; } = null!;

    private void InitializeDiscovery()
    {
        CloseDiscoveryCommand = new RelayCommand(() => DiscoverOpen = false);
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
        AddMatchAsAudioCommand = new AsyncRelayCommand<VideoMatch>(match => AddMatchCoreAsync(match, audioOnly: true),
            AsyncRelayCommandOptions.AllowConcurrentExecutions);
        AddMatchAsVideoCommand = new AsyncRelayCommand<VideoMatch>(match => AddMatchCoreAsync(match, audioOnly: false),
            AsyncRelayCommandOptions.AllowConcurrentExecutions);
    }

    private void ClearDiscovery()
    {
        DiscoverOpen = false;
        SearchText = "";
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

    internal void SetMatchesForTest(VideoMatch[] results)
    {
        Matches = results;
        DisposeMatchItems();
        foreach (var match in results) MatchItems.Add(new VideoMatchViewModel(match));
        OnPropertyChanged(nameof(HasMatches));
        OnPropertyChanged(nameof(ShowSearchEmpty));
    }

    internal Task AddMatchAsVideoAtQualityAsync(VideoMatch? match, string quality)
    {
        if (Array.IndexOf(VideoQualities, quality) < 0) return Task.CompletedTask;
        VideoQuality = quality;
        return AddMatchCoreAsync(match, audioOnly: false);
    }

    private async Task AddMatchCoreAsync(VideoMatch? match, bool audioOnly)
    {
        if (!CanAddMedia || IsSearching || match == null || !Matches.Contains(match)) return;
        var item = MatchItems.FirstOrDefault(m => m.Match == match);
        if (item is { IsAdding: true }) return;
        if (item != null) item.IsAdding = true;
        try
        {
            var added = await ImportAsync(urlOverride: match.Url, audioOnlyOverride: audioOnly);
            if (item != null && added) item.IsAdded = true;
        }
        finally
        {
            if (item != null) item.IsAdding = false;
        }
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
        OnPropertyChanged(nameof(ShowImportAction));
        OnPropertyChanged(nameof(CanRunImportAction));
        OnPropertyChanged(nameof(ImportLabel));
        OnPropertyChanged(nameof(SearchLabel));
    }

    private async Task SearchAsync()
    {
        if (!CanAddMedia || IsImporting || string.IsNullOrWhiteSpace(SearchText)) return;
        var query = SearchText.Trim();
        var fromSpotify = SpotifyTrack.IsSpotifyLink(query);
        if (!fromSpotify && query.Contains("://", StringComparison.Ordinal))
        {
            if (!JellyfinLink.TryParse(query, _settings.JellyfinServers, out _))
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
            }
            SearchError = false;
            // the search window only offers video qualities
            var added = await ImportAsync(urlOverride: query, audioOnlyOverride: false);
            if (added && SearchText.Trim() == query) SearchText = "";
            return;
        }

        using var import = new CancellationTokenSource();
        _import = import;
        SetLinkProgress(null);
        IsSearching = true;
        SearchError = false;
        OnPropertyChanged(nameof(IsImporting));
        OnPropertyChanged(nameof(CanRunImportAction));
        OnPropertyChanged(nameof(IsDownloading));
        OnPropertyChanged(nameof(IsLinkProgressIndeterminate));
        Matches = [];
        DisposeMatchItems();
        SearchHint = "";
        try
        {
            if (fromSpotify)
            {
                LinkStatus = "Looking up the Spotify song…";
                query = await LinkImport.SpotifyQueryAsync(query, import.Token);
                SearchText = query;
            }
            if (NeedsTool) await SetupAsync(import.Token);
            var results = await FindMatchesAsync(query, fromSpotify, import.Token);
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
            SearchHint = results.Length > 0 ? "" : SearchSongs
                ? "No songs found. Try a different title or choose Videos."
                : "No matches found. Try a different artist or song title.";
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
            SetLinkProgress(null);
            LinkStatus = "";
            IsSearching = false;
            OnPropertyChanged(nameof(IsImporting));
            OnPropertyChanged(nameof(CanRunImportAction));
            OnPropertyChanged(nameof(IsDownloading));
            OnPropertyChanged(nameof(IsLinkProgressIndeterminate));
        }
    }

    // a Spotify song falls back to videos when YouTube Music has no match or cannot be reached
    private async Task<VideoMatch[]> FindMatchesAsync(string query, bool fromSpotify, CancellationToken token)
    {
        if (SearchSongs || fromSpotify)
        {
            LinkStatus = "Searching YouTube Music…";
            try
            {
                var songs = await MusicSearch.SearchAsync(query, token);
                if (songs.Length > 0 || !fromSpotify)
                {
                    SetSearchSongs(true);
                    return songs;
                }
            }
            catch (InvalidDataException) when (fromSpotify)
            {
                token.ThrowIfCancellationRequested();
            }
            SetSearchSongs(false);
        }

        LinkStatus = "Searching YouTube…";
        return await LinkImport.SearchAsync(query, token);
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
