using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using LandMark.Combat;
using LandMark.Controls;
using LandMark.Platform;

namespace LandMark;

/// <summary>
/// One click-through border window per client that has active combat effects, kept over the client's visible
/// frame and always on top, so an alert shows even while another app covers the client (only exclusive
/// fullscreen covers it). Hidden while the client is minimized. A 100 ms timer follows the client and drives the flash.
///
/// Stacks: when a client behind others in its stack is attacked, the stack
/// gets one border over its Active client, with a tag per attacked character ("Mining Alt · 1 away", "PvP Main ·
/// Active"). With effects on two or more of them it takes turns, one character per flash (1.5 s with Flash off),
/// and the current one's tag is filled with its most important effect's color.
/// </summary>
internal sealed class CombatOverlays : IDisposable
{
    private readonly CombatService _combat;
    private readonly IWindowPlatform _os;
    private readonly SettingsStore _store;
    private readonly Engine _engine;
    /// <summary>
    /// Overlay windows by slot: one per stack (it moves to whichever client is in front, so cycling never tears it
    /// down mid-flash), one per unstacked client.
    /// </summary>
    private readonly Dictionary<string, OverlayWindow> _windows = new();
    private readonly DispatcherTimer _timer;
    private DateTime _flashStart = DateTime.UtcNow;
    /// <summary>The clock a stack's turns run on. Unlike the flash, it isn't restarted by each new hit, so turns keep moving.</summary>
    private readonly DateTime _turnClock = DateTime.UtcNow;
    /// <summary>The client Cycle stacked clients just brought forward, shown as "Name · Active" until a moment passes.</summary>
    private (nint Client, string Name, DateTime Until)? _cycled;
    private static readonly TimeSpan CycledFor = TimeSpan.FromSeconds(1.5);
    /// <summary>
    /// "Name · Active" bubbles, one per running stacked client, drawn ahead of time and kept invisible. Cycle
    /// stacked clients has the platform show the right one in the same step as the focus switch, so the name and
    /// the client change together and nothing has to be drawn at the moment of the press.
    /// </summary>
    private readonly Dictionary<nint, OverlayWindow> _bubbles = new();
    private readonly DispatcherTimer _bubbleTimer;
    private (nint Client, DateTime Until)? _bubbleShown;
    /// <summary>The overlay slots last drawn (an alert there names who's Active, so no bubble is needed).</summary>
    private HashSet<string> _alertSlots = new();
    /// <summary>The bubble's strip over the top of the client, in DIPs (the tag row sits at the border plus 8).</summary>
    private const double BubbleStripDip = 48;

