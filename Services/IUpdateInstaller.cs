using System;
using System.Threading;
using System.Threading.Tasks;

namespace playroom.Services;

/// <summary>Updates one kind of install in place. Installs without one link to the release page instead.</summary>
internal interface IUpdateInstaller
{
    // the release file for this install, or null when it can't be updated from inside the app
    UpdateAsset? FindAsset(UpdateInfo update);

    // downloads and verifies the file, reporting whole percents, and leaves the current install alone on failure.
    // a restart finishes the update where the platform can't replace a running app
    Task InstallAsync(UpdateAsset asset, IProgress<double>? progress, CancellationToken cancellation);

    // asks for the new version to start once this one closes, or returns false when it can't be found
    bool RequestRestart();

    // called last while the app closes
    void LaunchIfRequested();
}

/// <summary>Picks the installer matching how this copy of playroom was installed.</summary>
internal static class UpdateInstallers
{
    internal static IUpdateInstaller? Detect() =>
        OperatingSystem.IsLinux() ? AppImageInstaller.Detect() :
        OperatingSystem.IsWindows() ? InnoInstaller.Detect() : null;
}
