using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Tmds.DBus.Protocol;

namespace playroom.Services;

/// <summary>The window button layout and icon theme chosen in the user's Linux desktop.</summary>
internal sealed record LinuxDesktopSettings(string? ButtonLayout, string? IconTheme)
{
    private const string GnomeDefaultLayout = "appmenu:close";

    public static bool IsDesktop(string name) =>
        (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "")
        .Split(':').Contains(name, StringComparer.OrdinalIgnoreCase);

    public static string ConfigFolder => Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } folder
        ? folder
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");

    // the files GTK apps read; quick, but often missing on GNOME
    public static LinuxDesktopSettings ReadFiles(string configFolder)
    {
        string? layout = null, icons = null;
        foreach (var version in new[] { "gtk-4.0", "gtk-3.0" })
        {
            try
            {
                foreach (var line in File.ReadLines(Path.Combine(configFolder, version, "settings.ini")))
                {
                    var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
                    if (parts.Length != 2 || parts[1].Length == 0) continue;
                    if (parts[0] == "gtk-decoration-layout") layout ??= parts[1];
                    if (parts[0] == "gtk-icon-theme-name") icons ??= parts[1];
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // no such file, so the next one or the portal decides
            }
        }

        return new LinuxDesktopSettings(layout, icons);
    }

    // asks the desktop portal, which knows the live settings; missing values come from the fallback
    public static async Task<LinuxDesktopSettings> ReadPortalAsync(LinuxDesktopSettings fallback)
    {
        if (string.IsNullOrWhiteSpace(DBusAddress.Session)) return fallback;
        try
        {
            using var connection = new DBusConnection(DBusAddress.Session);
            await connection.ConnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            var layout = await ReadAsync(connection, "org.gnome.desktop.wm.preferences", "button-layout").ConfigureAwait(false);
            var icons = await ReadAsync(connection, "org.gnome.desktop.interface", "icon-theme").ConfigureAwait(false);
            // other desktops report GNOME's default when they never set a layout themselves
            if (layout == GnomeDefaultLayout && !IsDesktop("GNOME")) layout = null;
            return new LinuxDesktopSettings(layout ?? fallback.ButtonLayout, icons ?? fallback.IconTheme);
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    private static async Task<string?> ReadAsync(DBusConnection connection, string section, string key)
    {
        try
        {
            MessageBuffer request;
            using (var writer = connection.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: "org.freedesktop.portal.Desktop",
                    path: "/org/freedesktop/portal/desktop",
                    @interface: "org.freedesktop.portal.Settings",
                    member: "Read",
                    signature: "ss");
                writer.WriteString(section);
                writer.WriteString(key);
                request = writer.CreateMessage();
            }

            var value = await connection.CallMethodAsync(
                request,
                static (Message message, object? _) => message.GetBodyReader().ReadVariantValue(),
                null).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            while (value.Type == VariantValueType.Variant) value = value.GetVariantValue();
            return value.Type == VariantValueType.String && value.GetString() is { Length: > 0 } text ? text : null;
        }
        catch (DBusErrorReplyException)
        {
            // this desktop doesn't have the setting
            return null;
        }
    }
}
