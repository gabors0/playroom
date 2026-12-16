namespace playroom.ViewModels;

/// <summary>Color-only themes for the light and dark player layouts.</summary>
internal static class ColorPresets
{
    public static StudioPreset[] Create() =>
    [
        new("Cherry", "Black cherry and ruby", "#AC183E", "#FF738F", "#3F1029", "#A92040"),
        new("Sunset", "Plum and tangerine", "#B43D1A", "#FF9469", "#441E51", "#BD4929"),
        new("Mocha", "Espresso and oat milk", "#79503F", "#E7BD9B", "#342123", "#8C5942"),
        new("Solstice", "Midnight teal and honey", "#82600A", "#FFDD63", "#0E343E", "#926515"),
        new("Lime", "Charcoal and electric lime", "#526A07", "#C1F953", "#283425", "#557508"),
        new("Forest", "Pine and fern", "#24643D", "#8FD186", "#0D3229", "#3D7547"),
        new("Aurora", "Indigo and mint", "#026951", "#51EDB2", "#1F2151", "#087760"),
        new("Glacier", "Alpine blue and ice", "#14628A", "#A3E5FF", "#122D4D", "#3F679F"),
        new("Cobalt", "Deep navy and cobalt", "#244ACD", "#759FFF", "#111B43", "#274FDE"),
        new("Dusk", "Twilight and dusty rose", "#554A9F", "#A9ABFF", "#25204F", "#A04F6E"),
        new("Orchid", "Mulberry and lilac", "#843698", "#DE94FC", "#371844", "#844399"),
        new("Neon", "Ultraviolet and hot pink", "#AC136E", "#FF70C7", "#1A195F", "#B81C79"),
    ];
}
