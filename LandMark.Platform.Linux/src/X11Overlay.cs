using System.Runtime.InteropServices;
using System.Text;

namespace LandMark.Platform.Linux;

/// <summary>
/// X11 settings for LandMark's own overlay windows (Avalonia draws through Xwayland on Linux): an empty
/// input region, so clicks pass through to the client underneath, and a unique title, so the KWin script
/// can find each overlay and place it in KWin's coordinates (Xwayland's own coordinates are scaled, and
/// differently per display, so LandMark doesn't position overlays through X11).
/// </summary>
internal static class X11Overlay
{
    private const int ShapeInput = 2;
    private const int ShapeSet = 0;
    private const int Unsorted = 0;
    private const int PropModeReplace = 0;

    private static nint _display;
    private static bool _failed;
    private static readonly object Lock = new();

    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint name);
    [DllImport("libX11.so.6")] private static extern nint XInternAtom(nint display, string name, bool onlyIfExists);
    [DllImport("libX11.so.6")] private static extern int XChangeProperty(nint display, nint window, nint property, nint type, int format, int mode, byte[] data, int count);
    [DllImport("libX11.so.6")] private static extern int XChangeProperty(nint display, nint window, nint property, nint type, int format, int mode, nint[] data, int count);
    [DllImport("libX11.so.6")] private static extern int XFlush(nint display);
    [DllImport("libX11.so.6")] private static extern int XSync(nint display, bool discard);
    [DllImport("libX11.so.6")] private static extern int XUnmapWindow(nint display, nint window);
    [DllImport("libX11.so.6")] private static extern int XMapWindow(nint display, nint window);
    [DllImport("libX11.so.6")] private static extern int XGetWindowProperty(nint display, nint window, nint property, nint offset, nint length, bool delete,
        nint reqType, out nint actualType, out int actualFormat, out nuint items, out nuint bytesAfter, out nint data);
    [DllImport("libX11.so.6")] private static extern int XFree(nint data);
    [DllImport("libX11.so.6")] private static extern nint XDefaultRootWindow(nint display);
    [DllImport("libXext.so.6")] private static extern void XShapeCombineRectangles(nint display, nint window, int destKind, int xOff, int yOff, nint rectangles, int count, int op, int ordering);

    /// <summary>X11 window of each process, from the window manager's client list (refreshed when a pid isn't in it).</summary>
    private static readonly Dictionary<uint, nint> WindowOfPid = new();

    private const long WsExTopmost = 0x8;

    /// <summary>
    /// Whether a Wine window is in exclusive full screen, from the Windows extended style Wine publishes on it
    /// (_WINE_HWND_EXSTYLE): exclusive full screen makes the window topmost; a Fixed Window client isn't, even
    /// when it covers a display. Null when the window or the property can't be read.
    /// </summary>
    public static bool? IsWineExclusiveFullscreen(uint pid)
    {
        lock (Lock)
        {
            if (!Open()) return null;
            try
            {
                if (!WindowOfPid.TryGetValue(pid, out var window) || Cardinals(window, "_NET_WM_PID") is not [var p] || (uint)p != pid)
                {
                    window = 0;
                    WindowOfPid.Clear();
                    foreach (var w in Cardinals(XDefaultRootWindow(_display), "_NET_CLIENT_LIST") ?? [])
                        if (Cardinals((nint)w, "_NET_WM_PID") is [var owner] && Cardinals((nint)w, "_WINE_HWND_EXSTYLE") != null)
                            WindowOfPid[(uint)owner] = (nint)w;
                    if (!WindowOfPid.TryGetValue(pid, out window)) return null;
                }
                return Cardinals(window, "_WINE_HWND_EXSTYLE") is [var ex] ? (ex & WsExTopmost) != 0 : null;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _failed = true;
                Log.Write("X11: " + ex.Message);
                return null;
            }
        }
    }

    /// <summary>A 32-bit-format property (CARDINAL or WINDOW list) as numbers, or null if the window doesn't have it.</summary>
    private static long[]? Cardinals(nint window, string property)
    {
        if (XGetWindowProperty(_display, window, XInternAtom(_display, property, false), 0, 1024, false, 0 /* AnyPropertyType */,
                out _, out int format, out nuint items, out _, out nint data) != 0 || data == 0)
            return null;
        try
        {
            if (format != 32) return null;
            // Xlib hands 32-bit items back as C longs (8 bytes on 64-bit Linux).
            var values = new long[(int)items];
            Marshal.Copy(data, values, 0, values.Length);
            return values;
        }
        finally
        {
            XFree(data);
        }
    }

    private static bool Open()
    {
        if (_failed) return false;
        if (_display == 0) _display = XOpenDisplay(0);
        if (_display == 0)
        {
            _failed = true;
            Log.Write("X11: couldn't reach the X display.");
        }
        return _display != 0;
    }

    /// <summary>The title KWin will see for an overlay.</summary>
    public static string TitleFor(nint window) => $"LandMark combat alert {window}";

    /// <summary>Makes the window click-through and gives it its unique title. False if X11 isn't reachable.</summary>
    public static bool Prepare(nint window)
    {
        lock (Lock)
        {
            if (_failed) return false;
            try
            {
                if (_display == 0) _display = XOpenDisplay(0);
                if (_display == 0)
                {
                    _failed = true;
                    Log.Write("Combat alerts: couldn't reach the X display, so overlays can't be made click-through.");
                    return false;
                }
                // No input rectangles at all: every click goes to the window below.
                XShapeCombineRectangles(_display, window, ShapeInput, 0, 0, 0, 0, ShapeSet, Unsorted);

                // _NET_WM_NAME (UTF-8) is what KWin shows; WM_NAME for anything older.
                var title = Encoding.UTF8.GetBytes(TitleFor(window));
                XChangeProperty(_display, window, XInternAtom(_display, "_NET_WM_NAME", false),
                    XInternAtom(_display, "UTF8_STRING", false), 8, PropModeReplace, title, title.Length);
                XChangeProperty(_display, window, XInternAtom(_display, "WM_NAME", false),
                    XInternAtom(_display, "STRING", false), 8, PropModeReplace, title, title.Length);

                // An on-screen display (like KDE's volume popup) stays above everything, including a client KWin
                // treats as full screen: a borderless window that exactly covers a display, such as a Fixed Window
                // client in the Full spot. A "keep above" window would sit under it. KWin reads the type when a
                // window is shown, and Avalonia has already shown this one, so hide and show it again.
                var types = new[]
                {
                    XInternAtom(_display, "_KDE_NET_WM_WINDOW_TYPE_ON_SCREEN_DISPLAY", false),
                    XInternAtom(_display, "_NET_WM_WINDOW_TYPE_NOTIFICATION", false),
                };
                XChangeProperty(_display, window, XInternAtom(_display, "_NET_WM_WINDOW_TYPE", false),
                    XInternAtom(_display, "ATOM", false), 32, PropModeReplace, types, types.Length);
                XUnmapWindow(_display, window);
                XSync(_display, false);
                XMapWindow(_display, window);
                XFlush(_display);
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _failed = true;
                Log.Write("Combat alerts: " + ex.Message);
                return false;
            }
        }
    }
}
