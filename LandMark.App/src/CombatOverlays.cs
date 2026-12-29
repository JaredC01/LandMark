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
/// Stacks: when any of a stack's clients is attacked, the stack gets one border over the client in front, with every
/// active effect in it, and each client's effects under its name (see <see cref="StackRow"/>). The names themselves
/// are <see cref="StackNames"/>'s windows, so they change together with the client in front.
/// </summary>
internal sealed class CombatOverlays : IDisposable
{
    private readonly CombatService _combat;
    private readonly IWindowPlatform _os;
    private readonly SettingsStore _store;
    private readonly Engine _engine;
    private readonly OverlayPlacement _placement;
    private readonly StackNames _names;
    /// <summary>
    /// Overlay windows by slot: one per stack (it moves to whichever client is in front, so cycling never tears it
    /// down mid-flash), one per unstacked client.
    /// </summary>
    private readonly Dictionary<string, (OverlayWindow Window, CombatBorder Border)> _windows = new();
    private readonly DispatcherTimer _timer;
    private DateTime _flashStart = DateTime.UtcNow;
#if DEBUG
    /// <summary>Demo mode: the stack Cycle Stacked Clients just moved on, whose names show for a moment.</summary>
    private (nint Client, DateTime Until)? _cycled;
#endif

    public CombatOverlays(CombatService combat, IWindowPlatform os, SettingsStore store, Engine engine)
    {
        _combat = combat;
        _os = os;
        _store = store;
        _engine = engine;
        _placement = new OverlayPlacement(os, engine);
        _names = new StackNames(os, store, engine, _placement);
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Normal, (_, _) => Update());
        _combat.Changed += () => { _flashStart = DateTime.UtcNow; Update(); };
        _engine.StackCycled += OnStackCycled;
        _placement.CheckNow += () => { if (_windows.Count > 0) Update(); };
    }

    /// <summary>The stack's border moves to the client coming forward: after the switch, never during it, and again while it's raised.</summary>
    private void OnStackCycled(StackSwitch change)
    {
#if DEBUG
        if (!StackNames.UseWindows) _cycled = (change.Focus, DateTime.UtcNow.AddSeconds(1.5));
        else
#endif
        if (_windows.Count == 0) return;
        Dispatcher.UIThread.Post(Update, DispatcherPriority.Background);
        foreach (var ms in new[] { 40, 120, 250, 400 })
            DispatcherTimer.RunOnce(Update, TimeSpan.FromMilliseconds(ms), DispatcherPriority.Background);
    }

    private CombatAlertSettings Settings => _store.Settings.CombatAlerts;

#if DEBUG
    /// <summary>The overlays as last planned (demo snapshots).</summary>
    public IReadOnlyList<(IReadOnlySet<CombatEffect> Effects, IReadOnlyList<CombatTag> Tags, IReadOnlyList<StackColumn> Columns)> LastPlans { get; private set; } = [];
