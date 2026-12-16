namespace playroom.ViewModels;

/// <summary>Character palettes in row order on the third sheet of listening portraits.</summary>
internal static class FinalePresets
{
    private const string Atlas = "ListeningClubFinale";

    public static StudioPreset[] Create() =>
    [
        new("Orihime", "Bleach", "#9E4306", "#FFA96C", "#0C335C", "#4472A2", 0, Atlas),
        new("Roxy", "Mushoku Tensei", "#2D5AAE", "#A7CFFF", "#232851", "#3662AA", 1, Atlas),
        new("Eris", "Mushoku Tensei", "#BA1A26", "#FF877A", "#3B1316", "#BD2826", 2, Atlas),
        new("Coco", "Witch Hat Atelier", "#266749", "#B6E9A3", "#1D3430", "#507044", 3, Atlas),
        new("Mahiru", "The Angel Next Door Spoils Me Rotten", "#855600", "#FFE5A8", "#3A2927", "#955C20", 4, Atlas),
        new("Nene", "Toilet-Bound Hanako-kun", "#14665C", "#93F4D6", "#441633", "#267467", 5, Atlas),
        new("Oguri", "Umamusume: Cinderella Gray", "#4F3E9F", "#C6C8FF", "#212138", "#554197", 6, Atlas),
        new("Anya", "SPY × FAMILY", "#A83561", "#FFAAC9", "#16372F", "#A13C74", 7, Atlas),
        new("Miku", "Hatsune Miku: Colorful Stage!", "#00675F", "#48EADA", "#092838", "#087774", 8, Atlas),
        new("Bocchi", "Bocchi the Rock!", "#AA246C", "#FFA8D6", "#293560", "#A34774", 9, Atlas),
        new("Kana", "Oshi no Ko", "#991B42", "#FF879E", "#1D203E", "#A3193B", 10, Atlas),
        new("Yui", "K-ON!", "#835100", "#FFE064", "#1D2E4C", "#946331", 11, Atlas)
    ];
}
