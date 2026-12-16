using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Tmds.DBus.Protocol;

namespace playroom.Services;

/// <summary>
/// Exposes playroom over Linux D-Bus using the MPRIS 2.2 specification
/// (org.mpris.MediaPlayer2 and org.mpris.MediaPlayer2.Player).
/// </summary>
internal sealed class LinuxMprisBackend : IOsMediaBackend, IPathMethodHandler
{
    private const string ObjectPathValue = "/org/mpris/MediaPlayer2";
    private const string TrackIdPrefix = "/org/mpris/MediaPlayer2/track/";
    private const string NoTrackPath = "/org/mpris/MediaPlayer2/TrackList/NoTrack";
    private const string PrimaryBusName = "org.mpris.MediaPlayer2.playroom";
    private const string RootInterface = "org.mpris.MediaPlayer2";
    private const string PlayerInterface = "org.mpris.MediaPlayer2.Player";
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    private const string IntrospectableInterface = "org.freedesktop.DBus.Introspectable";
    private const string PeerInterface = "org.freedesktop.DBus.Peer";

    private const string IntrospectionXml = """
        <!DOCTYPE node PUBLIC "-//freedesktop//DTD D-BUS Object Introspection 1.0//EN"
         "http://www.freedesktop.org/standards/dbus/1.0/introspect.dtd">
        <node name="/org/mpris/MediaPlayer2">
          <interface name="org.freedesktop.DBus.Introspectable">
            <method name="Introspect">
              <arg name="xml_data" type="s" direction="out"/>
            </method>
          </interface>
          <interface name="org.freedesktop.DBus.Properties">
            <method name="Get">
              <arg name="interface_name" type="s" direction="in"/>
              <arg name="property_name" type="s" direction="in"/>
              <arg name="value" type="v" direction="out"/>
            </method>
            <method name="GetAll">
              <arg name="interface_name" type="s" direction="in"/>
              <arg name="properties" type="a{sv}" direction="out"/>
            </method>
            <method name="Set">
              <arg name="interface_name" type="s" direction="in"/>
              <arg name="property_name" type="s" direction="in"/>
              <arg name="value" type="v" direction="in"/>
            </method>
            <signal name="PropertiesChanged">
              <arg name="interface_name" type="s"/>
              <arg name="changed_properties" type="a{sv}"/>
              <arg name="invalidated_properties" type="as"/>
            </signal>
          </interface>
          <interface name="org.mpris.MediaPlayer2">
            <method name="Raise"/>
            <method name="Quit"/>
            <property name="CanQuit" type="b" access="read"/>
            <property name="CanRaise" type="b" access="read"/>
            <property name="CanSetFullscreen" type="b" access="read"/>
            <property name="Fullscreen" type="b" access="readwrite"/>
            <property name="HasTrackList" type="b" access="read"/>
            <property name="Identity" type="s" access="read"/>
            <property name="DesktopEntry" type="s" access="read"/>
            <property name="SupportedUriSchemes" type="as" access="read"/>
            <property name="SupportedMimeTypes" type="as" access="read"/>
          </interface>
          <interface name="org.mpris.MediaPlayer2.Player">
            <method name="Next"/>
            <method name="Previous"/>
            <method name="Pause"/>
            <method name="PlayPause"/>
            <method name="Stop"/>
            <method name="Play"/>
            <method name="Seek">
              <arg name="Offset" type="x" direction="in"/>
            </method>
            <method name="SetPosition">
              <arg name="TrackId" type="o" direction="in"/>
              <arg name="Position" type="x" direction="in"/>
            </method>
            <method name="OpenUri">
              <arg name="Uri" type="s" direction="in"/>
            </method>
            <signal name="Seeked">
              <arg name="Position" type="x"/>
            </signal>
            <property name="PlaybackStatus" type="s" access="read"/>
            <property name="Rate" type="d" access="readwrite"/>
            <property name="Metadata" type="a{sv}" access="read"/>
            <property name="Volume" type="d" access="readwrite"/>
            <property name="Position" type="x" access="read"/>
            <property name="MinimumRate" type="d" access="read"/>
            <property name="MaximumRate" type="d" access="read"/>
            <property name="CanGoNext" type="b" access="read"/>
            <property name="CanGoPrevious" type="b" access="read"/>
            <property name="CanPlay" type="b" access="read"/>
            <property name="CanPause" type="b" access="read"/>
            <property name="CanSeek" type="b" access="read"/>
            <property name="CanControl" type="b" access="read"/>
          </interface>
        </node>
        """;

