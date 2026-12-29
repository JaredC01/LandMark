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
        public readonly HashSet<uint> EverHad = new();   // also the ones that have closed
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
            app.EverHad.Add(id);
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
        // Not when LandMark closes: a client that's just being hidden would be shown again.
        if (!_disposed)
            foreach (var id in app.EverHad) _hideWanted.TryRemove((nint)id, out _);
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
        FocusRequest? waiting;
        lock (_focusLock)
        {
            waiting = _focusNext;
            _focusNext = null;
            Monitor.PulseAll(_focusLock);
        }
        ReleaseItems(waiting?.Items);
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

    /// <summary>
    /// Notes that a client was asked to come back, instead of forgetting its state: until its Dock animation ends (half a
    /// second) it doesn't answer, and the next getter would hold up the main thread that long. If macOS didn't do it after
    /// all, the refresh says so within a second.
    /// </summary>
    private void NoteShown(App app, Win win)
    {
        lock (_cacheLock)
        {
            _hidden[app.Pid] = false;
            _appVersion[app.Pid] = _appVersion.GetValueOrDefault(app.Pid) + 1;
            _version[win.Id] = _version.GetValueOrDefault(win.Id) + 1;
            if (_state.TryGetValue(win.Id, out var s)) _state[win.Id] = s with { Minimized = false };
        }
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

    /// <summary>Minimized, or hidden (how Fixed Window clients are put away), or on its way there.</summary>
    public bool IsMinimized(nint h) =>
        TryGet(h, out var win, out var app) && ((HideWanted(h) && Settling(h)) || State(win)?.Minimized == true || IsHidden(app));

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
        _hideWanted[h] = true;
        _lastHide = Environment.TickCount64;
        int e = mode == ClientMode.FixedWindow || !IsSettable(win.Element, "AXMinimized")
            ? PutAway(app.Element, "AXHidden", h)
            : PutAway(win.Element, "AXMinimized", h);
        InvalidateApp(app);
        if (e != AXSuccess) Log.Write($"Minimizing window {(uint)h} failed: {Err(e)}");
    }

    /// <summary>Unhides and un-minimizes without activating the client.</summary>
    public void Restore(nint h)
    {
        if (!TryGet(h, out var win, out var app)) return;
        NewOrder();
        _hideWanted[h] = false;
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
        NoteShown(app, win);
    }

    public void Raise(nint h)
    {
        NewOrder();
        if (_windows.TryGetValue((uint)h, out var w)) AXUIElementPerformAction(w.Element, S("AXRaise"));
    }

    // Cycle stacked clients: a worker thread, as on Windows, so the hotkey never waits on EVE (it answers
    // Accessibility calls about once per frame, so the three focus calls held the main thread ~50 ms). Newest
    // request wins. The bubble swap goes back to the main thread (AppKit) as soon as the calls are made.
    private sealed record FocusItem(nint App, nint Win, nint Handle, bool? Hidden, bool? Minimized);
    /// <summary>
    /// A press: the client that gets focus, then the ones that come forward beside it; and, at that moment, every
    /// client's window, <see cref="_order"/> and the version of the names and covers that change with it.
    /// </summary>
    private sealed record FocusRequest(FocusItem[] Items, HashSet<uint> Clients, int Order, int Swap, HashSet<int> Expected)
    {
        private readonly long _started = Environment.TickCount64;
        public long Age => Environment.TickCount64 - _started;
        /// <summary>The user went to another app since: focus and order are theirs.</summary>
        public volatile bool Elsewhere;
        /// <summary>The app that gets focus.</summary>
        public int Pid { get; init; }
        /// <summary>The app in front at the press, if any, and whether another has been in front since (main thread).</summary>
        public int? InFront { get; init; }
        public bool Left { get; set; }
        /// <summary>The app in front at the press was just being hidden, so macOS may still pick another by itself (main thread).</summary>
        public bool MacMayPick { get; set; }
        /// <summary>The app macOS picked then.</summary>
        public int? MacPicked { get; set; }
    }
    /// <summary>
    /// How long after a press its client is asked again to take focus, and how long the order is looked at: longer when it
    /// comes back from the Dock, because it doesn't answer for the first half second, and the rest of its stack follows.
    /// </summary>
    private const int FocusForMs = 1200, OrderForMs = 1300, OrderBroughtBackMs = 2000;
    /// <summary>How long a client coming back from the Dock may take until it's there, over everything else.</summary>
    private const int LandsInMs = 900;
    /// <summary>When the last client restored behind another has landed: a press that counts until then looks at the order that long.</summary>
    private long _landedBy;
    /// <summary>Apps LandMark gave focus to a moment ago: one of them coming to the front isn't the user going elsewhere (main thread).</summary>
    private readonly List<(int Pid, long At)> _gaveFocus = new();
    /// <summary>When a client was last hidden: macOS then picks another app to be active by itself (main thread).</summary>
    private long _lastHide = -10_000;
    /// <summary>The newest request (under _focusLock).</summary>
    private FocusRequest? _focusNext;
    /// <summary>
    /// Counts the times clients were brought forward or shown (a press, applying a layout, Show All): from then on,
    /// whatever was asked before leaves them alone. Changed under _focusLock, which wakes the worker.
    /// </summary>
    private volatile int _order;
    // The newest wish per window: true once the user hides it, false once something shows it. The workers' calls take
    // a while, so they check it, and hide the client again if the user did meanwhile.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, bool> _hideWanted = new();
    private readonly object _focusLock = new();
    private Thread? _focusThread;

    public void FocusSoon(nint h, IReadOnlyList<nint> alongside)
    {
        if (!TryGet(h, out _, out var focused)) return;
        var items = new List<FocusItem>();
        // Before the wishes below change: its own client may be the one just being hidden.
        var inFront = FrontmostPid();
        bool macMayPick = inFront is not { } pid || (_apps.TryGetValue(pid, out var front) && front.Windows.Any(w => HideWanted((nint)w) || Settling((nint)w)));
        foreach (var one in alongside.Prepend(h))
        {
            if (!TryGet(one, out var win, out var app)) continue;
            var (hidden, minimized) = PeekShown(app, win);
            _hideWanted[one] = false;
            // Retained for the worker: the window may be dropped from the cache meanwhile.
            items.Add(new FocusItem(CFRetain(app.Element), CFRetain(win.Element), one, hidden, minimized));
        }
        _pressed = h;
        var clients = _windows.Keys.ToHashSet();
        int swap = _overlaySwap.Version;
        GaveFocus(focused.Pid);
        var expected = _gaveFocus.Select(g => g.Pid).ToHashSet();
        if (inFront is { } now) expected.Add(now);
        FocusRequest? replaced;
        lock (_focusLock)
        {
            replaced = _focusNext;
            _focusNext = new FocusRequest(items.ToArray(), clients, ++_order, swap, expected) { Pid = focused.Pid, InFront = inFront, MacMayPick = macMayPick };
            Monitor.PulseAll(_focusLock);
        }
        ReleaseItems(replaced?.Items);
        if (_focusThread == null)
        {
            _focusThread = new Thread(FocusLoop) { IsBackground = true, Name = "LandMark focus" };
            _focusThread.Start();
        }
    }

    /// <summary>
    /// Whether this is a client the user has just hidden (main thread). Also one this press asked back since, as long as
    /// that hide may still be on its way; not one that Show All did, or a click on it wouldn't count.
    /// </summary>
    private bool BeingHidden(int pid, FocusRequest request) =>
        _apps.TryGetValue(pid, out var app) && app.Windows.Any(w => HideWanted((nint)w) || (Settling((nint)w) && request.Items.Any(i => i.Handle == (nint)w)));

    private void GaveFocus(int pid)
    {
        long now = Environment.TickCount64;
        _gaveFocus.RemoveAll(g => g.Pid == pid || now - g.At > 2000);
        _gaveFocus.Add((pid, now));
    }

    /// <summary>
    /// Ends a press when the user went to another app: one that wasn't in front at the press and that LandMark didn't
    /// just give focus to. Macs name the app in front reliably only on the main thread.
    /// </summary>
    private void CheckElsewhere(FocusRequest request) => OnMain(() =>
    {
        if (_disposed || FrontmostPid() is not { } pid) return;
        if (pid != request.InFront) request.Left = true;
        // The one app macOS picks can also be one that's expected here.
        if (request.Left && pid == request.Pid) request.MacMayPick = false;
        else if (request.MacMayPick && pid != request.InFront && request.Expected.Contains(pid) && !BeingHidden(pid, request)) request.MacPicked ??= pid;
        if (request.Expected.Contains(pid)) return;
        // macOS picks one app when the active one is hidden, which can go over other clients that are being hidden too.
        // Any other app is the user's choice.
        if (request.MacMayPick)
        {
            if (BeingHidden(pid, request) || request.MacPicked == pid) return;
            if (request.MacPicked == null && Environment.TickCount64 - _lastHide < 1000)
            {
                request.MacPicked = pid;
                return;
            }
        }
        request.Elsewhere = true;
        lock (_focusLock) Monitor.PulseAll(_focusLock);
    });

    /// <summary>
    /// Whether a press may ask for focus again right now: the main thread has just looked, and the user isn't elsewhere
    /// (worker thread; waits for that look). False once it's too late to ask.
    /// </summary>
    private bool StillOurs(FocusRequest request, int forMs = FocusForMs)
    {
        bool looked = false;
        CheckElsewhere(request);
        OnMain(() =>
        {
            lock (_focusLock)
            {
                looked = true;
                Monitor.PulseAll(_focusLock);
            }
        });
        lock (_focusLock)
            while (!looked && Counts(request) && forMs - request.Age is > 0 and var left) Monitor.Wait(_focusLock, (int)left);
        return looked && Counts(request) && request.Age < forMs;
    }

    /// <summary>The client of the newest press, until something else took over (main thread).</summary>
    private nint _pressed;

    public void EndFocusSoon()
    {
        NewOrder();
        if (_pressed != 0) _overlaySwap.Drop([_pressed], SetShown);
        _pressed = 0;
    }

    private void NewOrder()
    {
        lock (_focusLock)
        {
            _order++;
            Monitor.PulseAll(_focusLock);
        }
    }

    /// <summary>Whether a press still counts: nothing newer changed the clients' order, its client wasn't hidden, and the user didn't go elsewhere.</summary>
    private bool Counts(FocusRequest request) => !_disposed && !request.Elsewhere && _order == request.Order && !HideWanted(request.Items[0].Handle);

    private static void ReleaseItems(FocusItem[]? items)
    {
        foreach (var i in items ?? [])
        {
            CFRelease(i.App);
            CFRelease(i.Win);
        }
    }

    public void CancelFocusSoon(IReadOnlyCollection<nint> windows)
    {
        _overlaySwap.Drop(windows, SetShown);
        foreach (var h in windows) _hideWanted[h] = true;
    }

    private bool HideWanted(nint h) => _hideWanted.GetValueOrDefault(h);

    /// <summary>Whether the app is hidden and the window minimized, from the cache only (null: the worker has to ask EVE).</summary>
    private (bool? Hidden, bool? Minimized) PeekShown(App app, Win win)
    {
        if (Settling((nint)win.Id)) return (null, null);
        lock (_cacheLock)
            return (_hidden.TryGetValue(app.Pid, out var h) ? h : null,
                    _state.TryGetValue(win.Id, out var s) ? s.Minimized == true : null);
    }

    private void FocusLoop()
    {
        while (true)
        {
            FocusRequest next;
            lock (_focusLock)
            {
                while (_focusNext == null && !_disposed) Monitor.Wait(_focusLock);
                if (_disposed || _focusNext == null) return;
                next = _focusNext;
                _focusNext = null;
            }
            try { BringForward(next); }
            catch (Exception ex) { Log.Write(ex); }
            finally { ReleaseItems(next.Items); }
        }
    }

    /// <summary>One press (worker thread). Anything newer takes over at every step.</summary>
    private void BringForward(FocusRequest request)
    {
        var sw = Stopwatch.StartNew();
        var f = request.Items[0];
        var beside = request.Items[1..];
        bool broughtBack = false;
        // A press that had to wait (for the one before it, or for EVE to answer): the user may have gone to another app by
        // then. Only then: focus has to be asked for right after a client is asked back. A few milliseconds later, macOS
        // can hold on to the request until the client is there, half a second on, and take focus from where the user went.
        if (!Counts(request) || !Shown(f, out broughtBack) || !Counts(request)
            || (request.Age > 60 && !StillOurs(request, (int)request.Age + 1000)))
        {
            // Its names and covers won't change with it any more. The ones it would have hidden still are.
            OnMain(() => { if (!_disposed) _overlaySwap.Drop([f.Handle], SetShown, request.Swap); });
            return;
        }
        FocusElements(f.App, f.Win);
        HideAgainIfWanted(f);
        var forward = request.Items.Select(i => (uint)i.Handle).ToHashSet();
        OnMain(() =>
        {
            if (_disposed) return;
            // Not when Show All, Apply Layout or a hide ended the press while EVE was answering.
            if (_order == request.Order && !HideWanted(f.Handle)) ApplyOverlays(f.Handle, forward);
            else _overlaySwap.Drop([f.Handle], SetShown, request.Swap);
        });
        if (broughtBack) FocusBroughtBack(request, f);
        // The other sides' clients: raised without focus (macOS keeps them behind the focused client's own window).
        foreach (var b in beside)
        {
            if (!Counts(request)) return;
            if (!HideWanted(b.Handle) && Shown(b, out _)) AXUIElementPerformAction(b.Win, S("AXRaise"));
        }
        if (beside.Length > 0) OnMain(() => { if (!_disposed) CoversUnder(); });
        if (sw.ElapsedMilliseconds > 100) Log.Write($"Cycle stacked clients: focus took {sw.ElapsedMilliseconds} ms.");
        KeepOrder(request, f, beside, broughtBack ? OrderBroughtBackMs : OrderForMs);
    }

    /// <summary>macOS shows a hidden app again when it's given focus: puts the client away again if the user hid it in that moment.</summary>
    private void HideAgainIfWanted(FocusItem i)
    {
        if (!HideWanted(i.Handle)) return;
        if (IsSettable(i.Win, "AXMinimized")) PutAway(i.Win, "AXMinimized", i.Handle);
        else PutAway(i.App, "AXHidden", i.Handle);
    }

    /// <summary>
    /// Minimizes or hides a client, and makes sure it ends up as last asked: macOS says yes but does nothing when the
    /// window has just been asked to come back, and a call that's already on its way can land after a newer wish. So for
    /// a moment (off this thread) the client is compared with <see cref="_hideWanted"/> and put right, whichever way
    /// that is by then. Safe from any thread.
    /// </summary>
    private int PutAway(nint element, string attribute, nint handle)
    {
        _settling.AddOrUpdate(handle, 1, (_, n) => n + 1);
        int e = SetBool(element, attribute, true);
        CFRetain(element);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                foreach (int wait in (int[])[60, 120, 240, 400])
                {
                    Thread.Sleep(wait);
                    if (_disposed) return;
                    bool away = HideWanted(handle);
                    if (GetBool(element, attribute) == !away && !_disposed) SetBool(element, attribute, away);
                    if (HideWanted(handle) != away && !_disposed) SetBool(element, attribute, !away);
                }
            }
            catch (Exception ex) { Log.Write(ex); }
            finally
            {
                CFRelease(element);
                if (_settling.AddOrUpdate(handle, 0, (_, n) => n - 1) == 0) _settling.TryRemove(new(handle, 0));
            }
        });
        return e;
    }

    /// <summary>Clients <see cref="PutAway"/> is still looking after, and how many times over.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, int> _settling = new();

    private bool Settling(nint h) => _settling.GetValueOrDefault(h) > 0;

    /// <summary>
    /// macOS drops a request for focus made in the moment a window comes back from the Dock, so a client that was
    /// brought back is asked again until it has it (worker thread). Ends at the next press, or when the user goes to another app.
    /// </summary>
    private void FocusBroughtBack(FocusRequest request, FocusItem f)
    {
        while (request.Age < FocusForMs)
        {
            if (!WaitWhileCounts(request, 20) || GetBool(f.App, "AXFrontmost") == true || !StillOurs(request)) return;
            FocusElements(f.App, f.Win);
            HideAgainIfWanted(f);
        }
    }

    /// <summary>
    /// macOS puts a client raised without focus behind the active app's window, and with presses in quick succession
    /// that can still be the client before: on another side than the one getting focus, it then stays over the client
    /// that should show there. The client before can also still come up over a cover, and one coming back from the Dock
    /// goes over everything at the end. So the order is looked at again for about a second (longer only while the rest of
    /// a hidden stack is still coming back), and put right as long as the
    /// client that was given focus has it (worker thread). Ends at the next press, or when the user goes elsewhere.
    /// </summary>
    private void KeepOrder(FocusRequest request, FocusItem f, FocusItem[] beside, int forMs)
    {
        // Front to back: one stack's spot can lie inside another's, so their own order counts too.
        uint[] order = [(uint)f.Handle, .. beside.Reverse().Select(b => (uint)b.Handle)];
        bool hadFocus = false;
        long start = request.Age;
        for (int wait = 10; ; wait = Math.Min(wait * 2, 160))
        {
            CheckElsewhere(request);
            if (request.Age + wait > forMs && Environment.TickCount64 + wait > Interlocked.Read(ref _landedBy)) return;
            if (!WaitWhileCounts(request, wait)) return;
            if (GetBool(f.App, "AXFrontmost") != true)
            {
                // At first it can lose focus to a press before it that's still on its way; later, that's the user.
                if (hadFocus && request.Age - start > 200) return;
                continue;
            }
            hadFocus = true;
            var clients = OnScreen().Where(w => request.Clients.Contains(w.Id)).ToList();
            if (order.Where((id, i) => Buried(clients, id, order[..i])).Any())
                foreach (var i in beside.Append(f))
                    if (Counts(request) && !HideWanted(i.Handle)) AXUIElementPerformAction(i.Win, S("AXRaise"));
            OnMain(() => { if (Counts(request)) KeepCovers(request.Clients, f.Handle); });
        }
    }

    /// <summary>Waits that long, or until the press doesn't count any more (then false).</summary>
    private bool WaitWhileCounts(FocusRequest request, int ms)
    {
        long until = Environment.TickCount64 + ms;
        lock (_focusLock)
            while (Counts(request) && until - Environment.TickCount64 is > 0 and var left) Monitor.Wait(_focusLock, (int)left);
        return Counts(request);
    }

    /// <summary>Whether a window that shouldn't be over that one is (any but <paramref name="mayCover"/>). Windows front to back.</summary>
    private static bool Buried(List<(uint Id, uint Pid, Rectangle Rect, long Layer, double Alpha)> clients, uint window, IReadOnlyCollection<uint> mayCover)
    {
        int at = clients.FindIndex(w => w.Id == window);
        return clients.Take(Math.Max(at, 0)).Any(w => w.Id != window && !mayCover.Contains(w.Id)
            && Rectangle.Intersect(w.Rect, clients[at].Rect) is { Width: > 16, Height: > 16 });
    }

    /// <summary>Brings a cover forward again if the client before came up over it, and keeps it under the clients that came forward with it (main thread).</summary>
    private void KeepCovers(IReadOnlySet<uint> clients, nint front)
    {
        // Only covers that came forward a moment ago: over an older one, the user may have brought a client up since.
        var covers = _coversUp.Where(c => Environment.TickCount64 - c.Value.At < OrderBroughtBackMs)
            .Select(c => (Window: OverlayWindow(c.Key), c.Value.Over)).Where(c => c.Window != 0).ToList();
        if (covers.Count == 0 || !TryGet(front, out _, out var app) || FrontmostPid() != app.Pid) return;
        var screen = OnScreen();
        bool changed = false;
        foreach (var (win, over) in covers)
        {
            uint own = (uint)Send(win, Sel("windowNumber"));
            if (!Buried(screen.Where(w => w.Id == own || clients.Contains(w.Id)).ToList(), own, over)) continue;
            Send(win, Sel("orderFrontRegardless"));
            changed = true;
        }
        CoversUnder(screen: changed ? null : screen);
    }

    /// <summary>
    /// Makes sure a client isn't hidden or minimized (worker thread). False if the user hid it meanwhile.
    /// <paramref name="broughtBack"/>: it was, and is on its way back.
    /// </summary>
    private bool Shown(FocusItem i, out bool broughtBack)
    {
        broughtBack = false;
        if (i.Hidden == false && i.Minimized == false) return true;
        bool stays = ShowElements(i.App, i.Win, i.Handle, i.Hidden, i.Minimized, out broughtBack);
        if (broughtBack && stays) OnMain(() => { if (!_disposed && !HideWanted(i.Handle) && TryGet(i.Handle, out var win, out var app)) NoteShown(app, win); });
        return stays;
    }

    /// <summary>
    /// Unhides the app and un-minimizes the window (null: asks EVE whether that's needed). Safe from a worker thread:
    /// it only makes Accessibility calls. False if the user hid the client meanwhile; it's then hidden again.
    /// </summary>
    private bool ShowElements(nint appElement, nint winElement, nint handle, bool? hidden, bool? minimized, out bool changed)
    {
        bool show = hidden ?? GetBool(appElement, "AXHidden") == true, restore = minimized ?? GetBool(winElement, "AXMinimized") == true;
        changed = show || restore;
        int e = show ? SetBool(appElement, "AXHidden", false) : AXSuccess;
        if (e != AXSuccess) Log.Write($"Showing a client failed: {Err(e)}");
        e = restore ? SetBool(winElement, "AXMinimized", false) : AXSuccess;
        if (e != AXSuccess) Log.Write($"Restoring a client failed: {Err(e)}");
        if (!HideWanted(handle)) return true;
        if (show) PutAway(appElement, "AXHidden", handle);
        if (restore) PutAway(winElement, "AXMinimized", handle);
        return false;
    }

    /// <summary>
    /// The calls run off the main thread (each waits for EVE). macOS has no "restore behind", so the EVE client that has
    /// focus by then (usually <paramref name="front"/>) is raised again afterwards, and before it <paramref name="front"/>
    /// if that's on another side. With focus in another app, nothing is.
    /// </summary>
    public void RestoreBehind(nint h, nint front)
    {
        if (!TryGet(h, out var win, out var app)) return;
        var (hidden, minimized) = PeekShown(app, win);
        _hideWanted[h] = false;
        nint appElement = CFRetain(app.Element), winElement = CFRetain(win.Element);
        int order = _order;
        Interlocked.Exchange(ref _landedBy, Environment.TickCount64 + LandsInMs);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { if (!_disposed && !HideWanted(h)) ShowElements(appElement, winElement, h, hidden, minimized, out bool _); }
            catch (Exception ex) { Log.Write(ex); }
            finally
            {
                Interlocked.Exchange(ref _landedBy, Environment.TickCount64 + LandsInMs);
                CFRelease(appElement);
                CFRelease(winElement);
            }
            OnMain(() =>
            {
                if (_disposed) return;
                if (!HideWanted(h) && TryGet(h, out var shownWin, out var shown)) NoteShown(shown, shownWin);
                if (!_apps.TryGetValue(FrontmostPid() ?? 0, out var focused)) return;
                nint focusedElement = CFRetain(focused.Element);
                nint frontElement = _order == order && TryGet(front, out var frontWin, out var frontApp) && frontApp.Pid != focused.Pid ? CFRetain(frontWin.Element) : 0;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    nint top = 0;
                    try
                    {
                        if (_disposed) return;
                        if (frontElement != 0 && _order == order && !HideWanted(front)) AXUIElementPerformAction(frontElement, S("AXRaise"));
                        // Asked again here: focus may have moved on since.
                        if (GetBool(focusedElement, "AXFrontmost") == true && Get(focusedElement, "AXFocusedWindow", out top) == AXSuccess && top != 0)
                            AXUIElementPerformAction(top, S("AXRaise"));
                    }
                    catch (Exception ex) { Log.Write(ex); }
                    finally
                    {
                        if (top != 0) CFRelease(top);
                        if (frontElement != 0) CFRelease(frontElement);
                        CFRelease(focusedElement);
                    }
                });
            });
        });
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
        _overlaySwap.Decided(overlay, shown);
        SetShown(overlay, shown);
    }

    /// <summary>Changes wait for a client on a worker, but are made on the main thread, which closes overlays too: none reaches a closed one.</summary>
    public void ForgetOverlay(nint overlay)
    {
        _overlaySwap.Decided(overlay, null);
        _coversUp.Remove(overlay);
        if (!_shields.Remove(overlay, out var shield)) return;
        if (OverlayWindow(overlay) is not 0 and var win) Send(win, Sel("removeChildWindow:"), shield);
        Send(shield, Sel("close"));
        Send(shield, Sel("release"));
    }

    private void SetShown(nint overlay, bool shown)
    {
        if (!shown) _coversUp.Remove(overlay);
        var win = OverlayWindow(overlay);
        if (win == 0) return;
        SendDoubleArg(win, Sel("setAlphaValue:"), shown ? 1.0 : 0.0);
        if (!_shields.TryGetValue(overlay, out var shield)) return;
        SendDoubleArg(shield, Sel("setAlphaValue:"), shown ? 1.0 : 0.0);
        SendByteArg(shield, Sel("setIgnoresMouseEvents:"), (byte)(shown ? 0 : 1));
    }

    /// <summary>
    /// Over each cover, a clear panel that takes the clicks on it (main thread). The cover itself is an ordinary window,
    /// and a click on one of those makes LandMark the active app; a non-activating panel leaves EVE active.
    /// </summary>
    private readonly Dictionary<nint, nint> _shields = new();

    private readonly OverlaySwap _overlaySwap = new();

    public void ShowOverlayWithFocus(nint client, OverlayChange change) => _overlaySwap.Set(client, change);

    /// <summary>The change of names and covers waiting for this client (main thread).</summary>
    private void ApplyOverlays(nint client, IReadOnlySet<uint> forward)
    {
        _overlaySwap.Apply(client, SetShown, cover =>
        {
            if (OverlayWindow(cover) is not (not 0 and var win)) return;
            Send(win, Sel("orderFrontRegardless"));
            _coversUp[cover] = (Environment.TickCount64, forward);
            CoversUnder(new HashSet<uint> { (uint)client });
            SetShown(cover, true);
        });
    }

    /// <summary>The covers that are up: when each came forward, and the clients that came with it, which may be over it (main thread).</summary>
    private readonly Dictionary<nint, (long At, IReadOnlySet<uint> Over)> _coversUp = new();

    /// <summary>
    /// Puts those covers under the clients that came forward with them, where they share more than an edge (one stack's
    /// spot can lie inside another's). Main thread; the window server is asked, not EVE.
    /// </summary>
    private void CoversUnder(IReadOnlySet<uint>? only = null, List<(uint Id, uint Pid, Rectangle Rect, long Layer, double Alpha)>? screen = null)
    {
        if (_coversUp.Count == 0) return;
        // Front to back, at the ordinary level only: a client above it (Fixed Window, active) is over every cover.
        var windows = (screen ?? OnScreen()).Where(w => w.Layer == 0).ToList();
        foreach (var (cover, (_, over)) in _coversUp)
        {
            var clients = only ?? over;
            if (OverlayWindow(cover) is not (not 0 and var win)) continue;
            uint own = (uint)Send(win, Sel("windowNumber"));
            int at = windows.FindIndex(w => w.Id == own);
            if (at < 0) continue;
            int lowest = windows.FindLastIndex(w => clients.Contains(w.Id) && Rectangle.Intersect(w.Rect, windows[at].Rect) is { Width: > 16, Height: > 16 });
            if (lowest > at) SendOrder(win, Sel("orderWindow:relativeTo:"), -1 /* NSWindowBelow */, (nint)windows[lowest].Id);
        }
    }

    public bool Focus(nint h)
    {
        if (!TryGet(h, out var win, out var app)) return false;
        NewOrder();
        if (_pressed != 0 && _pressed != h) _overlaySwap.Drop([_pressed], SetShown);
        _pressed = 0;
        GaveFocus(app.Pid);
        FocusElements(app.Element, win.Element);
        ApplyOverlays(h, new HashSet<uint> { (uint)h });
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
        var all = OnScreen();
        if (all.Count == 0) return _ => null;
        foreach (var w in all)
        {
            offsets[w.Id] = list.Count;
            if (w.Layer != 0 || w.Alpha < 0.15 || w.Rect.Width <= 0 || w.Rect.Height <= 0) continue;
            list.Add(new CoveringWindow((nint)w.Id, w.Pid, w.Rect));
        }
        var covers = list.ToArray();
        return h => offsets.TryGetValue((uint)h, out int count)
            ? new ArraySegment<CoveringWindow>(covers, 0, count) : (IReadOnlyList<CoveringWindow>?)null;
    }

    /// <summary>The windows on screen, front to back, from the window server. Empty when it doesn't say.</summary>
    private static List<(uint Id, uint Pid, Rectangle Rect, long Layer, double Alpha)> OnScreen()
    {
        var list = new List<(uint, uint, Rectangle, long, double)>();
        try
        {
            var arr = CGWindowListCopyWindowInfo(kCGWindowListOptionOnScreenOnly | kCGWindowListExcludeDesktopElements, 0);
            if (arr == 0) return list;
            try
            {
                var n = CFArrayGetCount(arr);
                for (nint i = 0; i < n; i++)
                {
                    var d = CFArrayGetValueAtIndex(arr, i);
                    list.Add(((uint)(Long(CFDictionaryGetValue(d, S("kCGWindowNumber"))) ?? 0),
                        (uint)(Long(CFDictionaryGetValue(d, S("kCGWindowOwnerPID"))) ?? 0),
                        Bounds(d) ?? default,
                        Long(CFDictionaryGetValue(d, S("kCGWindowLayer"))) ?? -1,
                        Double(CFDictionaryGetValue(d, S("kCGWindowAlpha"))) ?? 1));
                }
            }
            finally { CFRelease(arr); }
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            return [];
        }
        return list;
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

    /// <summary>
    /// No shadow, left out of window cycling, at the ordinary level: other apps go over it. Clicks pass through the
    /// window itself; while it's shown, its panel (<see cref="_shields"/>) keeps them.
    /// </summary>
    public void PrepareCover(nint cover)
    {
        var win = OverlayWindow(cover);
        if (win == 0) return;
        SendByteArg(win, Sel("setIgnoresMouseEvents:"), 1);
        SendByteArg(win, Sel("setHasShadow:"), 0);
        SendUIntArg(win, Sel("setCollectionBehavior:"), 64);
        SendUIntArg(win, Sel("setLevel:"), 0);
        if (_shields.ContainsKey(cover)) return;
        const nuint nonactivatingPanel = 1 << 7, buffered = 2;
        var shield = SendInitWindow(Send(Class("NSPanel"), Sel("alloc")), Sel("initWithContentRect:styleMask:backing:defer:"),
            SendRect(win, Sel("frame")), nonactivatingPanel, buffered, 0);
        if (shield == 0) return;
        SendByteArg(shield, Sel("setReleasedWhenClosed:"), 0);
        SendByteArg(shield, Sel("setHidesOnDeactivate:"), 0);
        SendByteArg(shield, Sel("setOpaque:"), 0);
        SendByteArg(shield, Sel("setHasShadow:"), 0);
        Send(shield, Sel("setBackgroundColor:"), Send(Class("NSColor"), Sel("clearColor")));
        SendUIntArg(shield, Sel("setCollectionBehavior:"), 64);
        SendByteArg(shield, Sel("setIgnoresMouseEvents:"), 1);
        SendDoubleArg(shield, Sel("setAlphaValue:"), 0);
        SendOrder(win, Sel("addChildWindow:ordered:"), shield, 1 /* NSWindowAbove */);
        _shields[cover] = shield;
    }

    /// <summary>Sets the overlay's frame (Cocoa's origin is the primary display's bottom-left); its level keeps it on top.</summary>
    public void PlaceOverlay(nint overlay, Rectangle r)
    {
        var win = OverlayWindow(overlay);
        if (win == 0) return;
        double primaryHeight = CGDisplayBounds(CGMainDisplayID()).S.H;
        var frame = new CGRect { O = new CGPoint(r.X, primaryHeight - r.Bottom), S = new CGSize(r.Width, r.Height) };
        SendSetFrame(win, Sel("setFrame:display:"), frame, 1);
        if (_shields.TryGetValue(overlay, out var shield)) SendSetFrame(shield, Sel("setFrame:display:"), frame, 1);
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
