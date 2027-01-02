using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using playroom.Views;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Covers reading the system's window buttons and how the title bar behaves around the rest of the window.</summary>
internal static class TitleBarChecks
{
    private const string Cross = "<path d=\"M4 4 12 12M12 4 4 12\" fill=\"#111\"/>";

    internal static async Task RunAsync(DirectoryInfo directory)
    {
        CheckSvg(directory);
        CheckLayout();
        CheckDesktopFiles(directory);
        CheckIconThemes(directory);
        await CheckWindowAsync(directory);
    }

    private static string Svg(string content) => $"<svg viewBox=\"0 0 16 16\" xmlns=\"http://www.w3.org/2000/svg\">{content}</svg>";

    private static void CheckSvg(DirectoryInfo directory)
    {
        var kde = SvgGlyph.Parse("""
            <?xml version="1.0" encoding="UTF-8" standalone="no"?>
            <svg viewBox="0 0 50 50" xmlns="http://www.w3.org/2000/svg" version="1.2"><title>Qt</title><defs></defs>
            <g fill="none" stroke="black" stroke-width="1" fill-rule="evenodd">
            <g fill="none" stroke="#000000" transform="matrix(1,0,0,1,0,0)"></g>
            <g fill="none" stroke="#dcd7ba" stroke-width="1.01" transform="matrix(2.5,0,0,2.5,2.5,2.5)">
            <polyline points="5,5 13,13 " /><polyline points="13,5 5,13 " /></g></g></svg>
            """);
        Check(kde is { Layers.Count: 2, ViewBox.Width: 50 } && kde.Layers.All(l => Math.Abs(l.Stroke - 2.525) < 0.001),
            "KDE's exported button keeps its lines and scaled stroke");
        Check(SvgGlyph.Parse(Svg("<style>.a{}</style><path d=\"M8 4l-6 6z\" class=\"a\" fill=\"currentColor\"/>"))
            is { Layers: [{ Stroke: 0 }] }, "a symbolic icon is one filled shape");
        Check(SvgGlyph.Parse(Svg("<path d=\"M1 1L2 2\" style=\"fill:none;stroke:#fff;stroke-width:2px\"/>"))
            is { Layers: [{ Stroke: 2 }] }, "inline styles win over the defaults");

        string[] unusable =
        [
            Svg("<circle cx=\"8\" cy=\"8\" r=\"8\" fill=\"red\"/>" + Cross),
            Svg("<image href=\"a.png\"/>"),
            Svg("<g opacity=\"0.5\">" + Cross + "</g>"),
            Svg("<path d=\"nonsense\"/>"),
            Svg("<g transform=\"matrix(1)\">" + Cross + "</g>"),
            Svg(""),
            Svg(string.Concat(Enumerable.Repeat("<g>", 40)) + Cross + string.Concat(Enumerable.Repeat("</g>", 40))),
            "<svg viewBox=\"0 0 0 0\" xmlns=\"http://www.w3.org/2000/svg\">" + Cross + "</svg>",
            "<!DOCTYPE svg [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><svg viewBox=\"0 0 16 16\">&x;" + Cross + "</svg>",
            "not svg", "",
        ];
        for (var i = 0; i < unusable.Length; i++) Check(SvgGlyph.Parse(unusable[i]) is null, $"unusable artwork {i + 1} is skipped");

        var large = Path.Combine(directory.FullName, "large.svg");
        File.WriteAllText(large, Svg(Cross + new string(' ', 70_000)));
        Check(SvgGlyph.Load(large) is null && SvgGlyph.Load(large + ".missing") is null, "oversized and missing files are skipped");
    }