    private readonly object _gate = new();
    private readonly string? _busNameOverride;
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private IOsMediaCommandHandler? _handler;
    private DBusConnection? _connection;
    private OsMediaSnapshot _snapshot = OsMediaSnapshot.Empty;
    private OsMediaSnapshot? _lastEmitted;
    private string? _artFilePath;
    private string? _artUrl;
    private int _artRevision = -1;
    private bool _disposed;

    public LinuxMprisBackend(string? busNameOverride = null)
    {
        _busNameOverride = busNameOverride;
    }

    public string Path => ObjectPathValue;
    public bool HandlesChildPaths => false;
    public bool IsActive { get; private set; }
    internal string? BusName { get; private set; }
    internal Task<bool> ReadyTask => _ready.Task;

    public void Start(IOsMediaCommandHandler handler, nint windowHandle)
    {
        lock (_gate)
        {
            if (_disposed || _handler is not null)
            {
                return;
            }

            _handler = handler;
        }

        _ = Task.Run(ConnectAsync);
    }

    public void Update(OsMediaSnapshot snapshot)
    {
        DBusConnection? connection;
        OsMediaSnapshot? previous;
        string? artUrl;
        string? oldArtToDelete = null;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            previous = _lastEmitted;
            _snapshot = snapshot;

            if (snapshot.ArtworkRevision != _artRevision)
            {
                oldArtToDelete = _artFilePath;
                _artFilePath = WriteArtworkFile(snapshot.ArtworkBytes, snapshot.ArtworkMimeType, snapshot.ArtworkRevision);
                _artUrl = _artFilePath is not null ? new Uri(_artFilePath).AbsoluteUri : null;
                _artRevision = snapshot.ArtworkRevision;
            }

            artUrl = _artUrl;
            connection = _connection;
            if (connection is not null && IsActive)
            {
                _lastEmitted = snapshot;
            }
        }

        DeleteFileQuietly(oldArtToDelete);

        if (connection is null || !IsActive)
        {
            return;
        }

