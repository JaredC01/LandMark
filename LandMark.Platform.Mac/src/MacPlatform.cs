using System.Diagnostics;
using System.Runtime.InteropServices;
using static LandMark.Platform.Mac.Native;

namespace LandMark.Platform.Mac;

/// <summary>
/// The engine's window operations on macOS, through the Accessibility API (AX) and CoreGraphics.
/// Window handles are CGWindowIDs (from _AXUIElementGetWindow) cast to nint.
///
/// Everything runs on the main thread: Avalonia's UI thread is the macOS main thread, and AX observer
/// sources are added to the main run loop, so <see cref="WindowChanged"/> is raised there too. The one
/// exception is the state cache: EVE answers each AX request only about once per frame (~17 ms), so the
/// engine's checks would stall the window (typing hiccups). A background thread reads every client's
/// title, frame, minimized, full screen and subrole (one batched request each) about once a second, and
/// the getters read that cache. An AX notification or LandMark's own move/hide/show invalidates a window's
/// entry, and the next getter reads it live once.
///
/// There's no system-wide "window created" hook, so <see cref="CandidateWindows"/> (called by the engine
/// at start and every 2 s) doubles as the poll that finds new EVE processes, attaches an observer, and
/// retries registrations that failed because the process had only just started.
/// </summary>
public sealed unsafe class MacPlatform : IWindowPlatform
{
    private const string EveProcessName = "exefile";

    /// <summary>Observer refcon flag: set for per-window registrations (low 32 bits = window id), clear for app ones (= pid).</summary>
    private const long WindowRefcon = 1L << 40;

    private static readonly string[] AppNotifications =
    {
        "AXWindowCreated", "AXWindowMoved", "AXWindowResized", "AXWindowMiniaturized", "AXWindowDeminiaturized",
        "AXApplicationHidden", "AXApplicationShown",
    };

    private static readonly string[] WindowNotifications = { "AXTitleChanged", "AXUIElementDestroyed" };

    /// <summary>AX calls to a busy client give up after this long instead of the 6 s default, so the UI never stalls for long.</summary>
    private const float MessagingTimeout = 1.5f;

    /// <summary>Observer → owning platform, for the static AX callback.</summary>
    private static readonly Dictionary<nint, MacPlatform> Owners = new();

    private sealed class App
    {
        public int Pid;
        public nint Element;                       // retained
        public nint Observer;                      // retained; 0 until created
        public readonly HashSet<string> Pending = new(AppNotifications);
        public readonly HashSet<uint> Windows = new();
        public bool LoggedFailure;
        public int ListCountdown;                  // scans until AXWindows is listed again (windows arrive by notification)
    }

    private sealed class Win
    {
        public uint Id;
        public int Pid;
        public nint Element;                       // retained
        public readonly HashSet<string> Pending = new(WindowNotifications);
    }

    private readonly Dictionary<int, App> _apps = new();
    private readonly Dictionary<uint, Win> _windows = new();
    private bool _eventsOn;
    private volatile bool _disposed;
    private bool _loggedUntrusted;

    /// <summary>Guards _windows / _apps changes against the refresher's snapshot (the main thread reads without it).</summary>
    private readonly object _sync = new();

    // State cache (guarded by _cacheLock). Versions change on invalidation, so a background read that started
    // before a move can't overwrite fresher knowledge.
    private readonly object _cacheLock = new();
    private readonly Dictionary<uint, WindowState> _state = new();
    /// <summary>Title bar heights of Windowed clients, measured once by the refresh thread (EVE answers slowly).</summary>
    private readonly Dictionary<uint, int> _titleBar = new();
    private readonly Dictionary<int, bool> _hidden = new();
    private readonly Dictionary<uint, int> _version = new();
    private readonly Dictionary<int, int> _appVersion = new();
    private Thread? _refresher;

    /// <summary>How often the background thread refreshes the state cache.</summary>
    private const int RefreshMs = 1000;

    /// <summary>Re-list each app's windows this often (in 2 s scans) as a safety net; new windows arrive by notification.</summary>
    private const int ListEveryScans = 15;

    public event Action<nint, WindowEvent>? WindowChanged;

    public MacPlatform()
    {
        EnsureAppKit();
    }

    // ───────────────────────────── Events ─────────────────────────────

    /// <summary>Fixed Window clients can only be moved from outside, never resized, so they always fill their display.</summary>
    public bool FixedWindowFillsDisplay => true;

    /// <summary>Full screen is composited here: an overlay over it costs nothing.</summary>
    public bool CoveringEndsFullscreen => false;

