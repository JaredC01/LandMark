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
        // Down, perhaps up again before anyone looked, or gone.
        if (e is WindowEvent.MinimizeEnd or WindowEvent.Destroyed || (e == WindowEvent.MinimizeStart && Native.IsIconic(hwnd))) _leaving.TryRemove(hwnd, out _);
        if (e is { } we) WindowChanged?.Invoke(hwnd, we);
    }

    public void Dispose()
    {
        EndFocusSoon();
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
    /// <summary>One that's about to be minimized behind its stack counts already: whatever brings it back has to undo that too.</summary>
    public bool IsMinimized(nint h) => Native.IsIconic(h) || Leaving(h);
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

    /// <summary>
    /// A client that's still minimized here (or about to be) is on its way back (FocusSoon, RestoreBehind): this waits in
    /// the same queue as that restore, so it runs after it.
    /// </summary>
    public void Minimize(nint h, ClientMode mode)
    {
        if (IsMinimized(h))
        {
            _minimizeWaits[h] = Environment.TickCount64;
            Native.ShowWindowAsync(h, Native.SW_MINIMIZE);
        }
        else Native.ShowWindow(h, Native.SW_MINIMIZE);
    }

    public void Restore(nint h)
    {
        lock (_focusLock) _hid.Remove(h);
        // Still to be minimized: this waits behind that in the client's queue. A direct call would overtake it.
        bool waits = _minimizeWaits.TryRemove(h, out var asked) && Environment.TickCount64 - asked < 3000;
        if (waits || Leaving(h)) Native.ShowWindowAsync(h, Native.SW_SHOWNOACTIVATE);
        else Native.ShowWindow(h, Native.SW_SHOWNOACTIVATE);
    }

    /// <summary>Clients whose request to minimize waits in their queue behind one to come back, and since when.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, long> _minimizeWaits = new();

    public void RestoreSoon(nint h)
    {
        lock (_focusLock) _hid.Remove(h);
        Native.ShowWindowAsync(h, Native.SW_SHOWNOACTIVATE);
    }

    /// <summary>EVE draws a client behind another at full speed (14.5% of the graphics card against 15% in view, measured 2026-12-30).</summary>
    public bool CoveredClientsKeepDrawing => true;

    /// <summary>
    /// The request waits in the client's own queue: a client that's loading can take seconds to answer. A press on it
    /// meanwhile must not take it for one that stays up (<see cref="Leaving"/>).
    /// </summary>
    public bool PutAway(nint h, ClientMode mode)
    {
        if (Native.GetForegroundWindow() == h) return false;
        if (Native.IsIconic(h)) return true;
        _leaving[h] = Environment.TickCount64;
        Native.ShowWindowAsync(h, Native.SW_SHOWMINNOACTIVE);
        return true;
    }

    /// <summary>Clients asked to minimize behind their stack, and when.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, long> _leaving = new();

    public bool StillToMinimize(nint h) => Leaving(h);

    /// <summary>Whether a client was asked to minimize behind its stack and hasn't yet.</summary>
    private bool Leaving(nint h)
    {
        if (!_leaving.TryGetValue(h, out var asked)) return false;
        if (!Native.IsIconic(h) && Environment.TickCount64 - asked < 3000) return true;
        _leaving.TryRemove(h, out _);
        return false;
    }

    /// <summary>
    /// Click-through (layered + transparent), never activated, a tool window (no taskbar button, no Alt+Tab).
    /// LandMark's own <see cref="WindowsAbove"/> ignores click-through windows, so overlays don't count as covering a client.
    /// </summary>
    public void PrepareOverlay(nint overlay) => Prepare(overlay, Native.HWND_TOPMOST);   // over every app's windows (only exclusive fullscreen covers it)

    /// <summary>
    /// As an overlay, but among the normal windows (other apps go over it), and it takes the clicks on it. Hidden, it
    /// doesn't: Windows passes clicks through a layered window whose alpha is 0.
    /// </summary>
    public void PrepareCover(nint cover) => Prepare(cover, Native.HWND_NOTOPMOST, clickThrough: false);

    private static void Prepare(nint overlay, nint order, bool clickThrough = true)
    {
        long ex = Native.GetExStyle(overlay);
        ex |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
        ex &= ~(Native.WS_EX_APPWINDOW | Native.WS_EX_TRANSPARENT);
        if (clickThrough) ex |= Native.WS_EX_TRANSPARENT;
        Native.SetExStyle(overlay, ex);
        Native.SetLayeredWindowAttributes(overlay, 0, 255, Native.LWA_ALPHA);
        Native.SetWindowPos(overlay, order, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
    }

    /// <summary>Moves the overlay; it's topmost (<see cref="PrepareOverlay"/>), so its place in the window order stays.</summary>
    public void PlaceOverlay(nint overlay, Rectangle r) =>
        Native.SetWindowPos(overlay, IntPtr.Zero, r.X, r.Y, r.Width, r.Height,
            Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER | Native.SWP_NOZORDER);

    /// <summary>Layered alpha: at 0 the overlay's picture stays drawn and ready. Safe from any thread.</summary>
    public void SetOverlayShown(nint overlay, bool shown)
    {
        _overlaySwap.Decided(overlay, shown);
        SetShown(overlay, shown);
    }

    /// <summary>
    /// Windows can leave an overlay marked always on top while normal windows are over it (found 2026-12-30 with stack
    /// names made hours before; the taskbars of the other displays had sunk with them). Being made topmost again brings
    /// it back. Nothing is moved while it's where it belongs, so other programs' overlays keep their place too. Doesn't
    /// wait for any window's thread. Covers aren't always on top: they're the ones that take clicks. Never over
    /// exclusive fullscreen: any window coming over it ends it.
    /// </summary>
    public void KeepOverlayOnTop(nint overlay)
    {
        if ((Native.GetExStyle(overlay) & Native.WS_EX_TRANSPARENT) == 0) return;
        var at = Native.GetRect(overlay);
        nint over = Above(overlay).FirstOrDefault(w => Shares(Native.GetFrameBounds(w) ?? Native.GetRect(w), at));
        if (over == 0)
        {
            _lifted.TryRemove(overlay, out _);
            return;
        }
        // Some of Windows' own panels stay over everything whatever is asked. Then, after three tries, it's only
        // asked every 10 s, or LandMark would keep going over other programs' overlays for nothing.
        long now = Environment.TickCount64;
        int tries = _lifted.TryGetValue(overlay, out var last) && last.Under == over ? last.Tries : 0;
        if (tries >= 3 && now - last.At < 10_000) return;
        if (ExclusiveFullscreenArea() is { } full && Shares(full, at)) return;
        _lifted[overlay] = (over, now, tries + 1);
        PlaceBehindSoon(overlay, Native.HWND_TOPMOST);
    }

    /// <summary>Overlays put back on top and not seen there since: the window that was over each, when, and how often in a row.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, (nint Under, long At, int Tries)> _lifted = new();

    private static bool Shares(Rectangle a, Rectangle b)
    {
        var shared = Rectangle.Intersect(a, b);
        return shared.Width > 16 && shared.Height > 16;
    }

    public void ForgetOverlay(nint overlay)
    {
        _overlaySwap.Decided(overlay, null);
        _lifted.TryRemove(overlay, out _);
    }

    private void SetShown(nint overlay, bool shown)
    {
        Native.SetLayeredWindowAttributes(overlay, 0, shown ? (byte)255 : (byte)0, Native.LWA_ALPHA);
        if (shown) KeepOverlayOnTop(overlay);
    }

    private readonly OverlaySwap _overlaySwap = new();

    public void ShowOverlayWithFocus(nint client, OverlayChange change) => _overlaySwap.Set(client, change);

    public bool OverlaysChanging => _overlaySwap.Busy;

    /// <summary>
    /// The change of names and covers waiting for this client. Covers go on top of the normal windows by themselves, not
    /// behind the client: it may not have come forward in time (<see cref="WaitForRise"/>), and "behind it" is then at the back.
    /// </summary>
    /// <param name="alongside">The clients that come forward beside it, after this.</param>
    /// <param name="risen">Whether the client is over every other normal window by the time the covers change.</param>
    /// <param name="covers">Gets the covers that came up.</param>
    /// <param name="elsewhere">The window the user went to since the press, or 0.</param>
    /// <param name="id">The request it belongs to.</param>
    private void ApplyOverlays(int id, nint client, IReadOnlyList<nint> alongside, Func<bool>? beforeCovers = null, Func<bool>? risen = null, List<nint>? covers = null, Func<nint>? elsewhere = null) =>
        _overlaySwap.Apply(client, SetShown, cover =>
        {
            if (!Still(id)) return;
            bool front = risen?.Invoke() == true;
            bool shared = alongside.Prepend(client).Any(c => Overlap(cover, c));
            if (elsewhere?.Invoke() is { } user and not 0)
                foreach (var w in shared ? [cover, .. alongside, client] : new[] { cover }) IfStill(id, () => PlaceUnder(w, user), orNewer: true);
            else if (shared) CoverUnder(id, cover, client, alongside, front);
            else IfStill(id, () => LiftSoon(cover), orNewer: true);
            SetShown(cover, true);
            // Called off in that very moment. From here on, whoever called it off has the last word (OverlaySwap.Decided).
            if (!Still(id)) SetShown(cover, false);
            else covers?.Add(cover);
        }, beforeCovers);

    /// <summary>
    /// A cover whose spot has one of the press's own clients in it (a quarter inside a half): under the client in front,
    /// then the ones beside it between the two. The cover isn't left to its own thread like the rest: it has to be there
    /// first. That thread is LandMark's, so this doesn't wait for EVE. The ones beside it go here and not later: a press
    /// on another monitor may end this one before that, and the cover would stay over them.
    /// </summary>
    private void CoverUnder(int id, nint cover, nint client, IReadOnlyList<nint> alongside, bool risen)
    {
        if (risen)
        {
            Native.SetWindowPos(cover, client, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
            foreach (var a in alongside) IfStill(id, () => PlaceBehindSoon(a, client), orNewer: true);
            return;
        }
        Raise(cover);
        foreach (var c in alongside.Prepend(client)) IfStill(id, () => LiftSoon(c), orNewer: true);
    }

    /// <summary>Whether a request hasn't been called off. A newer press doesn't count as that: this one's covers are still wanted.</summary>
    private bool Still(int id)
    {
        lock (_focusLock) return _focusId == id || _focusTarget != 0;
    }

    /// <summary>
    /// Moves a window for a request, unless it was called off or (without <paramref name="orNewer"/>) a newer press took over.
    /// Inside the lock, so a hide or Apply Layout either stops it or comes after it. <paramref name="place"/> must not wait
    /// for any window's thread: LandMark's own may want the lock.
    /// </summary>
    private void IfStill(int id, Action place, bool orNewer = false)
    {
        lock (_focusLock)
            if (_focusId == id || (orNewer && _focusTarget != 0)) place();
    }

    /// <summary>Whether a client shares more than an edge with a cover, as they look on screen. One still coming back might.</summary>
    private static bool Overlap(nint a, nint b)
    {
        if (Native.IsIconic(b)) return true;
        return Shares(Native.GetFrameBounds(a) ?? Native.GetRect(a), Native.GetFrameBounds(b) ?? Native.GetRect(b));
    }

    /// <summary>Topmost, then straight back to normal: lifts it to the top of the normal windows without activating it.</summary>
    public void Raise(nint h)
    {
        // The calls below wait for the window's own thread, so not for a client that has stopped answering.
        if (Native.IsHungAppWindow(h))
        {
            LiftSoon(h);
            return;
        }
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
        // Newer than any press: that one leaves focus and order alone from here on.
        nint pressed = CallOff(out int id);
        lock (_focusLock)
        {
            NoteGave(h);
            _hid.Remove(h);
        }
        if (pressed != 0 && pressed != h) _overlaySwap.Drop([pressed], SetShown);
        bool ok = TakeFocus(h);
        ApplyOverlays(id, h, []);
        return ok;
    }

    public void EndFocusSoon()
    {
        if (CallOff(out _) is var pressed and not 0) _overlaySwap.Drop([pressed], SetShown);
    }

    /// <summary>Ends the newest press, wherever it is. Returns the client it was for, or 0.</summary>
    private nint CallOff(out int id)
    {
        lock (_focusLock)
        {
            nint pressed = _focusTarget;
            _focusNext = _focusTarget = 0;
            _focusAlong = [];
            id = ++_focusId;
            return pressed;
        }
    }

    /// <summary>
    /// <see cref="Native.BringWindowToTop"/> is what hands focus over while the queues are joined: without it, Windows
    /// refuses unless LandMark just got the hotkey (so for Macro Deck and the command line). It waits for the client.
    /// </summary>
    /// <param name="still">For a press: whether it still counts. Joining the queue can take a while, so that's asked right before focus.</param>
    private static bool TakeFocus(nint h, Func<bool>? still = null)
    {
        var fg = Native.GetForegroundWindow();
        if (fg == h) return true;
        uint fgThread = fg == IntPtr.Zero ? 0 : Native.GetWindowThreadProcessId(fg, out _);
        uint me = Native.GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != me && Native.AttachThreadInput(me, fgThread, true);
        try
        {
            if (still != null && !still()) return false;
            Native.BringWindowToTop(h);
            return Native.SetForegroundWindow(h) && Native.GetForegroundWindow() == h;
        }
        finally
        {
            if (attached) Native.AttachThreadInput(me, fgThread, false);
        }
    }

    // Cycle stacked clients: a worker thread so the hotkey never waits on EVE, newest request wins.
    // _focusId changes with every press and every cancel, so the worker can tell its request is out of date.
    private readonly object _focusLock = new();
    private nint _focusNext, _focusTarget;
    // The newest request's clients on the other sides (a monitor that cycles together).
    private nint[] _focusAlong = [];
    private int _focusId;
    /// <summary>The change of overlays that came with the newest request (<see cref="OverlaySwap.Version"/>).</summary>
    private int _focusChange;
    /// <summary>The window in front at the newest press, and whether Windows may still move on from it by itself (it was just hidden).</summary>
    private nint _focusFrom;
    private bool _focusFromHidden;
    /// <summary>When LandMark last gave a client focus: one of them coming to the front just after isn't the user going elsewhere.</summary>
    private readonly Dictionary<nint, long> _gave = new();
    /// <summary>Under _focusLock.</summary>
    private void NoteGave(nint h)
    {
        long now = Environment.TickCount64;
        foreach (var old in _gave.Where(g => now - g.Value > 2000).Select(g => g.Key).ToList()) _gave.Remove(old);
        _gave[h] = now;
    }
    /// <summary>The clients hidden last, and when: Windows then picks another window by itself.</summary>
    private HashSet<nint> _hid = [];
    private long _hidAt = -10_000;
    private readonly AutoResetEvent _focusWake = new(false);
    private Thread? _focusThread;

    public void FocusSoon(nint h, IReadOnlyList<nint> alongside)
    {
        nint from = Native.GetForegroundWindow();
        long now = Environment.TickCount64;
        lock (_focusLock)
        {
            _focusFrom = from;
            _focusFromHidden = IsMinimized(from) || (now - _hidAt < 1000 && (from == 0 || _hid.Contains(from)));
            NoteGave(h);
            _focusAlong = alongside.ToArray();
            _focusNext = _focusTarget = h;
            _focusChange = _overlaySwap.Version;
            _focusId++;
        }
        if (_focusThread == null)
        {
            _focusThread = new Thread(FocusLoop) { IsBackground = true, Name = "LandMark focus" };
            _focusThread.Start();
        }
        _focusWake.Set();
    }

    /// <summary>Restores already asked for can't be taken back; <see cref="Minimize"/> queues up behind them.</summary>
    public void CancelFocusSoon(IReadOnlyCollection<nint> windows)
    {
        _overlaySwap.Drop(windows, SetShown);
        lock (_focusLock)
        {
            long now = Environment.TickCount64;
            _hid = now - _hidAt < 1000 ? [.. _hid, .. windows] : [.. windows];
            _hidAt = now;
            _focusAlong = _focusAlong.Except(windows).ToArray();
            if (!windows.Contains(_focusTarget)) return;
            _focusNext = _focusTarget = 0;
            _focusAlong = [];
            _focusId++;
        }
    }

    private void FocusLoop()
    {
        // Clients of presses that newer ones overtook, also the ones beside the focused client: they may still come up.
        var before = new HashSet<nint>();
        // Those of them that were being brought back: Windows can hand focus to one as it comes up.
        var coming = new HashSet<nint>();
        var watch = new FocusWatch(before, coming);
        while (true)
        {
            _focusWake.WaitOne();
            nint h, from;
            int id, change;
            bool fromHidden;
            lock (_focusLock)
            {
                (h, id, change) = (_focusNext, _focusId, _focusChange);
                (from, fromHidden) = (_focusFrom, _focusFromHidden);
                _focusNext = 0;
            }
            if (h == 0) continue;
            Native.TimeBeginPeriod(1);   // the short waits below are really short
            try
            {
                var sw = Stopwatch.StartNew();
                long restored = 0;
                nint[] along = [];
                var back = watch.Back;   // clients this press brings back
                // Whether something newer took over: a press (when these clients finish restoring, they go behind its
                // clients), or a hide or Apply Layout (nothing more to do).
                bool TakenOver()
                {
                    lock (_focusLock)
                    {
                        if (_focusId == id) return false;
                        var (newer, newest) = (_focusNext, _focusAlong);
                        if (newer == 0)
                        {
                            before.Clear();
                            coming.Clear();
                            return true;
                        }
                        before.UnionWith(along.Prepend(h));
                        coming.UnionWith(back);
                        foreach (var late in back)
                            if (late != newer && !newest.Contains(late)) PlaceBehindSoon(late, newest.Length > 0 ? newest[0] : newer);
                        return true;
                    }
                }
                // The window the user went to since the press, or 0. Not one LandMark brought forward, nor the one Windows
                // picks by itself when the window in front was hidden or closed: any other after that is the user's.
                // With nothing in front at the press, a window that comes up at once was already on its way.
                watch.Press(h, from);
                bool WindowsMayPick() => fromHidden || (from == 0 ? sw.ElapsedMilliseconds < 200 : !Native.IsWindowVisible(from) || Native.IsIconic(from));
                nint UserIn()
                {
                    watch.Look(IsMinimized, Milliseconds());   // also while the client to focus takes longer
                    var now = Native.GetForegroundWindow();
                    long ms = Environment.TickCount64;
                    bool given;
                    lock (_focusLock)
                        given = (_gave.TryGetValue(now, out var at) && ms - at < 700) || (ms - _hidAt < 1000 && _hid.Contains(now));
                    return watch.User(now, given, WindowsMayPick(), Milliseconds());
                }
                // The same once it has lasted a moment: Windows puts windows of its own in front in passing.
                nint UserWentTo()
                {
                    var asked = Stopwatch.StartNew();
                    nint last = 0;
                    long since = 0;
                    while (UserIn() is var user and not 0 && Volatile.Read(ref _focusId) == id)
                    {
                        if (user != last) (last, since) = (user, asked.ElapsedMilliseconds);
                        else if (asked.ElapsedMilliseconds - since >= 30) return user;
                        if (asked.ElapsedMilliseconds >= 120) return user;
                        Thread.Sleep(2);
                    }
                    return 0;
                }
                nint went = 0;
                // Put away a moment ago and still to be minimized: it comes back from that, or it would go down with focus.
                long asked = _leaving.TryGetValue(h, out var since) ? since : 0;
                while (Leaving(h) && Volatile.Read(ref _focusId) == id)
                {
                    UserIn();   // notes what Windows picks
                    Thread.Sleep(2);
                }
                if (asked != 0 && Environment.TickCount64 - asked >= 3000 && !Native.IsIconic(h) && Volatile.Read(ref _focusId) == id)
                {
                    // Not answering, and it still has that request waiting.
                    Log.Write("Cycle stacked clients: the client didn't answer within 3 seconds, so it wasn't given focus.");
                    _overlaySwap.Drop([h], SetShown, change);
                    continue;
                }
                if (Native.IsIconic(h))
                {
                    // Not ShowWindow: it waits until EVE has finished restoring, and a hung client would block every later press.
                    // Asked for inside the lock, so a hide either stops it here or queues its minimize behind it.
                    lock (_focusLock)
                    {
                        if (_focusId != id)
                        {
                            if (_focusTarget != 0) continue;
                            before.Clear();   // hidden: nothing of the presses before is still to come up
                            coming.Clear();
                            continue;
                        }
                        watch.BringBack(h);
                        Native.ShowWindowAsync(h, Native.SW_SHOWNOACTIVATE);
                        along = _focusAlong;
                        foreach (var a in along)
                            if ((Native.IsIconic(a) || Leaving(a)) && watch.BringBack(a)) Native.ShowWindowAsync(a, Native.SW_SHOWNOACTIVATE);
                    }
                    while (Native.IsIconic(h) && Volatile.Read(ref _focusId) == id && sw.ElapsedMilliseconds < 3000)
                    {
                        UserIn();   // notes what Windows picks
                        Thread.Sleep(2);
                    }
                    if (TakenOver()) continue;
                    if (Native.IsIconic(h))
                    {
                        // Not answering. The calls below would wait for it, and no later press would get through.
                        Log.Write("Cycle stacked clients: the client didn't restore within 3 seconds, so it wasn't given focus.");
                        _overlaySwap.Drop([h], SetShown, change);   // or its names would wait for it from now on
                        continue;
                    }
                    restored = sw.ElapsedMilliseconds;
                    went = UserWentTo();   // coming back can take a while: focus is then the user's to keep
                }
                // LandMark just received the hotkey, so Windows lets it hand focus on directly: no joining EVE's
                // input queue and no extra raise, which both wait for EVE to answer. The slower Focus is the fallback.
                bool rises = Native.GetForegroundWindow() != h;
                bool ok = false, current;
                lock (_focusLock)
                {
                    current = _focusId == id;
                    if (current && went == 0) ok = Native.SetForegroundWindow(h);
                }
                if (!current)
                {
                    TakenOver();
                    continue;
                }
                var keep = new FocusKeeper(watch);
                if (!ok && went == 0) went = UserWentTo();
                // This may wait for the client, so not if it has stopped answering.
                bool MayAsk() => Volatile.Read(ref _focusId) == id && !Native.IsIconic(h) && !Native.IsHungAppWindow(h) && UserIn() == 0;
                if (!ok && went == 0 && MayAsk()) ok = TakeFocus(h, MayAsk);
                if (!ok && went == 0 && (went = UserWentTo()) == 0) IfStill(id, () => LiftSoon(h));
                if (went != 0)
                {
                    IfStill(id, () => PlaceUnder(h, went));
                    keep.Over = true;
                }
                // The other sides' clients: just behind this one, so over every other window. Each request waits in its
                // own client's queue, and a hide either stops it here or queues its minimize behind it.
                lock (_focusLock)
                {
                    along = _focusId == id ? _focusAlong : [];
                    foreach (var a in along)
                        if ((Native.IsIconic(a) || Leaving(a)) && watch.BringBack(a)) Native.ShowWindowAsync(a, Native.SW_SHOWNOACTIVATE);
                }
                var late = back.Union(coming).Where(w => w != h).ToHashSet();
                bool? risen = null;
                bool Risen() => risen ??= went == 0 && WaitForRise(h, late, id, rises, before, keep);
                // The window the user went to since, or 0: this press then stays under it.
                nint Elsewhere() => went != 0 ? went : !ok ? UserIn() : keep.Over && Native.GetForegroundWindow() is var now && now != h ? now : 0;
                var covers = new List<nint>();
                // The names change at once, the covers together with the client.
                ApplyOverlays(id, h, along, () =>
                {
                    Risen();
                    return Still(id);   // not when the user hid the clients meanwhile
                }, Risen, covers, Elsewhere);
                if (along.Length > 0)
                {
                    bool front = Risen();
                    nint user = Elsewhere();
                    lock (_focusLock)
                        if (_focusId == id)
                            foreach (var a in _focusAlong)
                                if (user != 0) PlaceUnder(a, user);
                                else if (front) PlaceBehindSoon(a, h);
                                else LiftSoon(a);
                }
                if (!ok || sw.ElapsedMilliseconds > 50)
                    Log.Write($"Cycle stacked clients: focus took {sw.ElapsedMilliseconds} ms{(restored > 0 ? $", {restored} of them restoring the client" : "")}{(ok ? "" : went != 0 ? " (not given: the user had gone to another window)" : " (refused; raised instead)")}.");
                before.ExceptWith(along.Prepend(h));
                if (went == 0 && (before.Count > 0 || along.Length > 1 || back.Count > 0 || (covers.Count > 0 && along.Length > 0))) StayOver(h, along, late, id, before, covers, keep);
                lock (_focusLock)
                    if (_focusId == id || _focusTarget == 0)   // nothing newer, or hidden
                    {
                        before.Clear();
                        coming.Clear();
                    }
                    else
                    {
                        before.UnionWith(along.Prepend(h));
                        coming.UnionWith(back);
                    }
            }
            catch (Exception ex)
            {
                Log.Write(ex);
            }
            finally
            {
                Native.TimeEndPeriod(1);
            }
        }
    }

    /// <summary>
    /// Both requests wait in the client's own queue, so they run one right after the other: a restored window lands on
    /// top of the others, and is put behind <paramref name="front"/> before it's drawn there.
    /// </summary>
    public void RestoreBehind(nint h, nint front)
    {
        Native.ShowWindowAsync(h, Native.SW_SHOWNOACTIVATE);
        PlaceBehindSoon(h, front);
    }

    /// <summary>
    /// Waits until a client that was given focus is over every other normal window. SetForegroundWindow returns before
    /// that: Windows moves the window once its own thread gets to it, for EVE about a frame later. False if it isn't
    /// there in time, or when a newer press or a hide took over. Now and then something stays over it all the same: then
    /// it's lifted, or the clients beside it would go over everything and it wouldn't.
    /// </summary>
    private bool WaitForRise(nint h, HashSet<nint> back, int id, bool rises, HashSet<nint> before, FocusKeeper keep)
    {
        var sw = Stopwatch.StartNew();
        long lifted = 0, over = 0;
        while (Above(h).Any())
        {
            long ms = sw.ElapsedMilliseconds;
            if (ms >= (rises ? 500 : 200) || Volatile.Read(ref _focusId) != id) return false;
            KeepFocus(h, back, id, keep);
            if (keep.Over && Native.GetForegroundWindow() != h) return false;   // the user went elsewhere
            LiftOver(h, id, before, sw, ref lifted);
            if (ms >= over + (rises || over > 0 ? 100 : 0) && Native.GetForegroundWindow() == h)
            {
                IfStill(id, () => LiftFocusedSoon(h));
                over = Math.Max(1, ms);
            }
            Thread.Sleep(1);
        }
        return true;
    }

    /// <summary>
    /// A client that was given focus and lost it again to a newer press still comes up when its thread gets to it, by
    /// then over the newer one: the user would type into a client they can't see. For a moment, that's put right, also
    /// for the clients beside it. Those are moved by their own threads, in any order: where one's spot lies inside
    /// another's, the smaller one (later in <paramref name="along"/>) belongs on top. Such a client can come up over a
    /// cover too, which would then hide nothing.
    /// </summary>
    private void StayOver(nint h, nint[] along, HashSet<nint> back, int id, HashSet<nint> before, List<nint> covers, FocusKeeper keep)
    {
        var sw = Stopwatch.StartNew();
        long lifted = 0;
        var placed = new long[along.Length];
        var covered = new long[covers.Count];
        var all = before.Concat(along).Concat(covers).Append(h).ToHashSet();
        var topmost = new Dictionary<nint, long>();
        while ((sw.ElapsedMilliseconds < 300 || keep.Watch.ElapsedMilliseconds < keep.Until) && Volatile.Read(ref _focusId) == id)
        {
            KeepFocus(h, back, id, keep);
            // Nothing that could still go wrong.
            if (keep.Over && before.Count == 0 && along.Length <= 1 && (covers.Count == 0 || along.Length == 0) && topmost.Count == 0 && sw.ElapsedMilliseconds >= 60) return;
            // Topmost for longer than a lift takes: it was placed behind a window just being lifted, and stays over everything.
            foreach (var w in all)
                if ((Native.GetExStyle(w) & Native.WS_EX_TOPMOST) == 0) topmost.Remove(w);
                else if (!topmost.TryGetValue(w, out var since)) topmost[w] = sw.ElapsedMilliseconds;
                else if (sw.ElapsedMilliseconds - since >= 20)
                {
                    IfStill(id, () => PlaceBehindSoon(w, Native.HWND_NOTOPMOST));
                    topmost.Remove(w);
                }
            LiftOver(h, id, before, sw, ref lifted);
            for (int i = 0; i < along.Length && Native.GetForegroundWindow() == h; i++)
            {
                var a = along[i];
                if (i == 0 && before.Count == 0) continue;
                if ((placed[i] != 0 && sw.ElapsedMilliseconds - placed[i] < 20) || Native.IsIconic(a)) continue;
                if (!Above(a).Any(w => (before.Contains(w) || Array.IndexOf(along, w, 0, i) >= 0) && Overlap(w, a))) continue;
                lock (_focusLock)
                    if (_focusId == id && _focusAlong.Contains(a)) PlaceBehindSoon(a, h);
                placed[i] = Math.Max(1, sw.ElapsedMilliseconds);
            }
            for (int i = 0; i < covers.Count && Native.GetForegroundWindow() == h; i++)
            {
                var cover = covers[i];
                if (covered[i] != 0 && sw.ElapsedMilliseconds - covered[i] < 20) continue;
                // A cover belongs over the clients of earlier presses, and under this one's: it and they are moved by
                // different threads, so putting the first right can upset the second.
                bool under = before.Count > 0 && Above(cover).Any(w => before.Contains(w) && Overlap(cover, w));
                var own = along.Prepend(h).Where(c => !Native.IsIconic(c) && Overlap(cover, c)).ToList();
                bool shared = own.Count > 0;
                if (!under && !own.Any(c => IsOver(cover, c))) continue;
                // Inside the lock nothing may wait for the cover's thread: it's LandMark's own, and may want the lock.
                lock (_focusLock)
                    if (_focusId == id && shared)
                    {
                        // The cover goes behind the lowest of them, not behind the one in front: whichever thread is last, it's right.
                        if (IsOver(cover, h)) LiftFocusedSoon(h);
                        foreach (var a in _focusAlong) PlaceBehindSoon(a, h);
                        PlaceBehindSoon(cover, _focusAlong.Where(own.Contains).FirstOrDefault(h));
                    }
                    else if (_focusId == id) LiftSoon(cover);
                covered[i] = Math.Max(1, sw.ElapsedMilliseconds);
            }
            Thread.Sleep(2);
        }
    }

    /// <summary>
    /// Windows can say yes to focus for a client that's just coming back and then give it to one restored along with it
    /// (stand-ins, right after everything was hidden). Asks again, at most every 20 ms, but only while focus is on one of
    /// those. Over once the client has kept focus for a moment with all of them up, after 0.3 s (longer while one is still
    /// to come up), or when the user or LandMark gave it to anything else: from then on, a change is the user's.
    /// </summary>
    private void KeepFocus(nint h, HashSet<nint> back, int id, FocusKeeper keep)
    {
        if (keep.Over) return;
        long ms = keep.Watch.ElapsedMilliseconds;
        // The ones still to come up, each until it has: later, going down again is another matter.
        keep.Coming ??= back.ToHashSet();
        keep.Coming.RemoveWhere(w => !IsMinimized(w));
        keep.Focus.Look(IsMinimized, Milliseconds());
        if (keep.Coming.Count > 0 && ms < 1000) keep.Until = Math.Max(keep.Until, ms + 100);
        var now = Native.GetForegroundWindow();
        if (now == h)
        {
            keep.Had = true;
            keep.Focus.Arrived();
            if (keep.Since < 0) keep.Since = ms;
            keep.Over = ms - keep.Since >= 60 && (keep.Coming.Count == 0 ? ms >= keep.Until - 40 : ms >= 1000);
            return;
        }
        keep.Since = -1;
        if (ms >= Math.Max(300, keep.Until))
        {
            keep.Over = true;
            return;
        }
        if (now == 0) return;   // in between
        // A client takes focus by itself only as it comes up. Later than that (nobody clicks this soon), the user went to it.
        if (!back.Contains(now) || !keep.Focus.ByItself(now, Milliseconds()))
        {
            // Right after the request, the window before may still be the one in front.
            keep.Over = keep.Had || ms > 100;
            return;
        }
        if (keep.Asked >= 0 && ms - keep.Asked < 20) return;
        bool asked = false;
        lock (_focusLock)
        {
            if (_focusId != id) keep.Over = true;
            else asked = Native.SetForegroundWindow(h);
        }
        if (!asked && !keep.Over && !Native.IsHungAppWindow(h)) TakeFocus(h, () => Volatile.Read(ref _focusId) == id && back.Contains(Native.GetForegroundWindow()));
        keep.Asked = ms;
    }

    /// <summary>Finer than <see cref="Environment.TickCount64"/>, which can be 16 ms behind.</summary>
    private static long Milliseconds() => (long)Stopwatch.GetElapsedTime(0).TotalMilliseconds;

    private sealed class FocusKeeper(FocusWatch focus)
    {
        public readonly Stopwatch Watch = Stopwatch.StartNew();
        /// <summary>Since when the client has focus, and when it was last asked for again (ms; -1: not).</summary>
        public long Since = -1, Asked = -1;
        /// <summary>It had focus at least once.</summary>
        public bool Had;
        public bool Over;
        /// <summary>Clients restored along with it that aren't up yet, and how long to look after focus because of them (ms).</summary>
        public HashSet<nint>? Coming;
        public readonly FocusWatch Focus = focus;
        public long Until;
    }

    /// <summary>Lifts a client that has focus over one of these, at most every 20 ms: it may take a frame.</summary>
    private void LiftOver(nint h, int id, HashSet<nint> before, Stopwatch sw, ref long lifted)
    {
        if (before.Count == 0 || (lifted != 0 && sw.ElapsedMilliseconds - lifted < 20)) return;
        if (Native.GetForegroundWindow() != h || !Above(h).Any(before.Contains)) return;
        IfStill(id, () => LiftFocusedSoon(h));
        lifted = Math.Max(1, sw.ElapsedMilliseconds);
    }

    /// <summary>As <see cref="Raise"/>, without waiting for the window's own thread: both steps wait in its queue.</summary>
    private static void LiftSoon(nint h)
    {
        const uint flags = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER | Native.SWP_ASYNCWINDOWPOS;
        Native.SetWindowPos(h, Native.HWND_TOPMOST, 0, 0, 0, 0, flags);
        Native.SetWindowPos(h, Native.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
    }

    /// <summary>
    /// Lifts the client that has focus, which Windows allows without the detour over topmost: a window placed behind it
    /// in that very moment would become topmost too, and stay it.
    /// </summary>
    private static void LiftFocusedSoon(nint h) => PlaceBehindSoon(h, Native.HWND_TOP);

    /// <summary>Right under the window the user is in; under a topmost one means on top of the normal windows.</summary>
    private static void PlaceUnder(nint h, nint front)
    {
        if ((Native.GetExStyle(front) & Native.WS_EX_TOPMOST) != 0) LiftSoon(h);
        else PlaceBehindSoon(h, front);
    }

    private static void PlaceBehindSoon(nint h, nint front) => Native.SetWindowPos(h, front, 0, 0, 0, 0,
        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER | Native.SWP_ASYNCWINDOWPOS);

    public void RequestClose(nint h) => Native.PostMessage(h, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

    // ───────────────────────────── Coverage ─────────────────────────────

    public IReadOnlyList<CoveringWindow> WindowsAbove(nint window) =>
        Above(window).Select(h => new CoveringWindow(h, Native.ProcessIdOf(h), Native.GetFrameBounds(h) ?? Native.GetRect(h))).ToList();

    /// <summary>Whether one window is anywhere above another. Unlike <see cref="Above"/>, this sees LandMark's covers.</summary>
    private static bool IsOver(nint upper, nint lower)
    {
        int guard = 0;
        for (var h = Native.GetWindow(lower, Native.GW_HWNDPREV); h != IntPtr.Zero && guard++ < 1000; h = Native.GetWindow(h, Native.GW_HWNDPREV))
            if (h == upper) return true;
        return false;
    }

    /// <summary>The windows of <see cref="WindowsAbove"/>, from the nearest up, one at a time.</summary>
    private static IEnumerable<nint> Above(nint window)
    {
        int guard = 0;
        for (var h = Native.GetWindow(window, Native.GW_HWNDPREV); h != IntPtr.Zero && guard++ < 1000; h = Native.GetWindow(h, Native.GW_HWNDPREV))
        {
            if (!Native.IsWindowVisible(h) || Native.IsIconic(h)) continue;
            long ex = Native.GetExStyle(h);
            // Always-on-top windows don't count: they're overlays (often invisible, like display-utility
            // snap zones), and no normal window can be brought above them anyway.
            if ((ex & Native.WS_EX_TOPMOST) != 0) continue;
            if ((ex & Native.WS_EX_TRANSPARENT) != 0 || Native.IsNearlyInvisible(h) || Native.IsCloaked(h)) continue;   // the slowest question last
            if ((ex & Native.WS_EX_NOACTIVATE) != 0 && Native.ProcessIdOf(h) == (uint)Environment.ProcessId) continue;   // LandMark's own dark cover
            yield return h;
        }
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
