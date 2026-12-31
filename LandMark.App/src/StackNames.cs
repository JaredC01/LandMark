using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using LandMark.Combat;
using LandMark.Controls;
using LandMark.Platform;

namespace LandMark;

/// <summary>
/// The names of a stack's clients along its top, and the dark cover over a side with nobody to show where a monitor
/// cycles its stacks together.
///
/// There's one window of names per running stacked client, with that client marked Active, drawn ahead of time and
/// kept invisible. Cycle Stacked Clients has the platform show the right one in the same step as the focus switch, so
/// the names and the client change together and nothing has to be drawn at the moment of the press.
/// </summary>
internal sealed class StackNames : IDisposable
{
    private readonly IWindowPlatform _os;
    private readonly SettingsStore _store;
    private readonly Engine _engine;
    private readonly OverlayPlacement _placement;
    private readonly Dictionary<nint, Strip> _strips = new();
    private readonly Dictionary<string, OverlayWindow> _covers = new();
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _focusTimer;
    private IReadOnlyList<StackView> _views = [];
    /// <summary>While Switching: until when each stack's names show.</summary>
    private readonly Dictionary<string, DateTime> _until = new();
    /// <summary>The last press, until the platform has made the change that came with it.</summary>
    private (HashSet<string> Keys, IReadOnlyList<nint> Focus, DateTime Until)? _pending;
    /// <summary>Stacks with a combat alert or a system change: their names show whatever the setting says.</summary>
    private HashSet<string> _alerts = new();
    /// <summary>Always: stacks whose names another app covers right now.</summary>
    private readonly HashSet<string> _hidden = new();
    private uint _front;
    private bool _checking, _checkAgain;
    /// <summary>Counts presses, so a look at the windows from before one isn't used after it.</summary>
    private int _presses;

    private static readonly TimeSpan ShownFor = TimeSpan.FromSeconds(1.5);
    /// <summary>Longer than the platform waits for a client before it leaves the names out (see <see cref="OverlaySwap"/>).</summary>
    private static readonly TimeSpan PendingFor = TimeSpan.FromSeconds(1.4);

    private sealed class Strip(OverlayWindow window, CombatBorder border)
    {
        public OverlayWindow Window { get; } = window;
        public CombatBorder Border { get; } = border;
        public string Drawn = "";
        public int? TitleBar;
    }

