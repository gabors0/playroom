using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace playroom.Services;

/// <summary>Replaces the running AppImage. Its mounted contents stay available until playroom closes.</summary>
[SupportedOSPlatform("linux")]
internal sealed partial class AppImageInstaller(string imagePath, HttpClient? http = null) : IUpdateInstaller
{
    internal const string AssetName = "playroom-linux-x64.AppImage";
    private bool _restart;

    internal string ImagePath => imagePath;

    internal static AppImageInstaller? Detect() => Detect(Environment.GetEnvironmentVariable("APPIMAGE"),
        Environment.GetEnvironmentVariable("APPDIR"), AppContext.BaseDirectory);

    // both variables leak into programs started from another AppImage, such as a terminal,
    // so they only count when playroom itself runs from inside the mounted folder
    internal static AppImageInstaller? Detect(string? image, string? mount, string baseDirectory)
    {
        if (!Path.IsPathFullyQualified(image ?? "") || !Path.IsPathFullyQualified(mount ?? "") ||
            !baseDirectory.StartsWith(mount!.TrimEnd('/') + "/", StringComparison.Ordinal)) return null;
        try
        {
            var file = new FileInfo(image!);
            file = file.ResolveLinkTarget(returnFinalTarget: true) as FileInfo ?? file;
            return file.Exists ? new AppImageInstaller(file.FullName) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public UpdateAsset? FindAsset(UpdateInfo update) =>
        update.Assets.FirstOrDefault(a => a.Name == AssetName) is { } asset && CanReplace() ? asset : null;

    private bool CanReplace()
    {
        var probe = Path.Combine(Path.GetDirectoryName(imagePath)!, $".playroom-{Guid.NewGuid():N}");
        try
        {
            using var file = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return File.Exists(imagePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public Task InstallAsync(UpdateAsset asset, IProgress<double>? progress, CancellationToken cancellation) =>
        UpdateDownload.SaveAsync(http ?? UpdateDownload.Client, asset, imagePath,
            File.GetUnixFileMode(imagePath) | UnixFileMode.UserExecute, progress, cancellation);

    public bool RequestRestart() => _restart = File.Exists(imagePath);

    public void LaunchIfRequested()
    {
        if (!_restart) return;
        _restart = false;
        ReleaseMount();
        try { Process.Start(new ProcessStartInfo(imagePath) { UseShellExecute = false })?.Dispose(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // the update is installed, so opening playroom by hand still works
        }
    }

    private const uint CloseRangeCloexec = 4;

    [LibraryImport("libc", EntryPoint = "close_range")]
    private static partial int CloseRange(uint first, uint last, uint flags);

    // the old AppImage stays mounted while anything holds its keep-alive pipe,
    // so don't pass open files on to the new version
    private static void ReleaseMount()
    {
        try { _ = CloseRange(3, uint.MaxValue, CloseRangeCloexec); }
        catch (EntryPointNotFoundException)
        {
            // musl lacks it, and the mount then goes away together with the new version
        }
    }
}
