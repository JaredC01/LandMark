using System.Text.Json.Nodes;

namespace LandMark.Platform.Linux;

/// <summary>
/// The engine's window operations on Linux (KDE Plasma 6), through <see cref="KWinBridge"/>. Window handles
/// are small numbers LandMark hands out for KWin's window ids. Rectangles are KWin's logical coordinates
/// (a 2560×1440 display at 150 % is 1707×960), rounded to whole numbers.
///
/// Reads come from what the bridge's script last reported, so they never wait on KWin. Moves and other
/// changes are queued to the script and happen a moment later; until KWin reports the new frame,
/// <see cref="GetRect"/> answers with the frame LandMark asked for.
/// </summary>
public sealed class LinuxPlatform : IWindowPlatform
{
    private const string EveProcessName = "exefile.exe";

    /// <summary>How long a requested frame stands in for KWin's report.</summary>
    private static readonly TimeSpan PendingFor = TimeSpan.FromSeconds(1.5);

    private readonly KWinBridge _bridge = KWinBridge.Shared;
    private readonly object _lock = new();
    private readonly Dictionary<string, nint> _handles = new();
    private readonly Dictionary<nint, string> _ids = new();
    private readonly Dictionary<nint, (Rectangle Rect, DateTime Until)> _pending = new();
    private long _nextHandle;
    private readonly WindowModes _modes = new();

    /// <summary>Descriptions of other apps' windows found covering a client, by the (negative) handle given to them.</summary>
    private readonly Dictionary<nint, string> _others = new();
    private long _nextOther;
    private bool _eventsOn;

    public event Action<nint, WindowEvent>? WindowChanged;

    /// <param name="post">Runs an action on the UI thread.</param>
    public LinuxPlatform(Action<Action> post)
    {
        _bridge.WindowChanged += OnWindowChanged;
        _bridge.WindowGone += OnWindowGone;
        _bridge.Reloaded += OnReloaded;
        _bridge.Start(post);
    }

    /// <summary>KWin resizes Fixed Window clients like any other window.</summary>
    public bool FixedWindowFillsDisplay => false;

    /// <summary>Full screen is composited here: an overlay over it costs nothing.</summary>
    public bool CoveringEndsFullscreen => false;

    public Rectangle? ExclusiveFullscreenArea() => null;

    /// <summary>As on Windows: the per-character panel setting applies to Fixed Window clients.</summary>
    public ClientMode? TaskbarSettingMode => ClientMode.FixedWindow;

    public void StartEvents() => _eventsOn = true;

    private void Raise(nint h, WindowEvent ev)
    {
        if (!_eventsOn) return;
        try { WindowChanged?.Invoke(h, ev); }
        catch (Exception ex) { Log.Write(ex); }
    }

    private void OnWindowChanged(KWindow? old, KWindow now)
    {
        var h = Handle(now.Id);
        if (old == null)
        {
            Raise(h, WindowEvent.Shown);
            return;
        }
        if (old.Title != now.Title) Raise(h, WindowEvent.TitleChanged);
        if (old.Minimized != now.Minimized) _leaving.TryRemove(h, out _);
        if (old.Minimized != now.Minimized) Raise(h, now.Minimized ? WindowEvent.MinimizeStart : WindowEvent.MinimizeEnd);
        if (old.Frame != now.Frame || old.FullScreen != now.FullScreen || old.MaximizeMode != now.MaximizeMode)
        {
            lock (_lock) _pending.Remove(h);
            Raise(h, WindowEvent.Moved);
        }
    }

    private void OnWindowGone(KWindow w)
    {
        nint h;
        lock (_lock)
        {
            if (!_handles.Remove(w.Id, out h)) return;
            _ids.Remove(h);
            _pending.Remove(h);
        }
        _modes.Forget(h);
        _leaving.TryRemove(h, out _);
        Raise(h, WindowEvent.Destroyed);
    }

    private nint Handle(string id)
    {
        lock (_lock)
        {
            if (_handles.TryGetValue(id, out var h)) return h;
            h = (nint)(++_nextHandle);
            _handles[id] = h;
            _ids[h] = id;
            return h;
        }
    }

