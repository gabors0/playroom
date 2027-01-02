using System.Runtime.InteropServices;
using Avalonia;

namespace playroom.Views;

/// <summary>Asks the X11 window manager to open its own menu for a client-drawn title bar.</summary>
internal static partial class X11WindowMenu
{
    private const string Xlib = "libX11.so.6";
    private const int ClientMessage = 33;
    private const int SubstructureNotifyMask = 1 << 19;
    private const int SubstructureRedirectMask = 1 << 20;

    internal static bool TryShow(nint window, PixelPoint position)
    {
        if (window == 0) return false;
        var display = XOpenDisplay(0);
        if (display == 0) return false;
        try
        {
            var menu = XInternAtom(display, "_GTK_SHOW_WINDOW_MENU", 1);
            if (menu == 0) return false;

            var message = new XClientMessageEvent
            {
                Type = ClientMessage,
                Display = display,
                Window = window,
                MessageType = menu,
                Format = 32,
                Device = 2, // virtual core pointer
                X = position.X,
                Y = position.Y,
            };
            return XSendEvent(display, XDefaultRootWindow(display), 0,
                SubstructureNotifyMask | SubstructureRedirectMask, in message) != 0;
        }
        finally
        {
            XCloseDisplay(display);
        }
    }

    /// <summary>Xlib stores the five client message values as native longs even for format 32.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct XClientMessageEvent
    {
        public int Type;
        public nuint Serial;
        public int SendEvent;
        public nint Display, Window, MessageType;
        public int Format;
        public nint Device, X, Y, Reserved1, Reserved2;
    }

    [LibraryImport(Xlib)]
    private static partial nint XOpenDisplay(nint name);

    [LibraryImport(Xlib)]
    private static partial nint XDefaultRootWindow(nint display);

    [LibraryImport(Xlib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint XInternAtom(nint display, string name, int onlyIfExists);

    [LibraryImport(Xlib)]
    private static partial int XSendEvent(nint display, nint destination, int propagate, nint mask, in XClientMessageEvent message);

    [LibraryImport(Xlib)]
    private static partial int XCloseDisplay(nint display);
}
