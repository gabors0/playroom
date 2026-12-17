using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace playroom.Services;

/// <summary>
/// Exposes playroom to macOS Control Center and hardware media keys via MediaPlayer.framework
/// (MPNowPlayingInfoCenter and MPRemoteCommandCenter) using the Objective-C runtime.
/// </summary>
internal sealed unsafe class MacOsMediaBackend : IOsMediaBackend
{
    private const string ObjCLib = "/usr/lib/libobjc.A.dylib";
    private const string MediaPlayerFramework = "/System/Library/Frameworks/MediaPlayer.framework/MediaPlayer";

    // MPNowPlayingPlaybackState enum
    private const nint PlaybackStatePlaying = 1;
    private const nint PlaybackStatePaused = 2;
    private const nint PlaybackStateStopped = 3;

    // MPRemoteCommandHandlerStatusSuccess
    private const nint CommandStatusSuccess = 0;

    private static readonly TimeSpan SkipOffset = TimeSpan.FromSeconds(10);

    private static readonly object TargetLock = new();
    private static IOsMediaCommandHandler? _activeHandler;
    private static nint _targetClass;
    private static nint _targetInstance;

    private readonly object _gate = new();
    private nint _frameworkHandle;
    private nint _infoCenter;
    private nint _commandCenter;
    private OsMediaSnapshot? _lastSnapshot;
    private bool _disposed;

    public bool IsActive { get; private set; }