    private string? Id(nint h)
    {
        lock (_lock) return _ids.GetValueOrDefault(h);
    }

    private KWindow? Win(nint h) => Id(h) is { } id ? _bridge.Window(id) : null;

    private void Command(string op, nint h, Action<JsonObject>? fill = null, bool replaceOp = false)
    {
        if (Id(h) is not { } id) return;
        var c = new JsonObject { ["op"] = op, ["id"] = id };
        fill?.Invoke(c);
        _bridge.Send(c, replaceOp);
    }

    // ───────────────────────────── Displays and windows ─────────────────────────────

    public List<MonitorInfo> GetMonitors()
    {
        // A display that's still waking up (or behind a sleeping KVM) can show up for a moment with no
        // maker or model and a placeholder 640×480 size. Leave it out until KWin has read its details.
        var screens = _bridge.Screens().Where(s => s.Make.Length > 0 || s.Model.Length > 0).ToList();
        return screens.Select((s, i) => new MonitorInfo
        {
            Id = string.IsNullOrEmpty(s.Serial) ? $"{s.Make}|{s.Model}|{s.Name}" : $"{s.Make}|{s.Model}|{s.Serial}",
            DeviceName = s.Name,
            Model = string.Join(" ", new[] { s.Make, s.Model }.Where(t => t.Length > 0)),
            Bounds = s.Bounds.Round(),
            WorkArea = s.Work.Round(),
            // KWin lists displays in Plasma's priority order; the first is the primary one.
            Primary = i == 0,
            ScalePercent = (int)Math.Round(s.Scale * 100),
        }).ToList();
    }

    public IReadOnlyList<nint> CandidateWindows() =>
        _bridge.Windows().Select(w => Handle(w.Id)).ToList();

    public bool IsCandidate(nint window) => Win(window) != null;

    public bool Exists(nint window) => Win(window) != null;

    public uint ProcessId(nint window) => Win(window)?.Pid ?? 0;

    public string Title(nint window) => Win(window)?.Title ?? "";

    /// <summary>One that's about to be minimized behind its stack counts already: whatever brings it back has to undo that too.</summary>
    public bool IsMinimized(nint window) => Win(window) is { } w && (w.Minimized || Leaving(window, w.Pid));

    public bool IsMaximized(nint window) => Win(window)?.MaximizeMode == 3;

    public Rectangle GetRect(nint window)
    {
        lock (_lock)
        {
            if (_pending.TryGetValue(window, out var p))
            {
                if (DateTime.UtcNow < p.Until) return p.Rect;
                _pending.Remove(window);
            }
        }
        return Win(window)?.Frame.Round() ?? Rectangle.Empty;
    }

    /// <summary>No invisible borders on Linux: the frame is what shows.</summary>
    public Rectangle? GetVisibleRect(nint window) => Exists(window) ? GetRect(window) : null;

    /// <summary>
    /// Inside EVE's Proton prefix (Wine's Documents for user steamuser). With several Steam libraries, the one whose
    /// logs were written last; with no prefix yet, the first library's path (Settings then says it's missing).
    /// </summary>
    public string GameLogFolder()
    {
        var folders = EvePrefix.Prefixes()
            .Select(p => LandMark.Combat.GameLogReader.InDocuments(Path.Combine(p, "drive_c", "users", "steamuser", "Documents")))
            .ToList();
        return folders.Where(Directory.Exists).OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault()
            ?? folders.FirstOrDefault()
            ?? LandMark.Combat.GameLogReader.InDocuments(Path.Combine(EvePrefix.SteamHome, "steamapps", "compatdata", EvePrefix.EveAppId, "pfx", "drive_c", "users", "steamuser", "Documents"));
    }

    /// <summary>KWin's frame top to its client top (the KDE title bar), in KWin's logical units.</summary>
    public int TitleBarHeight(nint window) =>
        Win(window) is { } w ? Math.Max(0, (int)Math.Round(w.Client.Y - w.Frame.Y)) : 0;