    private static void CheckLayout()
    {
        static string Text(string? layout) => WindowButtonLayout.Parse(layout) is var parsed
            ? string.Join(",", parsed.Left) + ":" + string.Join(",", parsed.Right) : "";
        Check(Text(":minimize,maximize,close") == ":Minimize,Maximize,Close", "buttons on the right");
        Check(Text("close,minimize:maximize") == "Close,Minimize:Maximize", "buttons on both sides");
        Check(Text("appmenu:close") == ":Close", "unknown buttons are left out");
        Check(Text("close:close") == "Close:", "a repeated button appears once");
        Check(Text(null) == ":Minimize,Maximize,Close" && Text("garbage") == Text(null), "a missing layout shows every button");
    }

    private static void CheckDesktopFiles(DirectoryInfo directory)
    {
        var config = directory.CreateSubdirectory("desktop-config");
        Check(LinuxDesktopSettings.ReadFiles(config.FullName) == new LinuxDesktopSettings(null, null), "no GTK settings is fine");
        File.WriteAllText(Path.Combine(config.CreateSubdirectory("gtk-3.0").FullName, "settings.ini"),
            "[Settings]\ngtk-decoration-layout=close:\ngtk-icon-theme-name=Old\n");
        File.WriteAllText(Path.Combine(config.CreateSubdirectory("gtk-4.0").FullName, "settings.ini"),
            "[Settings]\ngtk-icon-theme-name = New\nbroken line\n");
        Check(LinuxDesktopSettings.ReadFiles(config.FullName) == new LinuxDesktopSettings("close:", "New"),
            "GTK 4 settings win and GTK 3 fills the gaps");

        var assets = config.CreateSubdirectory("gtk-3.0/assets");
        foreach (var name in new[] { "close", "minimize", "maximize" })
            File.WriteAllText(Path.Combine(assets.FullName, name + "-normal.svg"), Svg(Cross));
        Check(WindowButtonShapes.FromKde(config.FullName) is null, "an incomplete KDE set is not mixed with other icons");
        File.WriteAllText(Path.Combine(assets.FullName, "maximized-normal.svg"), Svg(Cross));
        Check(WindowButtonShapes.FromKde(config.FullName) is { Source: "kde", Glyphs.Count: 4 }, "KDE's buttons are found");
    }

    private static void CheckIconThemes(DirectoryInfo directory)
    {
        var icons = directory.CreateSubdirectory("icon-themes");
        void Theme(string name, string inherits, string? content)
        {
            var folder = icons.CreateSubdirectory(name);
            File.WriteAllText(Path.Combine(folder.FullName, "index.theme"),
                $"[Icon Theme]\nInherits={inherits}\n[big]\nSize=48\n[small]\nSize=16\n");
            if (content is null) return;
            foreach (var size in new[] { "big", "small" })
            foreach (var shape in Enum.GetNames<WindowShape>())
                File.WriteAllText(Path.Combine(folder.CreateSubdirectory(size).FullName, $"window-{shape.ToLowerInvariant()}-symbolic.svg"),
                    size == "small" ? content : "wrong size");
        }

        Theme("Child", "Loop,Parent", null);
        Theme("Loop", "Child", null);
        Theme("Parent", "", Svg(Cross));
        Theme("Colorful", "", Svg("<path d=\"M0 0H9V9Z\" fill=\"red\"/>" + Cross));
        Theme("Adwaita", "", Svg(Cross));
        string? Source(string? theme) => WindowButtonShapes.FromIconTheme([icons.FullName], theme)?.Source;
        Check(Source("Child") == "icons:Parent", "icons come from the inherited theme, even when themes loop");
        Check(Source("Colorful") == "icons:Adwaita" && Source("Missing") == "icons:Adwaita" && Source("../Parent") == "icons:Adwaita",
            "unusable themes fall back to Adwaita");
        Check(WindowButtonShapes.FromIconTheme([Path.Combine(icons.FullName, "none")], null) is null, "no icon themes at all is fine");
    }

