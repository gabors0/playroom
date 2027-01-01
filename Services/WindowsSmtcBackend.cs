using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace playroom.Services;

/// <summary>
/// Exposes playroom to Windows 10/11 System Media Transport Controls (SMTC) via WinRT COM interop,
/// without requiring a Windows-only TargetFramework.
/// </summary>
internal sealed unsafe class WindowsSmtcBackend : IOsMediaBackend
{
    private const int MediaPlaybackStatusClosed = 0;
    private const int MediaPlaybackStatusStopped = 2;
    private const int MediaPlaybackStatusPlaying = 3;
    private const int MediaPlaybackStatusPaused = 4;

    private const int MediaPlaybackTypeMusic = 1;
    private const int MediaPlaybackTypeVideo = 2;

    private const int ButtonPlay = 0;
    private const int ButtonPause = 1;
    private const int ButtonStop = 2;
    private const int ButtonFastForward = 4;
    private const int ButtonRewind = 5;
    private const int ButtonNext = 6;
    private const int ButtonPrevious = 7;

    private static readonly TimeSpan SkipButtonOffset = TimeSpan.FromSeconds(10);
    private const long TimelineRefreshIntervalMs = 4000;

    private static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IidIAgileObject = new("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90");
    private static readonly Guid IidSmtcInterop = new("DDB0472D-C911-4A1F-86D9-DC3D71A95F5A");
    private static readonly Guid IidSmtc = new("99FA3FF4-1742-42A6-902E-087D41F965EC");
    private static readonly Guid IidSmtc2 = new("EA98D2F6-7F3C-4AF2-A586-72889808EFB1");
    private static readonly Guid IidMusicProperties2 = new("00368462-97D3-44B9-B00F-008AFCEFAF18");
    private static readonly Guid IidTimelineProperties = new("5125316A-C3A2-475B-8507-93534DC88F15");
    private static readonly Guid IidRandomAccessStream = new("905A0FE1-BC53-11DF-8C49-001E4FC686DA");
    private static readonly Guid IidRandomAccessStreamReferenceStatics = new("857309DC-3FBF-4E7D-986F-EF3B1A07A964");

    // WinRT parameterized TypedEventHandler IIDs (verified against Windows.Media metadata)
    private static readonly Guid IidButtonPressedHandler = new("0557E996-7B23-5BAE-AA81-EA0D671143A4");
    private static readonly Guid IidPositionChangeHandler = new("44E34F15-BDC0-50A7-ACE4-39E91FB753F1");

    private static readonly ComHandlerVtbl* SharedHandlerVtbl = AllocateHandlerVtbl();

    private readonly object _gate = new();
    private IOsMediaCommandHandler? _handler;
    private nint _smtc;
    private nint _smtc2;
    private nint _updater;
    private nint _buttonHandler;
    private nint _positionHandler;
    private long _buttonToken;
    private long _positionToken;
    private OsMediaSnapshot? _lastSnapshot;
    private int _artRevision = -1;
    private long _lastTimelineUpdateMs;
    private bool _disposed;

    public bool IsActive { get; private set; }

    public void Start(IOsMediaCommandHandler handler, nint windowHandle)
    {
        if (!OperatingSystem.IsWindows() || windowHandle == IntPtr.Zero)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed || _handler is not null)
            {
                return;
            }

            _handler = handler;