    public StackNames(IWindowPlatform os, SettingsStore store, Engine engine, OverlayPlacement placement)
    {
        (_os, _store, _engine, _placement) = (os, store, engine, placement);
        _engine.StackCycled += OnStackCycled;
        _engine.PressEnded += OnPressEnded;
        // The windows follow stacks, clients and nicknames: kept in step when anything changes, and each second.
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => { Sync(); CheckCovered(); });
        _timer.Start();
        // Another window in front: whose names show, and what covers them, may have changed.
        _focusTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => CheckFocus());
        _engine.Changed += () => Dispatcher.UIThread.Post(Sync, DispatcherPriority.Background);
        _engine.ShownChanged += () => Dispatcher.UIThread.Post(Sync, DispatcherPriority.Background);
        _placement.CheckNow += () => { if (_strips.Count > 0) Apply(); };
    }

    /// <summary>Real windows everywhere but the demo mode (it has no real clients; it draws a picture of the plan instead).</summary>
    public static bool UseWindows
    {
        get
        {
#if DEBUG
            if (LandMark.Demo.DemoMode.Active) return false;
#endif
            return true;
        }
    }

    private bool Always => _store.Settings.StackNames == StackNamesMode.Always;

    /// <summary>
    /// The columns of a stack with the client for <paramref name="step"/> in front, without alerts. Both windows that
    /// draw a stack's row (its names here, its alerts in <see cref="CombatOverlays"/>) use these, so they line up.
    /// </summary>
    public static List<StackColumn> Columns(StackView view, int step, AppSettings settings) =>
        view.Clients.Select(c => new StackColumn(settings.DisplayName(c.Name), view.Away(c, step), view.Steps - 1, [])).ToList();

    /// <summary>Whether the names of a stack are on screen (or about to be) in a window of their own, so an alert needn't draw them.</summary>
    public bool Ready(StackView view) =>
        !view.Covered && _strips.TryGetValue(view.Front.Handle, out var s) && s.Window.Handle != 0 && s.Window.Placed != null;

    /// <summary>The stacks that have an alert now.</summary>
    public void SetAlerts(HashSet<string> keys)
    {
        if (_alerts.SetEquals(keys)) return;
        _alerts = keys;
        Apply();
    }

    /// <summary>The setting changed.</summary>
    public void Refresh() { Sync(); CheckCovered(); }

    /// <summary>
    /// Cycle Stacked Clients picked these clients; the platform focuses them right after this returns.
    /// Must stay instant: nothing is drawn here.
    /// </summary>
    private void OnStackCycled(StackSwitch change)
    {
        if (!UseWindows) return;
        _presses++;
        _views = _engine.StackViews();
        var now = DateTime.UtcNow;
        var monitor = _views.FirstOrDefault(v => v.Together && v.Clients.Any(c => c.Handle == change.Focus))?.MonitorId;
        var show = new List<nint>();
        var hide = new List<nint>();
        var cover = new List<nint>();
        var uncover = new List<nint>();
        var keys = new HashSet<string>();
        foreach (var view in _views)
        {
            if (!(view.Together && view.MonitorId == monitor) && !view.Clients.Any(c => c.Handle == change.Focus)) continue;
            keys.Add(view.Key);
            _until[view.Key] = now + ShownFor;
            _hidden.Remove(view.Key);
            nint wanted = Wanted(view, null);
            foreach (var c in view.Clients)
                if (_strips.TryGetValue(c.Handle, out var s) && s.Window.Handle != 0)
                {
                    s.Window.Shown = c.Handle == wanted;
                    (s.Window.Shown ? show : hide).Add(s.Window.Handle);
                }
            if (_covers.TryGetValue(view.Key, out var w) && w.Handle != 0)
            {
                w.Shown = view.Covered;
                (view.Covered ? cover : uncover).Add(w.Handle);
            }
        }
        if (keys.Count == 0) return;
        _os.ShowOverlayWithFocus(change.Focus, new OverlayChange(show, hide, cover) { Uncover = uncover });
        // A press on another monitor may have replaced one that hadn't been carried out: that one's stacks are put right too.
        if (_pending is { } earlier) keys.UnionWith(earlier.Keys);
        _pending = (keys, change.Shown, now + PendingFor);
        // Windows for a client that only just joined are made, and names whose moment is over hidden.
        Dispatcher.UIThread.Post(Sync, DispatcherPriority.Background);
        DispatcherTimer.RunOnce(Apply, ShownFor + TimeSpan.FromMilliseconds(20), DispatcherPriority.Background);
    }

    /// <summary>Its clients won't get focus any more, so nothing waits for that: what should show now is said again right away.</summary>
    private void OnPressEnded(IReadOnlyCollection<nint>? hidden)
    {
        if (_pending is not { } p || (hidden != null && !p.Focus.Any(hidden.Contains))) return;
        _pending = p with { Until = DateTime.MinValue };
        Dispatcher.UIThread.Post(Sync, DispatcherPriority.Background);
    }

    /// <summary>The client whose names should show over a stack now, or 0. <paramref name="blocked"/>: null to skip that check.</summary>
    private nint Wanted(StackView view, List<System.Drawing.Rectangle>? blocked)
    {
        nint front = view.Front.Handle;
        // Covered: nobody is in front. An alert there draws the names itself.
        if (view.Covered || !_os.Exists(front)) return 0;
        // A Windowed client's title bar already reads "EVE - Name" on every system: no names over it for a switch alone.
        bool wanted = _alerts.Contains(view.Key)
            || (Always ? !_hidden.Contains(view.Key)
                : _until.TryGetValue(view.Key, out var until) && DateTime.UtcNow < until && !_engine.IsWindowed(front));
        if (!wanted || blocked == null) return wanted ? front : 0;
        // Minimized, or where covering exclusive fullscreen would end it.
        var frame = _placement.Frame(front, view.Clients.Select(c => c.Handle));
        return frame.IsEmpty || OverlayPlacement.IsBlocked(blocked, frame) ? 0 : front;
    }

    /// <summary>Shows and hides the windows as they should be now, except where a press is still being carried out.</summary>
    private void Apply()
    {
        try
        {
            HashSet<string>? force = null, waiting = null;
            if (_pending is { } p)
            {
                // The platform makes the change with the switch. Once that's done, say it again: a newer press may have replaced it.
                if (DateTime.UtcNow < p.Until && (_os.OverlaysChanging || (_os.ForegroundProcessId() is var front && p.Focus.All(c => _os.ProcessId(c) != front)))) waiting = p.Keys;
                else (force, _pending) = (p.Keys, null);
            }
            var blocked = _placement.BlockedAreas();
            foreach (var view in _views)
            {
                if (waiting?.Contains(view.Key) == true) continue;
                bool again = force?.Contains(view.Key) == true;
                nint wanted = Wanted(view, blocked);
                foreach (var c in view.Clients)
                    if (_strips.TryGetValue(c.Handle, out var s)) SetShown(s.Window, c.Handle == wanted, again);
                if (_covers.TryGetValue(view.Key, out var cover))
                    SetShown(cover, view.Covered && !(cover.Placed is { } r && OverlayPlacement.IsBlocked(blocked, r)), again);
            }
        }
        catch (Exception ex) { Log.Write(ex); }
    }

    private void SetShown(OverlayWindow window, bool shown, bool again)
    {
        if (window.Handle == 0 || (window.Shown == shown && !again)) return;
        window.Shown = shown;
        _os.SetOverlayShown(window.Handle, shown);
    }

    /// <summary>
    /// Keeps the windows in step with the stacks: one of names per running stacked client over its client's top edge,
    /// redrawn only when something in it changes, and one cover per stack on a monitor that cycles together.
    /// </summary>
    private void Sync()
    {
        if (!UseWindows) return;
        try
        {
            _views = _engine.StackViews();
            var clients = _views.SelectMany(v => v.Clients).Select(c => c.Handle).ToHashSet();
            foreach (var gone in _strips.Keys.Where(k => !clients.Contains(k)).ToList())
            {
                _strips[gone].Window.Close();
                _strips.Remove(gone);
            }
            var covered = _views.Where(v => v.Together).Select(v => v.Key).ToHashSet();
            foreach (var gone in _covers.Keys.Where(k => !covered.Contains(k)).ToList())
            {
                _covers[gone].Close();
                _covers.Remove(gone);
            }
            var live = _views.Select(v => v.Key).ToHashSet();
            foreach (var gone in _until.Keys.Where(k => !live.Contains(k)).ToList()) _until.Remove(gone);
            _hidden.IntersectWith(live);
            if (_views.Count > 0 != _focusTimer.IsEnabled) _focusTimer.IsEnabled = _views.Count > 0;

            var blocked = _placement.BlockedAreas();
            foreach (var view in _views)
            {
                var stack = view.Clients.Select(c => c.Handle).ToList();
                foreach (var c in view.Clients) SyncStrip(view, c, stack, blocked);
                if (!view.Together) continue;
                if (!_covers.TryGetValue(view.Key, out var cover))
                {
                    _covers[view.Key] = cover = new OverlayWindow(_os, new Border { Background = CoverBack });
                    cover.CreateHidden(cover: true);
                }
                var frame = _placement.Frame(view.Front.Handle, [view.Front.Handle, .. stack]);
                if (!frame.IsEmpty) cover.PlaceAt(frame);
            }
            Apply();
        }
        catch (Exception ex) { Log.Write(ex); }
    }

    private static readonly IBrush CoverBack = new SolidColorBrush(Color.Parse("#0B0B0B"));

    private void SyncStrip(StackView view, StackView.Entry client, IReadOnlyList<nint> stack, List<System.Drawing.Rectangle> blocked)
    {
        if (!_strips.TryGetValue(client.Handle, out var strip))
        {
            var border = new CombatBorder { ShowNames = true, ShowAlerts = false };
            _strips[client.Handle] = strip = new Strip(new OverlayWindow(_os, border), border);
            strip.Window.CreateHidden();
        }
        int width = _store.Settings.CombatAlerts.BorderWidth;
        double units = strip.Window.Units;
        // Minimized behind the front one, there's no title bar or place to measure: as it was, or as the front one's.
        bool behind = _os.CoveredClientsKeepDrawing && _os.Exists(client.Handle) && _os.IsMinimized(client.Handle);
        if (!behind) strip.TitleBar = _os.Exists(client.Handle) ? _os.TitleBarHeight(client.Handle) : 0;
        int bar = strip.TitleBar ?? (_os.Exists(view.Front.Handle) && !_os.IsMinimized(view.Front.Handle) ? _os.TitleBarHeight(view.Front.Handle) : 0);
        var columns = Columns(view, client.Step, _store.Settings);
        string drawn = $"{width}|{bar / units}|{string.Join("|", columns.Select(c => c.Name + c.Suffix + c.Farthest))}";
        if (strip.Drawn != drawn)
        {
            strip.Drawn = drawn;
            strip.Border.TitleBar = bar / units;
            strip.Border.BorderPx = width;
            strip.Border.Columns = columns;
            strip.Border.InvalidateVisual();
        }
        // Also while they're hidden, so they're in place before the next press or alert. Never over exclusive
        // fullscreen: even an invisible window coming over it would end it.
        if (strip.Window.Handle != 0 && strip.Window.Placed is { } at && !OverlayPlacement.IsBlocked(blocked, at)) _os.KeepOverlayOnTop(strip.Window.Handle);
        var rect = _placement.Frame(client.Handle, stack);
        if (rect.IsEmpty && behind) rect = _placement.Frame(view.Front.Handle, stack);   // where it comes up
        if (rect.IsEmpty) return;
        // From the client's top edge to just under the names (they start 8 below the border or the title bar).
        int height = (int)Math.Ceiling(strip.Border.RowTop(units) * units + (StackRow.NameHeight + 2) * units);
        strip.Window.PlaceAt(new System.Drawing.Rectangle(rect.X, rect.Y, rect.Width, Math.Min(height, rect.Height)));
    }

    private void CheckFocus()
    {
        uint front = _os.ForegroundProcessId();
        if (front == _front) return;
        _front = front;
        _engine.NoteStackFront();
        Sync();
        CheckCovered();
    }

    /// <summary>
    /// Always: hides the names of a stack another window covers, and shows them again when it's gone. Other EVE
    /// clients count too (a client over the whole monitor hides a split stack's names); the stack's own don't.
    /// </summary>
    private async void CheckCovered()
    {
        if (!UseWindows || !Always || _views.Count == 0) return;
        _checkAgain = true;
        if (_checking) return;
        _checking = true;
        try
        {
            while (_checkAgain)
            {
                _checkAgain = false;
                int press = _presses;
                var above = await Task.Run(_os.CaptureVisibility);
                if (press != _presses)
                {
                    _checkAgain = true;
                    continue;
                }
                foreach (var view in _views)
                {
                    if (!_strips.TryGetValue(view.Front.Handle, out var strip) || strip.Window.Placed is not { } at) continue;
                    if (above(view.Front.Handle) is not { } windows) continue;   // the system couldn't say
                    var (names, size) = (strip.Border.RowBounds, strip.Border.Bounds.Size);
                    if (size.Width <= 0 || size.Height <= 0) continue;
                    // By proportion: the window's own units differ from the screen's on some systems.
                    double sx = at.Width / size.Width, sy = at.Height / size.Height;
                    var area = new System.Drawing.Rectangle(at.X + (int)(names.X * sx), at.Y + (int)(names.Y * sy), (int)(names.Width * sx), (int)(names.Height * sy));
                    var own = view.Clients.Select(c => _os.ProcessId(c.Handle)).ToHashSet();
                    // Nor does a dark cover, which may only just be on its way out.
                    bool IsCover(CoveringWindow w) => w.ProcessId == Environment.ProcessId && _covers.Values.Any(cover => cover.Placed is { } c && Math.Abs(w.Rect.X - c.X) + Math.Abs(w.Rect.Y - c.Y) + Math.Abs(w.Rect.Width - c.Width) + Math.Abs(w.Rect.Height - c.Height) <= 4);
                    if (windows.Any(w => !own.Contains(w.ProcessId) && !IsCover(w) && OverlayPlacement.Overlaps(w.Rect, area))) _hidden.Add(view.Key);
                    else _hidden.Remove(view.Key);
                }
            }
            Apply();
        }
        catch (Exception ex) { Log.Write(ex); }
        finally { _checking = false; }
    }

    public void Dispose()
    {
        _timer.Stop();
        _focusTimer.Stop();
        foreach (var s in _strips.Values) s.Window.Close();
        _strips.Clear();
        foreach (var w in _covers.Values) w.Close();
        _covers.Clear();
    }
}
