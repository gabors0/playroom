using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

/// <summary>
/// Doki Theme selection, opt-in artwork downloads, and local window background state.
/// </summary>
public partial class MainWindowViewModel
{
    public IReadOnlyList<DokiTheme> DokiThemes { get; private set; } = [];

    private DokiTheme[] _filteredDokiThemes = [];

    public DokiTheme[] FilteredDokiThemes
    {
        get => _filteredDokiThemes;
        private set => SetProperty(ref _filteredDokiThemes, value);
    }

    private string _dokiFilter = "";

    public string DokiFilter
    {
        get => _dokiFilter;
        set
        {
            if (SetProperty(ref _dokiFilter, value))
            {
                RefreshDokiThemes();
            }
        }
    }

    private DokiTheme? _selectedDokiTheme;

    public DokiTheme? SelectedDokiTheme
    {
        get => _selectedDokiTheme;
        set
        {
            if (!SetProperty(ref _selectedDokiTheme, value))
            {
                return;
            }

            SaveSettings(_settings with { DokiThemeId = value?.Id ?? "" });
            if (!IsDownloadingArtwork)
            {
                _artworkStatus = "";
            }

            ApplyTheme(ThemePreference);
            UpdateSwatchSelections();
            OnPropertyChanged(nameof(HasDokiTheme));
            OnPropertyChanged(nameof(IsDokiArtworkCached));
            OnPropertyChanged(nameof(CanDownloadDokiArtwork));
            OnPropertyChanged(nameof(ArtworkStatus));
            OnPropertyChanged(nameof(HasArtworkStatus));
            OnPropertyChanged(nameof(CanCustomizeAccent));
            OnPropertyChanged(nameof(IsCustomAccentMode));
            OnPropertyChanged(nameof(AccentHint));
            OnPropertyChanged(nameof(HasAccentHint));
            OnPropertyChanged(nameof(EffectiveAccentHex));
            _ = RefreshBackgroundImageAsync();
        }
    }

    public bool HasDokiTheme => SelectedDokiTheme != null;

    private bool _showDokiArtwork;

    public bool ShowDokiArtwork
    {
        get => _showDokiArtwork;
        set
        {
            if (!SetProperty(ref _showDokiArtwork, value))
            {
                return;
            }

            SaveSettings(_settings with { ShowDokiArtwork = value });
            _ = RefreshBackgroundImageAsync();
        }
    }

    private CancellationTokenSource? _artworkDownload;

    public bool IsDownloadingArtwork => _artworkDownload != null;

    public bool IsDokiArtworkCached => SelectedDokiTheme is { } t && DokiThemeService.IsArtworkCached(t);

    public bool CanDownloadDokiArtwork => SelectedDokiTheme != null && !IsDownloadingArtwork;

    private string _artworkStatus = "";

    public string ArtworkStatus
    {
        get => _artworkStatus;
        private set
        {
            if (SetProperty(ref _artworkStatus, value))
            {
                OnPropertyChanged(nameof(HasArtworkStatus));
            }
        }
    }

    public bool HasArtworkStatus => _artworkStatus.Length > 0;

    private string _customBackgroundPath = "";

    public string CustomBackgroundPath
    {
        get => _customBackgroundPath;
        private set
        {
            if (SetProperty(ref _customBackgroundPath, value))
            {
                OnPropertyChanged(nameof(HasCustomBackground));
                OnPropertyChanged(nameof(CustomBackgroundName));
            }
        }
    }

    public bool HasCustomBackground => !string.IsNullOrEmpty(CustomBackgroundPath);

    public string CustomBackgroundName => HasCustomBackground ? Path.GetFileName(CustomBackgroundPath) : "None";

    private Bitmap? _windowBackgroundImage;
    private int _bgImageVersion;

    public Bitmap? WindowBackgroundImage
    {
        get => _windowBackgroundImage;
        private set
        {
            if (SetProperty(ref _windowBackgroundImage, value))
            {
                OnPropertyChanged(nameof(HasWindowBackgroundImage));
            }
        }
    }

    public bool HasWindowBackgroundImage => _windowBackgroundImage != null;

    private double _backgroundOpacity = 0.30;