        EmitChangedProperties(connection, previous, snapshot, artUrl);
    }

    public void NotifySeeked(TimeSpan position)
    {
        DBusConnection? connection;
        lock (_gate)
        {
            if (_disposed || !IsActive)
            {
                return;
            }

            connection = _connection;
        }

        if (connection is null)
        {
            return;
        }

        try
        {
            var microseconds = Math.Max(0L, (long)Math.Round(position.TotalMicroseconds));
            using var writer = connection.GetMessageWriter();
            writer.WriteSignalHeader(
                destination: null,
                path: ObjectPathValue,
                @interface: PlayerInterface,
                member: "Seeked",
                signature: "x");
            writer.WriteInt64(microseconds);
            connection.TrySendMessage(writer.CreateMessage());
        }
        catch (Exception)
        {
            // ignore transient D-Bus disconnects during playback
        }
    }

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        try
        {
            var request = context.Request;
            var iface = request.InterfaceAsString;
            var member = request.MemberAsString;

            if (iface == IntrospectableInterface && member == "Introspect")
            {
                using var writer = context.CreateReplyWriter("s");
                writer.WriteString(IntrospectionXml);
                context.Reply(writer.CreateMessage());
                return ValueTask.CompletedTask;
            }

            if (iface == PeerInterface && member == "Ping")
            {
                using var writer = context.CreateReplyWriter(null);
                context.Reply(writer.CreateMessage());
                return ValueTask.CompletedTask;
            }

            if (iface == PropertiesInterface)
            {
                HandlePropertiesMethod(context, member);
                return ValueTask.CompletedTask;
            }

            if (iface == RootInterface)
            {
                HandleRootMethod(context, member);
                return ValueTask.CompletedTask;
            }

            if (iface == PlayerInterface)
            {
                HandlePlayerMethod(context, member);
                return ValueTask.CompletedTask;
            }

            context.ReplyUnknownMethodError();
        }
        catch (Exception ex)
        {
            context.ReplyError("org.freedesktop.DBus.Error.Failed", ex.Message);
        }

        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        DBusConnection? connection;
        string? busName;
        string? artFile;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            IsActive = false;
            connection = _connection;
            _connection = null;
            busName = BusName;
            BusName = null;
            artFile = _artFilePath;
            _artFilePath = null;
            _artUrl = null;
        }

        _ready.TrySetResult(false);
        DeleteFileQuietly(artFile);

        if (connection is not null)
        {
            if (busName is not null)
            {
                try
                {
                    connection.ReleaseNameAsync(busName).GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                    // connection disposal also releases owned names
                }
            }

            try
            {
                connection.RemoveMethodHandler(ObjectPathValue);
                connection.Dispose();
            }
            catch (Exception)
            {
                // ignore errors during shutdown
            }
        }
    }

    private async Task ConnectAsync()
    {
        var address = DBusAddress.Session;
        if (string.IsNullOrWhiteSpace(address))
        {
            _ready.TrySetResult(false);
            return;
        }

        DBusConnection? connection = null;
        try
        {
            connection = new DBusConnection(address);
            await connection.ConnectAsync().ConfigureAwait(false);
            connection.AddMethodHandler(this);

            string? ownedName = null;
            if (!string.IsNullOrWhiteSpace(_busNameOverride))
            {
                if (await connection.TryRequestNameAsync(_busNameOverride, RequestNameOptions.None).ConfigureAwait(false))
                {
                    ownedName = _busNameOverride;
                }
            }
            else if (await connection.TryRequestNameAsync(PrimaryBusName, RequestNameOptions.None).ConfigureAwait(false))
            {
                ownedName = PrimaryBusName;
            }
            else
            {
                var fallback = $"{PrimaryBusName}.instance{Environment.ProcessId}";
                if (await connection.TryRequestNameAsync(fallback, RequestNameOptions.None).ConfigureAwait(false))
                {
                    ownedName = fallback;
                }
            }

            if (ownedName is null)
            {
                connection.Dispose();
                _ready.TrySetResult(false);
                return;
            }

            OsMediaSnapshot snapshot;
            string? artUrl;
            lock (_gate)
            {
                if (_disposed)
                {
                    connection.Dispose();
                    _ready.TrySetResult(false);
                    return;
                }

                _connection = connection;
                BusName = ownedName;
                IsActive = true;
                snapshot = _snapshot;
                artUrl = _artUrl;
                _lastEmitted = snapshot;
            }

            EmitChangedProperties(connection, previous: null, snapshot, artUrl);
            _ready.TrySetResult(true);
        }
        catch (Exception)
        {
            try
            {
                connection?.Dispose();
            }
            catch (Exception)
            {
                // ignore cleanup errors when session bus is unavailable
            }

            _ready.TrySetResult(false);
        }
    }

    private void HandleRootMethod(MethodContext context, string? member)
    {
        switch (member)
        {
            case "Raise":
                _handler?.OnRaiseWindow();
                ReplyEmpty(context);
                break;

            case "Quit":
                _handler?.OnQuitApp();
                ReplyEmpty(context);
                break;

            default:
                context.ReplyUnknownMethodError();
                break;
        }
    }

    private void HandlePlayerMethod(MethodContext context, string? member)
    {
        switch (member)
        {
            case "Play":
                _handler?.OnPlay();
                ReplyEmpty(context);
                break;

            case "Pause":
                _handler?.OnPause();
                ReplyEmpty(context);
                break;

            case "PlayPause":
                _handler?.OnPlayPause();
                ReplyEmpty(context);
                break;

            case "Stop":
                _handler?.OnStop();
                ReplyEmpty(context);
                break;

            case "Next":
                _handler?.OnNext();
                ReplyEmpty(context);
                break;

            case "Previous":
                _handler?.OnPrevious();
                ReplyEmpty(context);
                break;

            case "Seek":
            {
                var reader = context.Request.GetBodyReader();
                var offsetUs = reader.ReadInt64();
                _handler?.OnSeekRelative(TimeSpan.FromMicroseconds(offsetUs));
                ReplyEmpty(context);
                break;
            }

            case "SetPosition":
            {
                var reader = context.Request.GetBodyReader();
                var trackPath = reader.ReadObjectPathAsString();
                var positionUs = reader.ReadInt64();
                if (trackPath.StartsWith(TrackIdPrefix, StringComparison.Ordinal))
                {
                    var trackId = trackPath[TrackIdPrefix.Length..];
                    _handler?.OnSeekAbsolute(TimeSpan.FromMicroseconds(Math.Max(0L, positionUs)), trackId);
                }

                ReplyEmpty(context);
                break;
            }

            case "OpenUri":
            {
                // playroom does not accept unvalidated external URIs over D-Bus
                var reader = context.Request.GetBodyReader();
                _ = reader.ReadString();
                ReplyEmpty(context);
                break;
            }

            default:
                context.ReplyUnknownMethodError();
                break;
        }
    }

    private void HandlePropertiesMethod(MethodContext context, string? member)
    {
        var reader = context.Request.GetBodyReader();

        switch (member)
        {
            case "Get":
            {
                var iface = reader.ReadString();
                var prop = reader.ReadString();
                if (TryGetProperty(iface, prop, out var value))
                {
                    using var writer = context.CreateReplyWriter("v");
                    writer.WriteVariant(value);
                    context.Reply(writer.CreateMessage());
                }
                else
                {
                    context.ReplyError("org.freedesktop.DBus.Error.UnknownProperty", $"Unknown property {iface}.{prop}");
                }

                break;
            }

            case "GetAll":
            {
                var iface = reader.ReadString();
                var all = GetAllProperties(iface);
                using var writer = context.CreateReplyWriter("a{sv}");
                writer.WriteDictionary(all);
                context.Reply(writer.CreateMessage());
                break;
            }

            case "Set":
            {
                var iface = reader.ReadString();
                var prop = reader.ReadString();
                var value = reader.ReadVariantValue();

                if (iface == PlayerInterface && prop == "Volume")
                {
                    _handler?.OnSetVolume(value.GetDouble());
                    ReplyEmpty(context);
                }
                else if (iface == PlayerInterface && prop == "Rate")
                {
                    // playback rate is fixed at 1.0x for synced rooms
                    ReplyEmpty(context);
                }
                else if (iface == RootInterface && prop == "Fullscreen")
                {
                    ReplyEmpty(context);
                }
                else
                {
                    context.ReplyError("org.freedesktop.DBus.Error.PropertyReadOnly", $"Property {iface}.{prop} is read-only.");
                }

                break;
            }

            default:
                context.ReplyUnknownMethodError();
                break;
        }
    }

    private bool TryGetProperty(string iface, string prop, out VariantValue value)
    {
        OsMediaSnapshot snapshot;
        string? artUrl;
        lock (_gate)
        {
            snapshot = _snapshot;
            artUrl = _artUrl;
        }

        if (iface == RootInterface)
        {
            switch (prop)
            {
                case "CanQuit": value = true; return true;
                case "CanRaise": value = true; return true;
                case "CanSetFullscreen": value = false; return true;
                case "Fullscreen": value = false; return true;
                case "HasTrackList": value = false; return true;
                case "Identity": value = "Playroom"; return true;
                case "DesktopEntry": value = "playroom"; return true;
                case "SupportedUriSchemes": value = new Array<string>().AsVariantValue(); return true;
                case "SupportedMimeTypes": value = new Array<string>().AsVariantValue(); return true;
                default: value = default; return false;
            }
        }

        if (iface == PlayerInterface)
        {
            switch (prop)
            {
                case "PlaybackStatus": value = FormatStatus(snapshot.Status); return true;
                case "Rate": value = 1.0; return true;
                case "MinimumRate": value = 1.0; return true;
                case "MaximumRate": value = 1.0; return true;
                case "Metadata": value = BuildMetadata(snapshot, artUrl).AsVariantValue(); return true;
                case "Volume": value = snapshot.Volume; return true;
                case "Position": value = CurrentPositionMicroseconds(snapshot); return true;
                case "CanGoNext": value = snapshot.CanGoNext; return true;
                case "CanGoPrevious": value = snapshot.CanGoPrevious; return true;
                case "CanPlay": value = snapshot.CanPlay; return true;
                case "CanPause": value = snapshot.CanPause; return true;
                case "CanSeek": value = snapshot.CanSeek; return true;
                case "CanControl": value = snapshot.CanControl; return true;
                default: value = default; return false;
            }
        }

        value = default;
        return false;
    }

    private Dictionary<string, VariantValue> GetAllProperties(string iface)
    {
        OsMediaSnapshot snapshot;
        string? artUrl;
        lock (_gate)
        {
            snapshot = _snapshot;
            artUrl = _artUrl;
        }

        if (iface == RootInterface)
        {
            return new Dictionary<string, VariantValue>
            {
                ["CanQuit"] = true,
                ["CanRaise"] = true,
                ["CanSetFullscreen"] = false,
                ["Fullscreen"] = false,
                ["HasTrackList"] = false,
                ["Identity"] = "Playroom",
                ["DesktopEntry"] = "playroom",
                ["SupportedUriSchemes"] = new Array<string>().AsVariantValue(),
                ["SupportedMimeTypes"] = new Array<string>().AsVariantValue(),
            };
        }

        if (iface == PlayerInterface)
        {
            return new Dictionary<string, VariantValue>
            {
                ["PlaybackStatus"] = FormatStatus(snapshot.Status),
                ["Rate"] = 1.0,
                ["MinimumRate"] = 1.0,
                ["MaximumRate"] = 1.0,
                ["Metadata"] = BuildMetadata(snapshot, artUrl).AsVariantValue(),
                ["Volume"] = snapshot.Volume,
                ["Position"] = CurrentPositionMicroseconds(snapshot),
                ["CanGoNext"] = snapshot.CanGoNext,
                ["CanGoPrevious"] = snapshot.CanGoPrevious,
                ["CanPlay"] = snapshot.CanPlay,
                ["CanPause"] = snapshot.CanPause,
                ["CanSeek"] = snapshot.CanSeek,
                ["CanControl"] = snapshot.CanControl,
            };
        }

        return new Dictionary<string, VariantValue>();
    }

    private static Dict<string, VariantValue> BuildMetadata(OsMediaSnapshot snapshot, string? artUrl)
    {
        var metadata = new Dict<string, VariantValue>
        {
            ["mpris:trackid"] = new ObjectPath(snapshot.TrackId is not null
                ? TrackIdPrefix + snapshot.TrackId
                : NoTrackPath),
        };

        if (snapshot.TrackId is null)
        {
            return metadata;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.Title))
        {
            metadata["xesam:title"] = snapshot.Title;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.Artist))
        {
            metadata["xesam:artist"] = new Array<string>([snapshot.Artist]).AsVariantValue();
        }

        if (!string.IsNullOrWhiteSpace(snapshot.Album))
        {
            metadata["xesam:album"] = snapshot.Album;
        }

        if (snapshot.Duration > TimeSpan.Zero)
        {
            metadata["mpris:length"] = (long)Math.Round(snapshot.Duration.TotalMicroseconds);
        }

        if (!string.IsNullOrEmpty(artUrl))
        {
            metadata["mpris:artUrl"] = artUrl;
        }

        if (!string.IsNullOrEmpty(snapshot.LocalFileUri))
        {
            metadata["xesam:url"] = snapshot.LocalFileUri;
        }

        return metadata;
    }

    private static void EmitChangedProperties(
        DBusConnection connection,
        OsMediaSnapshot? previous,
        OsMediaSnapshot current,
        string? artUrl)
    {
        var changed = new Dictionary<string, VariantValue>();

        if (previous is null || previous.Status != current.Status)
        {
            changed["PlaybackStatus"] = FormatStatus(current.Status);
        }

        if (previous is null || MetadataChanged(previous, current))
        {
            changed["Metadata"] = BuildMetadata(current, artUrl).AsVariantValue();
        }

        if (previous is null || Math.Abs(previous.Volume - current.Volume) > 0.0001)
        {
            changed["Volume"] = current.Volume;
        }

        if (previous is null || previous.CanGoNext != current.CanGoNext)
        {
            changed["CanGoNext"] = current.CanGoNext;
        }

        if (previous is null || previous.CanGoPrevious != current.CanGoPrevious)
        {
            changed["CanGoPrevious"] = current.CanGoPrevious;
        }

        if (previous is null || previous.CanPlay != current.CanPlay)
        {
            changed["CanPlay"] = current.CanPlay;
        }

        if (previous is null || previous.CanPause != current.CanPause)
        {
            changed["CanPause"] = current.CanPause;
        }

        if (previous is null || previous.CanSeek != current.CanSeek)
        {
            changed["CanSeek"] = current.CanSeek;
        }

        if (previous is null || previous.CanControl != current.CanControl)
        {
            changed["CanControl"] = current.CanControl;
        }

        if (changed.Count == 0)
        {
            return;
        }

        try
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteSignalHeader(
                destination: null,
                path: ObjectPathValue,
                @interface: PropertiesInterface,
                member: "PropertiesChanged",
                signature: "sa{sv}as");
            writer.WriteString(PlayerInterface);
            writer.WriteDictionary(changed);
            writer.WriteArray(Array.Empty<string>());
            connection.TrySendMessage(writer.CreateMessage());
        }
        catch (Exception)
        {
            // ignore transient D-Bus disconnects
        }
    }

    private static bool MetadataChanged(OsMediaSnapshot previous, OsMediaSnapshot current) =>
        previous.TrackId != current.TrackId ||
        previous.Title != current.Title ||
        previous.Artist != current.Artist ||
        previous.Album != current.Album ||
        previous.Duration != current.Duration ||
        previous.ArtworkRevision != current.ArtworkRevision ||
        previous.LocalFileUri != current.LocalFileUri;

    private static long CurrentPositionMicroseconds(OsMediaSnapshot snapshot) =>
        Math.Max(0L, (long)Math.Round(snapshot.CurrentPosition(Environment.TickCount64).TotalMicroseconds));

    private static string FormatStatus(OsPlaybackStatus status) => status switch
    {
        OsPlaybackStatus.Playing => "Playing",
        OsPlaybackStatus.Paused => "Paused",
        _ => "Stopped",
    };

    private static void ReplyEmpty(MethodContext context)
    {
        if (context.NoReplyExpected)
        {
            return;
        }

        using var writer = context.CreateReplyWriter(null);
        context.Reply(writer.CreateMessage());
    }

    private static string? WriteArtworkFile(byte[]? bytes, string? mimeType, int revision)
    {
        if (bytes is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            var folder = System.IO.Path.Combine(AppPaths.Cache, "os-media");
            Directory.CreateDirectory(folder);
            var extension = ImageExtension(mimeType, bytes);
            var path = System.IO.Path.Combine(folder, $"art-{Environment.ProcessId}-{revision}{extension}");
            File.WriteAllBytes(path, bytes);
            return path;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string ImageExtension(string? mimeType, byte[] bytes)
    {
        if (string.Equals(mimeType, "image/png", StringComparison.OrdinalIgnoreCase) ||
            (bytes.Length >= 4 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47))
        {
            return ".png";
        }

        if (string.Equals(mimeType, "image/webp", StringComparison.OrdinalIgnoreCase))
        {
            return ".webp";
        }

        return ".jpg";
    }

    private static void DeleteFileQuietly(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // ignore cleanup errors on temp artwork
        }
    }
}
