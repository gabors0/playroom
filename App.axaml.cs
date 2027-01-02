using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using playroom.Services;
using playroom.ViewModels;
using playroom.Views;

namespace playroom;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var updateInstaller = UpdateInstallers.Detect();
            var mainViewModel = new MainWindowViewModel(
                () => desktop.Shutdown(),
                new LibVlcMediaPlayer(),
                new JsonSettingsService(),
                OsMediaFactory.CreateBackend(),
                OsMediaFactory.CreateInhibitor(),
                updateInstaller);
            desktop.Exit += (_, _) =>
            {
                mainViewModel.Dispose();
                // start the updated app only after this one let go of its room and player
                updateInstaller?.LaunchIfRequested();
            };

            desktop.MainWindow = new MainWindow
            {
                DataContext = mainViewModel,
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
