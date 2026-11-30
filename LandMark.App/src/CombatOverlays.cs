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
    private readonly Dictionary<nint, OverlayWindow> _windows = new();
    private readonly DispatcherTimer _timer;
    private DateTime _flashStart = DateTime.UtcNow;
    /// <summary>The clock a stack's turns run on. Unlike the flash, it isn't restarted by each new hit, so turns keep moving.</summary>
    private readonly DateTime _turnClock = DateTime.UtcNow;

    public CombatOverlays(CombatService combat, IWindowPlatform os, SettingsStore store, Engine engine)
    {
        _combat = combat;
        _os = os;
        _store = store;
        _engine = engine;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Normal, (_, _) => Update());
        _combat.Changed += () => { _flashStart = DateTime.UtcNow; Update(); };
    }

    private CombatAlertSettings Settings => _store.Settings.CombatAlerts;

    /// <summary>Redraws with the current settings (colors, width, names, flash).</summary>
    public void Refresh() => Update();

    private void Update()
    {
        try { UpdateCore(); }
        catch (Exception ex) { Log.Write(ex); }
    }

    /// <summary>What one overlay window shows: whose window it sits over, the effects to draw, and any tags.</summary>
    private sealed record Plan(nint Client, IReadOnlySet<CombatEffect> Effects, IReadOnlyList<CombatTag> Tags, bool StackTurns);

    /// <summary>
    /// One plan per overlay: a stack with an attacked client behind its Active one gets a single plan over the Active
    /// client (taking turns when several are attacked); everything else is one plan per attacked client, as before.
    /// </summary>
    private List<Plan> Plans(IReadOnlyDictionary<nint, HashSet<CombatEffect>> active, double elapsedMs, int turnMs, bool showNames)
    {
        var plans = new List<Plan>();
        var done = new HashSet<nint>();
        foreach (var (client, effects) in active)
        {
            if (done.Contains(client)) continue;
            var run = _engine.StackRun(client);
            var attacked = run?.Where(r => active.ContainsKey(r.Handle)).ToList();
            // Not stacked, or only the Active client is attacked: as before, no tags.
            if (run == null || attacked == null || attacked.Count == 0 || (attacked.Count == 1 && attacked[0].Handle == run[0].Handle))
            {
                plans.Add(new Plan(client, effects, Array.Empty<CombatTag>(), false));
                continue;
            }
            foreach (var r in run) done.Add(r.Handle);
            bool turns = attacked.Count > 1;
            int current = turns ? (int)(elapsedMs / turnMs) % attacked.Count : 0;
            var tags = attacked.Select((a, i) =>
            {
                int away = run.ToList().FindIndex(r => r.Handle == a.Handle);
                var fx = CombatEffects.All.Where(active[a.Handle].Contains).ToList();
                return new CombatTag($"{a.Name} · {(away == 0 ? "Active" : $"{away} away")}",
                    // Every attacked character's tag is filled with its own top effect, turn or not.
                    fx.Count > 0 ? fx[0] : null,
                    showNames ? fx : Array.Empty<CombatEffect>(),
                    turns && i != current);
            }).ToList();
            plans.Add(new Plan(run[0].Handle, active[attacked[current].Handle], tags, turns));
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
        var plans = Plans(active, (DateTime.UtcNow - _turnClock).TotalMilliseconds, period == 0 ? 1500 : period, s.ShowNames || testing);

        foreach (var gone in _windows.Keys.Where(k => plans.All(p => p.Client != k)).ToList())
        {
            _windows[gone].Close();
            _windows.Remove(gone);
        }
        if (active.Count == 0) { _timer.Stop(); return; }
        if (!_timer.IsEnabled) _timer.Start();

        foreach (var plan in plans)
        {
            var client = plan.Client;
            var effects = plan.Effects;
            if (!_os.Exists(client) || _os.IsMinimized(client))
            {
                if (_windows.TryGetValue(client, out var hidden)) hidden.Hide();
                continue;
            }
            var rect = _os.GetVisibleRect(client) ?? _os.GetRect(client);
            if (rect.Width < 50 || rect.Height < 50) continue;
            if (!_windows.TryGetValue(client, out var win))
            {
                win = new OverlayWindow(_os);
                _windows[client] = win;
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