            try
            {
                nint interop = GetActivationFactory("Windows.Media.SystemMediaTransportControls", IidSmtcInterop);
                if (interop == IntPtr.Zero)
                {
                    return;
                }

                nint smtc = IntPtr.Zero;
                try
                {
                    var iid = IidSmtc;
                    var hr = ((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)GetSlot(interop, 6))(
                        interop, windowHandle, &iid, &smtc);
                    if (hr < 0 || smtc == IntPtr.Zero)
                    {
                        return;
                    }
                }
                finally
                {
                    ReleaseCom(interop);
                }

                _smtc = smtc;
                _smtc2 = QueryInterface(_smtc, IidSmtc2);

                nint updater = IntPtr.Zero;
                var updaterHr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)GetSlot(_smtc, 8))(_smtc, &updater);
                if (updaterHr >= 0)
                {
                    _updater = updater;
                }

                _buttonHandler = CreateEventHandler(IidButtonPressedHandler, OnButtonPressed);
                if (_buttonHandler != IntPtr.Zero)
                {
                    long token = 0;
                    var hr = ((delegate* unmanaged[Stdcall]<nint, nint, long*, int>)GetSlot(_smtc, 32))(
                        _smtc, _buttonHandler, &token);
                    if (hr >= 0)
                    {
                        _buttonToken = token;
                    }
                }

                if (_smtc2 != IntPtr.Zero)
                {
                    _positionHandler = CreateEventHandler(IidPositionChangeHandler, OnPositionChangeRequested);
                    if (_positionHandler != IntPtr.Zero)
                    {
                        long token = 0;
                        var hr = ((delegate* unmanaged[Stdcall]<nint, nint, long*, int>)GetSlot(_smtc2, 13))(
                            _smtc2, _positionHandler, &token);
                        if (hr >= 0)
                        {
                            _positionToken = token;
                        }
                    }
                }

                IsActive = true;
            }
            catch (Exception)
            {
                CleanupLocked();
            }
        }
    }

    public void Update(OsMediaSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_disposed || !IsActive || _smtc == IntPtr.Zero)
            {
                return;
            }

            var previous = _lastSnapshot;
            _lastSnapshot = snapshot;

            try
            {
                var hasMedia = snapshot.TrackId is not null;
                var enabled = hasMedia || snapshot.CanPlay;

                if (previous is null || (previous.TrackId is not null || previous.CanPlay) != enabled)
                {
                    SetBool(_smtc, 11, enabled);
                }

                if (previous is null || previous.Status != snapshot.Status)
                {
                    var status = snapshot.Status switch
                    {
                        OsPlaybackStatus.Playing => MediaPlaybackStatusPlaying,
                        OsPlaybackStatus.Paused => MediaPlaybackStatusPaused,
                        _ => MediaPlaybackStatusStopped,
                    };
                    ((delegate* unmanaged[Stdcall]<nint, int, int>)GetSlot(_smtc, 7))(_smtc, status);
                }

                if (previous is null || previous.CanPlay != snapshot.CanPlay)
                    SetBool(_smtc, 13, snapshot.CanPlay);
                if (previous is null || previous.CanStop != snapshot.CanStop)
                    SetBool(_smtc, 15, snapshot.CanStop);
                if (previous is null || previous.CanPause != snapshot.CanPause)
                    SetBool(_smtc, 17, snapshot.CanPause);
                if (previous is null || previous.CanSeek != snapshot.CanSeek)
                {
                    SetBool(_smtc, 21, snapshot.CanSeek); // FastForward
                    SetBool(_smtc, 23, snapshot.CanSeek); // Rewind
                }
                if (previous is null || previous.CanGoPrevious != snapshot.CanGoPrevious)
                    SetBool(_smtc, 25, snapshot.CanGoPrevious);
                if (previous is null || previous.CanGoNext != snapshot.CanGoNext)
                    SetBool(_smtc, 27, snapshot.CanGoNext);

                if (_updater != IntPtr.Zero && (previous is null || MetadataChanged(previous, snapshot)))
                {
                    UpdateDisplayLocked(snapshot);
                }

                var now = Environment.TickCount64;
                var forceTimeline = previous is null ||
                                    previous.TrackId != snapshot.TrackId ||
                                    previous.Status != snapshot.Status ||
                                    previous.Duration != snapshot.Duration;
                if (_smtc2 != IntPtr.Zero && (forceTimeline || now - _lastTimelineUpdateMs >= TimelineRefreshIntervalMs))
                {
                    _lastTimelineUpdateMs = now;
                    UpdateTimelineLocked(snapshot.Position, snapshot.Duration, snapshot.CanSeek);
                }
            }
            catch (Exception)
            {
                // never interrupt playback on transient WinRT failures
            }
        }
    }

    public void NotifySeeked(TimeSpan position)
    {
        lock (_gate)
        {
            if (_disposed || !IsActive || _smtc2 == IntPtr.Zero || _lastSnapshot is not { } snapshot)
            {
                return;
            }

            try
            {
                _lastTimelineUpdateMs = Environment.TickCount64;
                UpdateTimelineLocked(position, snapshot.Duration, snapshot.CanSeek);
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
            CleanupLocked();
        }
    }

    private void UpdateDisplayLocked(OsMediaSnapshot snapshot)
    {
        if (snapshot.TrackId is null)
        {
            ((delegate* unmanaged[Stdcall]<nint, int>)GetSlot(_updater, 16))(_updater); // ClearAll
            ((delegate* unmanaged[Stdcall]<nint, int>)GetSlot(_updater, 17))(_updater); // Update
            _artRevision = snapshot.ArtworkRevision;
            return;
        }

        var mediaType = snapshot.IsVideo ? MediaPlaybackTypeVideo : MediaPlaybackTypeMusic;
        ((delegate* unmanaged[Stdcall]<nint, int, int>)GetSlot(_updater, 7))(_updater, mediaType);

        if (snapshot.IsVideo)
        {
            nint videoProps = IntPtr.Zero;
            if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)GetSlot(_updater, 13))(_updater, &videoProps) >= 0 &&
                videoProps != IntPtr.Zero)
            {
                try
                {
                    SetHStringProperty(videoProps, 7, snapshot.Title);
                    SetHStringProperty(videoProps, 9, snapshot.Artist ?? snapshot.Album ?? string.Empty);
                }
                finally
                {
                    ReleaseCom(videoProps);
                }
            }
        }
        else
        {
            nint musicProps = IntPtr.Zero;
            if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)GetSlot(_updater, 12))(_updater, &musicProps) >= 0 &&
                musicProps != IntPtr.Zero)
            {
                try
                {
                    SetHStringProperty(musicProps, 7, snapshot.Title);
                    SetHStringProperty(musicProps, 11, snapshot.Artist ?? string.Empty);

                    var musicProps2 = QueryInterface(musicProps, IidMusicProperties2);
                    if (musicProps2 != IntPtr.Zero)
                    {
                        try
                        {
                            SetHStringProperty(musicProps2, 7, snapshot.Album ?? string.Empty);
                        }
                        finally
                        {
                            ReleaseCom(musicProps2);
                        }
                    }
                }
                finally
                {
                    ReleaseCom(musicProps);
                }
            }
        }

        if (snapshot.ArtworkRevision != _artRevision)
        {
            _artRevision = snapshot.ArtworkRevision;
            UpdateThumbnailLocked(snapshot.ArtworkBytes);
        }

        ((delegate* unmanaged[Stdcall]<nint, int>)GetSlot(_updater, 17))(_updater); // Update
    }

    private void UpdateThumbnailLocked(byte[]? artworkBytes)
    {
        if (artworkBytes is not { Length: > 0 })
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, int>)GetSlot(_updater, 11))(_updater, IntPtr.Zero);
            return;
        }

        nint istream = IntPtr.Zero;
        nint ras = IntPtr.Zero;
        nint statics = IntPtr.Zero;
        nint streamRef = IntPtr.Zero;
        try
        {
            fixed (byte* ptr = artworkBytes)
            {
                istream = SHCreateMemStream(ptr, (uint)artworkBytes.Length);
            }

            if (istream == IntPtr.Zero)
            {
                return;
            }

            var iidRas = IidRandomAccessStream;
            if (CreateRandomAccessStreamOverStream(istream, 0, &iidRas, &ras) < 0 || ras == IntPtr.Zero)
            {
                return;
            }

            statics = GetActivationFactory("Windows.Storage.Streams.RandomAccessStreamReference", IidRandomAccessStreamReferenceStatics);
            if (statics == IntPtr.Zero)
            {
                return;
            }

            if (((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)GetSlot(statics, 8))(statics, ras, &streamRef) >= 0 &&
                streamRef != IntPtr.Zero)
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, int>)GetSlot(_updater, 11))(_updater, streamRef);
            }
        }
        finally
        {
            ReleaseCom(streamRef);
            ReleaseCom(statics);
            ReleaseCom(ras);
            ReleaseCom(istream);
        }
    }

    private void UpdateTimelineLocked(TimeSpan position, TimeSpan duration, bool canSeek)
    {
        if (_smtc2 == IntPtr.Zero)
        {
            return;
        }

        nint instance = ActivateInstance("Windows.Media.SystemMediaTransportControlsTimelineProperties");
        if (instance == IntPtr.Zero)
        {
            return;
        }

        nint timeline = IntPtr.Zero;
        try
        {
            timeline = QueryInterface(instance, IidTimelineProperties);
            if (timeline == IntPtr.Zero)
            {
                return;
            }

            var endTicks = Math.Max(0L, duration.Ticks);
            var posTicks = Math.Clamp(position.Ticks, 0L, endTicks > 0 ? endTicks : Math.Max(0L, position.Ticks));

            ((delegate* unmanaged[Stdcall]<nint, long, int>)GetSlot(timeline, 7))(timeline, 0L); // StartTime
            ((delegate* unmanaged[Stdcall]<nint, long, int>)GetSlot(timeline, 9))(timeline, endTicks); // EndTime
            ((delegate* unmanaged[Stdcall]<nint, long, int>)GetSlot(timeline, 11))(timeline, 0L); // MinSeekTime
            ((delegate* unmanaged[Stdcall]<nint, long, int>)GetSlot(timeline, 13))(timeline, canSeek ? endTicks : 0L); // MaxSeekTime
            ((delegate* unmanaged[Stdcall]<nint, long, int>)GetSlot(timeline, 15))(timeline, posTicks); // Position

            ((delegate* unmanaged[Stdcall]<nint, nint, int>)GetSlot(_smtc2, 12))(_smtc2, timeline);
        }
        finally
        {
            ReleaseCom(timeline);
            ReleaseCom(instance);
        }
    }

    private void OnButtonPressed(nint args)
    {
        if (args == IntPtr.Zero || _handler is not { } handler)
        {
            return;
        }

        int button = -1;
        var hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)GetSlot(args, 6))(args, &button);
        if (hr < 0)
        {
            return;
        }

        switch (button)
        {
            case ButtonPlay: handler.OnPlay(); break;
            case ButtonPause: handler.OnPause(); break;
            case ButtonStop: handler.OnStop(); break;
            case ButtonNext: handler.OnNext(); break;
            case ButtonPrevious: handler.OnPrevious(); break;
            case ButtonFastForward: handler.OnSeekRelative(SkipButtonOffset); break;
            case ButtonRewind: handler.OnSeekRelative(-SkipButtonOffset); break;
        }
    }

    private void OnPositionChangeRequested(nint args)
    {
        if (args == IntPtr.Zero || _handler is not { } handler)
        {
            return;
        }

        long ticks = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, long*, int>)GetSlot(args, 6))(args, &ticks);
        if (hr >= 0 && ticks >= 0)
        {
            handler.OnSeekAbsolute(TimeSpan.FromTicks(ticks), trackId: null);
        }
    }

    private void CleanupLocked()
    {
        try
        {
            if (_smtc2 != IntPtr.Zero && _positionToken != 0)
            {
                ((delegate* unmanaged[Stdcall]<nint, long, int>)GetSlot(_smtc2, 14))(_smtc2, _positionToken);
                _positionToken = 0;
            }

            if (_smtc != IntPtr.Zero && _buttonToken != 0)
            {
                ((delegate* unmanaged[Stdcall]<nint, long, int>)GetSlot(_smtc, 33))(_smtc, _buttonToken);
                _buttonToken = 0;
            }

            if (_updater != IntPtr.Zero)
            {
                ((delegate* unmanaged[Stdcall]<nint, int>)GetSlot(_updater, 16))(_updater); // ClearAll
                ((delegate* unmanaged[Stdcall]<nint, int>)GetSlot(_updater, 17))(_updater); // Update
            }

            if (_smtc != IntPtr.Zero)
            {
                ((delegate* unmanaged[Stdcall]<nint, int, int>)GetSlot(_smtc, 7))(_smtc, MediaPlaybackStatusClosed);
                SetBool(_smtc, 11, false);
            }
        }
        catch (Exception)
        {
        }

        ReleaseCom(_positionHandler);
        _positionHandler = IntPtr.Zero;
        ReleaseCom(_buttonHandler);
        _buttonHandler = IntPtr.Zero;
        ReleaseCom(_updater);
        _updater = IntPtr.Zero;
        ReleaseCom(_smtc2);
        _smtc2 = IntPtr.Zero;
        ReleaseCom(_smtc);
        _smtc = IntPtr.Zero;
    }

    private static bool MetadataChanged(OsMediaSnapshot previous, OsMediaSnapshot current) =>
        previous.TrackId != current.TrackId ||
        previous.Title != current.Title ||
        previous.Artist != current.Artist ||
        previous.Album != current.Album ||
        previous.IsVideo != current.IsVideo ||
        previous.ArtworkRevision != current.ArtworkRevision;

    private static void SetBool(nint comObj, int slot, bool value) =>
        ((delegate* unmanaged[Stdcall]<nint, byte, int>)GetSlot(comObj, slot))(comObj, value ? (byte)1 : (byte)0);

    private static void SetHStringProperty(nint comObj, int slot, string value)
    {
        nint hstring = CreateHString(value);
        try
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, int>)GetSlot(comObj, slot))(comObj, hstring);
        }
        finally
        {
            if (hstring != IntPtr.Zero)
            {
                WindowsDeleteString(hstring);
            }
        }
    }

    private static nint GetActivationFactory(string className, Guid iid)
    {
        nint hstring = CreateHString(className);
        if (hstring == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        try
        {
            nint factory = IntPtr.Zero;
            var hr = RoGetActivationFactory(hstring, &iid, &factory);
            return hr >= 0 ? factory : IntPtr.Zero;
        }
        finally
        {
            WindowsDeleteString(hstring);
        }
    }

    private static nint ActivateInstance(string className)
    {
        nint hstring = CreateHString(className);
        if (hstring == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        try
        {
            nint instance = IntPtr.Zero;
            var hr = RoActivateInstance(hstring, &instance);
            return hr >= 0 ? instance : IntPtr.Zero;
        }
        finally
        {
            WindowsDeleteString(hstring);
        }
    }

    private static nint CreateHString(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return IntPtr.Zero;
        }

        nint hstring = IntPtr.Zero;
        fixed (char* ptr = value)
        {
            var hr = WindowsCreateString(ptr, (uint)value.Length, &hstring);
            return hr >= 0 ? hstring : IntPtr.Zero;
        }
    }

    private static nint QueryInterface(nint comObj, Guid iid)
    {
        if (comObj == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        nint result = IntPtr.Zero;
        var hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)GetSlot(comObj, 0))(comObj, &iid, &result);
        return hr >= 0 ? result : IntPtr.Zero;
    }

    private static void ReleaseCom(nint comObj)
    {
        if (comObj != IntPtr.Zero)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint>)GetSlot(comObj, 2))(comObj);
        }
    }

    private static nint GetSlot(nint comObj, int index) => (*(nint**)comObj)[index];

    private static nint CreateEventHandler(Guid iid, Action<nint> callback)
    {
        var obj = (ComHandlerObject*)NativeMemory.Alloc((nuint)sizeof(ComHandlerObject));
        obj->Vtbl = SharedHandlerVtbl;
        obj->RefCount = 1;
        obj->Iid = iid;
        obj->CallbackHandle = GCHandle.ToIntPtr(GCHandle.Alloc(callback));
        return (nint)obj;
    }

    private static ComHandlerVtbl* AllocateHandlerVtbl()
    {
        var vtbl = (ComHandlerVtbl*)NativeMemory.Alloc((nuint)sizeof(ComHandlerVtbl));
        vtbl->QueryInterface = &HandlerQueryInterface;
        vtbl->AddRef = &HandlerAddRef;
        vtbl->Release = &HandlerRelease;
        vtbl->Invoke = &HandlerInvoke;
        return vtbl;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int HandlerQueryInterface(nint thisPtr, Guid* riid, nint* ppv)
    {
        if (ppv is null)
        {
            return unchecked((int)0x80004003); // E_POINTER
        }

        var obj = (ComHandlerObject*)thisPtr;
        var iid = *riid;
        if (iid == IidIUnknown || iid == IidIAgileObject || iid == obj->Iid)
        {
            *ppv = thisPtr;
            Interlocked.Increment(ref obj->RefCount);
            return 0;
        }

        *ppv = IntPtr.Zero;
        return unchecked((int)0x80004002); // E_NOINTERFACE
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint HandlerAddRef(nint thisPtr)
    {
        var obj = (ComHandlerObject*)thisPtr;
        return (uint)Interlocked.Increment(ref obj->RefCount);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint HandlerRelease(nint thisPtr)
    {
        var obj = (ComHandlerObject*)thisPtr;
        var count = Interlocked.Decrement(ref obj->RefCount);
        if (count == 0)
        {
            if (obj->CallbackHandle != IntPtr.Zero)
            {
                GCHandle.FromIntPtr(obj->CallbackHandle).Free();
            }

            NativeMemory.Free(obj);
        }

        return (uint)Math.Max(0, count);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int HandlerInvoke(nint thisPtr, nint sender, nint args)
    {
        try
        {
            var obj = (ComHandlerObject*)thisPtr;
            if (obj->CallbackHandle != IntPtr.Zero &&
                GCHandle.FromIntPtr(obj->CallbackHandle).Target is Action<nint> callback)
            {
                callback(args);
            }
        }
        catch (Exception)
        {
            // never let managed exceptions cross a COM boundary
        }

        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ComHandlerVtbl
    {
        public delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int> QueryInterface;
        public delegate* unmanaged[Stdcall]<nint, uint> AddRef;
        public delegate* unmanaged[Stdcall]<nint, uint> Release;
        public delegate* unmanaged[Stdcall]<nint, nint, nint, int> Invoke;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ComHandlerObject
    {
        public ComHandlerVtbl* Vtbl;
        public int RefCount;
        public Guid Iid;
        public nint CallbackHandle;
    }

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsCreateString(char* sourceString, uint length, nint* hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(nint hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(nint activatableClassId, Guid* iid, nint* factory);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoActivateInstance(nint activatableClassId, nint* instance);

    [DllImport("shlwapi.dll", ExactSpelling = true)]
    private static extern nint SHCreateMemStream(byte* pInit, uint cbInit);

    [DllImport("shcore.dll", ExactSpelling = true)]
    private static extern int CreateRandomAccessStreamOverStream(nint stream, int options, Guid* riid, nint* ppv);
}
