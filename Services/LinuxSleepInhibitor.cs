using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Tmds.DBus.Protocol;

namespace playroom.Services;

/// <summary>
/// Inhibits Linux display screensaver during video playback and system suspend during audio playback
/// via freedesktop ScreenSaver, PowerManagement, and XDG Desktop Portal D-Bus interfaces.
/// </summary>
internal sealed class LinuxSleepInhibitor : ISleepInhibitor
{
    private const string ScreenSaverBus = "org.freedesktop.ScreenSaver";
    private const string ScreenSaverPath = "/org/freedesktop/ScreenSaver";
    private const string ScreenSaverInterface = "org.freedesktop.ScreenSaver";

    private const string PowerBus = "org.freedesktop.PowerManagement.Inhibit";
    private const string PowerPath = "/org/freedesktop/PowerManagement/Inhibit";
    private const string PowerInterface = "org.freedesktop.PowerManagement.Inhibit";

    private const string PortalBus = "org.freedesktop.portal.Desktop";
    private const string PortalPath = "/org/freedesktop/portal/desktop";
    private const string PortalInhibitInterface = "org.freedesktop.portal.Inhibit";
    private const string PortalRequestInterface = "org.freedesktop.portal.Request";

    // XDG Inhibit Portal flags: 4 = Suspend, 8 = Idle
    private const uint PortalFlagSuspend = 4;
    private const uint PortalFlagIdle = 8;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeSpan _disposeWaitTimeout;
    private DBusConnection? _connection;
    private SleepInhibitMode _desiredMode = SleepInhibitMode.None;
    private SleepInhibitMode _appliedMode = SleepInhibitMode.None;
    private string? _activeBus;
    private string? _activePath;
    private string? _activeInterface;
    private uint? _activeCookie;
    private string? _activePortalHandle;
    private bool _disposed;

    public LinuxSleepInhibitor()
        : this(TimeSpan.FromSeconds(1))
    {
    }

    internal LinuxSleepInhibitor(TimeSpan disposeWaitTimeout)
    {
        _disposeWaitTimeout = disposeWaitTimeout;
    }

    internal SemaphoreSlim GateForTest => _gate;