    public ClientMode DetectMode(nint window)
    {
        if (Win(window) is not { } w) return ClientMode.Unknown;
        return _modes.Detect(window, w.FullScreen, w.Frame.Round() == w.Client.Round(), () => X11Overlay.IsWineExclusiveFullscreen(w.Pid));
    }

    public MoveOutcome SetRect(nint window, Rectangle raw)
    {
        if (!Exists(window)) return MoveOutcome.Failed;
        if (!_bridge.Connected) return MoveOutcome.Failed;
        lock (_lock) _pending[window] = (raw, DateTime.UtcNow + PendingFor);
        Command("move", window, c => c["r"] = new JsonArray(raw.X, raw.Y, raw.Width, raw.Height));
        return MoveOutcome.Moved;
    }

    public void NotifyMoveFinished(nint window) { }

    public void Unmaximize(nint window) => Command("unmaximize", window);

    /// <summary>KWin keeps a minimized window's frame, and restores it there.</summary>
    public Rectangle? GetRestoreRect(nint window, out bool restoresMaximized)
    {
        restoresMaximized = IsMaximized(window);
        return Exists(window) ? GetRect(window) : null;
    }

    public bool SetRestoreRect(nint window, Rectangle raw) => SetRect(window, raw) == MoveOutcome.Moved;

    public void Minimize(nint window, ClientMode mode) => Command("minimize", window, c => c["v"] = true);

    /// <summary>KWin lets a covered client draw at full speed (measured 2026-12-30).</summary>
    public bool CoveredClientsKeepDrawing => true;

    public bool PutAway(nint window, ClientMode mode)
    {
        if (Win(window) is not { } w) return true;
        if (w.Pid != 0 && w.Pid == _bridge.ActivePid) return false;
        if (!w.Minimized) _leaving[window] = Environment.TickCount64;
        Command("putAway", window);
        return true;
    }

    public bool StillToMinimize(nint window) => Win(window) is { Minimized: false } w && Leaving(window, w.Pid);

    /// <summary>
    /// Clients asked to minimize behind their stack that KWin hasn't told of yet, and when. KWin runs commands in order,
    /// so a later restore still wins. It leaves a client alone that's in use by then.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, long> _leaving = new();

    private bool Leaving(nint window, uint pid)
    {
        if (!_leaving.TryGetValue(window, out var asked)) return false;
        if (pid != _bridge.ActivePid && Environment.TickCount64 - asked < 1000) return true;
        _leaving.TryRemove(window, out _);
        return false;
    }

    public void HidingDone() => _bridge.Send(new JsonObject { ["op"] = "raiseActive" });

    public void Restore(nint window) => Command("minimize", window, c => c["v"] = false);

    public void Raise(nint window) => Command("raise", window);

    public bool Focus(nint window)
    {
        if (Id(window) is not { } id) return false;
        var c = new JsonObject { ["op"] = "focus", ["id"] = id };
        AddOverlays(c, window);
        var r = _bridge.Query(c);
        return (bool?)r?["ok"] ?? false;
    }

    /// <summary>
    /// A newer press on the same monitor replaces a focus KWin hasn't run yet; one on another monitor follows it.
    /// </summary>
    public void FocusSoon(nint window, IReadOnlyList<nint> alongside) => Command("focus", window, c =>
    {
        if (alongside.Count > 0) c["with"] = new JsonArray(alongside.Select(Id).Where(id => id != null).Select(id => (JsonNode)id!).ToArray());
        AddOverlays(c, window);
    }, replaceOp: true);

    /// <summary>KWin is asked for the pointer over D-Bus, so its script picks the side itself, in the same call as the focus.</summary>
    public bool PointerIsRemote => true;

    public void FocusSideSoon(nint window, IReadOnlyList<nint> alongside, IReadOnlyList<(nint Window, Rectangle Area)> sides) => Command("focus", window, c =>
    {
        var all = new JsonArray();
        foreach (var (side, area) in sides)
            if (Id(side) is { } id) all.Add(new JsonArray(id, area.X, area.Y, area.Width, area.Height));
        c["sides"] = all;
        c["with"] = new JsonArray(alongside.Select(Id).Where(id => id != null).Select(id => (JsonNode)id!).ToArray());
        AddOverlays(c, window);
    }, replaceOp: true);

