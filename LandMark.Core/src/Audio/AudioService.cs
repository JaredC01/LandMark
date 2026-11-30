using LandMark.Platform;

namespace LandMark.Audio;

/// <summary>
/// Client audio through LandMark (off by default). While on: every EVE client is routed away from the speakers
/// and captured, mixed by <see cref="AudioMixer"/> with each character's side, pitch and mute (and quieter
/// background clients if chosen), and played on the chosen output. Turning it off, or quitting, puts every
/// client back on the system default. Runs on the UI thread; a 100 ms timer follows focus and new clients.
/// </summary>
public sealed class AudioService : IDisposable
{
    private readonly SettingsStore _store;
    private readonly Engine _engine;
    private readonly IWindowPlatform _windows;
    private readonly IClientAudioPlatform _audio;
    private readonly IUiTimer _timer;
    private readonly AudioMixer _mixer = new();
    private readonly Dictionary<uint, IDisposable> _captures = new();
    private readonly HashSet<uint> _cleaned = new();
    private IDisposable? _output;
    private int _ticks;
    private string? _warning;

    public AudioService(SettingsStore store, Engine engine, IWindowPlatform windows, IClientAudioPlatform audio, IScheduler scheduler)
    {
        _store = store;
        _engine = engine;
        _windows = windows;
        _audio = audio;
        _timer = scheduler.CreateTimer(100, Tick);
        _audio.OutputsChanged += () => _outputsChanged = true;
    }

    private volatile bool _outputsChanged;

    /// <summary>Status or settings changed (focus, clients, warnings): refresh the UI.</summary>
    public event Action? Changed;

    public bool Running => _output != null;
    public AudioSetup Setup => _audio.CheckSetup();
    public string SetupNote => _audio.SetupNote;
    public int ClientCount => _captures.Count;
    /// <summary>Set when a client's output was changed away from LandMark (e.g. in Windows' Volume mixer).</summary>
    public string? Warning => _warning;
    public uint FocusedPid { get; private set; }
    /// <summary>Why client audio isn't running although it's turned on (shown in Settings), or null.</summary>
    public string? StartError { get; private set; }

    public IReadOnlyList<AudioDevice> OutputDevices() => _audio.OutputDevices();
    public string DefaultOutputName() => _audio.DefaultOutputName();

    /// <summary>Called once at startup.</summary>
    public void Start()
    {
        _timer.Start();
        if (_store.Settings.AudioEnabled && !TryStart(out var why))
            Log.Write($"Client audio didn't start: {why}");
    }

    /// <summary>Turns client audio on or off (saved). Returns a message if it couldn't start.</summary>
    public string? SetEnabled(bool on)
    {
        _store.Settings.AudioEnabled = on;
        _store.Save();
        if (!on) { Stop(); Changed?.Invoke(); return null; }
        var ok = TryStart(out var why);
        Changed?.Invoke();
        return ok ? null : why;
    }

    private bool TryStart(out string why)
    {
        bool ok = TryStartCore(out why);
        StartError = ok || !_store.Settings.AudioEnabled ? null : why;
        return ok;
    }

    private bool TryStartCore(out string why)
    {
        why = "";
        if (Running) return true;
        switch (_audio.CheckSetup())
        {
            case AudioSetup.NeedsCable: why = "VB-Cable isn't installed."; return false;
            case AudioSetup.NotSupported: why = "Client audio isn't available in this build yet."; return false;
        }
        try
        {
            _output = _audio.Play(PlayTarget(), _mixer.Fill);
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            why = ex is InvalidOperationException ? ex.Message : "The output device couldn't be opened.";
            return false;
        }
        _audio.StartGuard();
        _warning = null;
        Log.Write("Client audio on.");
        SyncClients();
        return true;
    }

    private void Stop()
    {
        if (!Running) return;
        foreach (var (pid, cap) in _captures)
        {
            try { cap.Dispose(); } catch (Exception ex) { Log.Write(ex); }
            _audio.Unroute(pid);
        }
        _captures.Clear();
        _mixer.Clear();
        try { _output?.Dispose(); } catch (Exception ex) { Log.Write(ex); }
        _output = null;
        _audio.StopGuard();
        _warning = null;
        Log.Write("Client audio off; clients are back on the default output.");
    }

    /// <summary>
    /// The device to play on: the chosen one while it's connected, otherwise the system default (so unplugging
    /// a headset falls back to the speakers, and plugging it back in returns to it).
    /// </summary>
    private string? PlayTarget()
    {
        var id = _store.Settings.AudioOutputDevice;
        if (id == null) return null;
        return _audio.OutputDevices().Any(d => d.Id == id) ? id : null;
    }

