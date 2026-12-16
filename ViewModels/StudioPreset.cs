using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace playroom.ViewModels;

/// <summary>A palette and an optional still portrait in the bundled fan illustration.</summary>
public sealed record StudioPreset(string Name, string Series, string Accent, string Bright,
    string Ink, string Glow, int Cell = -1, string Atlas = "ListeningClub")
{
    // Each page contains four independent portraits. Centre gaps vary between drawings.
    private static readonly Dictionary<string, Lazy<Bitmap>> Sheets = new();

    private CroppedBitmap CropPortrait()
    {
        var name = Atlas + (Cell / 4 + 1);
        if (!Sheets.TryGetValue(name, out var sheet))
        {
            Sheets[name] = sheet = new Lazy<Bitmap>(() =>
            {
                using var stream = AssetLoader.Open(new Uri($"avares://playroom/Assets/{name}.png"));
                return new Bitmap(stream);
            });
        }

        var width = sheet.Value.PixelSize.Width / 2;
        var bottom = Cell % 4 >= 2;
        var (top, height) = name switch
        {
            "ListeningClub1" => bottom ? (613, 635) : (0, 613),
            "ListeningClub2" => bottom ? (632, 613) : (0, 613),
            "ListeningClub3" => bottom ? (632, 613) : (6, 613),
            "ListeningClubReprise1" => bottom ? (631, 623) : (0, 625),
            "ListeningClubReprise2" => bottom ? (631, 623) : (0, 625),
            _ => (bottom ? 627 : 0, 627)
        };
        return new CroppedBitmap(sheet.Value, new PixelRect(Cell % 2 * width, top, width, height));
    }

    public IBrush Swatch { get; } = new LinearGradientBrush
    {
        StartPoint = RelativePoint.TopLeft,
        EndPoint = RelativePoint.BottomRight,
        GradientStops = new GradientStops
        {
            new(Color.Parse(Ink), 0), new(Color.Parse(Glow), .6), new(Color.Parse(Bright), 1)
        }
    };
    private CroppedBitmap? _portrait;
    public IImage? Portrait => Cell < 0 ? null : _portrait ??= CropPortrait();
}

/// <summary>Local appearance preferences. The selected character never enters a room message.</summary>
public partial class MainWindowViewModel
{
    public StudioPreset[] Presets { get; } =
    [
#if CHARACTER_THEMES
        new("Rem", "Re:ZERO", "#335CD6", "#85B3FF", "#10235B", "#4875DA", 0),
        new("Ram", "Re:ZERO", "#B83970", "#FF9FC7", "#521834", "#BB537B", 1),
        new("Zero Two", "Darling in the Franxx", "#C5374C", "#FF8594", "#49102B", "#C1424C", 2),
        new("Kagome", "Inuyasha", "#117057", "#70DDB8", "#0A3735", "#348763", 3),
        new("Monika", "Doki Doki Literature Club!", "#22773C", "#96DB8A", "#173C33", "#538E56", 4),
        new("Sayori", "Doki Doki Literature Club!", "#BB482E", "#FFAE95", "#61223B", "#E77756", 5),
        new("Yuri", "Doki Doki Literature Club!", "#7344BF", "#BF9CF9", "#30194E", "#8857BE", 6),
        new("Natsuki", "Doki Doki Literature Club!", "#BE2E87", "#FF94DB", "#59183C", "#D24C96", 7),
        new("Frieren", "Beyond Journey’s End", "#137078", "#8CE0DE", "#183B52", "#529CA5", 8),
        new("Maomao", "The Apothecary Diaries", "#0E7457", "#85E6AF", "#09342C", "#258561", 9),
        new("Momo", "DAN DA DAN", "#C53A53", "#FF8D9F", "#421C40", "#C14363", 10),
        new("Emilia", "Re:ZERO", "#7751C9", "#C4AAFF", "#372566", "#9674DB", 11),
        .. EncorePresets.Create(),
        .. FinalePresets.Create(),
        .. ReprisePresets.Create(),
#endif
        new("Iris", "Velvet violet", "#6646D7", "#BDABFF", "#25165B", "#7251CF"),
        new("Lagoon", "Ocean blue", "#006E82", "#57D7E8", "#072F50", "#1485A1"),
        new("Amber", "Golden hour", "#AC5209", "#FFBE6C", "#522236", "#D58025"),
        new("Graphite", "Monochrome", "#384659", "#C3CEDE", "#171B28", "#525F77"),
        .. ColorPresets.Create()
    ];

    public bool HasCharacterThemes => Presets[0].Cell >= 0;
    public string ThemeSearchHint => HasCharacterThemes ? "Search by name or series" : "Search colors";

    private StudioPreset _preset = null!;
    private bool _showCharacter;
    private bool _themesOpen;
    private bool _colorGallery;
    private string _themeFilter = "";
    public StudioPreset[] GalleryItems { get; private set; } = [];

    public StudioPreset? GallerySelection
    {
        get => GalleryItems.Contains(Preset) ? Preset : null;
        set
        {
            if (value != null && GalleryItems.Contains(value)) Preset = value;
        }
    }

    private void RefreshGallery()
    {
        var search = ThemeFilter.Trim();
        bool Matches(string text) => CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, search,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreSymbols) >= 0;
        // Keep the active palette when the list is hidden or filtered.
        GalleryItems = ThemesOpen ? Presets.Where(p => (p.Cell < 0) == ColorGallery &&
            (Matches(p.Name) || Matches(p.Series))).ToArray() : [];
        OnPropertyChanged(nameof(GalleryItems));
        OnPropertyChanged(nameof(GallerySelection));
    }

    public string ThemeFilter
    {
        get => _themeFilter;
        set
        {
            if (!SetProperty(ref _themeFilter, value)) return;
            RefreshGallery();
        }
    }

    public bool ColorGallery
    {
        get => _colorGallery;
        set
        {
            if (!SetProperty(ref _colorGallery, value || !HasCharacterThemes)) return;
            SetProperty(ref _themeFilter, "", nameof(ThemeFilter));
            RefreshGallery();
        }
    }

    public StudioPreset Preset
    {
        get => _preset;
        set
        {
            if (value == null || !SetProperty(ref _preset, value)) return;
            SaveSettings(_settings with { Preset = value.Name });
            OnPropertyChanged(nameof(GallerySelection));
            OnPropertyChanged(nameof(ShowPortrait));
        }
    }

    public bool ShowCharacter
    {
        get => _showCharacter;
        set
        {
            if (!SetProperty(ref _showCharacter, value)) return;
            SaveSettings(_settings with { ShowCharacter = value });
            OnPropertyChanged(nameof(ShowPortrait));
        }
    }

    public bool ShowPortrait => ShowCharacter && Preset.Cell >= 0;
    public bool ThemesOpen
    {
        get => _themesOpen;
        set
        {
            if (value)
            {
                ThemeFilter = "";
                ColorGallery = Preset.Cell < 0;
            }
            if (!SetProperty(ref _themesOpen, value)) return;
            RefreshGallery();
        }
    }
}
