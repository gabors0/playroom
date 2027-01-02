using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using playroom.Services;

namespace playroom.Views;

/// <summary>A button in the title bar.</summary>
internal enum WindowButtonKind
{
    Minimize,
    Maximize,
    Close,
}

/// <summary>A drawing on a title bar button; maximize becomes restore while maximized.</summary>
internal enum WindowShape
{
    Minimize,
    Maximize,
    Restore,
    Close,
}

/// <summary>Which window buttons sit on each side of the title bar.</summary>
internal sealed record WindowButtonLayout(IReadOnlyList<WindowButtonKind> Left, IReadOnlyList<WindowButtonKind> Right)
{
    public static readonly WindowButtonLayout Default =
        new([], [WindowButtonKind.Minimize, WindowButtonKind.Maximize, WindowButtonKind.Close]);

    // reads GTK's "left:right" format, such as "close:minimize,maximize"
    public static WindowButtonLayout Parse(string? text)
    {
        var sides = text?.Split(':') ?? [];
        if (sides.Length != 2) return Default;
        var used = new HashSet<WindowButtonKind>();
        return new WindowButtonLayout(ReadSide(sides[0], used), ReadSide(sides[1], used));
    }

    private static WindowButtonKind[] ReadSide(string side, HashSet<WindowButtonKind> used) => side
        .Split(',', StringSplitOptions.TrimEntries)
        .Select(name => name switch
        {
            "minimize" => WindowButtonKind.Minimize,
            "maximize" => WindowButtonKind.Maximize,
            "close" => WindowButtonKind.Close,
            // menus, icons and spacers have no place here
            _ => (WindowButtonKind?)null,
        })
        .Where(kind => kind is { } known && used.Add(known))
        .Select(kind => kind!.Value)
        .ToArray();
}

/// <summary>Window button shapes that all come from one place, drawn at the given size.</summary>
internal sealed record WindowButtonShapes(string Source, double Size, IReadOnlyDictionary<WindowShape, WindowGlyph> Glyphs)
{
    public const string WindowsFonts = "Segoe Fluent Icons, Segoe MDL2 Assets";

    private static readonly Rect SmallBox = new(0, 0, 16, 16);

    private static WindowButtonShapes BuiltIn => new("playroom", 16, new Dictionary<WindowShape, WindowGlyph>
    {
        [WindowShape.Minimize] = Outline("M4,8 L12,8"),
        [WindowShape.Maximize] = Outline("M4,4 L12,4 L12,12 L4,12 Z"),
        [WindowShape.Restore] = Outline("M4,6 L10,6 L10,12 L4,12 Z M6,6 L6,4 L12,4 L12,10 L10,10"),
        [WindowShape.Close] = Outline("M4,4 L12,12 M12,4 L4,12"),
    });

    public static WindowButtonShapes Load(string? iconTheme)
    {
        if (OperatingSystem.IsWindows()) return FromWindowsFont() ?? BuiltIn;
        if (!OperatingSystem.IsLinux()) return BuiltIn;
        return (LinuxDesktopSettings.IsDesktop("KDE") ? FromKde(LinuxDesktopSettings.ConfigFolder) : null)
               ?? FromIconTheme(IconFolders(), iconTheme)
               ?? BuiltIn;
    }

    private static WindowButtonShapes? FromWindowsFont()
    {
        var names = WindowsFonts.Split(", ");
        if (!FontManager.Current.SystemFonts.Any(font => names.Contains(font.Name, StringComparer.OrdinalIgnoreCase))) return null;
        return new WindowButtonShapes("windows", 10, new Dictionary<WindowShape, WindowGlyph>
        {
            [WindowShape.Minimize] = new(default, [], "\uE921"),
            [WindowShape.Maximize] = new(default, [], "\uE922"),
            [WindowShape.Restore] = new(default, [], "\uE923"),
            [WindowShape.Close] = new(default, [], "\uE8BB"),
        });
    }

