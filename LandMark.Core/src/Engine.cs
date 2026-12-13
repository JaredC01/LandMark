using System.Diagnostics;
using LandMark.Platform;

namespace LandMark;

public enum PlaceResult { Placed, InPlace, Deferred, Skipped, Fullscreen }

/// <summary>A windowed client's invisible borders (raw window rect minus visible frame), measured while visible.</summary>
public readonly record struct FrameInsets(int Left, int Top, int Right, int Bottom);

public enum ClientVisibility { Minimized, Behind, InFront }

/// <summary>How the running clients look right now: all in front, some hidden, or all minimized.</summary>
public sealed record ClientSummary(int InFront, int Behind, int Minimized)
{
    public int Total => InFront + Behind + Minimized;

    /// <summary>active (all in front), partial, inactive (all minimized), or none (no clients).</summary>
    public string State => Total == 0 ? "none" : InFront == Total ? "active" : Minimized == Total ? "inactive" : "partial";
}

/// <summary>One running EVE client window.</summary>
public sealed class TrackedClient
{
    /// <summary>The platform's window handle (Windows: HWND; macOS: window ID). Opaque to the engine.</summary>
    public nint Handle { get; init; }
    public uint Pid { get; init; }
    public string? Character { get; set; }

    /// <summary>
    /// True while the client waits for a character login: a new client, or one back at character select
    /// (title "EVE") after logging out. The next login moves the window to that character's spot.
    /// </summary>
    public bool AwaitingLogin { get; set; } = true;
    public bool Minimized { get; set; }
    public ClientMode LastKnownMode { get; set; } = ClientMode.Unknown;
    public bool PendingPlacement { get; set; }

    /// <summary>True while LandMark itself is restoring the client to place it; the restore guard stands down.</summary>
    public bool RestoringForPlacement { get; set; }

    public Rectangle LastNormalRect { get; set; }

    /// <summary>Windowed clients' border sizes, so their restore position can be set while minimized.</summary>
    public FrameInsets? Insets { get; set; }

    /// <summary>LandMark changed this client's restore position while it was minimized.</summary>
    public bool MovedWhileMinimized { get; set; }

    /// <summary>The last visibility reported, so a change to Behind is logged once, not every second.</summary>
    public ClientVisibility? LastVisibility { get; set; }
    public List<(DateTime At, Rectangle Rect)> History { get; } = new();

    // Restore guard
    public DateTime GuardUntil { get; set; }
    public Rectangle GuardRect { get; set; }
    public int GuardFixes { get; set; }

    /// <summary>Location changes before this time come from LandMark's own moves.</summary>
    public DateTime IgnoreMovesUntil { get; set; }

    // Display disconnect handling
    public string? DisplacedFrom { get; set; }
    public Rectangle PreDisplaceRect { get; set; }
    public Rectangle DisplacedRect { get; set; }
    public bool UserMovedSinceDisplace { get; set; }
    public Rectangle SnapshotRect { get; set; }
    public string? SnapshotMonitorId { get; set; }
    public Rectangle SnapshotMonitorBounds { get; set; }
}

/// <summary>
/// Watches EVE clients and places them. Everything runs on the UI thread. All OS work goes through
/// <see cref="IWindowPlatform"/>, so the same rules run on Windows and macOS.
/// </summary>
public sealed partial class Engine : IDisposable
{
    /// <summary>The EVE client's process name on both Windows (exefile.exe) and macOS (EVE.app/.../bin64/exefile).</summary>
    private const string EveProcessName = "exefile";

    private readonly SettingsStore _store;
    private readonly IWindowPlatform _os;
    private readonly IScheduler _scheduler;
    private readonly Dictionary<nint, TrackedClient> _clients = new();
    private readonly Dictionary<uint, bool> _pidIsEve = new();
    private readonly IUiTimer _poll;
    private readonly IUiTimer _settle;
    private DateTime _pidCacheReset = DateTime.UtcNow;
    private bool _settling;
    private bool _warnedElevated;

    public List<MonitorInfo> Monitors { get; private set; } = new();
    public List<string> PendingNewCharacters { get; } = new();

    /// <summary>Clients, monitors, or layouts changed; the UI should refresh.</summary>
    public event Action? Changed;
    /// <summary>A character was seen for the first time and has no spot.</summary>
    public event Action<string>? NewCharacter;
    /// <summary>A status message. The flag says whether it deserves a notification.</summary>
    public event Action<string, bool>? Status;

    public Engine(SettingsStore store, IWindowPlatform platform, IScheduler scheduler)
    {
        _store = store;
        _os = platform;
        _scheduler = scheduler;
        _poll = scheduler.CreateTimer(2000, Poll);
        _settle = scheduler.CreateTimer(5000, () => { _settle!.Stop(); OnSettled(); });
    }

    private AppSettings S => _store.Settings;
    public Layout ActiveLayout => _store.Active;

    private Layout? _viewed;

    /// <summary>The layout shown in the window (the selected tab). Edits go here; placement uses ActiveLayout.</summary>
    public Layout ViewedLayout
    {
        get
        {
            if (_viewed != null && !S.Layouts.Contains(_viewed)) _viewed = null;
            return _viewed ?? ActiveLayout;
        }
    }

    public void ViewLayout(Layout layout)
    {
        _viewed = layout;
        Changed?.Invoke();
    }

    public Spot? ViewedSpotFor(string name) => ViewedLayout.Spots.TryGetValue(name, out var s) ? s : null;

