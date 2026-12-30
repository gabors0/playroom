using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using playroom.Views;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Regression checks for visual, layout, and functional bug fixes.</summary>
internal static class BugFixChecks
{
    public static async Task RunAsync(DirectoryInfo directory)
    {
        await CheckSettingsRadioGroupsAcrossLayoutSwitchesAsync(directory);
    }

    // bug 1: removing explicit GroupName keeps wide and compact SettingsView radio buttons independent
    private static async Task CheckSettingsRadioGroupsAcrossLayoutSwitchesAsync(DirectoryInfo directory)
    {
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "bug1-radios.json"));
        using var vm = new MainWindowViewModel(() => { }, null, settings);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            var wideTabs = window.FindControl<TabControl>("WideTabControl")!;
            var wideSettings = window.FindControl<TabItem>("WideSettingsTab")!;
            var compactTabs = window.FindControl<TabControl>("CompactTabControl")!;

            wideTabs.SelectedItem = wideSettings;
            window.UpdateLayout();

            // cross the 800px breakpoint into compact mode and back so both SettingsView trees stay attached
            window.Width = 700;
            await Until(() => compactTabs.IsEffectivelyVisible, "switched to compact settings layout");
            window.UpdateLayout();

            window.Width = 960;
            await Until(() => wideTabs.IsEffectivelyVisible, "switched back to wide settings layout");
            window.UpdateLayout();

            RadioButton FindVisibleRadio(string label) =>
                window.GetVisualDescendants().OfType<RadioButton>()
                    .Single(r => r.IsEffectivelyVisible && Equals(r.Content, label));

            vm.ThemePreference = ThemePreference.Dark;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(FindVisibleRadio("Dark").IsChecked == true &&
                  FindVisibleRadio("Light").IsChecked != true,
                "Dark theme pill remains checked after wide->compact->wide switch");

            vm.ThemePreference = ThemePreference.Doki;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(FindVisibleRadio("Doki").IsChecked == true &&
                  FindVisibleRadio("Dark").IsChecked != true,
                "Doki theme pill remains checked after switching themes");

            vm.Background = BackgroundSource.DokiArtwork;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(FindVisibleRadio("Doki artwork").IsChecked == true &&
                  FindVisibleRadio("None").IsChecked != true,
                "Doki artwork background pill remains checked across duplicated SettingsView");

            vm.Background = BackgroundSource.None;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check(FindVisibleRadio("None").IsChecked == true &&
                  FindVisibleRadio("Doki artwork").IsChecked != true,
                "None background pill remains checked across duplicated SettingsView");
        }
        finally
        {
            window.Close();
        }
    }
}