    private static async Task CheckWindowAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "title-bar.json"));
        using var vm = new MainWindowViewModel(() => { }, new BugFixChecks.TestMediaPlayer(), settings);
        var window = new MainWindow { DataContext = vm, Width = 520, Height = 440 };
        window.Show();
        try
        {
            var area = window.FindControl<ThemeVariantScope>("TitleBarArea")!;
            var bar = window.FindControl<TitleBar>("AppTitleBar")!;
            var content = window.FindControl<Grid>("MainChrome")!;
            Check(!area.IsVisible, "a window with a system title bar doesn't get a second one");
            window.UpdateLayout();
            var contentHeight = content.Bounds.Height;

            window.DrawsTitleBar = true;
            bar.ShowButtons(WindowButtonLayout.Parse("close:minimize,maximize"), WindowButtonShapes.Load(null));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(area.IsEffectivelyVisible && bar.Bounds.Height == 32 && bar.ButtonSource is not null, "the title bar is shown");
            Check(window.MinHeight == 472 && Math.Abs(content.Bounds.Height - contentHeight) < 1, "the content keeps its height");

            Button Find(string kind) => bar.GetVisualDescendants().OfType<Button>().Single(b => b.Name == kind + "WindowButton");
            double Left(Visual visual) => visual.TranslatePoint(default, window)!.Value.X;
            void Click(string kind)
            {
                Find(kind).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
            }

            Check(Left(Find("Close")) < 20 && Left(Find("Minimize")) < Left(Find("Maximize")), "buttons follow the desktop's layout");
            Check(!Find("Close").Focusable && !Find("Maximize").Focusable, "window buttons leave the keyboard to playback");

            // a long song title at the smallest width
            vm.SetLocalMode(true);
            await vm.AddLocalFilesAsync([CreateSilence(directory, name: new string('W', 120) + ".wav", seconds: 4)]);
            vm.Player.PlayPauseCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var title = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "TitleText");
            Check(title.Text == vm.WindowTitle && title.Text.StartsWith("WWW"), "the title bar shows the song");
            Check(Left(Find("Maximize")) + Find("Maximize").Bounds.Width <= window.ClientSize.Width + 0.5 &&
                  Left(title) + title.Bounds.Width <= Left(Find("Minimize")) + 0.5, "a long title leaves room for the buttons");

            var state = window.FindControl<TextBlock>("StatusPlaybackState")!;
            Check(string.IsNullOrEmpty(state.Text), "the status bar no longer repeats the song");
            vm.Player.RoomWaitingText = "Waiting for Alex";
            Dispatcher.UIThread.RunJobs();
            Check(state.Text == "Waiting for Alex" && vm.Player.NowPlayingText.StartsWith("Waiting for Alex · WWW"),
                "the status bar still says what playback waits for");
            vm.Player.RoomWaitingText = "";

            Click("Maximize");
            Check(window.WindowState == WindowState.Maximized, "maximize button maximizes");
            Click("Maximize");
            Check(window.WindowState == WindowState.Normal, "and restores");
            Click("Minimize");
            Check(window.WindowState == WindowState.Minimized, "minimize button minimizes");
            window.WindowState = WindowState.FullScreen;
            Check(!area.IsVisible, "fullscreen hides the title bar");
            window.WindowState = WindowState.Normal;
            Check(area.IsVisible, "leaving fullscreen brings it back");

            vm.ClearQueueCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Check(Find("Close").IsEffectivelyEnabled && !content.IsEffectivelyEnabled, "the window can be closed during a confirmation");
            vm.CancelClearQueueCommand.Execute(null);

            // the setting takes effect at once and is remembered
            Check(!vm.UseSystemTitleBar && window.ExtendClientAreaToDecorationsHint == vm.CanDrawTitleBar, "playroom's bar is the default");
            vm.UseSystemTitleBar = true;
            Check(!window.ExtendClientAreaToDecorationsHint && settings.Load().SystemTitleBar, "the system title bar can be chosen");
            window.DrawsTitleBar = false;
            Check(!area.IsVisible && window.MinHeight == 440, "the window returns to its old minimum");

            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.DrawsTitleBar = true;
            Click("Close");
            Check(closed, "close button closes");
        }
        finally
        {
            window.Close();
        }
    }
}
