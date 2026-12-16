namespace playroom.ViewModels;

/// <summary>Color-only themes for the light and dark player layouts.</summary>
internal static class ColorPresets
{
    public static StudioPreset[] Create() =>
    [
        new("Cherry", "#AC183E", "#FF738F"),
        new("Sunset", "#B43D1A", "#FF9469"),
        new("Mocha", "#79503F", "#E7BD9B"),
        new("Solstice", "#82600A", "#FFDD63"),
        new("Lime", "#526A07", "#C1F953"),
        new("Forest", "#24643D", "#8FD186"),
        new("Aurora", "#026951", "#51EDB2"),
        new("Glacier", "#14628A", "#A3E5FF"),
        new("Cobalt", "#244ACD", "#759FFF"),
        new("Dusk", "#554A9F", "#A9ABFF"),
        new("Orchid", "#843698", "#DE94FC"),
        new("Neon", "#AC136E", "#FF70C7"),
    ];
}
