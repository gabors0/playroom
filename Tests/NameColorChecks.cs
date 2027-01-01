using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using playroom.Views;
using static playroom.Tests.Program;
using Path = System.IO.Path;

namespace playroom.Tests;

/// <summary>Covers how rooms hand out name colors, how they are saved and whether they stay readable.</summary>
internal static class NameColorChecks
{
    internal static async Task RunAsync(DirectoryInfo directory)
    {
        CheckHost();
        CheckSettings(directory);
        await CheckRoomAsync(directory);
    }

    private static void CheckHost()
    {
        var room = new HostedRoom("Owner", "Colors", "");
        NameColor ColorOf(Guid id) => room.Snapshot(room.OwnerId).Members!.Single(m => m.Id == id).Color;
        Guid Join(string name, NameColor color = NameColor.Auto, Guid? ticket = null)
        {
            var id = Guid.NewGuid();
            Check(room.Join(id, new(name, "", null, RoomSession.Protocol, ticket, color)).Error is null, $"{name} joined");
            return id;
        }

        var people = Enumerable.Range(1, 7).Select(i => Join($"Person {i}")).Prepend(room.OwnerId).ToArray();
        var colors = people.Select(ColorOf).ToArray();
        Check(!colors.Contains(NameColor.Auto) && colors.Distinct().Count() == 8, "the first eight people get different colors");
        Check(Enum.IsDefined(ColorOf(Join("Ninth"))), "a ninth person shares a color");

        var chosen = Join("Chooser", NameColor.Red);
        Check(ColorOf(chosen) == NameColor.Red, "a picked color is kept even when someone else has it");
        Check(ColorOf(Join("Newer", (NameColor)42)) is not NameColor.Auto and not (NameColor)42,
            "an unknown color becomes one the room knows");

        var update = room.Apply(chosen, new(RoomAction.SetColor, Color: NameColor.Teal), _ => false);
        Check(update.Members!.Single(m => m.Id == chosen).Color == NameColor.Teal && update.Message is null,
            "changing color updates members without a chat message");
        var said = room.Apply(chosen, new(RoomAction.Chat, Text: "hi"), _ => false).Message!;
        Check(said.Color == NameColor.Teal, "the host stamps chat with the sender's color");
        room.Apply(chosen, new(RoomAction.Rename, Text: "Renamed"), _ => false);
        Check(ColorOf(chosen) == NameColor.Teal, "renaming keeps the color");

        var ticket = room.Snapshot(chosen).Welcome!.ReconnectToken;
        room.Leave(chosen, _ => false, interrupted: true);
        Check(ColorOf(Join("Renamed", ticket: ticket)) == NameColor.Teal, "reconnecting keeps an automatic color");
    }

    private static void CheckSettings(DirectoryInfo directory)
    {
        var path = Path.Combine(directory.FullName, "name-color.json");
        var settings = new JsonSettingsService(path);
        Check(settings.Load().NameColor == NameColor.Auto, "name color starts automatic");
        File.WriteAllText(path, """{"NameColor":42}""");
        Check(settings.Load().NameColor == NameColor.Auto, "an unknown saved color falls back to automatic");
        using var vm = new MainWindowViewModel(() => { }, null, settings);
        vm.SelectNameColorCommand.Execute(vm.NameColorOptions.Single(o => o.Color == NameColor.Pink));
        Check(settings.Load().NameColor == NameColor.Pink && vm.NameColorOptions.Single(o => o.IsSelected).Color == NameColor.Pink,
            "the picked color is saved and marked");
    }

    private static async Task CheckRoomAsync(DirectoryInfo directory)
    {
        using var host = new MainWindowViewModel(() => { }, null,
            new JsonSettingsService(Path.Combine(directory.FullName, "name-color-host.json")));
        using var guest = new MainWindowViewModel(() => { }, null,
            new JsonSettingsService(Path.Combine(directory.FullName, "name-color-guest.json")));
        host.UserName = "Owner";
        host.NameColor = NameColor.Purple;
        guest.UserName = "Friend";
        var window = new MainWindow { DataContext = host, Width = 960, Height = 560 };
        window.Show();
        try
        {
            host.CreateRoomCommand.Execute(null);
            guest.JoinCodeDraft = host.CurrentRoom!.JoinCode;
            await ((IAsyncRelayCommand)guest.JoinWithCodeCommand).ExecuteAsync(null);
            await Until(() => host.CurrentRoom.Members.Count == 2, "friend joined");
            Check(guest.CurrentRoom!.Members.Single(m => !m.IsLocal).Color == NameColor.Purple, "the host's picked color reaches guests");
            Check(guest.NameColor == NameColor.Auto && guest.ShownNameColor is not NameColor.Auto and not NameColor.Purple,
                "an automatic pick differs from the host and shows next to the username");

            guest.NameColor = NameColor.Green;
            await Until(() => host.CurrentRoom.Members.Single(m => !m.IsLocal).Color == NameColor.Green &&
                              guest.ShownNameColor == NameColor.Green, "a new color reaches everyone live");
            guest.ChatDraft = "hello";
            guest.SendChatMessageCommand.Execute(null);
            await Until(() => host.ChatMessages.Any(m => m is { Body: "hello", Color: NameColor.Green }), "chat shows the sender's color");
            Check(host.ChatMessages.Where(m => m.IsSystem).All(m => m.Color == NameColor.Auto), "system messages stay neutral");

            CheckReadable(host, window);
            CheckPicker(host, window);
        }
        finally
        {
            guest.LeaveRoomCommand.Execute(null);
            host.LeaveRoomCommand.Execute(null);
            window.Close();
        }
    }