    public CombatOverlays(CombatService combat, IWindowPlatform os, SettingsStore store, Engine engine)
    {
        _combat = combat;
        _os = os;
        _store = store;
        _engine = engine;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Normal, (_, _) => Update());
        _combat.Changed += () => { _flashStart = DateTime.UtcNow; Update(); };
        _engine.StackCycled += OnStackCycled;
        // Bubbles follow stacks, clients and nicknames: kept in step when anything changes, and each second.
        _bubbleTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => SyncBubbles());
        _bubbleTimer.Start();
        _engine.Changed += () => Dispatcher.UIThread.Post(SyncBubbles, DispatcherPriority.Background);
        // Where covering exclusive fullscreen ends it (Windows), an alert must be gone the moment such an app comes
        // back or to the front, before it takes the display again (EVE took ~450 ms to give up; events take a few ms).
        _os.WindowChanged += (h, e) =>
        {
            if (!_os.CoveringEndsFullscreen || e is not (WindowEvent.MinimizeEnd or WindowEvent.Foreground)) return;
            // Windows reports a Fullscreen client coming to the front a little before it's restored: block its display from then.
            if (LooksFullscreen(h)) _rising = (h, DateTime.UtcNow.AddSeconds(3));
            else if (e == WindowEvent.Foreground) _rising = null;   // you went elsewhere (Alt+Tab, another app)
            if (_windows.Count > 0) Update();
        };
    }

    /// <summary>
    /// Displays an alert must stay off (Windows): where the app in front runs in exclusive fullscreen, and where a
    /// client in EVE's Fullscreen mode isn't minimized. Covering either would make it give up fullscreen.
    /// </summary>
    private List<System.Drawing.Rectangle> BlockedAreas()
    {
        var list = new List<System.Drawing.Rectangle>();
        if (!_os.CoveringEndsFullscreen) return list;
        if (_os.ExclusiveFullscreenArea() is { } area) list.Add(area);
        uint front = _os.ForegroundProcessId();
        foreach (var c in _engine.Clients.ToList())
        {
            var h = c.Handle;
            if (!_os.Exists(h) || !LooksFullscreen(h)) continue;
            bool min = _os.IsMinimized(h);
            if (!min) list.Add(_os.GetRect(h));
            else if (_os.ProcessId(h) == front) list.Add(_engine.LastShownRect(h));   // in front, still restoring
        }
        if (_rising is { } r && DateTime.UtcNow < r.Until && _os.Exists(r.Client)) list.Add(_engine.LastShownRect(r.Client));
        return list;
    }

    /// <summary>When each client was last seen in EVE's Fullscreen mode.</summary>
    private readonly Dictionary<nint, DateTime> _fullscreenSeen = new();

    /// <summary>
    /// In EVE's Fullscreen mode now, or within the last 5 s: while EVE restores a Fullscreen client, Windows briefly
    /// shows it as an ordinary borderless window (it read as Fixed Window for ~0.3 s in testing, 2026-12-12).
    /// </summary>
    private bool LooksFullscreen(nint h)
    {
        var now = DateTime.UtcNow;
        if (_engine.IsFullscreen(h)) { _fullscreenSeen[h] = now; return true; }
        if (!_fullscreenSeen.TryGetValue(h, out var seen)) return false;
        if ((now - seen).TotalSeconds < 5) return true;
        _fullscreenSeen.Remove(h);
        return false;
    }

    /// <summary>A Fullscreen client that just came to the front (Windows), until it's restored or 3 s pass.</summary>
    private (nint Client, DateTime Until)? _rising;

    /// <summary>
    /// A client that isn't the one in front keeps its alert inside its display's work area: the taskbar (or menu bar,
    /// panel) shows over it then, and Windows 11's taskbar takes no clicks through a window on top of it, click-through
    /// or not (found 2026-12-12). The one in front gets its whole frame (the taskbar hides behind a full-display client).
    /// </summary>
    private System.Drawing.Rectangle ClearOfTaskbar(nint client, System.Drawing.Rectangle rect)
    {
        if (_os.ProcessId(client) == _os.ForegroundProcessId()) return rect;
        var center = new System.Drawing.Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
        var mon = _engine.Monitors.FirstOrDefault(m => m.Bounds.Contains(center));
        if (mon == null) return rect;
        var clipped = System.Drawing.Rectangle.Intersect(rect, mon.WorkArea);
        return clipped.Width >= 50 && clipped.Height >= 50 ? clipped : rect;
    }

    /// <summary>
    /// Cycle stacked clients picked <paramref name="client"/>; the platform focuses it right after this returns.
    /// Must stay instant: nothing is drawn here.
    /// </summary>
    private void OnStackCycled(nint client, string name)
    {
        _cycled = (client, name, DateTime.UtcNow + CycledFor);
        bool alert = _engine.StackRun(client) is { } run && _alertSlots.Contains(StackSlot(run));
        // A Windowed client's title bar already reads "EVE - Name" on every system: no bubble over it.
        bool bubbled = !alert && UseBubbles && !_engine.IsWindowed(client);
        if (bubbled && _bubbles.TryGetValue(client, out var bubble) && bubble.Handle != 0)
        {
            // Shown by the platform in the same step as the focus switch; every other bubble is hidden in that step too.
            _os.ShowOverlayWithFocus(client, bubble.Handle, OtherBubbles(bubble));
            _bubbleShown = (client, DateTime.UtcNow + CycledFor);
            DispatcherTimer.RunOnce(HideBubbleIfDone, CycledFor + TimeSpan.FromMilliseconds(20), DispatcherPriority.Background);
        }
        else if (bubbled)
        {
            // No bubble ready for it yet (it only just joined a stack): make one, and show it once it's there.
            Dispatcher.UIThread.Post(() =>
            {
                SyncBubbles();
                if (_bubbles.TryGetValue(client, out var b) && b.Handle != 0 && _cycled is { } c && c.Client == client)
                {
                    foreach (var other in OtherBubbles(b)) _os.SetOverlayShown(other, false);
                    _os.SetOverlayShown(b.Handle, true);
                    _bubbleShown = (client, c.Until);
                    DispatcherTimer.RunOnce(HideBubbleIfDone, c.Until - DateTime.UtcNow + TimeSpan.FromMilliseconds(20), DispatcherPriority.Background);
                }
            }, DispatcherPriority.Background);
        }
        // An alert on this stack names who's Active in its own tag row instead: drawn after the switch, never
        // during it, and placed again a few times while the client is raised.
        Dispatcher.UIThread.Post(Update, DispatcherPriority.Background);
        foreach (var ms in new[] { 40, 120, 250, 400 })
            DispatcherTimer.RunOnce(Update, TimeSpan.FromMilliseconds(ms), DispatcherPriority.Background);
    }

    private List<nint> OtherBubbles(OverlayWindow bubble) =>
        _bubbles.Values.Where(b => b != bubble && b.Handle != 0).Select(b => b.Handle).ToList();

    /// <summary>Pre-drawn bubbles everywhere but the demo mode (it has no real windows; it draws the plan instead).</summary>
    private static bool UseBubbles
    {
        get
        {
#if DEBUG
            if (LandMark.Demo.DemoMode.Active) return false;
#endif
            return true;
        }
    }

    private void HideBubbleIfDone()
    {
        if (_bubbleShown is not { } shown || DateTime.UtcNow < shown.Until) return;
        if (_bubbles.TryGetValue(shown.Client, out var b) && b.Handle != 0) _os.SetOverlayShown(b.Handle, false);
        _bubbleShown = null;
    }

    /// <summary>
    /// One invisible "Name · Active" bubble per running stacked client that isn't Windowed (its title bar already
    /// shows the name), always on top over its client's top edge, redrawn
    /// only when its name changes (a relog, a nickname); closed when the client leaves its stack or closes.
    /// </summary>
    private void SyncBubbles()
    {
        try
        {
            var wanted = new Dictionary<nint, string>();
            if (UseBubbles)
                foreach (var (handle, name) in _engine.RunningClients())
                    if (_engine.StackRun(handle) != null && !_engine.IsWindowed(handle) && !_engine.IsFullscreen(handle)) wanted[handle] = $"{_store.Settings.DisplayName(name)} · Active";
            foreach (var gone in _bubbles.Keys.Where(k => !wanted.ContainsKey(k)).ToList())
            {
                _bubbles[gone].Close();
                _bubbles.Remove(gone);
                if (_bubbleShown?.Client == gone) _bubbleShown = null;
            }
            var s = Settings;
            foreach (var (client, text) in wanted)
            {
                if (!_bubbles.TryGetValue(client, out var win))
                {
                    win = new OverlayWindow(_os);
                    _bubbles[client] = win;
                    win.CreateHidden();
                }
                var b = win.Border;
                // Platform units per DIP: Windows places in physical pixels; macOS (points) and KWin (logical) in DIPs.
                double units = OperatingSystem.IsWindows() ? win.RenderScaling : 1;
                int bar = _os.Exists(client) ? _os.TitleBarHeight(client) : 0;
                if (b.Tags.Count == 0 || b.Tags[0].Text != text || b.BorderPx != s.BorderWidth || b.TitleBar != bar / units)
                {
                    b.TitleBar = bar / units;
                    b.Zones = BorderZones.For(new HashSet<CombatEffect>(), s.SpareEdges, s.Spots);
                    b.BorderPx = s.BorderWidth;
                    b.Tags = [new CombatTag(text, null, Array.Empty<CombatEffect>(), false, White: true)];
                    b.Names = Array.Empty<CombatEffect>();
                    b.Caption = null;
                    b.InvalidateVisual();
                }
                if (!_os.Exists(client) || _os.IsMinimized(client)) continue;
                var rect = _os.GetVisibleRect(client) ?? _os.GetRect(client);
                if (rect.Width < 50 || rect.Height < 50) continue;
                int h = (int)Math.Ceiling((BubbleStripDip + s.BorderWidth) * units) + bar;
                win.PlaceAt(new System.Drawing.Rectangle(rect.X, rect.Y, rect.Width, Math.Min(h, rect.Height)));
            }
        }
        catch (Exception ex) { Log.Write(ex); }
    }

    private CombatAlertSettings Settings => _store.Settings.CombatAlerts;