    public double BackgroundOpacity
    {
        get => _backgroundOpacity;
        set
        {
            var clamped = Math.Clamp(value, 0.05, 1.0);
            if (Math.Abs(_backgroundOpacity - clamped) < 0.001) return;
            _backgroundOpacity = clamped;
            SaveSettings(_settings with { BackgroundOpacity = clamped });
            OnPropertyChanged();
            OnPropertyChanged(nameof(BackgroundOpacityPercent));
            OnPropertyChanged(nameof(BackgroundOpacityText));
        }
    }

    public double BackgroundOpacityPercent
    {
        get => Math.Round(_backgroundOpacity * 100d);
        set => BackgroundOpacity = Math.Clamp(value, 5d, 100d) / 100d;
    }

    public string BackgroundOpacityText => $"{BackgroundOpacityPercent:0}%";

    public ICommand SelectDokiThemeCommand { get; private set; } = null!;
    public ICommand ClearDokiThemeCommand { get; private set; } = null!;
    public ICommand DownloadDokiArtworkCommand { get; private set; } = null!;
    public ICommand CancelArtworkDownloadCommand { get; private set; } = null!;
    public ICommand ClearDokiArtworkCommand { get; private set; } = null!;
    public ICommand ClearCustomBackgroundCommand { get; private set; } = null!;

    internal void InitializeDoki()
    {
        DokiThemes = SortDokiThemes(DokiThemeService.LoadCatalog());
        _selectedDokiTheme = string.IsNullOrWhiteSpace(_settings.DokiThemeId)
            ? null
            : DokiThemes.FirstOrDefault(t => string.Equals(t.Id, _settings.DokiThemeId, StringComparison.OrdinalIgnoreCase));
        _showDokiArtwork = _settings.ShowDokiArtwork;
        _customBackgroundPath = DokiThemeService.IsValidLocalImage(_settings.CustomBackgroundPath)
            ? _settings.CustomBackgroundPath
            : "";
        _backgroundOpacity = double.IsFinite(_settings.BackgroundOpacity)
            ? Math.Clamp(_settings.BackgroundOpacity, 0.05, 1.0)
            : 0.30;

        SelectDokiThemeCommand = new RelayCommand<DokiTheme?>(theme => SelectedDokiTheme = theme);
        ClearDokiThemeCommand = new RelayCommand(() => SelectedDokiTheme = null);
        DownloadDokiArtworkCommand = new AsyncRelayCommand(DownloadDokiArtworkAsync);
        CancelArtworkDownloadCommand = new RelayCommand(() => _artworkDownload?.Cancel());
        ClearDokiArtworkCommand = new RelayCommand(ClearDokiArtwork);
        ClearCustomBackgroundCommand = new RelayCommand(() => SetCustomBackground(null));

        RefreshDokiThemes();
        UpdateSwatchSelections();
        OnPropertyChanged(nameof(DokiThemes));
        OnPropertyChanged(nameof(SelectedDokiTheme));
        OnPropertyChanged(nameof(HasDokiTheme));
        OnPropertyChanged(nameof(ShowDokiArtwork));
        OnPropertyChanged(nameof(IsDokiArtworkCached));
        OnPropertyChanged(nameof(CanDownloadDokiArtwork));
        OnPropertyChanged(nameof(CustomBackgroundPath));
        OnPropertyChanged(nameof(HasCustomBackground));
        OnPropertyChanged(nameof(CustomBackgroundName));
        OnPropertyChanged(nameof(BackgroundOpacity));
        OnPropertyChanged(nameof(BackgroundOpacityPercent));
        OnPropertyChanged(nameof(BackgroundOpacityText));
        _ = RefreshBackgroundImageAsync();
    }

    private void DisposeDoki()
    {
        _artworkDownload?.Cancel();
        _bgImageVersion++;
        ReplaceWindowBackground(null);
    }

    public void SetCustomBackground(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            CustomBackgroundPath = "";
            SaveSettings(_settings with { CustomBackgroundPath = "" });
            _ = RefreshBackgroundImageAsync();
            return;
        }

        if (!DokiThemeService.IsValidLocalImage(path))
        {
            ShowStatusError("Select a PNG, JPEG or WebP image under 20 MiB.");
            return;
        }

