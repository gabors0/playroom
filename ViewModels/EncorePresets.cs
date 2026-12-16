namespace playroom.ViewModels;

/// <summary>Character palettes in row order on the second sheet of listening portraits.</summary>
internal static class EncorePresets
{
    private const string Atlas = "ListeningClubEncore";

    public static StudioPreset[] Create() =>
    [
        new("Marin", "My Dress-Up Darling", "#A63647", "#FFB48C", "#51213A", "#AD484B", 0, Atlas),
        new("Yor", "SPY × FAMILY", "#A71936", "#FFD081", "#340F27", "#AC1737", 1, Atlas),
        new("Fern", "Frieren: Beyond Journey’s End", "#71409B", "#DAADFF", "#281735", "#714389", 2, Atlas),
        new("Ai", "Oshi no Ko", "#AF1477", "#FF9CDE", "#25104E", "#A42C90", 3, Atlas),
        new("Nezuko", "Demon Slayer", "#AA3554", "#FFAEC5", "#3B202C", "#397157", 4, Atlas),
        new("Shinobu", "Demon Slayer", "#5851AB", "#A9FFE6", "#211943", "#6458AB", 5, Atlas),
        new("Ochaco", "My Hero Academia", "#9E3D66", "#FFB6DA", "#39212A", "#A54F75", 6, Atlas),
        new("Nobara", "Jujutsu Kaisen", "#9B4210", "#FFA869", "#102039", "#AD5329", 7, Atlas),
        new("Kaoruko", "The Fragrant Flower Blooms with Dignity", "#285C90", "#A3D5FF", "#162745", "#446A97", 8, Atlas),
        new("Holo", "Spice and Wolf", "#88441B", "#FFCB85", "#391723", "#9A552D", 9, Atlas),
        new("Makima", "Chainsaw Man", "#A62C20", "#FF997C", "#351723", "#AE422E", 10, Atlas),
        new("Violet", "Violet Evergarden", "#194EB5", "#95BCFF", "#102552", "#156D6D", 11, Atlas)
    ];
}