#endif

    /// <summary>Redraws with the current settings (colors, width, names, flash).</summary>
    public void Refresh()
    {
        _names.Refresh();
        Update();
    }

    private void Update()
    {
        try { UpdateCore(); }
        catch (Exception ex) { Log.Write(ex); }
    }

    /// <summary>What one overlay window shows: whose window it sits over, the effects to draw, and a name tag or a stack's columns.</summary>
    private sealed record Plan(nint Client, IReadOnlySet<CombatEffect> Effects, IReadOnlyList<CombatTag> Tags, string Slot, StackView? Stack = null, IReadOnlyList<StackColumn>? Columns = null);

    /// <summary>
    /// The tag row for one attacked client that isn't stacked: its name (nickname if in use) in a white tag, then its
    /// effects when "Show the names of active effects" is on. Every alert says whose it is, since alerts show over other apps.
    /// </summary>
    private IReadOnlyList<CombatTag> NameTag(nint client, IReadOnlySet<CombatEffect> effects, bool showNames)
    {
        var name = _engine.Clients.FirstOrDefault(c => c.Handle == client)?.Character;
        if (name == null) return [];
        return [new CombatTag(_store.Settings.DisplayName(name), showNames ? CombatEffects.All.Where(effects.Contains).ToList() : [])];
    }

    /// <summary>
    /// One plan per overlay: one for each stack with an attacked client or a client that changed systems behind the
    /// one in front, and one per attacked client that isn't stacked. Names are shown as nicknames where those are in use.
    /// </summary>
    private List<Plan> Plans(IReadOnlyDictionary<nint, HashSet<CombatEffect>> active, IReadOnlyDictionary<string, JumpNote> jumps, bool showNames, bool jumpFrom)
    {
        var plans = new List<Plan>();
        var stacked = new HashSet<nint>();
        foreach (var view in _engine.StackViews())
        {
            foreach (var c in view.Clients) stacked.Add(c.Handle);
            var columns = StackNames.Columns(view, view.Step, _store.Settings);
            var effects = new HashSet<CombatEffect>();
            bool any = false;
            for (int i = 0; i < columns.Count; i++)
            {
                var client = view.Clients[i];
                if (active.TryGetValue(client.Handle, out var set) && set.Count > 0)
                {
                    any = true;
                    effects.UnionWith(set);
                    var own = CombatEffects.All.Where(set.Contains).ToList();
                    columns[i] = showNames ? columns[i] with { Effects = own } : columns[i] with { Outline = own[0] };
                }
                // A system change counts only behind the client in front (that one is in view).
                if (columns[i].Away > 0 && jumps.TryGetValue(client.Name, out var jump))
                {
                    any = true;
                    string to = $"→ {jump.To}";
                    columns[i] = columns[i] with { Jump = jumpFrom && !string.IsNullOrEmpty(jump.From) ? $"{jump.From} {to}" : to, JumpShort = to };
                }
            }
#if DEBUG
            // Demo mode has no windows of names, so its picture shows them when they would be there.
            any |= !StackNames.UseWindows && (_store.Settings.StackNames == StackNamesMode.Always
                || (_cycled is { } cy && DateTime.UtcNow < cy.Until && view.Clients.Any(c => c.Handle == cy.Client)));
#endif
            if (any) plans.Add(new Plan(view.Front.Handle, effects, [], "stack:" + view.Key, view, columns));
        }
        foreach (var (client, effects) in active)
            if (!stacked.Contains(client))
                plans.Add(new Plan(client, effects, NameTag(client, effects, showNames), $"client:{client}"));
        return plans;
    }

    private void UpdateCore()
    {
        var s = Settings;
        bool testing = _combat.Testing;
        var layout = s.Spots;
        int period = s.FlashMs;
        double elapsed = (DateTime.UtcNow - _flashStart).TotalMilliseconds;
        bool hot = period == 0 || elapsed % period < Math.Min(300, period / 3.0);
        var plans = Plans(_combat.Active, s.StackJumps ? _combat.Jumps : new Dictionary<string, JumpNote>(), s.ShowNames || testing, s.StackJumpFrom);

#if DEBUG
        LastPlans = plans.Select(p => (p.Effects, p.Tags, p.Columns ?? [])).ToList();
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
            _windows[gone].Window.Close();
            _windows.Remove(gone);
        }
        _names.SetAlerts(plans.Where(p => p.Stack != null).Select(p => p.Stack!.Key).ToHashSet());
        if (plans.Count == 0) { _timer.Stop(); return; }
        if (!_timer.IsEnabled) _timer.Start();

        var blocked = _placement.BlockedAreas();
        foreach (var plan in plans)
        {
            var client = plan.Client;
            var rect = _placement.Frame(client, plan.Stack?.Clients.Select(c => c.Handle) ?? []);
            if (rect.IsEmpty || OverlayPlacement.IsBlocked(blocked, rect))
            {
                if (_windows.TryGetValue(plan.Slot, out var hidden)) hidden.Window.Hide();
                continue;
            }
            if (!_windows.TryGetValue(plan.Slot, out var overlay))
            {
                var border = new CombatBorder();
                _windows[plan.Slot] = overlay = (new OverlayWindow(_os, border), border);
            }
            var (win, b) = overlay;
            b.Zones = BorderZones.For(plan.Effects, s.SpareEdges, layout);
            b.ColorOf = e => Color.Parse(s.ColorOf(e));
            b.BorderPx = s.BorderWidth;
            // macOS rounds window corners; measured 16 pt on an EVE client (macOS 27.2, 2026-11-15).
            b.CornerRadius = OperatingSystem.IsMacOS() ? 16 : 0;
            b.TitleBar = _os.TitleBarHeight(client) / win.Units;
            b.Hot = hot;
            b.Glow = s.Glow;
            b.Tags = plan.Tags;
            b.Columns = plan.Columns ?? [];
            b.ShowNames = plan.Stack is { } stack && !_names.Ready(stack);
            b.Names = plan.Tags.Count > 0 || plan.Columns != null ? []
                : s.ShowNames || testing ? CombatEffects.All.Where(plan.Effects.Contains).ToList() : [];
            b.Caption = _combat.TestCaption;
            win.ShowOver(rect);
            b.InvalidateVisual();
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _names.Dispose();
        foreach (var w in _windows.Values) w.Window.Close();
        _windows.Clear();
    }
}
