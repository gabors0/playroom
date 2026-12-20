using System;
using System.Runtime.InteropServices;

namespace playroom.Services;

/// <summary>
/// Prevents Windows display sleep during video playback and system sleep during audio playback
/// via kernel32 PowerCreateRequest / PowerSetRequest.
/// </summary>
internal sealed class WindowsSleepInhibitor : ISleepInhibitor
{
    private const uint PowerRequestContextVersion = 0;
    private const uint PowerRequestContextSimpleString = 1;
    private const int PowerRequestDisplayRequired = 0;
    private const int PowerRequestSystemRequired = 1;

    private readonly object _gate = new();
    private nint _requestHandle = InvalidHandleValue;
    private bool _systemActive;
    private bool _displayActive;
    private bool _disposed;

    private static readonly nint InvalidHandleValue = new(-1);

    public void SetMode(SleepInhibitMode mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var wantSystem = mode is SleepInhibitMode.Audio or SleepInhibitMode.Video;
            var wantDisplay = mode == SleepInhibitMode.Video;

            if ((wantSystem || wantDisplay) && !EnsureHandleLocked())
            {
                return;
            }

            if (_requestHandle == IntPtr.Zero || _requestHandle == InvalidHandleValue)
            {
                return;
            }

            if (wantSystem != _systemActive)
            {
                if (wantSystem ? PowerSetRequest(_requestHandle, PowerRequestSystemRequired)
                               : PowerClearRequest(_requestHandle, PowerRequestSystemRequired))
                {
                    _systemActive = wantSystem;
                }
            }

            if (wantDisplay != _displayActive)
            {
                if (wantDisplay ? PowerSetRequest(_requestHandle, PowerRequestDisplayRequired)
                                : PowerClearRequest(_requestHandle, PowerRequestDisplayRequired))
                {
                    _displayActive = wantDisplay;
                }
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
            if (_requestHandle != IntPtr.Zero && _requestHandle != InvalidHandleValue)
            {
                if (_displayActive)
                {
                    PowerClearRequest(_requestHandle, PowerRequestDisplayRequired);
                    _displayActive = false;
                }

                if (_systemActive)
                {
                    PowerClearRequest(_requestHandle, PowerRequestSystemRequired);
                    _systemActive = false;
                }

                CloseHandle(_requestHandle);
                _requestHandle = InvalidHandleValue;
            }
        }
    }

    private bool EnsureHandleLocked()
    {
        if (_requestHandle != IntPtr.Zero && _requestHandle != InvalidHandleValue)
        {
            return true;
        }

        var reasonPtr = Marshal.StringToHGlobalUni("playroom media playback");
        try
        {
            var context = new ReasonContext
            {
                Version = PowerRequestContextVersion,
                Flags = PowerRequestContextSimpleString,
                SimpleReasonString = reasonPtr,
            };

            _requestHandle = PowerCreateRequest(ref context);
            return _requestHandle != IntPtr.Zero && _requestHandle != InvalidHandleValue;
        }
        catch (Exception)
        {
            _requestHandle = InvalidHandleValue;
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(reasonPtr);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        public nint SimpleReasonString;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(nint powerRequest, int requestType);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(nint powerRequest, int requestType);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