    public static bool Follows(Layout layout, string name) =>
        !layout.IgnoreShowAll.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>Characters skipped by Show All / Hide All in the active layout, in name order (for the tray menu).</summary>
    public IReadOnlyList<string> SkippedInActiveLayout() =>
        ActiveLayout.IgnoreShowAll
            .Where(n => S.Characters.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Sets whether a character is included in Show All / Hide All in the viewed layout (Included / Skipped).</summary>
    public void SetFollows(string name, bool follows)
    {
        var layout = ViewedLayout;
        layout.IgnoreShowAll.RemoveAll(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        if (!follows) layout.IgnoreShowAll.Add(name);
        _store.Save();
        Changed?.Invoke();
    }

    /// <summary>Whether a character gets a combat alert in a layout (the row's Combat squares).</summary>
    public static bool CombatOn(Layout layout, string name, LandMark.Combat.CombatEffect effect) =>
        !(layout.CombatOff.TryGetValue(name, out var off) && off.Contains(effect));

    /// <summary>Turns one combat alert on or off for a character in the viewed layout.</summary>
    public void SetCombat(string name, LandMark.Combat.CombatEffect effect, bool on)
    {
        var layout = ViewedLayout;
        var off = layout.CombatOff.TryGetValue(name, out var list) ? list : new List<LandMark.Combat.CombatEffect>();
        off.Remove(effect);
        if (!on) off.Add(effect);
        if (off.Count == 0) layout.CombatOff.Remove(name);
        else layout.CombatOff[name] = off;
        // No Changed: the square already shows the new state, and rebuilding the rows would swap it out from
        // under the pointer. Combat alerts read the layout on every tick.
        _store.Save();
    }

    private static Dictionary<string, List<LandMark.Combat.CombatEffect>> CopyCombat(Layout source) =>
        source.CombatOff.ToDictionary(kv => kv.Key, kv => new List<LandMark.Combat.CombatEffect>(kv.Value), StringComparer.OrdinalIgnoreCase);

    private bool FollowsShowAll(TrackedClient c) => c.Character == null || Follows(ActiveLayout, c.Character);

    // ───────────────────────────── Layout management ─────────────────────────────

    public enum LayoutStart { Copy, CurrentPositions, Empty }

    /// <summary>
    /// Layouts in the order everything shows them: the layout list, the tray / menu bar Load layout menu,
    /// and the Macro Deck plugin (its lists and Cycle / Next / Previous). A–Z by name (numbers in number
    /// order), or the user's own order.
    /// </summary>
    public IReadOnlyList<Layout> OrderedLayouts() =>
        S.LayoutSort == LayoutSort.Custom
            ? S.Layouts.ToList()
            : S.Layouts.OrderBy(l => l.Name, NaturalNameComparer.Instance).ToList();

    public void SetLayoutSort(LayoutSort sort)
    {
        if (S.LayoutSort == sort) return;
        S.LayoutSort = sort;
        _store.Save();
        Changed?.Invoke();
    }

    /// <summary>
    /// Moves a layout to a position in the custom order (0 = first). The stored list is the custom order, so
    /// it's kept even while the list is shown A–Z.
    /// </summary>
    public void MoveLayout(Layout layout, int index)
    {
        int from = S.Layouts.IndexOf(layout);
        if (from < 0) return;
        index = Math.Clamp(index, 0, S.Layouts.Count - 1);
        if (index == from) return;
        S.Layouts.RemoveAt(from);
        S.Layouts.Insert(index, layout);
        _store.Save();
        Changed?.Invoke();
    }

    /// <summary>Creates a layout from the viewed one (copy, current EVE client positions, or empty) and views it.</summary>
    public Layout CreateLayout(string name, LayoutStart start)
    {
        var source = ViewedLayout;
        var layout = new Layout { Name = name };
        if (start != LayoutStart.Empty)
        {
            foreach (var kv in source.Spots) layout.Spots[kv.Key] = kv.Value.Clone();
            layout.IgnoreShowAll = new List<string>(source.IgnoreShowAll);
            layout.CombatOff = CopyCombat(source);
            layout.StackOrder = CopyStacks(source);
        }
        S.Layouts.Add(layout);
        if (start == LayoutStart.CurrentPositions) Capture(layout);
        _viewed = layout;
        _store.Save();
        Changed?.Invoke();
        return layout;
    }

    public Layout DuplicateLayout(Layout source)
    {
        var name = $"{source.Name} copy";
        for (int i = 2; S.Layouts.Any(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase)); i++)
            name = $"{source.Name} copy {i}";
        var layout = new Layout { Name = name, IgnoreShowAll = new List<string>(source.IgnoreShowAll), CombatOff = CopyCombat(source), StackOrder = CopyStacks(source) };
        foreach (var kv in source.Spots) layout.Spots[kv.Key] = kv.Value.Clone();
        S.Layouts.Add(layout);
        _viewed = layout;
        _store.Save();
        Changed?.Invoke();
        return layout;
    }

    public void RenameLayout(Layout layout, string name)
    {
        bool wasActive = layout == ActiveLayout;
        layout.Name = name;
        if (wasActive) S.ActiveLayout = name;
        _store.Save();
        Changed?.Invoke();
    }

    /// <summary>Deletes a layout. The last layout can't be deleted. Deleting the active one makes the first remaining one (in list order) active.</summary>
    public bool DeleteLayout(Layout layout)
    {
        if (S.Layouts.Count <= 1) return false;
        bool wasActive = layout == ActiveLayout;
        S.Layouts.Remove(layout);
        if (wasActive) S.ActiveLayout = OrderedLayouts()[0].Name;
        if (_viewed == layout) _viewed = null;
        _store.Save();
        Changed?.Invoke();
        return true;
    }

    /// <summary>Makes the viewed layout the active one and applies it.</summary>
    public int ApplyViewedLayout() => LoadLayout(ViewedLayout.Name);
    public IReadOnlyCollection<TrackedClient> Clients => _clients.Values;

    // ───────────────────────────── Startup ─────────────────────────────

    public void Start()
    {
        Monitors = MonitorList.Normalize(_os.GetMonitors());
        UpdateKnownMonitors();
        ScanWindows(initial: true);

        _os.WindowChanged += OnWindowEvent;
        _os.StartEvents();
        _poll.Start();
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _poll.Stop();
        _settle.Stop();
        _poll.Dispose();
        _settle.Dispose();
        _os.WindowChanged -= OnWindowEvent;
    }

    // ───────────────────────────── Window events ─────────────────────────────

    private void OnWindowEvent(nint hwnd, WindowEvent ev)
    {
        if (hwnd == nint.Zero) return;
        try
        {
            _clients.TryGetValue(hwnd, out var client);
            switch (ev)
            {
                case WindowEvent.Moved:
                    if (client != null) OnLocation(client);
                    break;
                case WindowEvent.TitleChanged:
                    if (client != null) OnTitle(client, _os.Title(hwnd));
                    else if (TryTrack(hwnd, initial: false) is { } added) OnTitle(added, _os.Title(hwnd));
                    break;
                case WindowEvent.Shown:
                    if (client == null && TryTrack(hwnd, initial: false) is { } shown) OnTitle(shown, _os.Title(hwnd));
                    break;
                case WindowEvent.Destroyed:
                    if (client != null && _clients.Remove(hwnd)) Changed?.Invoke();
                    break;
                case WindowEvent.MinimizeStart:
                    if (client != null)
                    {
                        client.Minimized = true;
                        Changed?.Invoke();
                    }
                    break;
                case WindowEvent.MinimizeEnd:
                    if (client != null)
                    {
                        OnRestored(client);
                        Changed?.Invoke();
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }

    private bool IsEve(uint pid)
    {
        if (_pidIsEve.TryGetValue(pid, out var known)) return known;
        if (_os.IsEveProcess(pid) is { } said) return _pidIsEve[pid] = said;
        bool result;
        try
        {
            using var p = Process.GetProcessById((int)pid);
            result = string.Equals(p.ProcessName, EveProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            result = false;
        }
        _pidIsEve[pid] = result;
        return result;
    }

    private TrackedClient? TryTrack(nint hwnd, bool initial)
    {
        if (_clients.TryGetValue(hwnd, out var existing)) return existing;
        if (!_os.IsCandidate(hwnd)) return null;
        var title = _os.Title(hwnd);
        if (!title.StartsWith("EVE", StringComparison.Ordinal)) return null;
        uint pid = _os.ProcessId(hwnd);
        if (!IsEve(pid)) return null;

        var c = new TrackedClient { Handle = hwnd, Pid = pid };
        if (_os.IsMinimized(hwnd))
        {
            c.Minimized = true;
        }
        else
        {
            RecordRect(c, _os.GetRect(hwnd));
            SetMode(c, DetectMode(hwnd));
        }

        // Clients already logged in when LandMark starts aren't on their first launch.
        if (initial && ParseCharacter(title) is { } ch)
        {
            c.Character = ch;
            c.AwaitingLogin = false;
            NoteCharacter(ch);
            if (c.LastKnownMode != ClientMode.Unknown) SetMode(c, c.LastKnownMode);
        }

        _clients[hwnd] = c;
        Changed?.Invoke();
        return c;
    }

    public static string? ParseCharacter(string title)
    {
        const string prefix = "EVE - ";
        if (!title.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var name = title[prefix.Length..].Trim();
        return name.Length > 0 ? name : null;
    }

    private void OnTitle(TrackedClient c, string title)
    {
        var ch = ParseCharacter(title);
        if (ch == null)
        {
            // Back at character select ("EVE"): the next login, by any character, places the window again.
            if (title.Trim() == "EVE") c.AwaitingLogin = true;
            return;
        }
        bool same = string.Equals(ch, c.Character, StringComparison.OrdinalIgnoreCase);
        if (same && !c.AwaitingLogin) return;

        if (!same)
        {
            // A different character is always a new login, even if the "EVE" title in between was missed.
            c.AwaitingLogin = true;
            c.Character = ch;
            NoteCharacter(ch);
            if (c.LastKnownMode != ClientMode.Unknown) SetMode(c, c.LastKnownMode);
        }

        // Every character login moves the window to that character's spot in the active layout (first login,
        // a different character, or the same one again), unless paused or the character has no spot.
        if (c.AwaitingLogin)
        {
            c.AwaitingLogin = false;
            if (!S.Paused && SpotFor(ch) != null)
            {
                Delay(750, () =>
                {
                    if (!_clients.ContainsKey(c.Handle) || c.Character == null) return;
                    if (SpotFor(c.Character) is not { } spot) return;
                    Log.Write($"{c.Character} logged in; placing the window at its spot.");
                    if (PlaceClient(c, spot) == PlaceResult.Deferred) c.PendingPlacement = true;
                });
            }
        }
        Changed?.Invoke();
    }

    private void NoteCharacter(string ch)
    {
        if (S.Characters.Contains(ch, StringComparer.OrdinalIgnoreCase)) return;
        S.Characters.Add(ch);
        _store.Save();
        if (SpotFor(ch) == null && !PendingNewCharacters.Contains(ch, StringComparer.OrdinalIgnoreCase))
        {
            PendingNewCharacters.Add(ch);
            NewCharacter?.Invoke(ch);
        }
    }

    private void OnRestored(TrackedClient c)
    {
        c.Minimized = false;
        if (c.RestoringForPlacement) return; // LandMark restored it on purpose and moves it next.
        if (c.PendingPlacement)
        {
            c.PendingPlacement = false;
            // After a move while minimized, place it again even if it looks right, so EVE adopts the monitor.
            bool force = c.MovedWhileMinimized;
            c.MovedWhileMinimized = false;
            Delay(500, () =>
            {
                if (_clients.ContainsKey(c.Handle) && c.Character != null && SpotFor(c.Character) is { } spot)
                    if (PlaceClient(c, spot, force) == PlaceResult.Deferred) c.PendingPlacement = true;
            });
            return;
        }

        // Restore guard: EVE can jump a Fixed Window client back to its own saved monitor after a restore.
        if (S.RestoreGuard && ResolveMode(c) == ClientMode.FixedWindow && !c.LastNormalRect.IsEmpty)
        {
            c.GuardRect = c.LastNormalRect;
            c.GuardUntil = DateTime.UtcNow.AddSeconds(2);
            c.GuardFixes = 0;
            foreach (var ms in new[] { 150, 600, 1500 })
                Delay(ms, () => GuardCheck(c));
        }
    }

    /// <summary>
    /// Mode-change guard (shares the restore guard's setting). Switching between Windowed and Fixed Window
    /// makes EVE rebuild the window on its own saved display (EVE's Display Adapter), which on macOS never
    /// follows moves. So once EVE settles, put the client back at its spot in the active layout.
    /// </summary>
    private void OnModeChanged(TrackedClient c, ClientMode from, ClientMode to)
    {
        if (from is not (ClientMode.Windowed or ClientMode.FixedWindow)) return;
        if (to is not (ClientMode.Windowed or ClientMode.FixedWindow)) return;
        if (!S.RestoreGuard || S.Paused || c.Character == null || SpotFor(c.Character) == null) return;
        Log.Write($"{c.Character} changed from {ModeName(from)} to {ModeName(to)}; putting it back at its spot.");
        foreach (var ms in new[] { 1000, 2500 })
        {
            Delay(ms, () =>
            {
                if (!_clients.ContainsKey(c.Handle) || c.LastKnownMode != to || S.Paused) return;
                if (c.Character != null && SpotFor(c.Character) is { } spot && PlaceClient(c, spot) == PlaceResult.Placed)
                    Changed?.Invoke();
            });
        }
    }

    private void GuardCheck(TrackedClient c)
    {
        if (!_clients.ContainsKey(c.Handle) || _os.IsMinimized(c.Handle)) return;
        if (DateTime.UtcNow > c.GuardUntil.AddMilliseconds(250)) return;
        var r = _os.GetRect(c.Handle);
        if (r == c.GuardRect || c.GuardFixes >= 3) return;
        c.GuardFixes++;
        Log.Write($"Restore guard: moving {c.Character ?? "a client"} back from {r} to {c.GuardRect} (fix {c.GuardFixes}).");
        c.IgnoreMovesUntil = DateTime.UtcNow.AddSeconds(1);
        if (SetPos(c.Handle, c.GuardRect))
            _os.NotifyMoveFinished(c.Handle);
    }

    private void OnLocation(TrackedClient c)
    {
        if (c.Minimized || _os.IsMinimized(c.Handle)) return;
        var now = DateTime.UtcNow;
        if (now < c.GuardUntil)
        {
            GuardCheck(c);
            return;
        }
        if (_settling) return;
        var r = _os.GetRect(c.Handle);
        if (now >= c.IgnoreMovesUntil && c.DisplacedFrom != null && r != c.DisplacedRect)
            c.UserMovedSinceDisplace = true;
        RecordRect(c, r);
    }

    private static void RecordRect(TrackedClient c, Rectangle r)
    {
        if (r.IsEmpty || r.X <= -32000) return;
        c.LastNormalRect = r;
        var now = DateTime.UtcNow;
        c.History.Add((now, r));
        int firstRecent = c.History.FindIndex(h => (now - h.At).TotalSeconds <= 10);
        if (firstRecent > 1) c.History.RemoveRange(0, firstRecent - 1);
        if (c.History.Count > 200) c.History.RemoveRange(0, c.History.Count - 200);
    }

    private static Rectangle RectAsOf(TrackedClient c, DateTime cutoff)
    {
        for (int i = c.History.Count - 1; i >= 0; i--)
            if (c.History[i].At <= cutoff) return c.History[i].Rect;
        return c.History.Count > 0 ? c.History[0].Rect : c.LastNormalRect;
    }

    private void Poll()
    {
        try
        {
            bool changed = false;
            foreach (var h in _clients.Keys.ToList())
            {
                if (!_os.Exists(h))
                {
                    _clients.Remove(h);
                    changed = true;
                }
            }

            if ((DateTime.UtcNow - _pidCacheReset).TotalSeconds > 60)
            {
                _pidIsEve.Clear();
                _pidCacheReset = DateTime.UtcNow;
            }

            ScanWindows(initial: false);

            foreach (var c in _clients.Values.ToList())
            {
                if (!_clients.ContainsKey(c.Handle)) continue;
                OnTitle(c, _os.Title(c.Handle));
                bool iconic = _os.IsMinimized(c.Handle);
                if (iconic)
                {
                    if (!c.Minimized) changed = true;
                    c.Minimized = true;
                    continue;
                }
                if (c.Minimized)
                {
                    OnRestored(c);
                    changed = true;
                }
                var mode = DetectMode(c.Handle);
                if (mode != c.LastKnownMode)
                {
                    var old = c.LastKnownMode;
                    SetMode(c, mode);
                    OnModeChanged(c, old, mode);
                    changed = true;
                }
                if (mode == ClientMode.Windowed) UpdateInsets(c);
            }

            // Catch display changes that arrived without a WM_DISPLAYCHANGE (and scaling changes).
            if (!_settling)
            {
                var now = MonitorList.Normalize(_os.GetMonitors());
                if (now.Count > 0 && !MonitorList.SameIds(now, Monitors))
                {
                    OnDisplayChanged(lookbackSeconds: 4);
                }
                else if (now.Count > 0 && !MonitorList.SameGeometry(now, Monitors))
                {
                    Monitors = now;
                    UpdateKnownMonitors();
                    changed = true;
                }
            }

            NoteStackFront();
            if (changed) Changed?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }

    private void ScanWindows(bool initial)
    {
        foreach (var h in _os.CandidateWindows())
        {
            if (_clients.ContainsKey(h)) continue;
            var c = TryTrack(h, initial);
            if (c != null && !initial) OnTitle(c, _os.Title(h));
        }
    }

    // ───────────────────────────── Mode detection ─────────────────────────────

    /// <summary>Records a client's observed mode, and remembers it for the character across restarts.</summary>
    private void SetMode(TrackedClient c, ClientMode mode)
    {
        c.LastKnownMode = mode;
        if (mode == ClientMode.Unknown || c.Character == null) return;
        if (S.LastModes.TryGetValue(c.Character, out var saved) && saved == mode) return;
        S.LastModes[c.Character] = mode;
        _store.Save();
    }

    /// <summary>
    /// A client's mode, even while it's minimized: what LandMark saw, else what it remembers for the
    /// character, else what the other running clients use (EVE gives every client the same mode).
    /// </summary>
    public ClientMode ResolveMode(TrackedClient c)
    {
        if (c.LastKnownMode != ClientMode.Unknown) return c.LastKnownMode;
        if (c.Character != null && S.LastModes.TryGetValue(c.Character, out var saved)) return saved;
        var others = _clients.Values
            .Where(o => o != c && o.LastKnownMode != ClientMode.Unknown)
            .GroupBy(o => o.LastKnownMode)
            .OrderByDescending(g => g.Count())
            .FirstOrDefault();
        return others?.Key ?? ClientMode.Unknown;
    }

    public ClientMode DetectMode(nint h) => _os.Exists(h) ? _os.DetectMode(h) : ClientMode.Unknown;

    /// <summary>
    /// Whether a running client is in Windowed mode, so its title bar already shows "EVE - character" on every
    /// system (Windows, macOS, KDE).
    /// </summary>
    public bool IsWindowed(nint handle) =>
        _clients.TryGetValue(handle, out var c) && ResolveMode(c) == ClientMode.Windowed;

    /// <summary>Whether this character's client is running in EVE's Fullscreen mode (LandMark doesn't move it).</summary>
    public bool IsFullscreenCharacter(string name) => ClientFor(name) is { } c && ResolveMode(c) == ClientMode.Fullscreen;

    /// <summary>Whether a running client is in EVE's Fullscreen mode (EVE minimizes it whenever it loses focus).</summary>
    public bool IsFullscreen(nint handle) =>
        _clients.TryGetValue(handle, out var c) && ResolveMode(c) == ClientMode.Fullscreen;

    /// <summary>
    /// Where a client last was while not minimized; for one that's been minimized since LandMark started, where the
    /// OS will restore it. Empty if neither is known.
    /// </summary>
    public Rectangle LastShownRect(nint handle)
    {
        if (!_clients.TryGetValue(handle, out var c)) return Rectangle.Empty;
        if (!c.LastNormalRect.IsEmpty) return c.LastNormalRect;
        return _os.GetRestoreRect(handle, out _) ?? Rectangle.Empty;
    }

    /// <summary>
    /// macOS: whether a character's client always fills its display (Fixed Window can't be resized from
    /// outside there), so halves, corners and exact sizes don't apply. Uses the running client's mode, else
    /// the character's last seen mode. Always false on Windows.
    /// </summary>
    public bool AlwaysFull(string name)
    {
        if (!_os.FixedWindowFillsDisplay) return false;
        var c = ClientFor(name);
        var mode = c != null ? ResolveMode(c) : S.LastModes.TryGetValue(name, out var m) ? m : ClientMode.Unknown;
        return mode == ClientMode.FixedWindow;
    }

    public static string ModeName(ClientMode m) => m switch
    {
        ClientMode.Windowed => "Windowed",
        ClientMode.FixedWindow => "Fixed window",
        ClientMode.Fullscreen => "Fullscreen",
        _ => "Minimized",
    };

    // ───────────────────────────── Placement ─────────────────────────────

    public static Rectangle ZoneRect(Rectangle a, Zone z)
    {
        int hw = a.Width / 2, hh = a.Height / 2;
        return z switch
        {
            Zone.LeftHalf => new Rectangle(a.X, a.Y, hw, a.Height),
            Zone.RightHalf => new Rectangle(a.X + hw, a.Y, a.Width - hw, a.Height),
            Zone.TopHalf => new Rectangle(a.X, a.Y, a.Width, hh),
            Zone.BottomHalf => new Rectangle(a.X, a.Y + hh, a.Width, a.Height - hh),
            Zone.TopLeft => new Rectangle(a.X, a.Y, hw, hh),
            Zone.TopRight => new Rectangle(a.X + hw, a.Y, a.Width - hw, hh),
            Zone.BottomLeft => new Rectangle(a.X, a.Y + hh, hw, a.Height - hh),
            Zone.BottomRight => new Rectangle(a.X + hw, a.Y + hh, a.Width - hw, a.Height - hh),
            _ => a,
        };
    }

    /// <summary>A zone name that reads well mid-sentence, such as "the top-right quadrant".</summary>
    public static string ZonePhrase(Zone z) => z switch
    {
        Zone.TopLeft or Zone.TopRight or Zone.BottomLeft or Zone.BottomRight => $"the {ZoneName(z).ToLowerInvariant()} quadrant",
        Zone.Full => "full screen",
        _ => $"the {ZoneName(z).ToLowerInvariant()}",
    };

    public static string ZoneName(Zone z) => z switch
    {
        Zone.LeftHalf => "Left half",
        Zone.RightHalf => "Right half",
        Zone.TopHalf => "Top half",
        Zone.BottomHalf => "Bottom half",
        Zone.TopLeft => "Top-left",
        Zone.TopRight => "Top-right",
        Zone.BottomLeft => "Bottom-left",
        Zone.BottomRight => "Bottom-right",
        _ => "Full",
    };

    public bool MonitorTaskbarDefault(string monitorId) =>
        S.Monitors.FirstOrDefault(m => m.Id == monitorId)?.TaskbarDefault ?? true;

    public bool EffectiveTaskbar(Spot spot, string monitorId) => spot.Taskbar switch
    {
        TaskbarPref.Show => true,
        TaskbarPref.Hide => false,
        _ => MonitorTaskbarDefault(monitorId),
    };

    /// <summary>
    /// The area a spot's zone is measured in: the whole display where the client fills it (macOS Fixed Window);
    /// the usable area for modes the taskbar setting doesn't apply to (Windowed on Windows); otherwise the
    /// usable area or the covered area, by the character's taskbar setting (Windows Fixed Window).
    /// </summary>
    private Rectangle AreaFor(MonitorInfo mon, Spot spot, ClientMode mode)
    {
        if (FillsDisplay(mode)) return mon.Bounds;
        if (mode == ClientMode.Windowed && _os.TaskbarSettingMode != ClientMode.Windowed) return mon.WorkArea;
        return EffectiveTaskbar(spot, mon.Id) ? mon.WorkArea : mon.CoveredArea;
    }

    /// <summary>The client mode the per-character taskbar setting applies to on this OS (null on macOS: no setting).</summary>
    public ClientMode? TaskbarSettingMode => _os.TaskbarSettingMode;

    /// <summary>On macOS a Fixed Window client can't be resized from outside, so it always fills its display.</summary>
    private bool FillsDisplay(ClientMode mode) => mode == ClientMode.FixedWindow && _os.FixedWindowFillsDisplay;

    /// <summary>The zone actually used for a mode (Full where the client always fills its display).</summary>
    private Zone ZoneFor(Zone zone, ClientMode mode) => FillsDisplay(mode) ? Zone.Full : zone;

    public MonitorInfo? MonitorById(string? id) => id == null ? null : Monitors.FirstOrDefault(m => m.Id == id);
    private MonitorInfo? Primary => Monitors.FirstOrDefault(m => m.Primary) ?? Monitors.FirstOrDefault();

    private static Point Center(Rectangle r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);

    private static MonitorInfo? MonitorContaining(List<MonitorInfo> list, Rectangle r)
    {
        var c = Center(r);
        var hit = list.FirstOrDefault(m => m.Bounds.Contains(c));
        if (hit != null) return hit;
        return list
            .OrderBy(m => Math.Pow(Center(m.Bounds).X - c.X, 2) + Math.Pow(Center(m.Bounds).Y - c.Y, 2))
            .FirstOrDefault();
    }

    public Spot? SpotFor(string name) => ActiveLayout.Spots.TryGetValue(name, out var s) ? s : null;

    public TrackedClient? ClientFor(string name) =>
        _clients.Values.FirstOrDefault(c => string.Equals(c.Character, name, StringComparison.OrdinalIgnoreCase));

    public bool IsRunning(string name) => ClientFor(name) != null;

    /// <summary>Moves a client to a spot using the rules for its current mode.</summary>
    /// <summary>Where a client belongs for a spot (its visible area), or null if it can't be placed.</summary>
    private Rectangle? TargetFor(TrackedClient c, Spot spot, ClientMode mode, Rectangle current, out bool displaced)
    {
        displaced = false;
        var mon = MonitorById(spot.MonitorId);
        if (mon == null)
        {
            mon = Primary;
            displaced = true;
            if (mon == null) return null;
        }

        // EVE's Fullscreen mode opens on the display picked in EVE's own settings. Moving it makes EVE leave
        // fullscreen (Windows) or is undone by EVE, so LandMark never moves it.
        if (mode == ClientMode.Fullscreen) return null;
        if (FillsDisplay(mode)) return mon.Bounds;
        if (spot.Exact is { } ex && !displaced)
            return new Rectangle(mon.Bounds.X + ex.X, mon.Bounds.Y + ex.Y, ex.Width, ex.Height);
        return ZoneRect(AreaFor(mon, spot, mode), spot.Zone);
    }

    private void NoteDisplacement(TrackedClient c, Spot spot, bool displaced, Rectangle rect)
    {
        if (displaced)
        {
            c.DisplacedFrom = spot.MonitorId;
            c.PreDisplaceRect = Rectangle.Empty;
            c.DisplacedRect = rect;
            c.UserMovedSinceDisplace = false;
        }
        else
        {
            c.DisplacedFrom = null;
        }
    }

    /// <summary>
    /// Moves a visible client to its spot. A client that's already there (within 2 px) is left alone
    /// (InPlace), so it isn't nudged for no visible reason. <paramref name="force"/> places it anyway.
    /// </summary>
    public PlaceResult PlaceClient(TrackedClient c, Spot spot, bool force = false)
    {
        if (!_os.Exists(c.Handle)) return PlaceResult.Skipped;
        if (_os.IsMinimized(c.Handle)) return PlaceResult.Deferred;

        var mode = DetectMode(c.Handle);
        SetMode(c, mode);
        if (mode == ClientMode.Fullscreen) { c.PendingPlacement = false; return PlaceResult.Fullscreen; }
        if (mode == ClientMode.Windowed) UpdateInsets(c);

        var target = TargetFor(c, spot, mode, _os.GetRect(c.Handle), out bool displaced);
        if (target is not { } t) return PlaceResult.Skipped;

        bool inPlace = !force && Near(VisibleRect(c.Handle, mode), t);
        if (inPlace) RecordRect(c, _os.GetRect(c.Handle));
        else if (!MoveTo(c, t, mode)) return PlaceResult.Skipped;

        c.PendingPlacement = false;
        NoteDisplacement(c, spot, displaced, _os.GetRect(c.Handle));
        return inPlace ? PlaceResult.InPlace : PlaceResult.Placed;
    }

    /// <summary>
    /// Moves a minimized client without restoring it, by changing where Windows will restore it. It stays
    /// minimized and in the background. Windowed and Fixed Window clients only; Fullscreen (or unknown)
    /// returns Deferred. When restored, it's placed once more so EVE adopts the new monitor.
    /// </summary>
    public PlaceResult PlaceMinimized(TrackedClient c, Spot spot)
    {
        if (!_os.Exists(c.Handle)) return PlaceResult.Skipped;
        if (!_os.IsMinimized(c.Handle)) return PlaceClient(c, spot);

        var mode = ResolveMode(c);
        if (mode == ClientMode.Fullscreen) return PlaceResult.Fullscreen;
        if (mode is not (ClientMode.Windowed or ClientMode.FixedWindow)) return PlaceResult.Deferred;

        if (_os.GetRestoreRect(c.Handle, out bool restoresMaximized) is not { } normal) return PlaceResult.Deferred;

        var target = TargetFor(c, spot, mode, normal, out bool displaced);
        if (target is not { } t) return PlaceResult.Skipped;

        // The restore position is the raw window rect; windowed clients add their invisible borders.
        var raw = t;
        if (mode == ClientMode.Windowed)
        {
            if (c.Insets is not { } i) return PlaceResult.Deferred;
            raw = Rectangle.FromLTRB(t.Left - i.Left, t.Top - i.Top, t.Right + i.Right, t.Bottom + i.Bottom);
        }

        if (Near(normal, raw) && !restoresMaximized)
        {
            c.PendingPlacement = false;
            NoteDisplacement(c, spot, displaced, normal);
            return PlaceResult.InPlace;
        }

        // Stays minimized, nothing activated.
        if (!_os.SetRestoreRect(c.Handle, raw)) return PlaceResult.Deferred;

        c.LastNormalRect = raw;           // the restore guard returns it here if EVE jumps on restore
        c.MovedWhileMinimized = true;
        c.PendingPlacement = true;        // backstop: placed once more when it's restored
        NoteDisplacement(c, spot, displaced, raw);
        return PlaceResult.Placed;
    }

    private void UpdateInsets(TrackedClient c)
    {
        if (_os.IsMinimized(c.Handle) || _os.GetVisibleRect(c.Handle) is not { } frame) return;
        var raw = _os.GetRect(c.Handle);
        if (raw.IsEmpty || frame.IsEmpty) return;
        c.Insets = new FrameInsets(frame.Left - raw.Left, frame.Top - raw.Top, raw.Right - frame.Right, raw.Bottom - frame.Bottom);
    }

    /// <summary>Moves a client so its visible area matches <paramref name="target"/>.</summary>
    private bool MoveTo(TrackedClient c, Rectangle target, ClientMode mode)
    {
        var h = c.Handle;
        c.IgnoreMovesUntil = DateTime.UtcNow.AddSeconds(1.5);

        if (mode == ClientMode.Windowed)
        {
            // Windowed clients have invisible borders that change with scaling, so measure them live.
            if (_os.IsMaximized(h)) _os.Unmaximize(h);
            if (!SetPos(h, ToRaw(h, target))) return false;
            var second = ToRaw(h, target);
            if (second != _os.GetRect(h)) SetPos(h, second);
        }
        else
        {
            // Fixed Window and Fullscreen: move and resize only. Never minimize, restore, or maximize them.
            if (!SetPos(h, target)) return false;
            if (_os.GetRect(h) != target) SetPos(h, target);
            // The "move finished" notice makes EVE adopt the new monitor, so it stays there after a restore.
            _os.NotifyMoveFinished(h);
        }

        RecordRect(c, _os.GetRect(h));
        Delay(400, () => Verify(c, target, mode));
        return true;
    }

    private void Verify(TrackedClient c, Rectangle target, ClientMode mode)
    {
        if (!_clients.ContainsKey(c.Handle) || _os.IsMinimized(c.Handle)) return;
        var visible = VisibleRect(c.Handle, mode);
        if (!Near(visible, target))
        {
            c.IgnoreMovesUntil = DateTime.UtcNow.AddSeconds(1);
            SetPos(c.Handle, mode == ClientMode.Windowed ? ToRaw(c.Handle, target) : target);
            if (mode != ClientMode.Windowed)
                _os.NotifyMoveFinished(c.Handle);
            RecordRect(c, _os.GetRect(c.Handle));
        }
        if (c.DisplacedFrom != null) c.DisplacedRect = _os.GetRect(c.Handle);
    }

    private void MoveRaw(TrackedClient c, Rectangle raw, ClientMode mode)
    {
        c.IgnoreMovesUntil = DateTime.UtcNow.AddSeconds(1.5);
        if (!SetPos(c.Handle, raw)) return;
        if (_os.GetRect(c.Handle) != raw) SetPos(c.Handle, raw);
        if (mode != ClientMode.Windowed)
            _os.NotifyMoveFinished(c.Handle);
        RecordRect(c, _os.GetRect(c.Handle));
    }

    private static bool Near(Rectangle a, Rectangle b) =>
        Math.Abs(a.Left - b.Left) <= 2 && Math.Abs(a.Top - b.Top) <= 2 &&
        Math.Abs(a.Right - b.Right) <= 2 && Math.Abs(a.Bottom - b.Bottom) <= 2;

    private Rectangle VisibleRect(nint h, ClientMode mode) =>
        mode == ClientMode.Windowed ? (_os.GetVisibleRect(h) ?? _os.GetRect(h)) : _os.GetRect(h);

    /// <summary>Converts a visible rectangle to the full window rectangle, including invisible borders.</summary>
    private Rectangle ToRaw(nint h, Rectangle visible)
    {
        var raw = _os.GetRect(h);
        var vis = _os.GetVisibleRect(h) ?? raw;
        return Rectangle.FromLTRB(
            visible.Left - (vis.Left - raw.Left),
            visible.Top - (vis.Top - raw.Top),
            visible.Right + (raw.Right - vis.Right),
            visible.Bottom + (raw.Bottom - vis.Bottom));
    }

    private bool SetPos(nint h, Rectangle r)
    {
        var outcome = _os.SetRect(h, r);
        if (outcome == MoveOutcome.Moved) return true;
        if (outcome == MoveOutcome.AccessDenied && !_warnedElevated)
        {
            _warnedElevated = true;
            Status?.Invoke(OperatingSystem.IsMacOS()
                ? "LandMark can't move EVE clients. Turn LandMark on in System Settings > Privacy & Security > Accessibility, then try again."
                : "LandMark can't move an EVE client that's running as administrator. Run EVE normally, or run LandMark as administrator too.", true);
        }
        return false;
    }

    // ───────────────────────────── User actions ─────────────────────────────

    public int ApplyLayout()
    {
        int moved = 0, inPlace = 0, restored = 0, movedMinimized = 0, deferred = 0;
        var fullscreen = new List<string>();
        foreach (var c in _clients.Values.ToList())
        {
            if (c.Character == null || SpotFor(c.Character) is not { } spot) continue;

            if (_os.IsMinimized(c.Handle))
            {
                // Included clients may be restored (Show All when applying a layout). Skipped ones never are: they stay minimized
                // and only their restore position changes, if it needs to.
                if (FollowsShowAll(c) && CanRestoreToPlace(c))
                {
                    RestoreThenPlace(c);
                    restored++;
                    continue;
                }
                switch (PlaceMinimized(c, spot))
                {
                    case PlaceResult.Placed: movedMinimized++; break;
                    case PlaceResult.InPlace: inPlace++; break;
                    case PlaceResult.Deferred: c.PendingPlacement = true; deferred++; break;
                    case PlaceResult.Fullscreen: fullscreen.Add(S.DisplayName(c.Character)); break;
                }
                continue;
            }

            switch (PlaceClient(c, spot))
            {
                case PlaceResult.Placed: moved++; break;
                case PlaceResult.InPlace: inPlace++; break;
                case PlaceResult.Deferred: c.PendingPlacement = true; deferred++; break;
                case PlaceResult.Fullscreen: fullscreen.Add(S.DisplayName(c.Character)); break;
            }
        }

        // Show All when applying a layout: bring included clients to the front, after any restores have settled,
        // then give one of them focus (see FocusPrimaryClient). Skipped clients and exclusive Fullscreen ones are left where
        // they are in the stacking order.
        int raised = 0;
        if (S.RestoreMinimizedOnApply)
        {
            raised = _clients.Values.Count(c => _os.Exists(c.Handle) && FollowsShowAll(c) && ResolveMode(c) != ClientMode.Fullscreen
                                                 && (!_os.IsMinimized(c.Handle) || CanRestoreToPlace(c)));
            Delay(restored > 0 ? 900 : 50, () =>
            {
                BringAllToFront(stackOneInFront: true);
                FocusPrimaryClient();
            });
        }

        int total = moved + restored + movedMinimized;
        var msg = $"\"{ActiveLayout.Name}\" applied. {total} client{Plural(total)} moved";
        msg += inPlace > 0 ? $", {inPlace} already in place." : ".";
        if (restored > 0) msg += $" {restored} {(restored == 1 ? "was" : "were")} restored from minimized first.";
        if (movedMinimized > 0)
            msg += $" {movedMinimized} minimized client{Plural(movedMinimized)} {(movedMinimized == 1 ? "was" : "were")} moved without being restored.";
        if (deferred > 0)
            msg += $" {deferred} minimized client{Plural(deferred)} will move when you restore {(deferred == 1 ? "it" : "them")}.";
        if (raised > 0) msg += $" {raised} included client{Plural(raised)} brought to the front.";
        if (fullscreen.Count > 0) msg += " " + FullscreenNote(fullscreen);
        Status?.Invoke(msg, false);
        return total;
    }

    /// <summary>
    /// "Show All when applying a layout" (saved as RestoreMinimizedOnApply).
    /// A minimized client can be restored and placed when the setting is on and it was in Windowed or
    /// Fixed Window mode before it was minimized. Exclusive Fullscreen (or unknown) is never forced to
    /// restore, because that can freeze the client.
    /// </summary>
    private bool CanRestoreToPlace(TrackedClient c) =>
        S.RestoreMinimizedOnApply && (ResolveMode(c) is ClientMode.Windowed or ClientMode.FixedWindow);

    /// <summary>Restores a minimized client without taking focus, lets EVE settle, then moves it to its spot.</summary>
    private void RestoreThenPlace(TrackedClient c)
    {
        c.PendingPlacement = false;
        c.RestoringForPlacement = true;
        _os.Restore(c.Handle);
        Delay(600, () =>
        {
            c.RestoringForPlacement = false;
            if (!_clients.ContainsKey(c.Handle) || c.Character == null) return;
            if (_os.IsMinimized(c.Handle))
            {
                // It didn't restore; fall back to moving it when it's next restored.
                c.PendingPlacement = true;
                return;
            }
            c.Minimized = false;
            if (SpotFor(c.Character) is { } spot && PlaceClient(c, spot) == PlaceResult.Deferred)
                c.PendingPlacement = true;
        });
    }

    /// <summary>Switches to a layout and applies it. Returns how many clients moved.</summary>
    public int LoadLayout(string name)
    {
        if (S.Layouts.All(l => l.Name != name)) return 0;
        // If the window was showing the active layout, keep showing the active one after the switch.
        if (_viewed == null || _viewed == ActiveLayout) _viewed = null;
        S.ActiveLayout = name;
        _store.Save();
        Changed?.Invoke();
        return ApplyLayout();
    }

    /// <summary>"Scout is in Fullscreen, so it stays…" / "Scout and Hauler are in Fullscreen, so they stay…"</summary>
    public static string FullscreenNote(IReadOnlyList<string> names)
    {
        var list = names.Count switch
        {
            1 => names[0],
            2 => $"{names[0]} and {names[1]}",
            _ => string.Join(", ", names.Take(names.Count - 1)) + $" and {names[^1]}",
        };
        return names.Count == 1
            ? $"{list} is in Fullscreen, so it stays on the display picked in EVE's settings."
            : $"{list} are in Fullscreen, so they stay on the display picked in EVE's settings.";
    }

    public string MoveNow(string name)
    {
        var c = ClientFor(name);
        if (c == null) return $"{name} isn't running.";
        var spot = SpotFor(name);
        if (spot == null) return $"Give {name} a spot first by dragging it onto a monitor.";
        var r = PlaceClient(c, spot);
        if (r == PlaceResult.Fullscreen || (r == PlaceResult.Deferred && ResolveMode(c) == ClientMode.Fullscreen))
            return FullscreenNote(new[] { S.DisplayName(name) });
        if (r == PlaceResult.Placed) return $"{name} moved to its spot.";
        if (r == PlaceResult.InPlace) return $"{name} is already in its spot.";
        if (r == PlaceResult.Deferred)
        {
            if (CanRestoreToPlace(c))
            {
                RestoreThenPlace(c);
                return $"{name} was restored from minimized and moved to its spot.";
            }
            switch (PlaceMinimized(c, spot))
            {
                case PlaceResult.Placed:
                    return $"{name} stayed minimized. Its spot was updated, and it opens there when you restore it.";
                case PlaceResult.InPlace:
                    return $"{name} is minimized and already in its spot.";
                case PlaceResult.Deferred:
                    c.PendingPlacement = true;
                    return $"{name} is minimized. It moves to its spot when you restore it.";
            }
        }
        return $"{name} couldn't be moved.";
    }

    public string ResetSize(string name)
    {
        var c = ClientFor(name);
        if (c == null) return $"{name} isn't running.";
        if (_os.IsMinimized(c.Handle)) return $"{name} is minimized. Restore it first.";
        var mode = DetectMode(c.Handle);
        if (mode != ClientMode.FixedWindow)
            return $"Reset Size is for Fixed Window clients. {name} is in {ModeName(mode)} mode.";
        var mon = MonitorContaining(Monitors, _os.GetRect(c.Handle));
        if (mon == null) return "No display found.";
        MoveTo(c, mon.Bounds, mode);
        return $"{name} was reset to the full size of monitor {mon.Number}.";
    }

    /// <summary>Saves where the running EVE clients are on screen right now into the viewed layout.</summary>
    public int Capture() => Capture(ViewedLayout);

    public int Capture(Layout layout)
    {
        int n = 0;
        foreach (var c in _clients.Values)
        {
            if (c.Character == null || _os.IsMinimized(c.Handle)) continue;
            var mode = DetectMode(c.Handle);
            if (mode == ClientMode.Fullscreen) continue;   // where EVE put it, not a spot; keep the saved one
            var vis = VisibleRect(c.Handle, mode);
            var mon = MonitorContaining(Monitors, vis);
            if (mon == null) continue;

            var spot = layout.Spots.TryGetValue(c.Character, out var old) ? old : new Spot();
            spot.MonitorId = mon.Id;
            spot.Exact = null;
            if (mode == ClientMode.Fullscreen || FillsDisplay(mode))
            {
                spot.Zone = Zone.Full;
            }
            else
            {
                var (zoneWork, scoreWork) = BestZone(mon.WorkArea, vis);
                var (zoneFull, scoreFull) = BestZone(mon.CoveredArea, vis);
                bool monDefault = MonitorTaskbarDefault(mon.Id);
                bool applies = mode == _os.TaskbarSettingMode;
                bool taskbar = !applies || (mon.HasTaskbar ? scoreWork >= scoreFull : monDefault);
                spot.Zone = taskbar ? zoneWork : zoneFull;
                if (applies)
                    spot.Taskbar = taskbar == monDefault ? TaskbarPref.Default : (taskbar ? TaskbarPref.Show : TaskbarPref.Hide);
                if (S.CaptureMode == CaptureMode.ExactPosition)
                    spot.Exact = new ExactRect(vis.X - mon.Bounds.X, vis.Y - mon.Bounds.Y, vis.Width, vis.Height);
            }
            layout.Spots[c.Character] = spot;
            PendingNewCharacters.RemoveAll(p => string.Equals(p, c.Character, StringComparison.OrdinalIgnoreCase));
            n++;
        }
        TidyStacks(layout);
        _store.Save();
        Changed?.Invoke();
        return n;
    }

    private static (Zone Zone, double Score) BestZone(Rectangle area, Rectangle r)
    {
        var best = Zone.Full;
        double bestScore = -1;
        foreach (var z in Enum.GetValues<Zone>())
        {
            var score = Overlap(ZoneRect(area, z), r);
            if (score > bestScore)
            {
                bestScore = score;
                best = z;
            }
        }
        return (best, bestScore);
    }

    private static double Overlap(Rectangle a, Rectangle b)
    {
        var i = Rectangle.Intersect(a, b);
        if (i.IsEmpty) return 0;
        double inter = (double)i.Width * i.Height;
        double union = (double)a.Width * a.Height + (double)b.Width * b.Height - inter;
        return union <= 0 ? 0 : inter / union;
    }

    /// <summary>Saves a spot for each character. Clients already on that monitor give up the
    /// space the new one takes and keep the largest piece left. Returns who moved and where.</summary>
    public List<(string Name, Zone Zone)> AssignSpot(IEnumerable<string> names, string monitorId, Zone zone, out List<string> refused)
    {
        var target = ViewedLayout;
        var dropped = names.ToList();
        var moved = new List<(string Name, Zone Zone)>();
        refused = new List<string>();

        // A spot holds at most MaxStackFor(zone) characters. Characters already in that stack don't count twice.
        {
            var already = StackMembers(target, monitorId, zone);
            var newcomers = dropped.Where(n => !already.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
            int room = MaxStackFor(zone) - already.Count;
            if (newcomers.Count > room)
            {
                refused = newcomers.Skip(Math.Max(0, room)).ToList();
                var drop = refused;
                dropped.RemoveAll(n => drop.Contains(n, StringComparer.OrdinalIgnoreCase));
                if (dropped.Count == 0) return moved;
            }
        }
        var stackBefore = StackMembers(target, monitorId, zone).ToList();

        foreach (var kv in target.Spots)
        {
            if (dropped.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)) continue;
            var other = kv.Value;
            if (other.MonitorId != monitorId || other.Exact != null) continue;
            var newZone = MakeRoom(other.Zone, zone);
            if (newZone != other.Zone)
            {
                other.Zone = newZone;
                moved.Add((kv.Key, newZone));
            }
        }

        foreach (var name in dropped)
        {
            var spot = target.Spots.TryGetValue(name, out var old) ? old : new Spot();
            spot.MonitorId = monitorId;
            spot.Zone = zone;
            spot.Exact = null;
            target.Spots[name] = spot;
            PendingNewCharacters.RemoveAll(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
        }
        JoinStack(target, monitorId, zone, stackBefore, dropped);
        _store.Save();
        Changed?.Invoke();
        return moved;
    }

    // Zones as quarters of a monitor: top-left 1, top-right 2, bottom-left 4, bottom-right 8.
    public static int ZoneMask(Zone z) => z switch
    {
        Zone.TopLeft => 1,
        Zone.TopRight => 2,
        Zone.BottomLeft => 4,
        Zone.BottomRight => 8,
        Zone.TopHalf => 3,
        Zone.BottomHalf => 12,
        Zone.LeftHalf => 5,
        Zone.RightHalf => 10,
        _ => 15,
    };

    private static int Quarters(int mask) => System.Numerics.BitOperations.PopCount((uint)mask);

    /// <summary>Where an existing client goes when a new one is dropped onto part of its space.
    /// Dropping on Full shares the monitor, so nothing moves.</summary>
    public static Zone MakeRoom(Zone existing, Zone dropped)
    {
        if (dropped == Zone.Full) return existing;
        int own = ZoneMask(existing), taken = ZoneMask(dropped);
        if ((own & taken) == 0) return existing;
        int remaining = own & ~taken;
        if (remaining == 0) return existing;

        Zone? best = null;
        foreach (var z in Enum.GetValues<Zone>())
        {
            int m = ZoneMask(z);
            if ((m & ~remaining) != 0) continue;
            if (best == null)
            {
                best = z;
                continue;
            }
            int bm = ZoneMask(best.Value);
            bool larger = Quarters(m) > Quarters(bm);
            bool sideBySide = Quarters(m) == Quarters(bm)
                              && (z is Zone.LeftHalf or Zone.RightHalf)
                              && !(best.Value is Zone.LeftHalf or Zone.RightHalf);
            if (larger || sideBySide) best = z;
        }
        return best ?? existing;
    }

    public void Unassign(IEnumerable<string> names)
    {
        foreach (var name in names) ViewedLayout.Spots.Remove(name);
        TidyStacks(ViewedLayout);
        _store.Save();
        Changed?.Invoke();
    }

    public void SetTaskbarPref(string name, TaskbarPref pref)
    {
        if (ViewedSpotFor(name) is not { } spot) return;
        spot.Taskbar = pref;
        // A stack shares one taskbar choice, so a client behind never peeks out above or below the front one.
        if (StackFor(ViewedLayout, name) is { } members)
            foreach (var n in members)
                if (ViewedLayout.Spots.TryGetValue(n, out var other)) other.Taskbar = pref;
        _store.Save();
        Changed?.Invoke();
    }

    public void SetMonitorTaskbarDefault(string monitorId, bool on)
    {
        var k = S.Monitors.FirstOrDefault(m => m.Id == monitorId);
        if (k == null) return;
        k.TaskbarDefault = on;
        _store.Save();
        Changed?.Invoke();
    }

    public void ForgetMonitor(string monitorId)
    {
        foreach (var layout in S.Layouts)
            foreach (var key in layout.Spots.Where(kv => kv.Value.MonitorId == monitorId).Select(kv => kv.Key).ToList())
                layout.Spots.Remove(key);
        foreach (var layout in S.Layouts) layout.StackOrder.Remove(monitorId);
        S.Monitors.RemoveAll(m => m.Id == monitorId);
        foreach (var c in _clients.Values.Where(c => c.DisplacedFrom == monitorId))
            c.DisplacedFrom = null;
        _store.Save();
        Changed?.Invoke();
    }

    public void ForgetCharacter(string name)
    {
        S.Characters.RemoveAll(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));
        foreach (var layout in S.Layouts)
        {
            layout.Spots.Remove(name);
            TidyStacks(layout);
        }
        PendingNewCharacters.RemoveAll(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
        _store.Save();
        Changed?.Invoke();
    }

    public void DismissPending()
    {
        PendingNewCharacters.Clear();
        Changed?.Invoke();
    }

    public void NotifyChanged() => Changed?.Invoke();

    /// <summary>Monitors referenced by the active layout (or a displaced client) that aren't connected.</summary>
    public List<KnownMonitor> GetGhosts()
    {
        var present = Monitors.Select(m => m.Id).ToHashSet();
        var ids = ViewedLayout.Spots.Values.Select(s => s.MonitorId)
            .Concat(_clients.Values.Where(c => c.DisplacedFrom != null).Select(c => c.DisplacedFrom!))
            .Where(id => !present.Contains(id))
            .ToHashSet();
        return S.Monitors.Where(k => ids.Contains(k.Id)).ToList();
    }

    // ───────────────────────────── Show and minimize all ─────────────────────────────

    /// <summary>
    /// Whether a client is minimized, mostly hidden behind other windows, or in front. Windows of any EVE
    /// process don't count as covering (stacked characters are normal), and neither do always-on-top,
    /// click-through, nearly see-through or hidden windows (overlays, other virtual desktops). A client is "in front"
    /// when at least 80% of it is showing.
    /// </summary>
    public ClientVisibility GetVisibility(TrackedClient c)
    {
        if (_os.IsMinimized(c.Handle)) return Report(c, ClientVisibility.Minimized, null);
        var mode = ResolveMode(c);
        var target = mode == ClientMode.Windowed ? (_os.GetVisibleRect(c.Handle) ?? _os.GetRect(c.Handle)) : _os.GetRect(c.Handle);
        var desktop = Monitors.Count > 0 ? Monitors.Select(m => m.Bounds).Aggregate(Rectangle.Union) : target;
        target.Intersect(desktop);
        if (target.Width <= 0 || target.Height <= 0) return ClientVisibility.Behind;

        // Windows owned by any EVE process never count (extra windows of a client, other clients), nor
        // LandMark's own (combat borders and cycle bubbles sit over clients on every system).
        // The platform already leaves out always-on-top windows (overlays, often invisible, like
        // display-utility snap zones, that no normal window can be raised above), click-through and
        // nearly see-through windows, and windows on other desktops or Spaces.
        var evePids = new HashSet<uint>(_clients.Values.Select(x => x.Pid));
        uint self = (uint)Environment.ProcessId;
        var covers = new List<(nint Hwnd, Rectangle Rect)>();
        foreach (var w in _os.WindowsAbove(c.Handle))
        {
            if (_clients.ContainsKey(w.Handle) || evePids.Contains(w.ProcessId) || w.ProcessId == self) continue;
            var r = w.Rect;
            r.Intersect(target);
            if (r.Width > 0 && r.Height > 0) covers.Add((w.Handle, r));
        }
        if (covers.Count == 0) return Report(c, ClientVisibility.InFront, null);

        // Sample a grid of points to measure how much of the client is covered.
        const int cols = 32, rows = 18;
        int covered = 0;
        for (int i = 0; i < cols; i++)
        {
            for (int j = 0; j < rows; j++)
            {
                var p = new Point(target.X + (int)((i + 0.5) * target.Width / cols), target.Y + (int)((j + 0.5) * target.Height / rows));
                if (covers.Any(r => r.Rect.Contains(p))) covered++;
            }
        }
        return covered <= cols * rows * 0.2
            ? Report(c, ClientVisibility.InFront, null)
            : Report(c, ClientVisibility.Behind, (covers, 100.0 * covered / (cols * rows)));
    }

    /// <summary>Records a client's visibility, and logs which windows cover it when it first counts as behind.</summary>
    private ClientVisibility Report(TrackedClient c, ClientVisibility v, (List<(nint Hwnd, Rectangle Rect)> Covers, double Percent)? why)
    {
        if (v == ClientVisibility.Behind && c.LastVisibility != ClientVisibility.Behind && why is { } w)
        {
            var details = w.Covers.Select(x => $"{_os.Describe(x.Hwnd)} rect={x.Rect}");
            Log.Write($"{c.Character ?? "A client"} counts as behind other windows ({w.Percent:0}% covered) by: {string.Join("; ", details)}");
        }
        c.LastVisibility = v;
        return v;
    }

    public ClientSummary SummarizeClients()
    {
        int front = 0, behind = 0, minimized = 0;
        foreach (var c in _clients.Values)
        {
            if (!_os.Exists(c.Handle) || !FollowsShowAll(c)) continue;
            switch (GetVisibility(c))
            {
                case ClientVisibility.InFront: front++; break;
                case ClientVisibility.Behind: behind++; break;
                default: minimized++; break;
            }
        }
        return new ClientSummary(front, behind, minimized);
    }

    /// <summary>Hide All: minimizes every included EVE client (on macOS, Fixed Window clients are hidden instead).</summary>
    public string MinimizeAll()
    {
        int n = 0;
        foreach (var c in _clients.Values.ToList())
        {
            if (!_os.Exists(c.Handle) || _os.IsMinimized(c.Handle) || !FollowsShowAll(c)) continue;
            _os.Minimize(c.Handle, ResolveMode(c));
            c.Minimized = true;
            n++;
        }
        var message = n == 0 ? "All clients were already hidden." : $"{n} client{Plural(n)} hidden.";
        message += SkippedNote();
        Status?.Invoke(message, false);
        return message;
    }

    /// <summary>
    /// Restores minimized clients to where they were and brings every client to the front, including
    /// ones that were only behind other windows. Doesn't take focus. A client that was in exclusive
    /// Fullscreen (or whose mode is unknown) isn't forced to restore.
    /// </summary>
    public string RestoreAll()
    {
        int restored = 0, skipped = 0;
        foreach (var c in _clients.Values.ToList())
        {
            if (!_os.Exists(c.Handle) || !_os.IsMinimized(c.Handle) || !FollowsShowAll(c)) continue;
            if (ResolveMode(c) is ClientMode.Windowed or ClientMode.FixedWindow)
            {
                _os.Restore(c.Handle);
                restored++;
            }
            else
            {
                skipped++;
            }
        }

        // Give restores a moment (and the restore guard its chance), then raise everything.
        Delay(restored > 0 ? 450 : 1, () => BringAllToFront(stackOneInFront: false));

        int total = _clients.Values.Count(c => _os.Exists(c.Handle) && FollowsShowAll(c)) - skipped;
        var message = $"{total} client{Plural(total)} brought to the front";
        message += restored > 0 ? $", {restored} restored from minimized." : ".";
        if (skipped > 0)
            message += $" {skipped} minimized client{Plural(skipped)} in Fullscreen (or with an unknown mode) {(skipped == 1 ? "was" : "were")} left minimized.";
        message += SkippedNote();
        Status?.Invoke(message, false);
        return message;
    }

    /// <summary>The clients BringAllToFront raises: included, visible, and not in exclusive Fullscreen.</summary>
    private IEnumerable<TrackedClient> RaisableClients() =>
        _clients.Values.ToList().Where(c => _os.Exists(c.Handle) && !_os.IsMinimized(c.Handle) && FollowsShowAll(c)
                                            && ResolveMode(c) != ClientMode.Fullscreen);

    /// <summary>
    /// Raises every included, visible client above other windows without activating it. In a stack the
    /// client meant to be in front is raised last: number 1 (the first running one) after applying a layout,
    /// otherwise the one already in front, so Show All doesn't reshuffle a stack.
    /// </summary>
    private void BringAllToFront(bool stackOneInFront)
    {
        foreach (var c in RaisableClients().OrderBy(c => RaiseRank(c, stackOneInFront)).ToList()) _os.Raise(c.Handle);
        if (stackOneInFront) ResetStackFronts();
        Changed?.Invoke();
    }

    /// <summary>
    /// After applying a layout: gives focus to the raised client on the primary display. With several
    /// there, picks in reading order: topmost first, and among top edges within a few pixels, leftmost.
    /// With none there, focus stays where it was. Skipped clients never get focus.
    /// </summary>
    private void FocusPrimaryClient()
    {
        if (PickFocusClient() is not { } c) return;
        if (!_os.Focus(c.Handle)) Log.Write($"Couldn't give {c.Character ?? "a client"} focus after applying a layout.");
    }

    private TrackedClient? PickFocusClient()
    {
        if (Primary is not { } primary) return null;
        var onPrimary = RaisableClients()
            .OrderBy(c => c.Character is { } n ? Math.Max(0, StackIndex(ActiveLayout, n)) : 0)
            .Select(c => (Client: c, Rect: VisibleRect(c.Handle, ResolveMode(c))))
            .Where(x => !x.Rect.IsEmpty && primary.Bounds.Contains(Center(x.Rect)))
            .ToList();
        return PickReadingOrder(onPrimary.Select(x => (x.Client, x.Rect)));
    }

    /// <summary>The top-left item in English reading order: lowest top edge (within <paramref name="tolerance"/> px), then lowest left edge.</summary>
    public static T? PickReadingOrder<T>(IEnumerable<(T Item, Rectangle Rect)> items, int tolerance = 4) where T : class
    {
        var list = items.ToList();
        if (list.Count == 0) return null;
        int top = list.Min(x => x.Rect.Top);
        return list.Where(x => x.Rect.Top <= top + tolerance).OrderBy(x => x.Rect.Left).ThenBy(x => x.Rect.Top).First().Item;
    }

    private string SkippedNote()
    {
        var skipped = _clients.Values.Where(c => _os.Exists(c.Handle) && !FollowsShowAll(c)).Select(c => c.Character!).ToList();
        return skipped.Count == 0 ? "" : $" Skipped: {string.Join(", ", skipped)}.";
    }

    /// <summary>Running clients, for the Close clients window: window handle and character name.</summary>
    public IReadOnlyList<(nint Handle, string Name)> RunningClients() =>
        _clients.Values
            .Where(c => _os.Exists(c.Handle))
            .OrderBy(c => c.Character ?? "~", StringComparer.OrdinalIgnoreCase)
            .Select(c => (c.Handle, c.Character ?? "EVE (not logged in)"))
            .ToList();

    /// <summary>
    /// Asks clients to close, the same as clicking each window's X (never force-closed). About 10 seconds
    /// later, any still open are reported, for example when EVE is waiting at a quit prompt.
    /// </summary>
    public string CloseClients(IReadOnlyList<(nint Handle, string Name)> clients)
    {
        int n = 0;
        foreach (var (handle, _) in clients)
        {
            if (!_os.Exists(handle)) continue;
            _os.RequestClose(handle);
            n++;
        }
        Delay(10_000, () =>
        {
            var still = clients.Where(x => _os.Exists(x.Handle)).Select(x => x.Name).ToList();
            if (still.Count > 0)
                Status?.Invoke($"{string.Join(", ", still)} {(still.Count == 1 ? "is" : "are")} still open. EVE may be waiting at a quit prompt.", true);
        });
        var message = $"Asked {n} client{Plural(n)} to close.";
        Status?.Invoke(message, false);
        return message;
    }

    /// <summary>Minimizes everything when all clients are in front; otherwise restores and raises them all.</summary>
    public string ToggleClients() => SummarizeClients().State == "active" ? MinimizeAll() : RestoreAll();

    // ───────────────────────────── Display changes ─────────────────────────────

    public void OnDisplayChanged() => OnDisplayChanged(1.5);

    private void OnDisplayChanged(double lookbackSeconds)
    {
        if (!_settling)
        {
            _settling = true;
            var before = Monitors;
            var cutoff = DateTime.UtcNow.AddSeconds(-lookbackSeconds);
            foreach (var c in _clients.Values)
            {
                var r = RectAsOf(c, cutoff);
                c.SnapshotRect = r;
                var m = r.IsEmpty ? null : MonitorContaining(before, r);
                c.SnapshotMonitorId = m?.Id;
                c.SnapshotMonitorBounds = m?.Bounds ?? Rectangle.Empty;
            }
        }
        // Wait for displays to settle; KVMs reconnect monitors one at a time.
        _settle.Stop();
        _settle.Start();
    }

    public void OnWorkAreaChanged()
    {
        if (_settling) return;
        Monitors = MonitorList.Normalize(_os.GetMonitors());
        Changed?.Invoke();
    }

    private void OnSettled()
    {
        try
        {
            var now = MonitorList.Normalize(_os.GetMonitors());
            if (now.Count == 0)
            {
                // Every display is gone (for example, the KVM is on another PC). Keep waiting.
                _settle.Start();
                return;
            }
            Monitors = now;
            UpdateKnownMonitors();
            _settling = false;

            var primary = Primary;
            int moved = 0, returned = 0;
            foreach (var c in _clients.Values.ToList())
            {
                if (c.Character == null || !_os.Exists(c.Handle) || _os.IsMinimized(c.Handle)) continue;
                var mode = DetectMode(c.Handle);
                if (mode is ClientMode.Fullscreen or ClientMode.Unknown) continue;

                if (c.DisplacedFrom != null)
                {
                    var home = MonitorById(c.DisplacedFrom);
                    if (home == null) continue;
                    // Its display is back. Return it, unless the person moved it themselves.
                    if (!c.UserMovedSinceDisplace)
                    {
                        if (!c.PreDisplaceRect.IsEmpty && home.Bounds.Contains(Center(c.PreDisplaceRect)))
                        {
                            MoveRaw(c, c.PreDisplaceRect, mode);
                            returned++;
                        }
                        else if (SpotFor(c.Character) is { } sp && sp.MonitorId == home.Id)
                        {
                            PlaceClient(c, sp);
                            returned++;
                        }
                    }
                    c.DisplacedFrom = null;
                    continue;
                }

                if (c.SnapshotMonitorId == null) continue;
                var was = MonitorById(c.SnapshotMonitorId);
                if (was != null)
                {
                    // Same display, same geometry, but Windows shuffled the window during the change: put it back.
                    if (was.Bounds == c.SnapshotMonitorBounds && _os.GetRect(c.Handle) != c.SnapshotRect && !_os.IsMaximized(c.Handle))
                    {
                        MoveRaw(c, c.SnapshotRect, mode);
                        returned++;
                    }
                }
                else if (primary != null)
                {
                    // Its display disappeared: wait on the primary display in the same zone.
                    var sp = SpotFor(c.Character);
                    var useSpot = sp != null && sp.MonitorId == c.SnapshotMonitorId ? sp : null;
                    var target = ZoneRect(AreaFor(primary, useSpot ?? new Spot(), mode), ZoneFor(useSpot?.Zone ?? Zone.Full, mode));
                    if (MoveTo(c, target, mode))
                    {
                        c.PreDisplaceRect = c.SnapshotRect;
                        c.DisplacedFrom = c.SnapshotMonitorId;
                        c.DisplacedRect = _os.GetRect(c.Handle);
                        c.UserMovedSinceDisplace = false;
                        moved++;
                    }
                }
            }

            if (moved > 0)
                Status?.Invoke($"A display disconnected. {moved} client{Plural(moved)} moved to the primary display until it returns.", false);
            if (returned > 0)
                Status?.Invoke($"Displays settled. {returned} client{Plural(returned)} returned to {(returned == 1 ? "its spot" : "their spots")}.", false);
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            _settling = false;
            Log.Write(ex);
        }
    }

    private void UpdateKnownMonitors()
    {
        foreach (var m in Monitors)
        {
            var k = S.Monitors.FirstOrDefault(x => x.Id == m.Id);
            if (k == null)
            {
                k = new KnownMonitor { Id = m.Id, TaskbarDefault = true };
                S.Monitors.Add(k);
            }
            k.Model = m.Model;
            k.X = m.Bounds.X;
            k.Y = m.Bounds.Y;
            k.Width = m.Bounds.Width;
            k.Height = m.Bounds.Height;
        }
        _store.Save();
    }

    // ───────────────────────────── Helpers ─────────────────────────────

    private static string Plural(int n) => n == 1 ? "" : "s";

    /// <summary>Runs an action on the UI thread after a delay.</summary>
    public void Delay(int ms, Action action) => _scheduler.Delay(ms, action);
}