    // KDE draws its current window decoration into these files for GTK apps
    internal static WindowButtonShapes? FromKde(string configFolder)
    {
        var folder = Path.Combine(configFolder, "gtk-3.0", "assets");
        return Collect("kde", 20, shape => SvgGlyph.Load(Path.Combine(folder, shape switch
        {
            WindowShape.Minimize => "minimize-normal.svg",
            WindowShape.Maximize => "maximize-normal.svg",
            WindowShape.Restore => "maximized-normal.svg",
            _ => "close-normal.svg",
        })));
    }

    // follows the icon theme and the themes it builds on, ending with Adwaita
    internal static WindowButtonShapes? FromIconTheme(IReadOnlyList<string> iconFolders, string? theme)
    {
        var pending = new Queue<string>(new[] { theme ?? "", "Adwaita" }.Where(IsThemeName));
        var visited = new HashSet<string>();
        while (pending.TryDequeue(out var name))
        {
            if (!visited.Add(name)) continue;
            var folders = iconFolders.Select(folder => Path.Combine(folder, name)).Where(Directory.Exists).ToArray();
            var (sizes, parents) = ReadIndex(folders);
            var shapes = Collect("icons:" + name, 16, shape => folders
                .SelectMany(folder => sizes.Select(size => Path.Combine(folder, size, IconName(shape))))
                .Where(File.Exists)
                .Select(SvgGlyph.Load)
                .FirstOrDefault());
            if (shapes is not null) return shapes;
            // parents come before the final Adwaita fallback
            pending = new Queue<string>(parents.Where(IsThemeName).Concat(pending));
        }

        return null;
    }

    private static string IconName(WindowShape shape) => $"window-{shape.ToString().ToLowerInvariant()}-symbolic.svg";

    private static bool IsThemeName(string name) => name.Length > 0 && name is not ("." or "..") && !name.Contains('/');

    // the theme's folders with 16 px icons, and the themes it inherits from
    private static (List<string> Sizes, string[] Parents) ReadIndex(string[] themeFolders)
    {
        var sizes = new List<string>();
        string[] parents = [];
        var index = themeFolders.Select(folder => Path.Combine(folder, "index.theme")).FirstOrDefault(File.Exists);
        if (index is null) return (sizes, parents);
        try
        {
            string section = "", size = "", min = "", max = "";
            void EndSection()
            {
                var fixedSize = size == "16";
                var scales = int.TryParse(min, out var low) && int.TryParse(max, out var high) && low <= 16 && high >= 16;
                if (section != "Icon Theme" && !section.Contains("..") && (fixedSize || scales)) sizes.Add(section);
                size = min = max = "";
            }

            foreach (var line in File.ReadLines(index))
            {
                if (line.StartsWith('[') && line.TrimEnd().EndsWith(']'))
                {
                    EndSection();
                    section = line.Trim()[1..^1];
                    continue;
                }

                var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
                if (parts.Length != 2) continue;
                switch (parts[0])
                {
                    case "Inherits" when section == "Icon Theme":
                        parents = parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        break;
                    case "Size": size = parts[1]; break;
                    case "MinSize": min = parts[1]; break;
                    case "MaxSize": max = parts[1]; break;
                }
            }

            EndSection();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // an unreadable theme is skipped
        }

        return (sizes, parents);
    }

    private static string[] IconFolders()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } own ? own : Path.Combine(home, ".local", "share");
        var shared = (Environment.GetEnvironmentVariable("XDG_DATA_DIRS") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries);
        return new[] { Path.Combine(home, ".icons"), Path.Combine(data, "icons") }
            .Concat(shared.Concat(["/usr/local/share", "/usr/share"]).Select(folder => Path.Combine(folder, "icons")))
            .Distinct()
            .ToArray();
    }

    // one missing shape rejects the source, so styles never mix
    private static WindowButtonShapes? Collect(string source, double size, Func<WindowShape, WindowGlyph?> load)
    {
        var glyphs = new Dictionary<WindowShape, WindowGlyph>();
        foreach (var shape in Enum.GetValues<WindowShape>())
        {
            if (load(shape) is not { } glyph) return null;
            glyphs[shape] = glyph;
        }

        return new WindowButtonShapes(source, size, glyphs);
    }

    private static WindowGlyph Outline(string path) => new(SmallBox, [new GlyphLayer(StreamGeometry.Parse(path), 1)]);
}
