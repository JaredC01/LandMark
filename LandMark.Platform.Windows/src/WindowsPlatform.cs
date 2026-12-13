using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LandMark.Platform.Windows;

/// <summary>
/// The engine's window operations on Windows, using Win32 (window handles are HWNDs). This is the code
/// that used to live inside Engine; behavior is unchanged, except <see cref="Focus"/>, which is new.
/// </summary>
public sealed class WindowsPlatform : IWindowPlatform
{
    private readonly List<IntPtr> _hooks = new();
    private readonly Native.WinEventDelegate _winEventProc;

    public event Action<nint, WindowEvent>? WindowChanged;

    public WindowsPlatform()
    {
        _winEventProc = OnWinEvent;
    }

    // ───────────────────────────── Events ─────────────────────────────

    /// <summary>Windows can resize Fixed Window clients, so zones and the taskbar setting apply.</summary>
    public bool FixedWindowFillsDisplay => false;

    public bool CoveringEndsFullscreen => true;

    public Rectangle? ExclusiveFullscreenArea()
    {
        if (!Native.IsD3DExclusiveFullscreen()) return null;
        var fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero) return null;
        var info = new Native.MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFOEX>() };
        var mon = Native.MonitorFromWindow(fg, Native.MONITOR_DEFAULTTONEAREST);
        return mon != IntPtr.Zero && Native.GetMonitorInfo(mon, ref info) ? info.rcMonitor.ToRectangle() : null;
    }

    /// <summary>On Windows the taskbar setting is for Fixed Window clients; windowed ones always keep clear of it.</summary>
    public ClientMode? TaskbarSettingMode => ClientMode.FixedWindow;

    public void StartEvents()
    {
        if (_hooks.Count > 0) return;
        uint flags = Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS;
        _hooks.Add(Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _winEventProc, 0, 0, flags));
        _hooks.Add(Native.SetWinEventHook(Native.EVENT_SYSTEM_MINIMIZESTART, Native.EVENT_SYSTEM_MINIMIZEEND, IntPtr.Zero, _winEventProc, 0, 0, flags));
        _hooks.Add(Native.SetWinEventHook(Native.EVENT_OBJECT_DESTROY, Native.EVENT_OBJECT_SHOW, IntPtr.Zero, _winEventProc, 0, 0, flags));
        _hooks.Add(Native.SetWinEventHook(Native.EVENT_OBJECT_LOCATIONCHANGE, Native.EVENT_OBJECT_NAMECHANGE, IntPtr.Zero, _winEventProc, 0, 0, flags));
    }

    private void OnWinEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (hwnd == IntPtr.Zero || idObject != Native.OBJID_WINDOW || idChild != 0) return;
        WindowEvent? e = ev switch
        {
            Native.EVENT_OBJECT_LOCATIONCHANGE => WindowEvent.Moved,
            Native.EVENT_OBJECT_NAMECHANGE => WindowEvent.TitleChanged,
            Native.EVENT_OBJECT_SHOW => WindowEvent.Shown,
            Native.EVENT_OBJECT_DESTROY => WindowEvent.Destroyed,
            Native.EVENT_SYSTEM_MINIMIZESTART => WindowEvent.MinimizeStart,
            Native.EVENT_SYSTEM_MINIMIZEEND => WindowEvent.MinimizeEnd,
            Native.EVENT_SYSTEM_FOREGROUND => WindowEvent.Foreground,
            _ => null,
        };
        if (e is { } we) WindowChanged?.Invoke(hwnd, we);
    }

    public void Dispose()
    {
        foreach (var h in _hooks)
            if (h != IntPtr.Zero) Native.UnhookWinEvent(h);
        _hooks.Clear();
    }

    // ───────────────────────────── Displays and windows ─────────────────────────────

    public List<MonitorInfo> GetMonitors() => WindowsMonitors.Enumerate();

    public IReadOnlyList<nint> CandidateWindows()
    {
        var found = new List<nint>();
        Native.EnumWindowsProc proc = (h, _) => { found.Add(h); return true; };
        Native.EnumWindows(proc, IntPtr.Zero);
        GC.KeepAlive(proc);
        return found;
    }

    public bool IsCandidate(nint h) =>
        Native.IsWindowVisible(h) && Native.IsWindow(h) && Native.GetWindow(h, Native.GW_OWNER) == IntPtr.Zero;

    public bool Exists(nint h) => Native.IsWindow(h);
    public uint ProcessId(nint h) => Native.ProcessIdOf(h);
    public string Title(nint h) => Native.GetTitle(h);
    public bool IsMinimized(nint h) => Native.IsIconic(h);
    public bool IsMaximized(nint h) => Native.IsZoomed(h);
    public Rectangle GetRect(nint h) => Native.GetRect(h);

    /// <summary>The visible frame, excluding Windows 11's invisible resize borders.</summary>
    public Rectangle? GetVisibleRect(nint h) => Native.GetFrameBounds(h);

    /// <summary>From the visible frame's top to the client area's top, in physical pixels (per-monitor DPI aware).</summary>
    public string GameLogFolder() =>
        LandMark.Combat.GameLogReader.InDocuments(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));

    public int TitleBarHeight(nint h)
    {
        if ((Native.GetStyle(h) & Native.WS_CAPTION) != Native.WS_CAPTION) return 0;
        if (Native.GetFrameBounds(h) is not { } frame || Native.ClientTop(h) is not { } top) return 0;
        return Math.Max(0, top - frame.Y);
    }

    public ClientMode DetectMode(nint h)
    {
        if ((Native.GetStyle(h) & Native.WS_CAPTION) == Native.WS_CAPTION) return ClientMode.Windowed;
        // A borderless client that's minimized could be Fixed Window or exclusive Fullscreen; don't guess.
        if (Native.IsIconic(h)) return ClientMode.Unknown;
        if (Native.GetForegroundWindow() == h && Native.IsD3DExclusiveFullscreen()) return ClientMode.Fullscreen;
        return ClientMode.FixedWindow;
    }

    // ───────────────────────────── Moving ─────────────────────────────

    public MoveOutcome SetRect(nint h, Rectangle r)
    {
        if (Native.SetWindowPos(h, IntPtr.Zero, r.X, r.Y, r.Width, r.Height, Native.SWP_FLAGS)) return MoveOutcome.Moved;
        // Access denied: the client runs as administrator and LandMark doesn't.
        return Marshal.GetLastWin32Error() == 5 ? MoveOutcome.AccessDenied : MoveOutcome.Failed;
    }

    /// <summary>The "move finished" notice makes EVE adopt the new monitor, so it stays there after a restore.</summary>
    public void NotifyMoveFinished(nint h) => Native.PostMessage(h, Native.WM_EXITSIZEMOVE, IntPtr.Zero, IntPtr.Zero);

    public void Unmaximize(nint h) => Native.ShowWindow(h, Native.SW_RESTORE);

    public Rectangle? GetRestoreRect(nint h, out bool restoresMaximized)
    {
        restoresMaximized = false;
        var wp = new Native.WINDOWPLACEMENT { length = Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
        if (!Native.GetWindowPlacement(h, ref wp)) return null;
        restoresMaximized = (wp.flags & Native.WPF_RESTORETOMAXIMIZED) != 0;
        return FromWorkspace(h, wp.rcNormalPosition.ToRectangle());
    }

    public bool SetRestoreRect(nint h, Rectangle raw)
    {
        var wp = new Native.WINDOWPLACEMENT { length = Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
        if (!Native.GetWindowPlacement(h, ref wp)) return false;
        var ws = ToWorkspace(h, raw);
        wp.rcNormalPosition = new Native.RECT { Left = ws.Left, Top = ws.Top, Right = ws.Right, Bottom = ws.Bottom };
        wp.flags &= ~Native.WPF_RESTORETOMAXIMIZED;
        wp.showCmd = Native.SW_SHOWMINNOACTIVE; // stays minimized, nothing activated
        return Native.SetWindowPlacement(h, ref wp);
    }

    /// <summary>
    /// Restore positions of normal top-level windows are in workspace coordinates, which are offset by any
    /// taskbar on the top or left of the monitor. Tool windows use plain screen coordinates.
    /// </summary>
    private static Point WorkspaceOffset(nint h, Rectangle r)
    {
        if ((Native.GetExStyle(h) & Native.WS_EX_TOOLWINDOW) != 0) return Point.Empty;
        var monitors = WindowsMonitors.Enumerate();
        var center = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
        var mon = monitors.FirstOrDefault(m => m.Bounds.Contains(center))
                  ?? monitors.FirstOrDefault(m => m.Primary) ?? monitors.FirstOrDefault();
        return mon == null ? Point.Empty : new Point(mon.WorkArea.X - mon.Bounds.X, mon.WorkArea.Y - mon.Bounds.Y);
    }

    private static Rectangle FromWorkspace(nint h, Rectangle r)
    {
        var o = WorkspaceOffset(h, r);
        r.Offset(o.X, o.Y);
        return r;
    }

    private static Rectangle ToWorkspace(nint h, Rectangle r)
    {
        var o = WorkspaceOffset(h, r);
        r.Offset(-o.X, -o.Y);
        return r;
    }

    // ───────────────────────────── Show, hide, stack, focus ─────────────────────────────

    public void Minimize(nint h, ClientMode mode) => Native.ShowWindow(h, Native.SW_MINIMIZE);

    public void Restore(nint h) => Native.ShowWindow(h, Native.SW_SHOWNOACTIVATE);

    /// <summary>Topmost, then straight back to normal: lifts it to the top of the normal windows without activating it.</summary>
    /// <summary>
    /// Click-through (layered + transparent), never activated, a tool window (no taskbar button, no Alt+Tab).
    /// LandMark's own <see cref="WindowsAbove"/> ignores click-through windows, so overlays don't count as covering a client.
    /// </summary>
    public void PrepareOverlay(nint overlay)
    {
        long ex = Native.GetExStyle(overlay);
        ex |= Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
        ex &= ~Native.WS_EX_APPWINDOW;
        Native.SetExStyle(overlay, ex);
        Native.SetLayeredWindowAttributes(overlay, 0, 255, Native.LWA_ALPHA);
        // Always on top: over every app's windows (only exclusive fullscreen covers it).
        Native.SetWindowPos(overlay, Native.HWND_TOPMOST, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
    }

    /// <summary>Moves the overlay; it's topmost (<see cref="PrepareOverlay"/>), so its place in the window order stays.</summary>
    public void PlaceOverlay(nint overlay, Rectangle r) =>
        Native.SetWindowPos(overlay, IntPtr.Zero, r.X, r.Y, r.Width, r.Height,
            Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER | Native.SWP_NOZORDER);

    /// <summary>Layered alpha: at 0 the overlay's picture stays drawn and ready. Safe from any thread.</summary>
    public void SetOverlayShown(nint overlay, bool shown) =>
        Native.SetLayeredWindowAttributes(overlay, 0, shown ? (byte)255 : (byte)0, Native.LWA_ALPHA);

    private readonly OverlaySwap _overlaySwap = new();

    public void ShowOverlayWithFocus(nint client, nint show, IReadOnlyList<nint> hide) => _overlaySwap.Set(client, show, hide);

    public void Raise(nint h)
    {
        const uint flags = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER;
        Native.SetWindowPos(h, Native.HWND_TOPMOST, 0, 0, 0, 0, flags);
        Native.SetWindowPos(h, Native.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
    }

    /// <summary>
    /// Windows only lets the app that has focus hand it on. Briefly joining the focused window's input
    /// queue (AttachThreadInput) makes LandMark count as that app for the hand-off. No input is sent.
    /// </summary>
    public bool Focus(nint h)
    {
        var fg = Native.GetForegroundWindow();
        if (fg == h)
        {
            _overlaySwap.Apply(h, SetOverlayShown);
            return true;
        }
        uint fgThread = fg == IntPtr.Zero ? 0 : Native.GetWindowThreadProcessId(fg, out _);
        uint me = Native.GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != me && Native.AttachThreadInput(me, fgThread, true);
        try
        {
            Native.BringWindowToTop(h);
            bool ok = Native.SetForegroundWindow(h) && Native.GetForegroundWindow() == h;
            _overlaySwap.Apply(h, SetOverlayShown);
            return ok;
        }
        finally
        {
            if (attached) Native.AttachThreadInput(me, fgThread, false);
        }
    }

    // Cycle stacked clients: a worker thread so the hotkey never waits on EVE, newest request wins.
    private nint _focusNext;
    private readonly AutoResetEvent _focusWake = new(false);
    private Thread? _focusThread;

    public void FocusSoon(nint h)
    {
        Interlocked.Exchange(ref _focusNext, h);
        if (_focusThread == null)
        {
            _focusThread = new Thread(FocusLoop) { IsBackground = true, Name = "LandMark focus" };
            _focusThread.Start();
        }
        _focusWake.Set();
    }

    private void FocusLoop()
    {
        while (true)
        {
            _focusWake.WaitOne();
            var h = Interlocked.Exchange(ref _focusNext, 0);
            if (h == 0) continue;
            try
            {
                var sw = Stopwatch.StartNew();
                // LandMark just received the hotkey, so Windows lets it hand focus on directly: no joining EVE's
                // input queue and no extra raise, which both wait for EVE to answer. The slower Focus is the fallback.
                bool ok = Native.SetForegroundWindow(h);
                if (!ok) ok = Focus(h);
                if (!ok) Raise(h);
                _overlaySwap.Apply(h, SetOverlayShown);
                if (!ok || sw.ElapsedMilliseconds > 30)
                    Log.Write($"Cycle stacked clients: focus took {sw.ElapsedMilliseconds} ms{(ok ? "" : " (refused; raised instead)")}.");
            }
            catch (Exception ex)
            {
                Log.Write(ex);
            }
        }
    }

    public void RequestClose(nint h) => Native.PostMessage(h, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

    // ───────────────────────────── Coverage ─────────────────────────────

    public IReadOnlyList<CoveringWindow> WindowsAbove(nint window)
    {
        var list = new List<CoveringWindow>();
        int guard = 0;
        for (var h = Native.GetWindow(window, Native.GW_HWNDPREV); h != IntPtr.Zero && guard++ < 1000; h = Native.GetWindow(h, Native.GW_HWNDPREV))
        {
            if (!Native.IsWindowVisible(h) || Native.IsIconic(h) || Native.IsCloaked(h)) continue;
            long ex = Native.GetExStyle(h);
            // Always-on-top windows don't count: they're overlays (often invisible, like display-utility
            // snap zones), and no normal window can be brought above them anyway.
            if ((ex & Native.WS_EX_TOPMOST) != 0) continue;
            if ((ex & Native.WS_EX_TRANSPARENT) != 0 || Native.IsNearlyInvisible(h)) continue;
            list.Add(new CoveringWindow(h, Native.ProcessIdOf(h), Native.GetFrameBounds(h) ?? Native.GetRect(h)));
        }
        return list;
    }

    public uint ForegroundProcessId()
    {
        var h = Native.GetForegroundWindow();
        return h == IntPtr.Zero ? 0 : Native.ProcessIdOf(h);
    }

    public Point? CursorPosition() => Native.GetCursorPos(out var p) ? new Point(p.X, p.Y) : null;

    public string Describe(nint h)
    {
        string proc;
        try { proc = Process.GetProcessById((int)Native.ProcessIdOf(h)).ProcessName; }
        catch { proc = "?"; }
        long ex = Native.GetExStyle(h);
        var flags = new List<string>();
        if ((ex & Native.WS_EX_LAYERED) != 0) flags.Add("layered");
        if ((ex & Native.WS_EX_TOOLWINDOW) != 0) flags.Add("tool-window");
        return $"{proc} class={Native.GetClass(h)} title='{Native.GetTitle(h)}' {string.Join(",", flags)}".TrimEnd();
    }
}