    /// <summary>
    /// The system default output changed or a device came or went: reopen playback where it should be now.
    /// (Playback is opened on a device, not on "the default", so without this it stayed on the old one.)
    /// </summary>
    private void OnOutputsChanged()
    {
        if (!Running) return;
        var target = PlayTarget();
        Log.Write($"Audio outputs changed; client audio now plays on {(target == null ? $"the default output ({_audio.DefaultOutputName()})" : target)}.");
        try { _output?.Dispose(); } catch (Exception ex) { Log.Write(ex); }
        _output = null;
        try { _output = _audio.Play(target, _mixer.Fill); }
        catch (Exception ex)
        {
            Log.Write(ex);
            Stop();
            StartError = ex is InvalidOperationException ? ex.Message : "The output device couldn't be opened.";
        }
    }

    /// <summary>Restarts playback on a different output device (null = system default).</summary>
    public void SetOutput(string? deviceId)
    {
        _store.Settings.AudioOutputDevice = deviceId;
        _store.Save();
        if (!Running) return;
        try { _output?.Dispose(); } catch (Exception ex) { Log.Write(ex); }
        try { _output = _audio.Play(PlayTarget(), _mixer.Fill); }
        catch (Exception ex)
        {
            Log.Write(ex);
            _output = _audio.Play(null, _mixer.Fill);
        }
        Changed?.Invoke();
    }

    /// <summary>Sends every client back through LandMark after someone changed it (the warning's button).</summary>
    public void Reroute()
    {
        foreach (var pid in _captures.Keys) _audio.Route(pid);
        _warning = null;
        Changed?.Invoke();
    }

    /// <summary>A setting changed: apply gains, sides and pitches now.</summary>
    public void Apply()
    {
        _store.Save();
        UpdateMix();
        Changed?.Invoke();
    }

    public CharacterAudio For(string name)
    {
        if (!_store.Settings.CharacterAudio.TryGetValue(name, out var a))
            _store.Settings.CharacterAudio[name] = a = new CharacterAudio();
        return a;
    }

    public bool IsFocused(string name)
    {
        var c = _engine.ClientFor(name);
        return c != null && c.Pid == FocusedPid;
    }

    /// <summary>The side a character is heard on now (from its monitor, its own setting, or center).</summary>
    public AudioSide EffectiveSide(string name) => _store.Settings.AudioSideMode switch
    {
        AudioSideMode.Off => AudioSide.Center,
        AudioSideMode.Manual => For(name).Side,
        _ => SideByMonitor(name),
    };

    /// <summary>
    /// By monitor: where the client's window is now (its last position, so moving a window moves its sound;
    /// its spot in the active layout if it hasn't been seen yet). Displays are grouped into columns by
    /// left-to-right position: the leftmost column is Left, the rightmost Right, any between Center, and a
    /// single column Center. Stacked displays share a column. (The first version compared against the
    /// primary display, which made a leftmost primary Center: found on a Mac, 2026-11-09.)
    /// </summary>
    private AudioSide SideByMonitor(string name)
    {
        var monitors = _engine.Monitors;
        if (monitors.Count == 0) return AudioSide.Center;
        Rectangle? where = null;
        if (_engine.ClientFor(name) is { } c && !c.LastNormalRect.IsEmpty) where = c.LastNormalRect;
        else if (_engine.SpotFor(name) is { } spot && _engine.MonitorById(spot.MonitorId) is { } mon) where = mon.Bounds;
        if (where is not { } r) return AudioSide.Center;

        var centre = new Point(r.Left + r.Width / 2, r.Top + r.Height / 2);
        var home = monitors.FirstOrDefault(m => m.Bounds.Contains(centre))
                   ?? monitors.OrderBy(m => Distance(m.Bounds, centre)).First();
        var columns = Columns(monitors.Select(m => m.Bounds).ToList());
        if (columns.Count <= 1) return AudioSide.Center;
        int col = columns.FindIndex(cl => cl.Left <= home.Bounds.Left + home.Bounds.Width / 2 && home.Bounds.Left + home.Bounds.Width / 2 < cl.Right);
        if (col == 0) return AudioSide.Left;
        if (col == columns.Count - 1) return AudioSide.Right;
        return AudioSide.Center;
    }

    /// <summary>Displays grouped into left-to-right columns: a display whose centre lies over a column joins it.</summary>
    private static List<(int Left, int Right)> Columns(List<Rectangle> displays)
    {
        var cols = new List<(int Left, int Right)>();
        foreach (var d in displays.OrderBy(d => d.Left + d.Width / 2))
        {
            int cx = d.Left + d.Width / 2;
            int i = cols.FindIndex(c => c.Left <= cx && cx < c.Right);
            if (i >= 0) cols[i] = (Math.Min(cols[i].Left, d.Left), Math.Max(cols[i].Right, d.Right));
            else cols.Add((d.Left, d.Right));
        }
        return cols.OrderBy(c => c.Left).ToList();
    }