    public void Start(IOsMediaCommandHandler handler, nint windowHandle)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed || IsActive)
            {
                return;
            }

            try
            {
                if (!NativeLibrary.TryLoad(MediaPlayerFramework, out _frameworkHandle))
                {
                    return;
                }

                var infoCenterClass = objc_getClass("MPNowPlayingInfoCenter");
                var commandCenterClass = objc_getClass("MPRemoteCommandCenter");
                if (infoCenterClass == IntPtr.Zero || commandCenterClass == IntPtr.Zero)
                {
                    return;
                }

                _infoCenter = SendPtr(infoCenterClass, Sel("defaultCenter"));
                _commandCenter = SendPtr(commandCenterClass, Sel("sharedCommandCenter"));
                if (_infoCenter == IntPtr.Zero || _commandCenter == IntPtr.Zero)
                {
                    return;
                }

                var target = EnsureTarget(handler);
                if (target == IntPtr.Zero)
                {
                    return;
                }

                RegisterCommand("playCommand", target, "handlePlay:");
                RegisterCommand("pauseCommand", target, "handlePause:");
                RegisterCommand("togglePlayPauseCommand", target, "handleTogglePlayPause:");
                RegisterCommand("stopCommand", target, "handleStop:");
                RegisterCommand("nextTrackCommand", target, "handleNext:");
                RegisterCommand("previousTrackCommand", target, "handlePrevious:");
                RegisterCommand("changePlaybackPositionCommand", target, "handleChangePosition:");
                RegisterCommand("skipForwardCommand", target, "handleSkipForward:");
                RegisterCommand("skipBackwardCommand", target, "handleSkipBackward:");

                IsActive = true;
            }
            catch (Exception)
            {
                IsActive = false;
            }
        }
    }

    public void Update(OsMediaSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_disposed || !IsActive || _infoCenter == IntPtr.Zero || _commandCenter == IntPtr.Zero)
            {
                return;
            }

            _lastSnapshot = snapshot;
            try
            {
                SetCommandEnabled("playCommand", snapshot.CanPlay);
                SetCommandEnabled("pauseCommand", snapshot.CanPause);
                SetCommandEnabled("togglePlayPauseCommand", snapshot.CanPlay || snapshot.CanPause);
                SetCommandEnabled("stopCommand", snapshot.CanStop);
                SetCommandEnabled("nextTrackCommand", snapshot.CanGoNext);
                SetCommandEnabled("previousTrackCommand", snapshot.CanGoPrevious);
                SetCommandEnabled("changePlaybackPositionCommand", snapshot.CanSeek);
                SetCommandEnabled("skipForwardCommand", snapshot.CanSeek);
                SetCommandEnabled("skipBackwardCommand", snapshot.CanSeek);

                var state = snapshot.Status switch
                {
                    OsPlaybackStatus.Playing => PlaybackStatePlaying,
                    OsPlaybackStatus.Paused => PlaybackStatePaused,
                    _ => PlaybackStateStopped,
                };
                SendVoidPtr(_infoCenter, Sel("setPlaybackState:"), state);

                if (snapshot.TrackId is null)
                {
                    SendVoidPtr(_infoCenter, Sel("setNowPlayingInfo:"), IntPtr.Zero);
                    return;
                }

                PublishNowPlayingInfoLocked(snapshot, snapshot.Position);
            }
            catch (Exception)
            {
            }
        }
    }

    public void NotifySeeked(TimeSpan position)
    {
        lock (_gate)
        {
            if (_disposed || !IsActive || _infoCenter == IntPtr.Zero || _lastSnapshot is not { TrackId: not null } snapshot)
            {
                return;
            }

            try
            {
                PublishNowPlayingInfoLocked(snapshot, position);
            }
            catch (Exception)
            {
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            IsActive = false;

            try
            {
                if (_infoCenter != IntPtr.Zero)
                {
                    SendVoidPtr(_infoCenter, Sel("setPlaybackState:"), PlaybackStateStopped);
                    SendVoidPtr(_infoCenter, Sel("setNowPlayingInfo:"), IntPtr.Zero);
                }

                if (_commandCenter != IntPtr.Zero && _targetInstance != IntPtr.Zero)
                {
                    UnregisterCommand("playCommand", _targetInstance);
                    UnregisterCommand("pauseCommand", _targetInstance);
                    UnregisterCommand("togglePlayPauseCommand", _targetInstance);
                    UnregisterCommand("stopCommand", _targetInstance);
                    UnregisterCommand("nextTrackCommand", _targetInstance);
                    UnregisterCommand("previousTrackCommand", _targetInstance);
                    UnregisterCommand("changePlaybackPositionCommand", _targetInstance);
                    UnregisterCommand("skipForwardCommand", _targetInstance);
                    UnregisterCommand("skipBackwardCommand", _targetInstance);
                }
            }
            catch (Exception)
            {
            }

            lock (TargetLock)
            {
                _activeHandler = null;
            }
        }
    }

    private void PublishNowPlayingInfoLocked(OsMediaSnapshot snapshot, TimeSpan position)
    {
        var dictClass = objc_getClass("NSMutableDictionary");
        if (dictClass == IntPtr.Zero)
        {
            return;
        }

        var dict = SendPtr(dictClass, Sel("dictionary"));
        if (dict == IntPtr.Zero)
        {
            return;
        }

        SetStringEntry(dict, "title", snapshot.Title);
        if (!string.IsNullOrWhiteSpace(snapshot.Artist))
        {
            SetStringEntry(dict, "artist", snapshot.Artist);
        }

        if (!string.IsNullOrWhiteSpace(snapshot.Album))
        {
            SetStringEntry(dict, "albumTitle", snapshot.Album);
        }

        if (snapshot.Duration > TimeSpan.Zero)
        {
            SetDoubleEntry(dict, "playbackDuration", snapshot.Duration.TotalSeconds);
        }

        SetDoubleEntry(dict, "MPNowPlayingInfoPropertyElapsedPlaybackTime", Math.Max(0d, position.TotalSeconds));
        SetDoubleEntry(dict, "MPNowPlayingInfoPropertyPlaybackRate", snapshot.Status == OsPlaybackStatus.Playing ? 1.0 : 0.0);

        SendVoidPtr(_infoCenter, Sel("setNowPlayingInfo:"), dict);
    }

    private void RegisterCommand(string property, nint target, string actionName)
    {
        var command = SendPtr(_commandCenter, Sel(property));
        if (command != IntPtr.Zero)
        {
            SendVoidPtrPtr(command, Sel("addTarget:action:"), target, Sel(actionName));
        }
    }

    private void UnregisterCommand(string property, nint target)
    {
        var command = SendPtr(_commandCenter, Sel(property));
        if (command != IntPtr.Zero)
        {
            SendVoidPtr(command, Sel("removeTarget:"), target);
        }
    }

    private void SetCommandEnabled(string property, bool enabled)
    {
        var command = SendPtr(_commandCenter, Sel(property));
        if (command != IntPtr.Zero)
        {
            SendVoidBool(command, Sel("setEnabled:"), enabled ? (byte)1 : (byte)0);
        }
    }

    private static nint EnsureTarget(IOsMediaCommandHandler handler)
    {
        lock (TargetLock)
        {
            _activeHandler = handler;
            if (_targetInstance != IntPtr.Zero)
            {
                return _targetInstance;
            }

            var nsObject = objc_getClass("NSObject");
            if (nsObject == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            _targetClass = objc_allocateClassPair(nsObject, "PlayroomRemoteCommandTarget", 0);
            if (_targetClass == IntPtr.Zero)
            {
                _targetClass = objc_getClass("PlayroomRemoteCommandTarget");
            }
            else
            {
                AddMethod(_targetClass, "handlePlay:", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint>)&HandlePlay);
                AddMethod(_targetClass, "handlePause:", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint>)&HandlePause);
                AddMethod(_targetClass, "handleTogglePlayPause:", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint>)&HandleTogglePlayPause);
                AddMethod(_targetClass, "handleStop:", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint>)&HandleStop);
                AddMethod(_targetClass, "handleNext:", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint>)&HandleNext);
                AddMethod(_targetClass, "handlePrevious:", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint>)&HandlePrevious);
                AddMethod(_targetClass, "handleChangePosition:", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint>)&HandleChangePosition);
                AddMethod(_targetClass, "handleSkipForward:", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint>)&HandleSkipForward);
                AddMethod(_targetClass, "handleSkipBackward:", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint>)&HandleSkipBackward);
                objc_registerClassPair(_targetClass);
            }

            _targetInstance = SendPtr(SendPtr(_targetClass, Sel("alloc")), Sel("init"));
            return _targetInstance;
        }
    }

    private static void AddMethod(nint cls, string selector, nint imp) =>
        class_addMethod(cls, Sel(selector), imp, "q@:@");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint HandlePlay(nint self, nint cmd, nint evt) { _activeHandler?.OnPlay(); return CommandStatusSuccess; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint HandlePause(nint self, nint cmd, nint evt) { _activeHandler?.OnPause(); return CommandStatusSuccess; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint HandleTogglePlayPause(nint self, nint cmd, nint evt) { _activeHandler?.OnPlayPause(); return CommandStatusSuccess; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint HandleStop(nint self, nint cmd, nint evt) { _activeHandler?.OnStop(); return CommandStatusSuccess; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint HandleNext(nint self, nint cmd, nint evt) { _activeHandler?.OnNext(); return CommandStatusSuccess; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint HandlePrevious(nint self, nint cmd, nint evt) { _activeHandler?.OnPrevious(); return CommandStatusSuccess; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint HandleSkipForward(nint self, nint cmd, nint evt) { _activeHandler?.OnSeekRelative(SkipOffset); return CommandStatusSuccess; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint HandleSkipBackward(nint self, nint cmd, nint evt) { _activeHandler?.OnSeekRelative(-SkipOffset); return CommandStatusSuccess; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint HandleChangePosition(nint self, nint cmd, nint evt)
    {
        if (evt != IntPtr.Zero)
        {
            var seconds = SendDouble(evt, Sel("positionTime"));
            if (!double.IsNaN(seconds) && seconds >= 0)
            {
                _activeHandler?.OnSeekAbsolute(TimeSpan.FromSeconds(seconds), trackId: null);
            }
        }

        return CommandStatusSuccess;
    }

    private static void SetStringEntry(nint dict, string key, string value)
    {
        var nsKey = CreateNSString(key);
        var nsVal = CreateNSString(value);
        if (nsKey != IntPtr.Zero && nsVal != IntPtr.Zero)
        {
            SendVoidPtrPtr(dict, Sel("setObject:forKey:"), nsVal, nsKey);
        }
    }

    private static void SetDoubleEntry(nint dict, string key, double value)
    {
        var nsNumberClass = objc_getClass("NSNumber");
        var nsKey = CreateNSString(key);
        if (nsNumberClass == IntPtr.Zero || nsKey == IntPtr.Zero)
        {
            return;
        }

        var nsVal = SendPtrDouble(nsNumberClass, Sel("numberWithDouble:"), value);
        if (nsVal != IntPtr.Zero)
        {
            SendVoidPtrPtr(dict, Sel("setObject:forKey:"), nsVal, nsKey);
        }
    }

    private static nint CreateNSString(string text)
    {
        var nsStringClass = objc_getClass("NSString");
        if (nsStringClass == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var utf8 = Encoding.UTF8.GetBytes(text + '\0');
        fixed (byte* ptr = utf8)
        {
            return SendPtrPtr(nsStringClass, Sel("stringWithUTF8String:"), (nint)ptr);
        }
    }

    private static nint Sel(string name) => sel_registerName(name);

    [DllImport(ObjCLib, CharSet = CharSet.Ansi)]
    private static extern nint objc_getClass(string name);

    [DllImport(ObjCLib, CharSet = CharSet.Ansi)]
    private static extern nint sel_registerName(string name);

    [DllImport(ObjCLib, CharSet = CharSet.Ansi)]
    private static extern nint objc_allocateClassPair(nint superclass, string name, nuint extraBytes);

    [DllImport(ObjCLib)]
    private static extern void objc_registerClassPair(nint cls);

    [DllImport(ObjCLib, CharSet = CharSet.Ansi)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool class_addMethod(nint cls, nint name, nint imp, string types);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern nint SendPtr(nint receiver, nint selector);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern nint SendPtrPtr(nint receiver, nint selector, nint arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern nint SendPtrDouble(nint receiver, nint selector, double arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern double SendDouble(nint receiver, nint selector);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void SendVoidPtr(nint receiver, nint selector, nint arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void SendVoidBool(nint receiver, nint selector, byte arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void SendVoidPtrPtr(nint receiver, nint selector, nint arg1, nint arg2);
}
