using System;
using System.Runtime.InteropServices;

namespace playroom.Services;

/// <summary>
/// Prevents macOS display sleep during video playback and system sleep during audio playback
/// via IOKit IOPMAssertionCreateWithName.
/// </summary>
internal sealed class MacOsSleepInhibitor : ISleepInhibitor
{
    private const string IoKitLib = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint AssertionLevelOn = 255;
    private const uint CfStringEncodingUtf8 = 0x08000100;

    private readonly object _gate = new();
    private uint _assertionId;
    private SleepInhibitMode _currentMode = SleepInhibitMode.None;
    private bool _disposed;

    public void SetMode(SleepInhibitMode mode)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed || mode == _currentMode)
            {
                return;
            }

            ReleaseLocked();

            if (mode == SleepInhibitMode.None)
            {
                return;
            }

            var typeName = mode == SleepInhibitMode.Video
                ? "PreventUserIdleDisplaySleep"
                : "PreventUserIdleSystemSleep";
            var reason = mode == SleepInhibitMode.Video
                ? "Playing video in playroom"
                : "Playing audio in playroom";

            nint cfType = IntPtr.Zero;
            nint cfReason = IntPtr.Zero;
            try
            {
                cfType = CFStringCreateWithCString(IntPtr.Zero, typeName, CfStringEncodingUtf8);
                cfReason = CFStringCreateWithCString(IntPtr.Zero, reason, CfStringEncodingUtf8);
                if (cfType != IntPtr.Zero && cfReason != IntPtr.Zero &&
                    IOPMAssertionCreateWithName(cfType, AssertionLevelOn, cfReason, out var id) == 0)
                {
                    _assertionId = id;
                    _currentMode = mode;
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                if (cfReason != IntPtr.Zero) CFRelease(cfReason);
                if (cfType != IntPtr.Zero) CFRelease(cfType);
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
            ReleaseLocked();
        }
    }

    private void ReleaseLocked()
    {
        if (_assertionId != 0)
        {
            try
            {
                IOPMAssertionRelease(_assertionId);
            }
            catch (Exception)
            {
            }

            _assertionId = 0;
        }

        _currentMode = SleepInhibitMode.None;
    }

    [DllImport(IoKitLib)]
    private static extern int IOPMAssertionCreateWithName(nint assertionType, uint assertionLevel, nint assertionName, out uint assertionId);

    [DllImport(IoKitLib)]
    private static extern int IOPMAssertionRelease(uint assertionId);

    [DllImport(CoreFoundationLib, CharSet = CharSet.Ansi)]
    private static extern nint CFStringCreateWithCString(nint alloc, string cStr, uint encoding);

    [DllImport(CoreFoundationLib)]
    private static extern void CFRelease(nint cf);
}
