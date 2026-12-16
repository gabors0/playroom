namespace playroom.ViewModels;

/// <summary>Character palettes in row order on the fourth sheet of listening portraits.</summary>
internal static class ReprisePresets
{
    private const string Atlas = "ListeningClubReprise";

    public static StudioPreset[] Create() =>
    [
        new("Nami", "One Piece", "#994900", "#FFB643", "#103050", "#086C9F", 0, Atlas),
        new("Yoruichi", "Bleach", "#6F35A5", "#C793FF", "#2B123A", "#7F3E9F", 1, Atlas),
        new("Rukia", "Bleach", "#244DA0", "#CAEDFF", "#171B2C", "#416CA6", 2, Atlas),
        new("Robin", "One Piece", "#743089", "#FFABDC", "#301545", "#9B4583", 3, Atlas),
        new("Chinatsu", "Blue Box", "#076289", "#73D4FF", "#112D48", "#1B689D", 4, Atlas),
        new("Hina", "Blue Box", "#A82E66", "#FF9BBE", "#401834", "#A33A60", 5, Atlas),
        new("Aira", "DAN DA DAN", "#9D4057", "#FFB1BA", "#241D43", "#99405B", 6, Atlas),
        new("Mai", "Rascal Does Not Dream of Bunny Girl Senpai", "#344C86", "#A1C2FF", "#1B1F37", "#40598E", 7, Atlas),
        new("Asuna", "Sword Art Online", "#AC2921", "#FFA38A", "#3B1615", "#AC3A1F", 8, Atlas),
        new("Kurumi", "Date A Live", "#8E1030", "#FFB84C", "#260F21", "#9B1237", 9, Atlas),
        new("Alya", "Alya Sometimes Hides Her Feelings in Russian", "#2D5AAB", "#C6D5FF", "#252D51", "#536AA3", 10, Atlas),
        new("Übel", "Frieren: Beyond Journey’s End", "#00644D", "#51E2BF", "#142737", "#096657", 11, Atlas)
    ];
}
