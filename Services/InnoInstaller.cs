using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace playroom.Services;

/// <summary>Updates a copy installed by Packaging/playroom.iss by running the next version's installer.</summary>
internal sealed class InnoInstaller(string setupPath, bool allUsers, HttpClient? http = null) : IUpdateInstaller
{
    internal const string AssetName = "playroom-win-x64-setup.exe";
    // AppId from Packaging/playroom.iss with the suffix Inno Setup adds
    private const string UninstallKey =
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{0378606A-71BD-46AE-8434-68D2FC76E1EF}_is1";
    private bool _restart;

    internal bool AllUsers => allUsers;

    [SupportedOSPlatform("windows")]
    internal static InnoInstaller? Detect()
    {
        if (AppPaths.Data is not { } data) return null;
        var found = Detect(InstallFolder(Registry.CurrentUser), InstallFolder(Registry.LocalMachine),
            AppContext.BaseDirectory, Path.Combine(data, "updates", AssetName));
        found?.RemoveUsedSetup();
        return found;
    }

    // a portable copy can run on a computer that also has playroom installed, so the folder has to match
    internal static InnoInstaller? Detect(string? userFolder, string? machineFolder, string baseDirectory, string setupPath) =>
        IsSameFolder(userFolder, baseDirectory) ? new(setupPath, allUsers: false) :
        IsSameFolder(machineFolder, baseDirectory) ? new(setupPath, allUsers: true) : null;

    private static bool IsSameFolder(string? folder, string other) =>
        !string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder) &&
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(other)), StringComparison.OrdinalIgnoreCase);

    [SupportedOSPlatform("windows")]
    private static string? InstallFolder(RegistryKey hive)
    {
        try
        {
            using var key = hive.OpenSubKey(UninstallKey);
            return key?.GetValue("InstallLocation") as string;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    // the installer can't delete itself, so the version it installed does
    private void RemoveUsedSetup()
    {
        try
        {
            if (File.Exists(setupPath) && Environment.ProcessPath is { } app &&
                ReleaseVersion.TryParse(FileVersionInfo.GetVersionInfo(setupPath).ProductVersion, out var setup) &&
                ReleaseVersion.TryParse(FileVersionInfo.GetVersionInfo(app).ProductVersion, out var current) &&
                setup.CompareTo(current) <= 0) File.Delete(setupPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // it may still be closing, so the next start tries again
        }
    }

    public UpdateAsset? FindAsset(UpdateInfo update) => update.Assets.FirstOrDefault(a => a.Name == AssetName);

    public Task InstallAsync(UpdateAsset asset, IProgress<double>? progress, CancellationToken cancellation)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(setupPath)!);
        return UpdateDownload.SaveAsync(http ?? UpdateDownload.Client, asset, setupPath, null, progress, cancellation);
    }

    public bool RequestRestart() => _restart = File.Exists(setupPath);

    // shows only the progress window and any errors, then opens the new version (see [Run] in playroom.iss).
    // keeping the original scope updates the same copy; one for all users asks for an admin again
    internal ProcessStartInfo Command => new(setupPath,
        ["/SILENT", "/NOCANCEL", "/NORESTART", allUsers ? "/ALLUSERS" : "/CURRENTUSER", "/relaunch=1"])
    {
        UseShellExecute = false
    };

    public void LaunchIfRequested()
    {
        if (!_restart) return;
        _restart = false;
        try { Process.Start(Command)?.Dispose(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // the old version is untouched and offers the update again next time
        }
    }
}
