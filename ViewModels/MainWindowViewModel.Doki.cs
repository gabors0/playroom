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
/// Doki Theme selection, opt-in artwork downloads, and the window background choice.
/// </summary>
public partial class MainWindowViewModel
{
    // optional test seam replacing remote Doki artwork HTTP downloads
    internal Func<DokiTheme, CancellationToken, Task>? DokiArtworkDownloader { get; set; }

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
            if (value is null && IsDokiTheme)
            {
                // the Doki list can drop its selection while filtering; the active theme stays
                OnPropertyChanged();
                return;
            }

            if (!SetProperty(ref _selectedDokiTheme, value))
            {
                return;
            }

            SaveSettings(_settings with { DokiThemeId = value?.Id ?? "" });
            if (!IsDownloadingArtwork)
            {
                _artworkStatus = "";
            }

            OnPropertyChanged(nameof(HasDokiTheme));
            OnPropertyChanged(nameof(IsDokiArtworkCached));
            OnPropertyChanged(nameof(CanDownloadDokiArtwork));
            OnPropertyChanged(nameof(ArtworkStatus));
            OnPropertyChanged(nameof(HasArtworkStatus));
            OnPropertyChanged(nameof(EffectiveAccentHex));
            if (value != null && ThemePreference != ThemePreference.Doki)
            {
                // picking a Doki theme is a theme choice
                ThemePreference = ThemePreference.Doki;
            }
            else
            {
                ApplyTheme(ThemePreference);
            }

            _ = RefreshBackgroundImageAsync();
        }
    }

    public bool HasDokiTheme => SelectedDokiTheme != null;

    private BackgroundSource _background;

    // the one image shown behind the window; Doki artwork only applies on the Doki theme
    public BackgroundSource Background
    {
        get => _background;
        set
        {
            if (!Enum.IsDefined(value) ||
                (value == BackgroundSource.DokiArtwork && !IsDokiTheme) ||
                !SetProperty(ref _background, value))
            {
                return;
            }

            SaveSettings(_settings with { Background = value });
            RefreshBackgroundSelection();
            _ = RefreshBackgroundImageAsync();
        }
    }

    // re-announces the background choice after the view toggled a radio button without changing it
    internal void RefreshBackgroundSelection()
    {
        OnPropertyChanged(nameof(IsBackgroundNone));
        OnPropertyChanged(nameof(IsBackgroundDokiArtwork));
        OnPropertyChanged(nameof(IsBackgroundImage));
    }

    public bool IsBackgroundNone => Background == BackgroundSource.None;
    public bool IsBackgroundDokiArtwork => Background == BackgroundSource.DokiArtwork;
    public bool IsBackgroundImage => Background == BackgroundSource.Image;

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

    // the Image option reuses the remembered file only while it is still a readable image
    public bool CanReuseCustomBackground => DokiThemeService.IsValidLocalImage(CustomBackgroundPath);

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
    public ICommand SetBackgroundCommand { get; private set; } = null!;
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
        if (_themePreference == ThemePreference.Doki && _selectedDokiTheme is null && DokiThemes.Count > 0)
        {
            _selectedDokiTheme = DokiThemes[0];
        }

        _background = _settings.Background == BackgroundSource.DokiArtwork && _themePreference != ThemePreference.Doki
            ? BackgroundSource.None
            : _settings.Background;
        _customBackgroundPath = DokiThemeService.IsValidLocalImage(_settings.CustomBackgroundPath)
            ? _settings.CustomBackgroundPath
            : "";
        _backgroundOpacity = double.IsFinite(_settings.BackgroundOpacity)
            ? Math.Clamp(_settings.BackgroundOpacity, 0.05, 1.0)
            : 0.30;

        SelectDokiThemeCommand = new RelayCommand<DokiTheme?>(theme => SelectedDokiTheme = theme);
        SetBackgroundCommand = new RelayCommand<BackgroundSource>(source => Background = source);
        DownloadDokiArtworkCommand = new AsyncRelayCommand(DownloadDokiArtworkAsync);
        CancelArtworkDownloadCommand = new RelayCommand(() => _artworkDownload?.Cancel());
        ClearDokiArtworkCommand = new RelayCommand(ClearDokiArtwork);
        ClearCustomBackgroundCommand = new RelayCommand(() => SetCustomBackground(null));

        RefreshDokiThemes();
        UpdateSwatchSelections();
        OnPropertyChanged(nameof(DokiThemes));
        OnPropertyChanged(nameof(SelectedDokiTheme));
        OnPropertyChanged(nameof(HasDokiTheme));
        OnPropertyChanged(nameof(Background));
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
            if (Background == BackgroundSource.Image)
            {
                Background = BackgroundSource.None;
            }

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
        Background = BackgroundSource.Image;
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
        DokiTheme[] next;
        if (search.Length == 0)
        {
            // DokiThemes is already sorted once in InitializeDoki
            next = DokiThemes as DokiTheme[] ?? DokiThemes.ToArray();
        }
        else
        {
            var selected = _selectedDokiTheme;

            bool Matches(string text) => CultureInfo.InvariantCulture.CompareInfo.IndexOf(
                text, search, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreSymbols) >= 0;

            // the selected theme always stays listed so the picker keeps showing what is applied
            next = DokiThemes
                .Where(t => ReferenceEquals(t, selected) || Matches(t.Name) || Matches(t.DisplayName) || Matches(t.Group))
                .ToArray();
        }

        if (_filteredDokiThemes.SequenceEqual(next))
        {
            return;
        }

        FilteredDokiThemes = next;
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
            if (DokiArtworkDownloader is not null)
            {
                await DokiArtworkDownloader(theme, download.Token);
            }
            else
            {
                await DokiThemeService.DownloadArtworkAsync(theme, download.Token);
            }

            if (download.IsCancellationRequested)
            {
                return;
            }

            if (ReferenceEquals(SelectedDokiTheme, theme))
            {
                Background = BackgroundSource.DokiArtwork;
                ArtworkStatus = $"{theme.Name} artwork saved.";
            }
            else
            {
                // user switched to another Doki theme while this download ran; clear stale downloading status
                ArtworkStatus = "";
            }

            OnPropertyChanged(nameof(IsDokiArtworkCached));
            await RefreshBackgroundImageAsync();
        }
        catch (OperationCanceledException)
        {
            ArtworkStatus = ReferenceEquals(SelectedDokiTheme, theme) ? "Artwork download canceled." : "";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            var message = ex is InvalidDataException
                ? ex.Message
                : "Could not download theme artwork. Check your connection and disk space.";
            ArtworkStatus = ReferenceEquals(SelectedDokiTheme, theme) ? message : "";
            ShowStatusError(message);
        }
        finally
        {
            if (ReferenceEquals(_artworkDownload, download))
            {
                _artworkDownload = null;
                if (download.IsCancellationRequested && !ReferenceEquals(SelectedDokiTheme, theme))
                {
                    ArtworkStatus = "";
                }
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

        if (_background == BackgroundSource.Image && DokiThemeService.IsValidLocalImage(_customBackgroundPath))
        {
            sourcePath = _customBackgroundPath;
        }
        else if (_background == BackgroundSource.DokiArtwork && IsDokiTheme &&
                 _selectedDokiTheme is { } theme && DokiThemeService.IsArtworkCached(theme))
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