#if DEBUG
    /// <summary>The overlays as last planned (demo snapshots).</summary>
    public IReadOnlyList<(IReadOnlySet<CombatEffect> Effects, IReadOnlyList<CombatTag> Tags)> LastPlans { get; private set; } = [];
#endif

    /// <summary>Redraws with the current settings (colors, width, names, flash).</summary>
    public void Refresh() => Update();

    private void Update()
    {
        try { UpdateCore(); }
        catch (Exception ex) { Log.Write(ex); }
    }

    /// <summary>What one overlay window shows: whose window it sits over, the effects to draw, and any tags.</summary>
    private sealed record Plan(nint Client, IReadOnlySet<CombatEffect> Effects, IReadOnlyList<CombatTag> Tags, bool StackTurns, string Slot);

    /// <summary>
    /// The tag row for one attacked client: its name (nickname if in use) in a white tag, then its effects when
    /// "Show the names of active effects" is on. Every alert says whose it is, since alerts show over other apps.
    /// </summary>
    private IReadOnlyList<CombatTag> NameTag(nint client, string? suffix, IReadOnlySet<CombatEffect> effects, bool showNames)
    {
        var name = _engine.Clients.FirstOrDefault(c => c.Handle == client)?.Character;
        if (name == null) return Array.Empty<CombatTag>();
        var fx = showNames ? CombatEffects.All.Where(effects.Contains).ToList() : new List<CombatEffect>();
        return [new CombatTag(_store.Settings.DisplayName(name) + suffix, null, fx, false, White: true)];
    }

    /// <summary>The overlay slot for a client: its stack's (whoever is in front), or its own when it isn't stacked.</summary>
    private string SlotOf(nint client) => _engine.StackRun(client) is { } run ? StackSlot(run) : $"client:{client}";

    private static string StackSlot(IReadOnlyList<(nint Handle, string Name)> run) =>
        "stack:" + string.Join(",", run.Select(r => r.Handle).OrderBy(h => h));

    /// <summary>
    /// One plan per overlay: a stack with an attacked client, or a client that changed systems, behind its Active one
    /// gets a single plan over the Active client (attacked characters take turns; system changes don't); everything
    /// else is one plan per attacked client, as before. Names are shown as nicknames where those are in use.
    /// </summary>
    private List<Plan> Plans(IReadOnlyDictionary<nint, HashSet<CombatEffect>> active, IReadOnlyDictionary<string, JumpNote> jumps,
        double elapsedMs, int turnMs, bool showNames, bool jumpFrom)
    {
        var plans = new List<Plan>();
        var done = new HashSet<nint>();
        var candidates = active.Keys.ToList();
        foreach (var name in jumps.Keys)
            if (_engine.ClientFor(name) is { } jc && !candidates.Contains(jc.Handle)) candidates.Add(jc.Handle);

        foreach (var client in candidates)
        {
            if (done.Contains(client)) continue;
            var run = _engine.StackRun(client);
            if (run == null)
            {
                // Not stacked: a plain border if it's attacked; a system change isn't shown (the client is in view).
                if (active.TryGetValue(client, out var own))
                    plans.Add(new Plan(client, own, NameTag(client, null, own, showNames), false, $"client:{client}"));
                continue;
            }
            foreach (var r in run) done.Add(r.Handle);
            var attacked = run.Where(r => active.ContainsKey(r.Handle)).ToList();
            // System changes count only behind the Active client (the Active one is in view).
            var jumped = run.Skip(1).Where(r => jumps.ContainsKey(r.Name)).Select(r => r.Handle).ToHashSet();
            if (jumped.Count == 0 && attacked.All(a => a.Handle == run[0].Handle))
            {
                // Only the Active client attacked: its name and effects, as on a client of its own.
                foreach (var a in attacked)
                    plans.Add(new Plan(a.Handle, active[a.Handle], NameTag(a.Handle, " · Active", active[a.Handle], showNames), false, StackSlot(run)));
                continue;
            }
            bool turns = attacked.Count > 1;
            int current = turns ? (int)(elapsedMs / turnMs) % attacked.Count : 0;
            var tags = run.Select((r, away) => (r, away))
                .Where(x => active.ContainsKey(x.r.Handle) || jumped.Contains(x.r.Handle))
                .Select(x =>
                {
                    var fx = active.TryGetValue(x.r.Handle, out var set)
                        ? CombatEffects.All.Where(set.Contains).ToList() : new List<CombatEffect>();
                    int turn = attacked.FindIndex(a => a.Handle == x.r.Handle);
                    string? jump = jumped.Contains(x.r.Handle) && jumps.TryGetValue(x.r.Name, out var j)
                        ? (jumpFrom && !string.IsNullOrEmpty(j.From) ? $"{j.From} → {j.To}" : $"→ {j.To}") : null;
                    // Name tags are white for everyone (like the cycle bubble); the effect tags carry the colors.
                    return new CombatTag($"{_store.Settings.DisplayName(x.r.Name)} · {(x.away == 0 ? "Active" : $"{x.away} away")}",
                        null,
                        showNames ? fx : Array.Empty<CombatEffect>(),
                        turns && turn >= 0 && turn != current,
                        jump, White: true);
                }).ToList();
            // Just cycled to a client that has no tag of its own: name it first, so it's clear who's in front.
            if (_cycled is { } cyc && cyc.Client == run[0].Handle && DateTime.UtcNow < cyc.Until
                && !active.ContainsKey(run[0].Handle) && !jumped.Contains(run[0].Handle))
                tags.Insert(0, new CombatTag($"{_store.Settings.DisplayName(run[0].Name)} · Active", null, Array.Empty<CombatEffect>(), false, White: true));
            var effects = attacked.Count > 0 ? active[attacked[current].Handle] : new HashSet<CombatEffect>();
            plans.Add(new Plan(run[0].Handle, effects, tags, turns, StackSlot(run)));
        }

        // Just cycled to: "Name · Active" over that client, unless an alert there already names who's Active.
        // Outside the demo mode that's a pre-drawn bubble window (see OnStackCycled), not a plan.
        if (_cycled is { } cy)
        {
            if (DateTime.UtcNow >= cy.Until) _cycled = null;
            else if (!UseBubbles && !_engine.IsWindowed(cy.Client) && plans.All(p => p.Client != cy.Client))
                plans.Add(new Plan(cy.Client, new HashSet<CombatEffect>(),
                    [new CombatTag($"{_store.Settings.DisplayName(cy.Name)} · Active", null, Array.Empty<CombatEffect>(), false, White: true)], false,
                    SlotOf(cy.Client)));
        }
        return plans;
    }

    private void UpdateCore()
    {
        var active = _combat.Active;
        var s = Settings;
        bool testing = _combat.Testing;
        var layout = s.Spots;
        int period = s.FlashMs;
        double elapsed = (DateTime.UtcNow - _flashStart).TotalMilliseconds;
        bool hot = period == 0 || elapsed % period < Math.Min(300, period / 3.0);
        var plans = Plans(active, s.StackJumps ? _combat.Jumps : new Dictionary<string, JumpNote>(),
            (DateTime.UtcNow - _turnClock).TotalMilliseconds, period == 0 ? 1500 : period, s.ShowNames || testing, s.StackJumpFrom);

#if DEBUG
        LastPlans = plans.Select(p => (p.Effects, p.Tags)).ToList();
        if (LandMark.Demo.DemoMode.Active)
        {
            if (plans.Count == 0) _timer.Stop();
            else if (!_timer.IsEnabled) _timer.Start();
            return;
        }
#endif
        var needed = plans.Select(p => p.Slot).ToHashSet();
        _alertSlots = needed;
        foreach (var gone in _windows.Keys.Where(k => !needed.Contains(k)).ToList())
        {
            _windows[gone].Close();
            _windows.Remove(gone);
        }
        if (plans.Count == 0) { _timer.Stop(); return; }
        if (!_timer.IsEnabled) _timer.Start();

        var blocked = BlockedAreas();
        foreach (var plan in plans)
        {
            var client = plan.Client;
            var effects = plan.Effects;
            System.Drawing.Rectangle rect;
            if (!_os.Exists(client)) rect = System.Drawing.Rectangle.Empty;
            // EVE minimizes a Fullscreen client as soon as it loses focus, so its alert shows where it fills its display.
            else if (_os.IsMinimized(client)) rect = LooksFullscreen(client) ? _engine.LastShownRect(client) : System.Drawing.Rectangle.Empty;
            else rect = _os.GetVisibleRect(client) ?? _os.GetRect(client);
            if (!rect.IsEmpty) rect = ClearOfTaskbar(client, rect);
            if (rect.Width < 50 || rect.Height < 50 || blocked.Any(a => Overlaps(a, rect)))
            {
                if (_windows.TryGetValue(plan.Slot, out var hidden)) hidden.Hide();
                continue;
            }
            if (!_windows.TryGetValue(plan.Slot, out var win))
            {
                win = new OverlayWindow(_os);
                _windows[plan.Slot] = win;
            }
            var b = win.Border;
            b.Zones = BorderZones.For(effects, s.SpareEdges, layout);
            b.ColorOf = e => Color.Parse(s.ColorOf(e));
            b.BorderPx = s.BorderWidth;
            // macOS rounds window corners; measured 16 pt on an EVE client (macOS 27.2, 2026-11-15).
            b.CornerRadius = OperatingSystem.IsMacOS() ? 16 : 0;
            b.TitleBar = _os.TitleBarHeight(client) / (OperatingSystem.IsWindows() ? win.RenderScaling : 1);
            b.Hot = hot;
            b.Glow = s.Glow;
            b.Tags = plan.Tags;
            b.Names = plan.Tags.Count > 0 ? Array.Empty<CombatEffect>()
                : s.ShowNames || testing ? CombatEffects.All.Where(effects.Contains).ToList() : Array.Empty<CombatEffect>();
            b.Caption = _combat.TestCaption;
            win.ShowOver(rect);
            b.InvalidateVisual();
        }
    }

    /// <summary>More than a sliver in common (a window's shadow or a rounding pixel doesn't count).</summary>
    private static bool Overlaps(System.Drawing.Rectangle a, System.Drawing.Rectangle b)
    {
        var i = System.Drawing.Rectangle.Intersect(a, b);
        return i.Width > 16 && i.Height > 16;
    }

    public void Dispose()
    {
        _timer.Stop();
        _bubbleTimer.Stop();
        foreach (var w in _windows.Values) w.Close();
        _windows.Clear();
        foreach (var w in _bubbles.Values) w.Close();
        _bubbles.Clear();
    }

    /// <summary>A borderless, transparent, click-through window that only draws the border.</summary>
    private sealed class OverlayWindow : Window
    {
        private readonly IWindowPlatform _os;
        private nint _handle;

        public CombatBorder Border { get; } = new();

        /// <summary>The native handle once the window exists (0 before).</summary>
        public nint Handle => _handle;

        private System.Drawing.Rectangle? _placed;

        public OverlayWindow(IWindowPlatform os)
        {
            _os = os;
            WindowDecorations = WindowDecorations.None;
            Background = Brushes.Transparent;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            ShowInTaskbar = false;
            ShowActivated = false;
            CanResize = false;
            Focusable = false;
            IsHitTestVisible = false;
            Title = "LandMark combat alert";
            Width = 200;
            Height = 200;
            Content = Border;
        }

        public void ShowOver(System.Drawing.Rectangle rect)
        {
            if (!IsVisible)
            {
                Position = new PixelPoint(rect.X, rect.Y);
                Show();
                if (_handle == 0 && TryGetPlatformHandle() is { } h)
                {
                    _handle = h.Handle;
                    _os.PrepareOverlay(_handle);
                }
            }
            if (_handle != 0) _os.PlaceOverlay(_handle, rect);
        }

        /// <summary>
        /// Opens the window invisible and out of sight (a cycle bubble): drawn and ready, shown later by the
        /// platform with <see cref="IWindowPlatform.SetOverlayShown"/> or <see cref="IWindowPlatform.ShowOverlayWithFocus"/>.
        /// Always on top like every overlay, so a press only changes which bubble is visible: the client EVE raises
        /// a moment after it gets focus can't cover it, and nothing has to be reordered.
        /// </summary>
        public void CreateHidden()
        {
            Position = new PixelPoint(-32000, -32000);
            Show();
            if (TryGetPlatformHandle() is { } h)
            {
                _handle = h.Handle;
                _os.PrepareOverlay(_handle);
                _os.SetOverlayShown(_handle, false);
            }
        }

        /// <summary>Keeps the window over <paramref name="rect"/>; nothing is sent while it's already there.</summary>
        public void PlaceAt(System.Drawing.Rectangle rect)
        {
            if (_handle == 0 || _placed == rect) return;
            _placed = rect;
            _os.PlaceOverlay(_handle, rect);
        }
    }
}
