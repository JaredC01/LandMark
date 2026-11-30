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
/// frame and stacked just above it (so other windows over the client cover the border too). Hidden while the
/// client is minimized. A 100 ms timer follows the client and drives the flash.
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

    public CombatOverlays(CombatService combat, IWindowPlatform os, SettingsStore store, Engine engine)
    {
        _combat = combat;
        _os = os;
        _store = store;
        _engine = engine;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Normal, (_, _) => Update());
        _combat.Changed += () => { _flashStart = DateTime.UtcNow; Update(); };
        _engine.StackCycled += (client, name) =>
        {
            if (!_store.Settings.CycleShowsActive) return;
            _cycled = (client, name, DateTime.UtcNow + CycledFor);
            // Draw after the switch, never during it: the cycle hotkey must stay instant. The client is raised a moment
            // later in the background, so place the bubble again a few times while that settles.
            Dispatcher.UIThread.Post(Update, DispatcherPriority.Background);
            foreach (var ms in new[] { 40, 120, 250, 400 })
                DispatcherTimer.RunOnce(Update, TimeSpan.FromMilliseconds(ms), DispatcherPriority.Background);
        };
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
                if (active.TryGetValue(client, out var own)) plans.Add(new Plan(client, own, Array.Empty<CombatTag>(), false, $"client:{client}"));
                continue;
            }
            foreach (var r in run) done.Add(r.Handle);
            var attacked = run.Where(r => active.ContainsKey(r.Handle)).ToList();
            // System changes count only behind the Active client (the Active one is in view).
            var jumped = run.Skip(1).Where(r => jumps.ContainsKey(r.Name)).Select(r => r.Handle).ToHashSet();
            if (jumped.Count == 0 && attacked.All(a => a.Handle == run[0].Handle))
            {
                // Only the Active client attacked: as before, no tags.
                foreach (var a in attacked) plans.Add(new Plan(a.Handle, active[a.Handle], Array.Empty<CombatTag>(), false, StackSlot(run)));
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
                    return new CombatTag($"{_store.Settings.DisplayName(x.r.Name)} · {(x.away == 0 ? "Active" : $"{x.away} away")}",
                        // Every attacked character's tag is filled with its own top effect, turn or not.
                        fx.Count > 0 ? fx[0] : null,
                        showNames ? fx : Array.Empty<CombatEffect>(),
                        turns && turn >= 0 && turn != current,
                        jump);
                }).ToList();
            // Just cycled to a client that has no tag of its own: name it first, so it's clear who's in front.
            if (_cycled is { } cyc && cyc.Client == run[0].Handle && DateTime.UtcNow < cyc.Until
                && !active.ContainsKey(run[0].Handle) && !jumped.Contains(run[0].Handle))
                tags.Insert(0, new CombatTag($"{_store.Settings.DisplayName(run[0].Name)} · Active", null, Array.Empty<CombatEffect>(), false, White: true));
            var effects = attacked.Count > 0 ? active[attacked[current].Handle] : new HashSet<CombatEffect>();
            plans.Add(new Plan(run[0].Handle, effects, tags, turns, StackSlot(run)));
        }

        // Just cycled to: "Name · Active" over that client, unless an alert there already names who's Active.
        if (_cycled is { } cy)
        {
            if (DateTime.UtcNow >= cy.Until || !_store.Settings.CycleShowsActive) _cycled = null;
            else if (plans.All(p => p.Client != cy.Client))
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
        foreach (var gone in _windows.Keys.Where(k => !needed.Contains(k)).ToList())
        {
            _windows[gone].Close();
            _windows.Remove(gone);
        }
        if (plans.Count == 0) { _timer.Stop(); return; }
        if (!_timer.IsEnabled) _timer.Start();

        foreach (var plan in plans)
        {
            var client = plan.Client;
            var effects = plan.Effects;
            if (!_os.Exists(client) || _os.IsMinimized(client))
            {
                if (_windows.TryGetValue(plan.Slot, out var hidden)) hidden.Hide();
                continue;
            }
            var rect = _os.GetVisibleRect(client) ?? _os.GetRect(client);
            if (rect.Width < 50 || rect.Height < 50) continue;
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
            b.Hot = hot;
            b.Glow = s.Glow;
            b.Tags = plan.Tags;
            b.Names = plan.Tags.Count > 0 ? Array.Empty<CombatEffect>()
                : s.ShowNames || testing ? CombatEffects.All.Where(effects.Contains).ToList() : Array.Empty<CombatEffect>();
            b.Caption = _combat.TestCaption;
            win.ShowOver(client, rect);
            b.InvalidateVisual();
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        foreach (var w in _windows.Values) w.Close();
        _windows.Clear();
    }

    /// <summary>A borderless, transparent, click-through window that only draws the border.</summary>
    private sealed class OverlayWindow : Window
    {
        private readonly IWindowPlatform _os;
        private nint _handle;

        public CombatBorder Border { get; } = new();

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

        public void ShowOver(nint client, System.Drawing.Rectangle rect)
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
            if (_handle != 0) _os.PlaceOverlay(_handle, client, rect);
        }
    }
}
