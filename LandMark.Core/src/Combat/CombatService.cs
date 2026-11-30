using LandMark.Platform;

namespace LandMark.Combat;

/// <summary>
/// Combat alerts (off by default): follows EVE's game logs and works out which effects are on each running
/// client, for the border overlays in the app. Runs on the UI thread on a 250 ms timer. Reads text files only.
/// </summary>
public sealed class CombatService : IDisposable
{
    private readonly SettingsStore _store;
    private readonly Engine _engine;
    private readonly IWindowPlatform _windows;
    private readonly IUiTimer _timer;
    private readonly GameLogReader _reader = new();
    private readonly CombatTracker _tracker = new();
    private Dictionary<nint, HashSet<CombatEffect>> _active = new();
    private readonly Dictionary<string, JumpNote> _jumps = new(StringComparer.OrdinalIgnoreCase);
    private string? _focused;
    private bool _wasEnabled;
    private DateTime _testStart;
    private bool _testing;

    public CombatService(SettingsStore store, Engine engine, IWindowPlatform windows, IScheduler scheduler)
    {
        _store = store;
        _engine = engine;
        _windows = windows;
        _timer = scheduler.CreateTimer(250, Tick);
    }

    /// <summary>Which effects show on which client changed (or a test step changed).</summary>
    public event Action? Changed;

    private CombatAlertSettings Settings => _store.Settings.CombatAlerts;

    /// <summary>Active effects by client window, already filtered to the effects being watched.</summary>
    public IReadOnlyDictionary<nint, HashSet<CombatEffect>> Active => _active;

    /// <summary>
    /// Recent system changes by character (Settings › Combat alerts › Show when a stacked character changes systems):
    /// each lasts <see cref="CombatAlertSettings.StackJumpSeconds"/>, or until that character's client is brought to the
    /// front. The overlays show them only for characters behind others in a stack.
    /// </summary>
    public IReadOnlyDictionary<string, JumpNote> Jumps => _jumps;

    /// <summary>The caption to show in the middle of each client during a test, or null.</summary>
    public (string Title, string Detail)? TestCaption { get; private set; }

    public bool Testing => _testing;

    public string LogFolder => _reader.Folder;

    /// <summary>One line for Settings: what's being read, or why nothing is.</summary>
    public string Status
    {
        get
        {
            if (!Settings.Enabled) return "";
            if (!_reader.FolderExists) return $"EVE's game log folder wasn't found ({_reader.Folder}). Log in a character once, then check again.";
            int n = _reader.Characters.Count;
            return n == 0 ? "Waiting for a character's game log (EVE starts one at login)."
                : $"Reading the game logs of {n} character{(n == 1 ? "" : "s")}.";
        }
    }

    public void Start()
    {
        Log.Write($"Combat alerts: {CycleTimes.Count} module cycle times loaded.");
        _timer.Start();
    }

    public void SetEnabled(bool on)
    {
        Settings.Enabled = on;
        _store.Save();
        Tick();
    }

    /// <summary>Shows each effect for 2 s on every open client, then all five together, with names.</summary>
    public void StartTest()
    {
        _testing = true;
        _testStart = DateTime.UtcNow;
        Tick();
    }

    private static readonly TimeSpan TestStep = TimeSpan.FromSeconds(2);

    private void Tick()
    {
        try { TickCore(); }
        catch (Exception ex) { Log.Write(ex); }
    }

    private void TickCore()
    {
        var now = DateTime.UtcNow;
        var next = new Dictionary<nint, HashSet<CombatEffect>>();
        bool jumpsChanged = false;
        (string, string)? caption = null;

        bool enabled = Settings.Enabled;
        if (enabled != _wasEnabled)
        {
            _reader.Reset();
            _tracker.Clear();
            _jumps.Clear();
            _wasEnabled = enabled;
            Log.Write(enabled ? $"Combat alerts on; reading {_reader.Folder}." : "Combat alerts off.");
        }

        if (enabled)
        {
            _tracker.DamageTimeout = TimeSpan.FromSeconds(Settings.DamageSeconds);
            var jumpsBefore = string.Join("|", _jumps.Select(kv => $"{kv.Key}>{kv.Value.To}"));
            foreach (var (character, line) in _reader.ReadNew())
            {
                if (GameLogParser.Parse(line) is not { } ev) continue;
                _tracker.Add(character, ev, now);
                if (ev.Kind == LogEventKind.Jump && ev.To != null && Settings.StackJumps)
                    _jumps[character] = new JumpNote(ev.From, ev.To, now + TimeSpan.FromSeconds(Settings.StackJumpSeconds));
            }

            // Bringing a client to the front counts as seeing its Scram / Disruption, and its system change.
            uint fg = _windows.ForegroundProcessId();
            var focused = _engine.Clients.FirstOrDefault(c => c.Pid == fg && c.Character != null)?.Character;
            if (focused != _focused)
            {
                if (focused != null)
                {
                    _tracker.Focused(focused);
                    _jumps.Remove(focused);
                }
                _focused = focused;
            }
            foreach (var gone in _jumps.Where(kv => kv.Value.Until <= now || !Settings.StackJumps).Select(kv => kv.Key).ToList())
                _jumps.Remove(gone);
            jumpsChanged = jumpsBefore != string.Join("|", _jumps.Select(kv => $"{kv.Key}>{kv.Value.To}"));

            foreach (var c in _engine.Clients)
            {
                if (c.Character == null) continue;
                var set = _tracker.Active(c.Character, now);
                var layout = _engine.ActiveLayout;
                set.RemoveWhere(e => !Settings.Watches(e) || !Engine.CombatOn(layout, c.Character, e));
                if (set.Count > 0) next[c.Handle] = set;
            }
        }

        if (_testing)
        {
            int step = (int)((now - _testStart) / TestStep);
            var all = CombatEffects.All;
            if (step > all.Length) _testing = false;
            else
            {
                var set = step < all.Length ? new HashSet<CombatEffect> { all[step] } : new HashSet<CombatEffect>(all);
                caption = step < all.Length
                    ? (CombatEffects.Name(all[step]), CombatEffects.SpotName(Settings.Spots.SpotOf(all[step])) + (Settings.SpareEdges ? " (fills the whole border when it's the only effect)" : ""))
                    : ("All five at once", "Each on its own edges");
                next.Clear();
                foreach (var c in _engine.Clients) next[c.Handle] = set;
            }
        }

        bool changed = jumpsChanged || caption != TestCaption || next.Count != _active.Count
            || next.Any(kv => !_active.TryGetValue(kv.Key, out var old) || !old.SetEquals(kv.Value));
        _active = next;
        TestCaption = caption;
        if (changed) Changed?.Invoke();
    }

    public void Dispose() => _timer.Dispose();
}

/// <summary>A character's recent system change: where from (if known), where to, and until when to show it.</summary>
public sealed record JumpNote(string? From, string To, DateTime Until);
