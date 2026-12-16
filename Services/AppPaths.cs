using System;
using System.IO;

namespace playroom.Services;

/// <summary>Writable locations are independent of the install and launch directories.</summary>
internal static class AppPaths
{
    // a new Linux profile may not have a data directory yet
    internal static string? Data { get; } = InProfile(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify));

    internal static string? InProfile(string? root) =>
        !string.IsNullOrEmpty(root) && Path.IsPathFullyQualified(root) ? Path.Combine(root, "playroom") : null;

    internal static string Cache
    {
        get
        {
            var folder = Data;
            if (OperatingSystem.IsLinux())
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile,
                    Environment.SpecialFolderOption.DoNotVerify);
                folder = InProfile(Environment.GetEnvironmentVariable("XDG_CACHE_HOME"))
                    ?? InProfile(Path.Combine(home, ".cache"));
            }
            return folder != null ? Path.Combine(folder, "cache")
                : throw new IOException("No user folder is available for the media cache.");
        }
    }

    // downloaded temporary media lives alongside the room chunk cache
    internal static string Downloads => Path.Combine(Cache, "downloads");
}