    public void SetMode(SleepInhibitMode mode)
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        _desiredMode = mode;
        _ = Task.Run(SyncAsync);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, true))
        {
            return;
        }

        _desiredMode = SleepInhibitMode.None;
        var acquired = false;
        try
        {
            acquired = _gate.Wait(_disposeWaitTimeout);
            if (acquired)
            {
                try
                {
                    ReleaseActiveAsync().GetAwaiter().GetResult();
                    Interlocked.Exchange(ref _connection, null)?.Dispose();
                }
                finally
                {
                    _gate.Release();
                }
            }
            else
            {
                // SyncAsync still holds _gate (e.g. slow D-Bus call); close the connection without releasing a semaphore we do not own
                Interlocked.Exchange(ref _connection, null)?.Dispose();
            }
        }
        catch (Exception)
        {
            // closing the D-Bus connection also releases all active inhibitions
            try
            {
                Interlocked.Exchange(ref _connection, null)?.Dispose();
            }
            catch (Exception)
            {
            }
        }
        finally
        {
            if (acquired)
            {
                _gate.Dispose();
            }
        }
    }

    private async Task SyncAsync()
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            while (!Volatile.Read(ref _disposed))
            {
                var target = _desiredMode;
                if (target == _appliedMode)
                {
                    return;
                }

                await ReleaseActiveAsync().ConfigureAwait(false);
                _appliedMode = SleepInhibitMode.None;

                if (target == SleepInhibitMode.None || Volatile.Read(ref _disposed))
                {
                    return;
                }

                var connection = await EnsureConnectionAsync().ConfigureAwait(false);
                if (connection is null)
                {
                    _appliedMode = target;
                    return;
                }

                if (target == SleepInhibitMode.Video)
                {
                    var acquired =
                        await TryAcquireCookieAsync(connection, ScreenSaverBus, ScreenSaverPath, ScreenSaverInterface, "Playing video").ConfigureAwait(false) ||
                        await TryAcquirePortalAsync(connection, PortalFlagIdle | PortalFlagSuspend, "Playing video").ConfigureAwait(false);
                    _ = acquired;
                }
                else if (target == SleepInhibitMode.Audio)
                {
                    var acquired =
                        await TryAcquireCookieAsync(connection, PowerBus, PowerPath, PowerInterface, "Playing audio").ConfigureAwait(false) ||
                        await TryAcquirePortalAsync(connection, PortalFlagSuspend, "Playing audio").ConfigureAwait(false);
                    _ = acquired;
                }

                _appliedMode = target;
            }

            if (Volatile.Read(ref _disposed))
            {
                await ReleaseActiveAsync().ConfigureAwait(false);
                Interlocked.Exchange(ref _connection, null)?.Dispose();
            }
        }
        catch (Exception)
        {
            // sleep inhibition is best-effort and must never interrupt playback
        }
        finally
        {
            try
            {
                _gate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task<DBusConnection?> EnsureConnectionAsync()
    {
        if (Volatile.Read(ref _disposed))
        {
            return null;
        }

        if (_connection is { } existing)
        {
            return existing;
        }

        var address = DBusAddress.Session;
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        try
        {
            var connection = new DBusConnection(address);
            await connection.ConnectAsync().ConfigureAwait(false);
            if (Volatile.Read(ref _disposed))
            {
                connection.Dispose();
                return null;
            }

            Interlocked.Exchange(ref _connection, connection)?.Dispose();
            return connection;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<bool> TryAcquireCookieAsync(
        DBusConnection connection,
        string bus,
        string path,
        string iface,
        string reason)
    {
        try
        {
            MessageBuffer request;
            using (var writer = connection.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: bus,
                    path: path,
                    @interface: iface,
                    member: "Inhibit",
                    signature: "ss");
                writer.WriteString("playroom");
                writer.WriteString(reason);
                request = writer.CreateMessage();
            }

            var cookie = await connection.CallMethodAsync(
                request,
                static (Message message, object? _) => message.GetBodyReader().ReadUInt32(),
                null).ConfigureAwait(false);

            _activeBus = bus;
            _activePath = path;
            _activeInterface = iface;
            _activeCookie = cookie;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<bool> TryAcquirePortalAsync(DBusConnection connection, uint flags, string reason)
    {
        try
        {
            MessageBuffer request;
            using (var writer = connection.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: PortalBus,
                    path: PortalPath,
                    @interface: PortalInhibitInterface,
                    member: "Inhibit",
                    signature: "sua{sv}");
                writer.WriteString(string.Empty);
                writer.WriteUInt32(flags);
                writer.WriteDictionary(new Dictionary<string, VariantValue>
                {
                    ["reason"] = reason,
                });
                request = writer.CreateMessage();
            }

            var handle = await connection.CallMethodAsync(
                request,
                static (Message message, object? _) => message.GetBodyReader().ReadObjectPathAsString(),
                null).ConfigureAwait(false);

            _activePortalHandle = handle;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task ReleaseActiveAsync()
    {
        var connection = _connection;
        var cookie = _activeCookie;
        var bus = _activeBus;
        var path = _activePath;
        var iface = _activeInterface;
        var portalHandle = _activePortalHandle;

        _activeCookie = null;
        _activeBus = null;
        _activePath = null;
        _activeInterface = null;
        _activePortalHandle = null;

        if (connection is null)
        {
            return;
        }

        if (cookie.HasValue && bus is not null && path is not null && iface is not null)
        {
            try
            {
                MessageBuffer request;
                using (var writer = connection.GetMessageWriter())
                {
                    writer.WriteMethodCallHeader(
                        destination: bus,
                        path: path,
                        @interface: iface,
                        member: "UnInhibit",
                        signature: "u");
                    writer.WriteUInt32(cookie.Value);
                    request = writer.CreateMessage();
                }

                await connection.CallMethodAsync(request).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        if (!string.IsNullOrEmpty(portalHandle))
        {
            try
            {
                MessageBuffer request;
                using (var writer = connection.GetMessageWriter())
                {
                    writer.WriteMethodCallHeader(
                        destination: PortalBus,
                        path: portalHandle,
                        @interface: PortalRequestInterface,
                        member: "Close");
                    request = writer.CreateMessage();
                }

                await connection.CallMethodAsync(request).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }
}