    private static Color Shade(Control control, string key) =>
        control.TryFindResource(key, control.ActualThemeVariant, out var value) && value is ISolidColorBrush brush
            ? brush.Color
            : throw new InvalidOperationException($"{key} is missing");

    private static void CheckReadable(MainWindowViewModel vm, MainWindow window)
    {
        void CheckTheme(string theme)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var back = Shade(window, "SemiColorBackground0");
            foreach (var color in NameColors.All.Where(c => c != NameColor.Auto))
            {
                var ratio = ThemeAccentResolver.ContrastRatio(Shade(window, NameColorBrush.ResourceKey(color)), back);
                Check(ratio >= 4.5, $"{theme}: {color} names are readable ({ratio:F1})");
                Check(ThemeAccentResolver.ContrastRatio(Shade(window, NameColorBrush.ResourceKey(color, onDark: true)),
                    Color.Parse("#121212")) >= 4.5, $"{theme}: {color} names are readable over video");
            }

            var name = window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text?.StartsWith("Friend") == true &&
                t.IsEffectivelyVisible);
            Check((name.Foreground as ISolidColorBrush)?.Color == Shade(window, NameColorBrush.ResourceKey(NameColor.Green)),
                $"{theme}: the member list uses the name color");
        }

        foreach (var theme in new[] { ThemePreference.Light, ThemePreference.Dark, ThemePreference.Black })
        {
            vm.ThemePreference = theme;
            CheckTheme(theme.ToString());
        }

        foreach (var doki in new[] { vm.DokiThemes.First(t => t.Dark), vm.DokiThemes.First(t => !t.Dark) })
        {
            vm.SelectedDokiTheme = doki;
            CheckTheme(doki.Name);
        }

        vm.SelectedDokiTheme = null;
        vm.ThemePreference = ThemePreference.Light;
    }

    private static void CheckPicker(MainWindowViewModel vm, MainWindow window)
    {
        window.FindControl<TabControl>("WideTabControl")!.SelectedItem = window.FindControl<TabItem>("WideSettingsTab");
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var button = window.GetVisualDescendants().OfType<Button>().First(b => b.Name == "NameColorButton" && b.IsEffectivelyVisible);
        var box = button.GetVisualParent()!.GetVisualDescendants().OfType<TextBox>().First();
        var gap = button.TranslatePoint(default, window)!.Value.X - box.TranslatePoint(new Point(box.Bounds.Width, 0), window)!.Value.X;
        Check(gap is >= 0 and < 24, $"the color picker sits right next to the username ({gap:F0}px)");

        button.Flyout!.ShowAt(button);
        Dispatcher.UIThread.RunJobs();
        var list = (ItemsControl)((Flyout)button.Flyout).Content!;
        list.UpdateLayout();
        var circles = list.GetVisualDescendants().OfType<Button>().ToArray();
        Check(circles.Length == NameColors.All.Length, "the picker offers every color and automatic");
        var orange = circles.Single(c => c.DataContext is NameColorOption { Color: NameColor.Orange });
        Check(orange.Command?.CanExecute(orange.CommandParameter) == true, "picker circles are bound");
        orange.Command!.Execute(orange.CommandParameter);
        Dispatcher.UIThread.RunJobs();
        Check(vm.CurrentRoom!.LocalMember!.Color == NameColor.Orange &&
              (button.GetVisualDescendants().OfType<Ellipse>().First().Fill as ISolidColorBrush)?.Color ==
              Shade(window, NameColorBrush.ResourceKey(NameColor.Orange)), "picking a circle recolors the button and the name");
        button.Flyout.Hide();
    }
}