        var fullPath = Path.GetFullPath(path);
        CustomBackgroundPath = fullPath;
        SaveSettings(_settings with { CustomBackgroundPath = fullPath });
        ClearStatusError();
        _ = RefreshBackgroundImageAsync();
    }

    private static DokiTheme[] SortDokiThemes(IEnumerable<DokiTheme> themes) => themes
        .OrderBy(t => t.Name, StringComparer.InvariantCultureIgnoreCase)
        .ThenBy(t => t.Group, StringComparer.InvariantCultureIgnoreCase)
        .ThenBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private void RefreshDokiThemes()
    {
        var search = DokiFilter.Trim();
        if (search.Length == 0)
        {
            FilteredDokiThemes = SortDokiThemes(DokiThemes);
            return;
        }

        bool Matches(string text) => CultureInfo.InvariantCulture.CompareInfo.IndexOf(
            text, search, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreSymbols) >= 0;

        FilteredDokiThemes = SortDokiThemes(DokiThemes
            .Where(t => Matches(t.Name) || Matches(t.DisplayName) || Matches(t.Group)));
    }

    private async Task DownloadDokiArtworkAsync()
    {
        if (SelectedDokiTheme is not { } theme || IsDownloadingArtwork)
        {
            return;
        }

        using var download = new CancellationTokenSource();
        _artworkDownload = download;
        OnPropertyChanged(nameof(IsDownloadingArtwork));
        OnPropertyChanged(nameof(CanDownloadDokiArtwork));
        ArtworkStatus = $"Downloading {theme.Name} artwork…";
        ClearStatusError();

        try
        {
            await DokiThemeService.DownloadArtworkAsync(theme, download.Token);
            if (download.IsCancellationRequested)
            {
                return;
            }

            if (ReferenceEquals(SelectedDokiTheme, theme))
            {
                ShowDokiArtwork = true;
                ArtworkStatus = $"{theme.Name} artwork saved.";
            }

            OnPropertyChanged(nameof(IsDokiArtworkCached));
            await RefreshBackgroundImageAsync();
        }
        catch (OperationCanceledException)
        {
            ArtworkStatus = "Artwork download canceled.";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            var message = ex is InvalidDataException
                ? ex.Message
                : "Could not download theme artwork. Check your connection and disk space.";
            ArtworkStatus = message;
            ShowStatusError(message);
        }
        finally
        {
            if (ReferenceEquals(_artworkDownload, download))
            {
                _artworkDownload = null;
            }

            OnPropertyChanged(nameof(IsDownloadingArtwork));
            OnPropertyChanged(nameof(CanDownloadDokiArtwork));
            OnPropertyChanged(nameof(IsDokiArtworkCached));
        }
    }

    private void ClearDokiArtwork()
    {
        if (SelectedDokiTheme is not { } theme)
        {
            return;
        }

        DokiThemeService.DeleteArtwork(theme);
        ArtworkStatus = "";
        OnPropertyChanged(nameof(IsDokiArtworkCached));
        _ = RefreshBackgroundImageAsync();
    }

    private async Task RefreshBackgroundImageAsync()
    {
        var version = ++_bgImageVersion;
        string? sourcePath = null;

        if (DokiThemeService.IsValidLocalImage(_customBackgroundPath))
        {
            sourcePath = _customBackgroundPath;
        }
        else if (_selectedDokiTheme is { } theme && _showDokiArtwork && DokiThemeService.IsArtworkCached(theme))
        {
            sourcePath = DokiThemeService.GetCachedArtworkPath(theme);
        }

        if (sourcePath is null)
        {
            ReplaceWindowBackground(null);
            return;
        }

        var decoded = await Task.Run(() =>
        {
            try
            {
                using var stream = File.OpenRead(sourcePath);
                return Bitmap.DecodeToWidth(stream, 1280);
            }
            catch (Exception)
            {
                // a missing or unreadable background image must not break the window
                return null;
            }
        });

        if (version != _bgImageVersion)
        {
            decoded?.Dispose();
            return;
        }

        ReplaceWindowBackground(decoded);
    }

    private void ReplaceWindowBackground(Bitmap? next)
    {
        var previous = _windowBackgroundImage;
        if (ReferenceEquals(previous, next))
        {
            return;
        }

        WindowBackgroundImage = next;
        previous?.Dispose();
    }
}