    /// <summary>Nothing to do: KWin runs commands in the order they were sent, so the Minimize that follows has the last word.</summary>
    public void CancelFocusSoon(IReadOnlyCollection<nint> windows) { }

    public void RestoreBehind(nint window, nint front)
    {
        if (Id(front) is { } f) Command("restoreBehind", window, c => c["front"] = f);
    }

    private readonly OverlaySwap _overlaySwap = new();

    public void ShowOverlayWithFocus(nint client, OverlayChange change) => _overlaySwap.Set(client, change);

    /// <summary>
    /// The waiting change of names rides on the focus command, so KWin activates the client and changes the names in
    /// the same script call, and both reach the screen in the same frame.
    /// </summary>
    private void AddOverlays(JsonObject command, nint window)
    {
        if (_overlaySwap.Take(window) is not { } change) return;
        IReadOnlyList<nint> hide = [.. change.Hide, .. change.Uncover];
        static JsonArray Titles(IReadOnlyList<nint> overlays) => new(overlays.Select(o => (JsonNode)X11Overlay.TitleFor(o)).ToArray());
        command["show"] = Titles(change.Show);
        command["hide"] = Titles(hide);
        command["covers"] = Titles(change.Covers);
        foreach (var o in hide) NoteShown(o, false);
        foreach (var o in change.Show) NoteShown(o, true);
        foreach (var o in change.Covers) NoteShown(o, true);
    }

    /// <summary>What each overlay was last asked to be, for a script that has to be told again.</summary>
    private readonly Dictionary<nint, bool> _shown = new();

    private void NoteShown(nint overlay, bool shown)
    {
        lock (_lock) _shown[overlay] = shown;
        SetCoverClickable(overlay, shown);
    }

    /// <summary>A script loaded again would show every overlay it's asked to place, the hidden ones too.</summary>
    private void OnReloaded()
    {
        KeyValuePair<nint, bool>[] all;
        lock (_lock)
        {
            all = _shown.ToArray();
            _overlays.Clear();   // where they go is sent again as well
        }
        foreach (var (overlay, shown) in all) SetOverlayShown(overlay, shown);
    }

    /// <summary>KWin sets the overlay's opacity: at 0 its picture stays drawn and ready.</summary>
    public void SetOverlayShown(nint overlay, bool shown)
    {
        NoteShown(overlay, shown);
        _bridge.Send(new JsonObject { ["op"] = "overlayShown", ["title"] = X11Overlay.TitleFor(overlay), ["shown"] = shown });
    }

    /// <summary>A shown cover takes the clicks on it. At opacity 0 it would too, so a hidden one is made to let them through.</summary>
    private void SetCoverClickable(nint overlay, bool shown)
    {
        lock (_lock)
            if (!_covers.Contains(overlay)) return;
        X11Overlay.SetClickable(overlay, shown);
    }

    public void ForgetOverlay(nint overlay)
    {
        lock (_lock)
        {
            _covers.Remove(overlay);
            _overlays.Remove(overlay);
            _shown.Remove(overlay);
        }
    }

    public void RequestClose(nint window) => Command("close", window);

    public IReadOnlyList<CoveringWindow>? WindowsAbove(nint window) => CaptureVisibility()(window);

    public Func<nint, IReadOnlyList<CoveringWindow>?> CaptureVisibility()
    {
        if (_bridge.Query(new JsonObject { ["op"] = "stacking" })?["stack"] is not JsonArray a)
            return _ => null;
        var offsets = new Dictionary<string, int>();
        var list = new List<CoveringWindow>();
        lock (_lock)
        {
            if (_others.Count > 200) _others.Clear();
            foreach (var o in a.OfType<JsonObject>().Reverse())
            {
                offsets[(string)o["id"]!] = list.Count;
                if (o["frame"] == null) continue;
                // Not a client, so no lasting handle: a negative one, only good for Describe.
                var h = _handles.TryGetValue((string)o["id"]!, out var known) ? known : (nint)(-(++_nextOther));
                var rect = RectD.From(o["frame"]).Round();
                uint pid = (uint?)o["pid"] ?? 0;
                if (h < 0) _others[h] = $"\"{(string?)o["title"]}\" class {(string?)o["cls"]} pid {pid} frame {rect}";
                list.Add(new CoveringWindow(h, pid, rect));
            }
        }
        var covers = list.ToArray();
        return h => Id(h) is { } id && offsets.TryGetValue(id, out int count)
            ? new ArraySegment<CoveringWindow>(covers, 0, count) : (IReadOnlyList<CoveringWindow>?)null;
    }