    public Rectangle? ExclusiveFullscreenArea() => null;

    /// <summary>On macOS the Dock setting is for windowed clients (fixed window ones always fill the display).</summary>
    public ClientMode? TaskbarSettingMode => null;

    public void StartEvents()
    {
        _eventsOn = true;
        try { Scan(); } catch (Exception ex) { Log.Write(ex); }
        if (_refresher == null)
        {
            _refresher = new Thread(RefreshLoop) { IsBackground = true, Name = "LandMark AX refresh" };
            _refresher.Start();
        }
    }

    private void Raise(uint id, WindowEvent ev)
    {
        if (!_eventsOn || _disposed) return;
        try { WindowChanged?.Invoke((nint)id, ev); }
        catch (Exception ex) { Log.Write(ex); }
    }

    [UnmanagedCallersOnly]
    private static void OnAxNotification(nint observer, nint element, nint notification, nint refcon)
    {
        try
        {
            MacPlatform? owner;
            lock (Owners) Owners.TryGetValue(observer, out owner);
            owner?.HandleNotification(element, Str(notification) ?? "", refcon);
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }

    private void HandleNotification(nint element, string name, nint refcon)
    {
        if (_disposed) return;
        long rc = refcon;
        if ((rc & WindowRefcon) != 0)
        {
            // Per-window registration: the refcon names the window (a destroyed element may not report it).
            uint id = (uint)(rc & 0xFFFFFFFF);
            switch (name)
            {
                case "AXUIElementDestroyed":
                    if (DropWindow(id)) Raise(id, WindowEvent.Destroyed);
                    break;
                case "AXTitleChanged":
                    Invalidate(id);
                    Raise(id, WindowEvent.TitleChanged);
                    break;
            }
            return;
        }

        int pid = (int)rc;
        switch (name)
        {
            case "AXApplicationHidden":
            case "AXApplicationShown":
                if (_apps.TryGetValue(pid, out var app))
                {
                    InvalidateApp(app);
                    foreach (var w in app.Windows.ToList())
                        Raise(w, name == "AXApplicationHidden" ? WindowEvent.MinimizeStart : WindowEvent.MinimizeEnd);
                }
                return;
            case "AXWindowCreated":
            {
                if (!_apps.TryGetValue(pid, out var owner) || GetString(element, "AXRole") != "AXWindow") return;
                if (WindowId(element) is not { } id) return;
                if (!_windows.ContainsKey(id)) AddWindow(owner, id, CFRetain(element));
                Raise(id, WindowEvent.Shown);
                return;
            }
        }

        WindowEvent? ev = name switch
        {
            "AXWindowMoved" or "AXWindowResized" => WindowEvent.Moved,
            "AXWindowMiniaturized" => WindowEvent.MinimizeStart,
            "AXWindowDeminiaturized" => WindowEvent.MinimizeEnd,
            _ => null,
        };
        if (ev is { } e && FindWindow(pid, element) is { } wid)
        {
            Invalidate(wid);
            Raise(wid, e);
        }
    }

    /// <summary>The cached window id for an element: its own id if it reports one, else a match by CFEqual.</summary>
    private uint? FindWindow(int pid, nint element)
    {
        if (WindowId(element) is { } id) return _windows.ContainsKey(id) ? id : null;
        if (!_apps.TryGetValue(pid, out var app)) return null;
        foreach (var w in app.Windows)
            if (_windows.TryGetValue(w, out var win) && CFEqual(win.Element, element) != 0) return w;
        return null;
    }

    // ───────────────────────────── Discovery and cache ─────────────────────────────

    /// <summary>
    /// Finds exefile processes, attaches observers (retrying failed registrations), picks up new windows,
    /// and returns the window ids of every client. A hidden app may list no AXWindows, so its last known
    /// windows are kept while the process lives.
    /// </summary>
    public IReadOnlyList<nint> CandidateWindows()
    {
        try
        {
            Scan();
            return _windows.Keys.Select(id => (nint)id).ToList();
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            return Array.Empty<nint>();
        }
    }

    private void Scan()
    {
        if (_disposed) return;
        // Without Accessibility permission every AX call fails, and calling into other apps makes macOS
        // show its "would like to control this computer" warning again. The shell asks for permission.
        if (AXIsProcessTrusted() == 0)
        {
            if (!_loggedUntrusted) Log.Write("No Accessibility permission yet: not looking for clients.");
            _loggedUntrusted = true;
            return;
        }
        _loggedUntrusted = false;
        var pids = EvePids();
        foreach (var gone in _apps.Keys.Where(p => !pids.Contains(p)).ToList()) DropApp(gone);

        foreach (var pid in pids)
        {
            if (!_apps.TryGetValue(pid, out var app))
            {
                var el = AXUIElementCreateApplication(pid);
                if (el == 0) continue;
                AXUIElementSetMessagingTimeout(el, MessagingTimeout);
                app = new App { Pid = pid, Element = el };
                lock (_sync) _apps[pid] = app;
            }
            EnsureObserver(app);

            // Listing windows is a slow round trip to EVE. New windows arrive by AXWindowCreated, so list
            // only until the app has a window, and then now and then as a safety net.
            bool settled = app.Windows.Count > 0 && app.Windows.All(id => _windows.TryGetValue(id, out var w) && w.Pending.Count == 0);
            if (settled && --app.ListCountdown > 0) continue;
            app.ListCountdown = ListEveryScans;

            var seen = new HashSet<uint>();
            var listed = GetArray(app.Element, "AXWindows", out int err);
            foreach (var w in listed)
            {
                if (WindowId(w) is not { } id)
                {
                    CFRelease(w);
                    continue;
                }
                seen.Add(id);
                if (_windows.TryGetValue(id, out var known))
                {
                    CFRelease(w);
                    RegisterWindow(app, known);
                }
                else
                {
                    AddWindow(app, id, w);
                }
            }

            // Windows the app no longer lists (and that aren't just hidden) are dropped once their element is dead.
            if (err == AXSuccess && !IsHidden(app))
                foreach (var id in app.Windows.Where(i => !seen.Contains(i)).ToList())
                    if (_windows.TryGetValue(id, out var win) && IsDead(win))
                        DropWindow(id);
        }
    }

    private static bool IsDead(Win win)
    {
        int e = Get(win.Element, "AXRole", out var role);
        if (role != 0) CFRelease(role);
        return e == AXErrorInvalidUIElement;
    }

    private static HashSet<int> EvePids()
    {
        var set = new HashSet<int>();
        foreach (var p in Process.GetProcessesByName(EveProcessName))
        {
            try { set.Add(p.Id); }
            catch { }
            finally { p.Dispose(); }
        }
        return set;
    }

    private void EnsureObserver(App app)
    {
        if (app.Observer == 0)
        {
            int e = AXObserverCreate(app.Pid, &OnAxNotification, out var obs);
            if (e != AXSuccess || obs == 0)
            {
                LogOnce(app, $"AXObserverCreate failed for pid {app.Pid}: {Err(e)}");
                return;
            }
            app.Observer = obs;
            lock (Owners) Owners[obs] = this;
            CFRunLoopAddSource(CFRunLoopGetMain(), AXObserverGetRunLoopSource(obs), kCFRunLoopCommonModes);
        }

        foreach (var n in app.Pending.ToList())
        {
            int e = AXObserverAddNotification(app.Observer, app.Element, S(n), app.Pid);
            if (e == AXSuccess || e == AXErrorNotificationAlreadyRegistered) app.Pending.Remove(n);
            // Right after launch the app can't answer yet (CannotComplete); without permission nothing works
            // (APIDisabled). Both are retried on the next scan. Anything else won't get better.
            else if (e != AXErrorCannotComplete && e != AXErrorAPIDisabled)
            {
                app.Pending.Remove(n);
                Log.Write($"Couldn't watch {n} for pid {app.Pid}: {Err(e)}");
            }
            else LogOnce(app, $"Watching pid {app.Pid} isn't possible yet ({Err(e)}); retrying.");
        }
    }

    private static void LogOnce(App app, string text)
    {
        if (app.LoggedFailure) return;
        app.LoggedFailure = true;
        Log.Write(text);
    }

    /// <summary>Caches a window. Takes ownership of one retain on <paramref name="element"/>.</summary>
    private void AddWindow(App app, uint id, nint element)
    {
        AXUIElementSetMessagingTimeout(element, MessagingTimeout);
        var win = new Win { Id = id, Pid = app.Pid, Element = element };
        lock (_sync)
        {
            _windows[id] = win;
            app.Windows.Add(id);
        }
        RegisterWindow(app, win);
    }

    private static void RegisterWindow(App app, Win win)
    {
        if (app.Observer == 0 || win.Pending.Count == 0) return;
        foreach (var n in win.Pending.ToList())
        {
            int e = AXObserverAddNotification(app.Observer, win.Element, S(n), (nint)(WindowRefcon | win.Id));
            if (e == AXSuccess || e == AXErrorNotificationAlreadyRegistered) win.Pending.Remove(n);
            else if (e != AXErrorCannotComplete && e != AXErrorAPIDisabled) win.Pending.Remove(n);
        }
    }

    private bool DropWindow(uint id)
    {
        Win? win;
        lock (_sync)
        {
            if (!_windows.Remove(id, out win)) return false;
            if (_apps.TryGetValue(win.Pid, out var a)) a.Windows.Remove(id);
        }
        Invalidate(id);
        lock (_cacheLock) _titleBar.Remove(id);
        if (_apps.TryGetValue(win.Pid, out var app))
        {
            if (app.Observer != 0)
                foreach (var n in WindowNotifications)
                    AXObserverRemoveNotification(app.Observer, win.Element, S(n));
        }
        CFRelease(win.Element);
        return true;
    }

    private void DropApp(int pid)
    {
        App? app;
        var dropped = new List<Win>();
        lock (_sync)
        {
            if (!_apps.Remove(pid, out app)) return;
            foreach (var id in app.Windows.ToList())
                if (_windows.Remove(id, out var win)) dropped.Add(win);
        }
        foreach (var win in dropped)
        {
            Invalidate(win.Id);
            lock (_cacheLock) _titleBar.Remove(win.Id);
            CFRelease(win.Element);
        }
        InvalidateApp(app);
        if (app.Observer != 0)
        {
            foreach (var n in AppNotifications) AXObserverRemoveNotification(app.Observer, app.Element, S(n));
            CFRunLoopRemoveSource(CFRunLoopGetMain(), AXObserverGetRunLoopSource(app.Observer), kCFRunLoopCommonModes);
            lock (Owners) Owners.Remove(app.Observer);
            CFRelease(app.Observer);
        }
        CFRelease(app.Element);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; // stops the refresher; it holds its own retains, so releasing here is safe
        try
        {
            foreach (var pid in _apps.Keys.ToList()) DropApp(pid);
            lock (_sync)
            {
                foreach (var win in _windows.Values) CFRelease(win.Element);
                _windows.Clear();
            }
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }

    private bool TryGet(nint h, out Win win, out App app)
    {
        app = null!;
        return _windows.TryGetValue((uint)h, out win!) && _apps.TryGetValue(win.Pid, out app!);
    }

    /// <summary>Whether the client's app is hidden (cached; read live when unknown).</summary>
    private bool IsHidden(App app)
    {
        int ver;
        lock (_cacheLock)
        {
            if (_hidden.TryGetValue(app.Pid, out var h)) return h;
            ver = _appVersion.GetValueOrDefault(app.Pid);
        }
        var live = GetBool(app.Element, "AXHidden");
        if (live is { } v)
            lock (_cacheLock)
                if (_appVersion.GetValueOrDefault(app.Pid) == ver) _hidden[app.Pid] = v;
        return live == true;
    }

    // ───────────────────────────── State cache ─────────────────────────────

    /// <summary>A window's cached state, read live (and cached) when there's no entry. Null if EVE didn't answer.</summary>
    private WindowState? State(Win win)
    {
        int ver;
        lock (_cacheLock)
        {
            if (_state.TryGetValue(win.Id, out var s)) return s;
            ver = _version.GetValueOrDefault(win.Id);
        }
        var live = ReadWindowState(win.Element);
        if (live != null)
            lock (_cacheLock)
                if (_version.GetValueOrDefault(win.Id) == ver) _state[win.Id] = live;
        return live;
    }

    /// <summary>Forgets a window's cached state, so the next getter reads it live.</summary>
    private void Invalidate(uint id)
    {
        lock (_cacheLock)
        {
            _state.Remove(id);
            _version[id] = _version.GetValueOrDefault(id) + 1;
        }
    }

    private void InvalidateApp(App app)
    {
        lock (_cacheLock)
        {
            _hidden.Remove(app.Pid);
            _appVersion[app.Pid] = _appVersion.GetValueOrDefault(app.Pid) + 1;
        }
        foreach (var id in app.Windows.ToList()) Invalidate(id);
    }

    /// <summary>Background: refreshes every client's cached state about once a second, off the main thread.</summary>
    private void RefreshLoop()
    {
        while (!_disposed)
        {
            Thread.Sleep(RefreshMs);
            if (_disposed) break;
            try { RefreshOnce(); }
            catch (Exception ex) { Log.Write(ex); }
        }
    }

    private void RefreshOnce()
    {
        if (AXIsProcessTrusted() == 0) return;
        var wins = new List<(uint Id, nint El, int Ver)>();
        var apps = new List<(int Pid, nint El, int Ver)>();
        lock (_sync)
        {
            lock (_cacheLock)
            {
                foreach (var w in _windows.Values) wins.Add((w.Id, CFRetain(w.Element), _version.GetValueOrDefault(w.Id)));
                foreach (var a in _apps.Values) apps.Add((a.Pid, CFRetain(a.Element), _appVersion.GetValueOrDefault(a.Pid)));
            }
        }
        try
        {
            foreach (var (pid, el, ver) in apps)
            {
                if (_disposed) return;
                if (GetBool(el, "AXHidden") is not { } hidden) continue;
                lock (_cacheLock)
                    if (_appVersion.GetValueOrDefault(pid) == ver) _hidden[pid] = hidden;
            }
            foreach (var (id, el, ver) in wins)
            {
                if (_disposed) return;
                if (ReadWindowState(el) is not { } s) continue;
                lock (_cacheLock)
                    if (_version.GetValueOrDefault(id) == ver) _state[id] = s;
                bool titled = s.Subrole == "AXStandardWindow" && s.Rect is not null;
                bool known;
                lock (_cacheLock)
                {
                    if (!titled) _titleBar.Remove(id); // measured again if it turns Windowed
                    known = _titleBar.ContainsKey(id);
                }
                if (titled && !known && MeasureTitleBar(el, s.Rect!.Value.Y) is { } bar)
                    lock (_cacheLock) _titleBar[id] = bar;
            }
        }
        finally
        {
            foreach (var w in wins) CFRelease(w.El);
            foreach (var a in apps) CFRelease(a.El);
        }
    }

    // ───────────────────────────── Displays and windows ─────────────────────────────

    public List<MonitorInfo> GetMonitors()
    {
        try { return MacMonitors.Enumerate(); }
        catch (Exception ex)
        {
            Log.Write(ex);
            return new List<MonitorInfo>();
        }
    }

    /// <summary>A known AXWindow of an exefile process.</summary>
    public bool IsCandidate(nint h) => _windows.ContainsKey((uint)h);

    public bool Exists(nint h)
    {
        if (!TryGet(h, out var win, out var app)) return false;
        if (!ProcessAlive(app.Pid))
        {
            DropApp(app.Pid);
            return false;
        }
        if (State(win) is { Dead: true })
        {
            DropWindow(win.Id);
            return false;
        }
        return true; // a busy client (no answer) still exists
    }

    public uint ProcessId(nint h) => _windows.TryGetValue((uint)h, out var w) ? (uint)w.Pid : 0;

    public string Title(nint h) => _windows.TryGetValue((uint)h, out var w) ? State(w)?.Title ?? "" : "";

    /// <summary>Minimized, or hidden (how Fixed Window clients are put away).</summary>
    public bool IsMinimized(nint h) =>
        TryGet(h, out var win, out var app) && (State(win)?.Minimized == true || IsHidden(app));

    public bool IsMaximized(nint h) => false;

    public Rectangle GetRect(nint h)
    {
        if (!_windows.TryGetValue((uint)h, out var w)) return Rectangle.Empty;
        return State(w)?.Rect ?? Rectangle.Empty;
    }

    /// <summary>Mac windows have no invisible borders: the visible frame is the window rectangle.</summary>
    public Rectangle? GetVisibleRect(nint h) => GetRect(h);

    public string GameLogFolder() => LandMark.Combat.GameLogReader.InDocuments(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents"));

    /// <summary>Windowed clients only; 0 until the refresh thread has measured it (within a second).</summary>
    public int TitleBarHeight(nint h)
    {
        if (!_windows.TryGetValue((uint)h, out var w) || State(w)?.Subrole != "AXStandardWindow") return 0;
        lock (_cacheLock) return _titleBar.GetValueOrDefault(w.Id);
    }

    public ClientMode DetectMode(nint h)
    {
        if (!TryGet(h, out var win, out var app) || State(win) is not { } s) return ClientMode.Unknown;
        if (s.FullScreen == true) return ClientMode.Fullscreen;
        if (s.Subrole == "AXStandardWindow") return ClientMode.Windowed;
        if (s.Minimized == true || IsHidden(app)) return ClientMode.Unknown;
        return ClientMode.FixedWindow;
    }

    // ───────────────────────────── Moving ─────────────────────────────

    public MoveOutcome SetRect(nint h, Rectangle r)
    {
        try
        {
            if (!_windows.TryGetValue((uint)h, out var w)) return MoveOutcome.Failed;
            int e = Place(w.Element, r);
            Invalidate(w.Id);
            if (e == AXSuccess) return MoveOutcome.Moved;
            Log.Write($"Moving window {(uint)h} to {r} failed: {Err(e)}");
            return e == AXErrorAPIDisabled ? MoveOutcome.AccessDenied : MoveOutcome.Failed;
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            return MoveOutcome.Failed;
        }
    }

    /// <summary>
    /// Size, position, then size again only if the first one was clamped (a window can't be larger than
    /// the display it starts on). Fixed Window clients can only be moved.
    /// </summary>
    private static int Place(nint el, Rectangle r)
    {
        var size = new CGSize(r.Width, r.Height);
        var pos = new CGPoint(r.X, r.Y);
        if (!IsSettable(el, "AXSize")) return SetPoint(el, pos);
        int e = SetSize(el, size);
        if (e != AXSuccess) return e;
        e = SetPoint(el, pos);
        if (e != AXSuccess) return e;
        if (GetSize(el) is { } now && ((int)Math.Round(now.W) != r.Width || (int)Math.Round(now.H) != r.Height))
            e = SetSize(el, size);
        return e;
    }

    public void NotifyMoveFinished(nint h) { }

    public void Unmaximize(nint h) { }

    /// <summary>AX position and size stay readable while minimized or hidden.</summary>
    public Rectangle? GetRestoreRect(nint h, out bool restoresMaximized)
    {
        restoresMaximized = false;
        return _windows.TryGetValue((uint)h, out var w) ? State(w)?.Rect : null;
    }

    /// <summary>Moving a minimized window keeps it minimized and it restores at the new spot; a hidden app stays hidden.</summary>
    public bool SetRestoreRect(nint h, Rectangle raw) => SetRect(h, raw) == MoveOutcome.Moved;

    // ───────────────────────────── Show, hide, stack, focus ─────────────────────────────

    /// <summary>Fixed Window clients can't be minimized from outside (AXMinimized is ignored), so their app is hidden instead.</summary>
    public void Minimize(nint h, ClientMode mode)
    {
        if (!TryGet(h, out var win, out var app)) return;
        int e = mode == ClientMode.FixedWindow || !IsSettable(win.Element, "AXMinimized")
            ? SetBool(app.Element, "AXHidden", true)
            : SetBool(win.Element, "AXMinimized", true);
        InvalidateApp(app);
        if (e != AXSuccess) Log.Write($"Minimizing window {(uint)h} failed: {Err(e)}");
    }

    /// <summary>Unhides and un-minimizes without activating the client.</summary>
    public void Restore(nint h)
    {
        if (!TryGet(h, out var win, out var app)) return;
        if (IsHidden(app))
        {
            int e = SetBool(app.Element, "AXHidden", false);
            if (e != AXSuccess) Log.Write($"Showing pid {app.Pid} failed: {Err(e)}");
        }
        if (State(win)?.Minimized == true)
        {
            int e = SetBool(win.Element, "AXMinimized", false);
            if (e != AXSuccess) Log.Write($"Restoring window {(uint)h} failed: {Err(e)}");
        }
        InvalidateApp(app);
    }

    public void Raise(nint h)
    {
        if (_windows.TryGetValue((uint)h, out var w)) AXUIElementPerformAction(w.Element, S("AXRaise"));
    }

    // Cycle stacked clients: a worker thread, as on Windows, so the hotkey never waits on EVE (it answers
    // Accessibility calls about once per frame, so the three focus calls held the main thread ~50 ms). Newest
    // request wins. The bubble swap goes back to the main thread (AppKit) as soon as the calls are made.
    private (nint App, nint Win, nint Handle)? _focusNext;
    private readonly object _focusLock = new();
    private readonly AutoResetEvent _focusWake = new(false);
    private Thread? _focusThread;

    public void FocusSoon(nint h)
    {
        if (!TryGet(h, out var win, out var app)) return;
        (nint App, nint Win, nint Handle)? replaced;
        lock (_focusLock)
        {
            replaced = _focusNext;
            // Retained for the worker: the window may be dropped from the cache meanwhile.
            _focusNext = (CFRetain(app.Element), CFRetain(win.Element), h);
        }
        if (replaced is { } r) { CFRelease(r.App); CFRelease(r.Win); }
        if (_focusThread == null)
        {
            _focusThread = new Thread(FocusLoop) { IsBackground = true, Name = "LandMark focus" };
            _focusThread.Start();
        }
        _focusWake.Set();
    }

    private void FocusLoop()
    {
        while (!_disposed)
        {
            _focusWake.WaitOne();
            (nint App, nint Win, nint Handle)? next;
            lock (_focusLock)
            {
                next = _focusNext;
                _focusNext = null;
            }
            if (next is not { } f) continue;
            try
            {
                var sw = Stopwatch.StartNew();
                FocusElements(f.App, f.Win);
                OnMain(() => _overlaySwap.Apply(f.Handle, SetOverlayShown));
                if (sw.ElapsedMilliseconds > 100) Log.Write($"Cycle stacked clients: focus took {sw.ElapsedMilliseconds} ms.");
            }
            catch (Exception ex) { Log.Write(ex); }
            finally
            {
                CFRelease(f.App);
                CFRelease(f.Win);
            }
        }
    }

    /// <summary>Makes the app frontmost and the window its main one, then raises it (no input is sent).</summary>
    private static void FocusElements(nint appElement, nint winElement)
    {
        SetBool(appElement, "AXFrontmost", true);
        SetBool(winElement, "AXMain", true);
        AXUIElementPerformAction(winElement, S("AXRaise"));
    }

    /// <summary>Alpha 0 keeps the overlay's picture drawn and ready; alpha 1 shows it at once.</summary>
    public void SetOverlayShown(nint overlay, bool shown)
    {
        var win = OverlayWindow(overlay);
        if (win == 0) return;
        SendDoubleArg(win, Sel("setAlphaValue:"), shown ? 1.0 : 0.0);
    }

    private readonly OverlaySwap _overlaySwap = new();

    public void ShowOverlayWithFocus(nint client, nint show, IReadOnlyList<nint> hide) => _overlaySwap.Set(client, show, hide);

    public bool Focus(nint h)
    {
        if (!TryGet(h, out var win, out var app)) return false;
        FocusElements(app.Element, win.Element);
        _overlaySwap.Apply(h, SetOverlayShown);
        // NSWorkspace may only catch up once the run loop turns, so also accept the client saying it's frontmost.
        return FrontmostPid() == app.Pid || GetBool(app.Element, "AXFrontmost") == true;
    }

    /// <summary>Presses the close button if the window has one; otherwise asks the app to quit (never forced).</summary>
    public void RequestClose(nint h)
    {
        if (!TryGet(h, out var win, out var app)) return;
        if (Get(win.Element, "AXCloseButton", out var button) == AXSuccess && button != 0)
        {
            try
            {
                if (AXUIElementPerformAction(button, S("AXPress")) == AXSuccess) return;
            }
            finally { CFRelease(button); }
        }

        var pool = objc_autoreleasePoolPush();
        try
        {
            var running = SendPid(Class("NSRunningApplication"), Sel("runningApplicationWithProcessIdentifier:"), app.Pid);
            if (running == 0 || SendBool(running, Sel("terminate")) == 0) Log.Write($"Asking pid {app.Pid} to quit failed.");
        }
        finally { objc_autoreleasePoolPop(pool); }
    }

    // ───────────────────────────── Coverage ─────────────────────────────

    /// <summary>
    /// On-screen windows in front of this one, front to back. Only layer 0 (normal windows) counts: that
    /// skips the menu bar, Dock, notification banners and other overlays. Off-screen Spaces, minimized and
    /// hidden windows aren't in the on-screen list at all.
    /// </summary>
    public IReadOnlyList<CoveringWindow>? WindowsAbove(nint window) => CaptureVisibility()(window);

    public Func<nint, IReadOnlyList<CoveringWindow>?> CaptureVisibility()
    {
        var offsets = new Dictionary<uint, int>();
        var list = new List<CoveringWindow>();
        try
        {
            var arr = CGWindowListCopyWindowInfo(kCGWindowListOptionOnScreenOnly | kCGWindowListExcludeDesktopElements, 0);
            if (arr == 0) return _ => null;
            try
            {
                var n = CFArrayGetCount(arr);
                for (nint i = 0; i < n; i++)
                {
                    var d = CFArrayGetValueAtIndex(arr, i);
                    var id = (uint)(Long(CFDictionaryGetValue(d, S("kCGWindowNumber"))) ?? 0);
                    offsets[id] = list.Count;
                    if ((Long(CFDictionaryGetValue(d, S("kCGWindowLayer"))) ?? -1) != 0) continue;
                    if ((Double(CFDictionaryGetValue(d, S("kCGWindowAlpha"))) ?? 1) < 0.15) continue;
                    if (Bounds(d) is not { } r || r.Width <= 0 || r.Height <= 0) continue;
                    var pid = (uint)(Long(CFDictionaryGetValue(d, S("kCGWindowOwnerPID"))) ?? 0);
                    list.Add(new CoveringWindow((nint)id, pid, r));
                }
            }
            finally { CFRelease(arr); }
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            return _ => null;
        }
        var covers = list.ToArray();
        return h => offsets.TryGetValue((uint)h, out int count)
            ? new ArraySegment<CoveringWindow>(covers, 0, count) : (IReadOnlyList<CoveringWindow>?)null;
    }

    private static Rectangle? Bounds(nint dict)
    {
        var b = CFDictionaryGetValue(dict, S("kCGWindowBounds"));
        if (b == 0 || CGRectMakeWithDictionaryRepresentation(b, out var rect) == 0) return null;
        return rect.ToRectangle();
    }

    public uint ForegroundProcessId() => FrontmostPid() is int pid and > 0 ? (uint)pid : 0;

    public Point? CursorPosition()
    {
        var e = CGEventCreate(0);
        if (e == 0) return null;
        try
        {
            var p = CGEventGetLocation(e);
            return new Point((int)Math.Round(p.X), (int)Math.Round(p.Y));
        }
        finally { CFRelease(e); }
    }

    /// <summary>The NSWindow for an Avalonia handle, which may be the window or its content view.</summary>
    private static nint OverlayWindow(nint handle)
    {
        if (handle == 0) return 0;
        return SendBool(handle, Sel("isKindOfClass:"), Class("NSView")) != 0 ? Send(handle, Sel("window")) : handle;
    }

    /// <summary>Mouse events pass through, no shadow, on every Space and beside full-screen apps, left out of window cycling.</summary>
    public void PrepareOverlay(nint overlay)
    {
        var win = OverlayWindow(overlay);
        if (win == 0) return;
        SendByteArg(win, Sel("setIgnoresMouseEvents:"), 1);
        SendByteArg(win, Sel("setHasShadow:"), 0);
        // canJoinAllSpaces (1) | ignoresCycle (64) | fullScreenAuxiliary (256): shows in every Space, full-screen ones too.
        SendUIntArg(win, Sel("setCollectionBehavior:"), 1 | 64 | 256);
        // Above the active EVE client, which lifts its own window to level 25 (NSStatusWindowLevel; measured
        // 2026-12-11) over the menu bar.
        SendUIntArg(win, Sel("setLevel:"), OverlayLevel);
    }

    private const nuint OverlayLevel = 26;

    /// <summary>Sets the overlay's frame (Cocoa's origin is the primary display's bottom-left); its level keeps it on top.</summary>
    public void PlaceOverlay(nint overlay, Rectangle r)
    {
        var win = OverlayWindow(overlay);
        if (win == 0) return;
        double primaryHeight = CGDisplayBounds(CGMainDisplayID()).S.H;
        var frame = new CGRect { O = new CGPoint(r.X, primaryHeight - r.Bottom), S = new CGSize(r.Width, r.Height) };
        SendSetFrame(win, Sel("setFrame:display:"), frame, 1);
    }

    public string Describe(nint h)
    {
        try
        {
            uint id = (uint)h;
            string? axTitle = _windows.TryGetValue(id, out var w) ? State(w)?.Title : null;
            var arr = CGWindowListCopyWindowInfo(kCGWindowListOptionIncludingWindow, id);
            if (arr == 0) return $"window {id}";
            try
            {
                if (CFArrayGetCount(arr) == 0) return $"window {id} title='{axTitle}'";
                var d = CFArrayGetValueAtIndex(arr, 0);
                var owner = Str(CFDictionaryGetValue(d, S("kCGWindowOwnerName"))) ?? "?";
                var pid = Long(CFDictionaryGetValue(d, S("kCGWindowOwnerPID"))) ?? 0;
                // Window names from CoreGraphics need Screen Recording permission; AX titles don't.
                var name = axTitle ?? Str(CFDictionaryGetValue(d, S("kCGWindowName")));
                var layer = Long(CFDictionaryGetValue(d, S("kCGWindowLayer"))) ?? 0;
                var bounds = Bounds(d);
                return $"{owner} (pid {pid}) window {id}" + (name != null ? $" title='{name}'" : "") + $" layer={layer} bounds={bounds}";
            }
            finally { CFRelease(arr); }
        }
        catch (Exception ex)
        {
            return $"window {(uint)h} ({ex.Message})";
        }
    }
}