    private static double Distance(Rectangle b, Point p)
    {
        int dx = Math.Max(Math.Max(b.Left - p.X, 0), p.X - b.Right);
        int dy = Math.Max(Math.Max(b.Top - p.Y, 0), p.Y - b.Bottom);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private void Tick()
    {
        try
        {
            if (_outputsChanged)
            {
                _outputsChanged = false;
                OnOutputsChanged();
                Changed?.Invoke(); // Settings shows the default output's name
            }
            if (!Running)
            {
                // Audio off: put back any client still routed (LandMark crashed, or quit before it could).
                foreach (var c in _engine.Clients)
                    if (_cleaned.Add(c.Pid) && _audio.IsRouted(c.Pid))
                    {
                        _audio.Unroute(c.Pid);
                        Log.Write($"Put a client (pid {c.Pid}) back on the default output.");
                    }
                return;
            }
            // The focused client is the EVE client that last had keyboard focus: clicking into LandMark, a
            // browser or voice chat doesn't make every client "background".
            var foreground = _windows.ForegroundProcessId();
            uint focused = FocusedPid;
            if (_engine.Clients.Any(c => c.Pid == foreground)) focused = foreground;
            else if (_engine.Clients.All(c => c.Pid != focused)) focused = 0;
            bool changed = focused != FocusedPid;
            FocusedPid = focused;
            changed |= SyncClients();
            if (++_ticks % 20 == 0) changed |= CheckRouting();
            changed |= UpdateMix(); // a side changed (By monitor: a window moved to another display)
            if (changed) Changed?.Invoke();
        }
        catch (Exception ex) { Log.Write(ex); }
    }

    /// <summary>Starts capturing new clients and stops ones that closed. True if the set changed.</summary>
    private bool SyncClients()
    {
        var pids = _engine.Clients.Select(c => c.Pid).ToHashSet();
        bool changed = false;
        foreach (var pid in pids.Where(p => !_captures.ContainsKey(p)).ToList())
        {
            if (!_audio.Route(pid)) Log.Write($"Windows refused to route client pid {pid}; it plays directly.");
            _mixer.Add(pid);
            try
            {
                _captures[pid] = _audio.Capture(pid, (buf, n) => _mixer.Write(pid, buf, n));
                changed = true;
            }
            catch (Exception ex)
            {
                Log.Write(ex);
                _mixer.Remove(pid);
                _audio.Unroute(pid);
            }
        }
        foreach (var pid in _captures.Keys.Where(p => !pids.Contains(p)).ToList())
        {
            try { _captures[pid].Dispose(); } catch (Exception ex) { Log.Write(ex); }
            _captures.Remove(pid);
            _mixer.Remove(pid);
            changed = true;
        }
        if (changed) UpdateMix();
        return changed;
    }

    private bool CheckRouting()
    {
        string? elsewhere = null;
        foreach (var pid in _captures.Keys)
            if (_audio.RoutedElsewhere(pid) is { } name) { elsewhere = name; break; }
        var warning = elsewhere == null ? null
            : $"EVE's output was changed to {elsewhere} in Windows settings, so it isn't going through LandMark.";
        if (warning == _warning) return false;
        _warning = warning;
        return true;
    }

    private readonly Dictionary<uint, AudioSide> _sides = new();

    /// <summary>Applies gains, sides and pitches. True if a client's side changed since last time.</summary>
    private bool UpdateMix()
    {
        bool sideChanged = false;
        var s = _store.Settings;
        float background = !s.AudioQuieter ? 1f : s.AudioMuteBackground ? 0f : (float)Math.Pow(10, s.AudioQuieterDb / 20);
        foreach (var c in _engine.Clients)
        {
            if (!_captures.ContainsKey(c.Pid)) continue;
            var name = c.Character;
            var a = name == null ? null : For(name);
            float gain = c.Pid == FocusedPid ? 1f : background;
            if (a?.Mute == true) gain = 0;
            var side = name == null ? AudioSide.Center : EffectiveSide(name);
            if (!_sides.TryGetValue(c.Pid, out var was) || was != side) { _sides[c.Pid] = side; sideChanged = true; }
            _mixer.Set(c.Pid, gain, side, a?.Pitch ?? 0);
        }
        return sideChanged;
    }

    public void Dispose()
    {
        _timer.Dispose();
        Stop();
    }
}