    public string Describe(nint window) =>
        window < 0 ? (Other(window) ?? $"window {window}")
        : Win(window) is { } w
            ? $"\"{w.Title}\" class {w.Class} pid {w.Pid} frame {w.Frame.Round()}{(w.Minimized ? " minimized" : "")}{(w.FullScreen ? " fullscreen" : "")}"
            : $"window {window} (gone)";

    private string? Other(nint h)
    {
        lock (_lock) return _others.GetValueOrDefault(h);
    }

    public uint ForegroundProcessId() => _bridge.ActivePid;

    public Point? CursorPosition() => Rounded(_bridge.Cursor());

    public void PointerSoon(Action<Point?> then) => _bridge.CursorSoon(c => then(Rounded(c)));

    private static Point? Rounded((double X, double Y)? p) => p is { } c ? new Point((int)Math.Round(c.X), (int)Math.Round(c.Y)) : null;

    /// <summary>
    /// EVE under Proton runs as exefile.exe. When the process can't be seen (a Steam runtime container hides
    /// it), its window is the evidence: a client's title is "EVE" or "EVE - character".
    /// </summary>
    public bool? IsEveProcess(uint pid)
    {
        try
        {
            string comm = File.ReadAllText($"/proc/{pid}/comm").Trim();
            return string.Equals(comm, EveProcessName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(comm, "exefile", StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return _bridge.Windows().Any(w => w.Pid == pid && (w.Title == "EVE" || w.Title.StartsWith("EVE - ", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Where and when each overlay was last sent, so an unchanged spot isn't sent every tick. Sent again after
    /// a moment anyway: KWin treats an overlay shown again as a new window and may have placed it elsewhere.
    /// </summary>
    private readonly Dictionary<nint, (Rectangle Rect, DateTime At)> _overlays = new();

    /// <summary>Click-through and a unique title (X11); the KWin script does the rest when it's placed.</summary>
    public void PrepareOverlay(nint overlay)
    {
        X11Overlay.Prepare(overlay);
        lock (_lock) _overlays.Remove(overlay);
    }

    /// <summary>LandMark's covers, so the KWin script keeps them among the normal windows.</summary>
    private readonly HashSet<nint> _covers = new();

    public void PrepareCover(nint cover)
    {
        X11Overlay.Prepare(cover, onTop: false);
        lock (_lock)
        {
            _covers.Add(cover);
            _overlays.Remove(cover);
        }
    }

    /// <summary>
    /// Places the overlay through KWin, in the same coordinates as the clients. The script keeps it above
    /// other windows (keep above, in the on-screen-display layer, so it's over fullscreen windows too).
    /// </summary>
    public void PlaceOverlay(nint overlay, Rectangle rect)
    {
        bool cover;
        lock (_lock)
        {
            cover = _covers.Contains(overlay);
            var now = DateTime.UtcNow;
            if (_overlays.TryGetValue(overlay, out var last) && last.Rect == rect && now - last.At < TimeSpan.FromMilliseconds(500)) return;
            _overlays[overlay] = (rect, now);
        }
        _bridge.Send(new JsonObject
        {
            ["op"] = "overlay",
            ["title"] = X11Overlay.TitleFor(overlay),
            ["r"] = new JsonArray(rect.X, rect.Y, rect.Width, rect.Height),
            ["cover"] = cover,
        });
    }

    public void Dispose()
    {
        _bridge.WindowChanged -= OnWindowChanged;
        _bridge.WindowGone -= OnWindowGone;
        _bridge.Reloaded -= OnReloaded;
        _bridge.Dispose();
    }
}
