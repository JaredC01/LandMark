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
    private readonly HashSet<uint> _failedCaptures = new();
    private readonly HashSet<uint> _cleaned = new();
    private IDisposable? _output;
    private int _ticks;
    private string? _warning;

    // Turned on (clients routed and captured, guard running) is separate from having an output open: output
    // trouble (a headset dropping or reconnecting) never turns client audio off or touches the routing.
    private bool _active;
    /// <summary>The device the open output plays on: an ID, or null for the system default.</summary>
    private string? _outputId;
    /// <summary>When the last device event arrived; playback reopens once events have been quiet for a second.</summary>
    private DateTime? _outputChangedAt;
    /// <summary>Since when nothing plays, or the chosen device couldn't be opened (playing on the default instead).</summary>
    private DateTime? _troubleSince;
    private DateTime _nextTry;
    private int _failures;
    private bool _lostNotified;
    private string? _outputError;
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LostNotice = TimeSpan.FromSeconds(60);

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

    /// <summary>Client audio is on: clients are routed through LandMark (whether or not an output is open right now).</summary>
    public bool Running => _active;
    /// <summary>An output is open and playing LandMark's mix.</summary>
    public bool Playing => _output != null;

    /// <summary>No output has opened for a minute while client audio is on (shown once per outage).</summary>
    public event Action<string>? OutputLost;

    /// <summary>The chosen output's name, if one was chosen (kept so Settings can name it while it's unplugged).</summary>
    public string? ChosenOutputName => _store.Settings.AudioOutputDevice == null ? null : _store.Settings.AudioOutputDeviceName ?? "The chosen output";

    /// <summary>True if an output was chosen and it isn't connected now.</summary>
    public bool ChosenOutputMissing => _store.Settings.AudioOutputDevice is { } id && _audio.OutputDevices().All(d => d.Id != id);

    /// <summary>A line for Settings about where the mix plays, when it isn't simply on the chosen output; else null.</summary>
    public string? OutputNote
    {
        get
        {
            if (!_active) return null;
            if (_output == null)
                return $"Nothing is playing: {_outputError ?? "the output couldn't be opened"}. LandMark keeps trying and plays as soon as an output opens.";
            if (ChosenOutputMissing)
                return $"{ChosenOutputName} isn't connected. Playing on the default output ({_audio.DefaultOutputName()}) until it's back.";
            if (_outputId != PlayTarget())
                return $"{ChosenOutputName} couldn't be opened yet. Playing on the default output ({_audio.DefaultOutputName()}) meanwhile.";
            if (_troubleSince != null)
                return $"{(PlayTarget() == null ? $"The default output ({_audio.DefaultOutputName()})" : ChosenOutputName)} couldn't be opened yet. Still playing on {OutputName(_outputDevice)} meanwhile.";
            return null;
        }
    }
    public AudioSetup Setup => _audio.CheckSetup();
    public string SetupNote => _audio.SetupNote;
    public int ClientCount => _captures.Count;
    /// <summary>Set when a client's output was changed away from LandMark (e.g. in Windows' Volume mixer).</summary>
    public string? Warning => _failedCaptures.Count switch
    {
        0 => _warning,
        1 => "Couldn't capture 1 client's sound. Playing it through the default audio device.",
        var n => $"Couldn't capture {n} clients' sound. Playing them through the default audio device.",
    };
    public uint FocusedPid { get; private set; }
    /// <summary>Why client audio isn't running although it's turned on (shown in Settings), or null.</summary>
    public string? StartError { get; private set; }

    public IReadOnlyList<AudioDevice> OutputDevices() => _audio.OutputDevices();
    public string DefaultOutputName() => _audio.DefaultOutputName();

    /// <summary>Called once at startup.</summary>
    public void Start()
    {
        _timer.Start();
        if (_store.Settings.AudioEnabled && !TryStart(userAsked: false, out var why))
            Log.Write($"Client audio didn't start: {why}");
    }

    /// <summary>Turns client audio on or off (saved). Returns a message if it couldn't start.</summary>
    public string? SetEnabled(bool on)
    {
        _store.Settings.AudioEnabled = on;
        _store.Save();
        if (!on) { Stop(); Changed?.Invoke(); return null; }
        var ok = TryStart(userAsked: true, out var why);
        Changed?.Invoke();
        return ok ? null : why;
    }

    private bool TryStart(bool userAsked, out string why)
    {
        bool ok = TryStartCore(userAsked, out why);
        StartError = ok || !_store.Settings.AudioEnabled ? null : why;
        return ok;
    }

    private bool TryStartCore(bool userAsked, out string why)
    {
        why = "";
        if (_active) return true;
        switch (_audio.CheckSetup())
        {
            case AudioSetup.NeedsCable: why = "VB-Cable isn't installed."; return false;
            case AudioSetup.NotSupported: why = "Client audio isn't available in this build yet."; return false;
        }
        OpenOutput();
        // When the user turns it on, a setup problem (Windows' default output is VB-Cable) is reported instead of
        // starting with nothing to hear. Any other failure (a device still connecting) starts anyway and keeps trying.
        if (_output == null && userAsked && _outputErrorIsSetup)
        {
            why = _outputError ?? "The output device couldn't be opened.";
            ResetOutputState();
            return false;
        }
        _active = true;
        _audio.StartGuard();
        _warning = null;
        Log.Write(_output != null ? "Client audio on." : "Client audio on; waiting for an output to open.");
        SyncClients();
        return true;
    }

    private void Stop()
    {
        if (!_active) return;
        foreach (var (pid, cap) in _captures)
        {
            try { cap.Dispose(); } catch (Exception ex) { Log.Write(ex); }
            _audio.Unroute(pid);
        }
        _captures.Clear();
        _failedCaptures.Clear();
        _mixer.Clear();
        CloseOutput();
        ResetOutputState();
        _active = false;
        _audio.StopGuard();
        _warning = null;
        Log.Write("Client audio off; clients are back on the default output.");
    }

    private bool _outputErrorIsSetup;

    private void CloseOutput()
    {
        try { _output?.Dispose(); } catch (Exception ex) { Log.Write(ex); }
        _output = null;
        _outputDevice = null;
    }

    private void ResetOutputState()
    {
        _outputChangedAt = null;
        _troubleSince = null;
        _failures = 0;
        _lostNotified = false;
        _outputError = null;
        _outputErrorIsSetup = false;
    }

    /// <summary>
    /// Opens playback where it belongs now: the chosen device, or the system default. If the chosen device won't
    /// open, plays on the default meanwhile. Keeps the current output if nothing new opens. The tick retries.
    /// </summary>
    private void OpenOutput()
    {
        var want = PlayTarget();
        if (want != null && _store.Settings.AudioOutputDeviceName == null)
        {
            // Settings from before the name was kept: remember it now, while the device is connected.
            _store.Settings.AudioOutputDeviceName = _audio.OutputDevices().FirstOrDefault(d => d.Id == want)?.Name;
            _store.Save();
        }
        bool ok = TryPlay(want) || (want != null && TryPlay(null));
        // Nothing new opened: keep playing where we were if that device is still connected (a headset that has
        // just become the default may refuse for a moment while the speakers still work); otherwise close it.
        if (!ok && !OldOutputStillThere()) CloseOutput();
        NoteTrouble(ok && _outputId == want);
    }

    /// <summary>The device the open output plays on (resolved from "default" when it was opened).</summary>
    private string? _outputDevice;

    private bool OldOutputStillThere() =>
        _output != null && CurrentDevice() is { } dev && _audio.OutputDevices().Any(d => d.Id == dev);

    /// <summary>The device the open output plays on now (it may have followed the default by itself on Linux).</summary>
    private string? CurrentDevice() => (_output as IAudioOutput)?.DeviceId ?? _outputDevice;

    private string OutputName(string? id) =>
        (id == null ? null : _audio.OutputDevices().FirstOrDefault(d => d.Id == id)?.Name) ?? "the previous output";

    /// <summary>Opens playback on one device (null = default) and swaps it in. False if it couldn't be opened.</summary>
    private bool TryPlay(string? id)
    {
        try
        {
            var device = id ?? _audio.DefaultOutputId();
            var output = _audio.Play(id, _mixer.Fill);
            CloseOutput();
            _output = output;
            _outputId = id;
            _outputDevice = device;
            return true;
        }
        catch (Exception ex)
        {
            _failures++;
            _outputErrorIsSetup = ex is AudioSetupException;
            _outputError = ex is InvalidOperationException ? ex.Message.TrimEnd('.') : "the output device couldn't be opened";
            // A long outage retries every 5 s: log the first few failures in full, then one line now and then.
            if (_failures <= 3) Log.Write(ex);
            else if (_failures % 12 == 0) Log.Write($"Client audio output still can't be opened ({_failures} tries): {ex.Message}");
            return false;
        }
    }

    /// <summary>Tracks whether playback is where it should be, schedules the next try, and logs recovery.</summary>
    private void NoteTrouble(bool fine)
    {
        var now = DateTime.UtcNow;
        if (fine)
        {
            if (_troubleSince is { } since)
                Log.Write($"Client audio output is back after {(now - since).TotalSeconds:0} s.");
            ResetOutputState();
            return;
        }
        _troubleSince ??= now;
        // Every second for the first 15 s (a device finishing its connection), then every 5 s.
        _nextTry = now + (now - _troubleSince.Value < TimeSpan.FromSeconds(15) ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(5));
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
    /// The system default output changed or a device came or went, and the events have settled: reopen playback
    /// where it should be now. (Playback is opened on a device, not on "the default", so without this it stayed
    /// on the old one.) Windows sends several events per switch, and a headset that has just reconnected can
    /// refuse to open for a moment; a failure here keeps client audio on and the tick keeps trying.
    /// </summary>
    private void OnOutputsChanged()
    {
        if (!_active) return;
        var target = PlayTarget();
        var where = target == null ? $"the default output ({_audio.DefaultOutputName()})" : ChosenOutputName;
        // Already playing on the right device and still working: keep it. Reopening anyway gave a short dropout
        // on every change (another device plugged in, the default changed while a device was chosen).
        if (_output is IAudioOutput { Alive: true } current && _outputId == target
            && (target ?? _audio.DefaultOutputId()) is { } want && current.DeviceId == want)
        {
            Log.Write($"Audio outputs changed; client audio stays on {where}.");
            NoteTrouble(true);
            return;
        }
        Log.Write($"Audio outputs changed; client audio now plays on {where}.");
        OpenOutput();
    }

    /// <summary>Restarts playback on a different output device (null = system default).</summary>
    public void SetOutput(string? deviceId)
    {
        _store.Settings.AudioOutputDevice = deviceId;
        _store.Settings.AudioOutputDeviceName = deviceId == null ? null : _audio.OutputDevices().FirstOrDefault(d => d.Id == deviceId)?.Name;
        _store.Save();
        if (!_active) return;
        ResetOutputState();
        OpenOutput();
        Changed?.Invoke();
    }

    /// <summary>Sends every client back through LandMark after someone changed it (the warning's button).</summary>
    public void Reroute()
    {
        _failedCaptures.Clear();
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

    /// <summary>The balance a character is heard with now: from its monitor, the character, the active layout, or both ears.</summary>
    public AudioSide EffectiveSide(string name) => _store.Settings.BalanceMode switch
    {
        AudioMode.ByMonitor => MonitorOf(name) is { } m ? SideOf(m) : AudioSide.Center,
        AudioMode.PerCharacter => For(name).Side,
        AudioMode.PerLayout => LayoutSide(_engine.ActiveLayout, name),
        _ => AudioSide.Center,
    };

    /// <summary>The pitch a character is heard at now, in semitones: from its monitor, the character, the active layout, or 0.</summary>
    public int EffectivePitch(string name) => _store.Settings.PitchMode switch
    {
        AudioMode.ByMonitor => MonitorOf(name) is { } m ? MonitorPitch(m.Id) : 0,
        AudioMode.PerCharacter => For(name).Pitch,
        AudioMode.PerLayout => LayoutPitch(_engine.ActiveLayout, name),
        _ => 0,
    };

    /// <summary>A character's Per Layout balance in a layout; a character with none there uses its Per Character balance.</summary>
    public AudioSide LayoutSide(Layout layout, string name) =>
        layout.Balance.TryGetValue(name, out var side) ? side : For(name).Side;

    /// <summary>A character's Per Layout pitch in a layout; a character with none there uses its Per Character pitch.</summary>
    public int LayoutPitch(Layout layout, string name) =>
        layout.Pitch.TryGetValue(name, out var pitch) ? pitch : For(name).Pitch;

    public void SetLayoutSide(Layout layout, string name, AudioSide side)
    {
        layout.Balance[name] = side;
        Apply();
    }

    public void SetLayoutPitch(Layout layout, string name, int pitch)
    {
        layout.Pitch[name] = Math.Clamp(pitch, -12, 12);
        Apply();
    }

    /// <summary>A monitor's pitch for By Monitor (the same in every layout; kept while the monitor is disconnected).</summary>
    public int MonitorPitch(string monitorId) =>
        _store.Settings.Monitors.FirstOrDefault(m => m.Id == monitorId)?.Pitch ?? 0;

    public void SetMonitorPitch(string monitorId, int pitch)
    {
        if (_store.Settings.Monitors.FirstOrDefault(m => m.Id == monitorId) is not { } known)
        {
            // Not remembered yet (it's settling): keep its pitch anyway; the settle fills in the rest.
            known = new KnownMonitor { Id = monitorId, TaskbarDefault = true };
            _store.Settings.Monitors.Add(known);
        }
        known.Pitch = Math.Clamp(pitch, -12, 12);
        Apply();
    }

    /// <summary>
    /// By Monitor: the monitor the client's window is on now (its last position, so moving a window moves its
    /// sound; its spot's monitor in the active layout if it hasn't been seen yet).
    /// </summary>
    private MonitorInfo? MonitorOf(string name)
    {
        var monitors = _engine.Monitors;
        if (monitors.Count == 0) return null;
        Rectangle? where = null;
        // LastShownRect: where it was last seen up, or for a client minimized since LandMark started, where it restores.
        if (_engine.ClientFor(name) is { } c && _engine.LastShownRect(c.Handle) is { IsEmpty: false } shown) where = shown;
        else if (_engine.SpotFor(name) is { } spot && _engine.MonitorById(spot.MonitorId) is { } mon) where = mon.Bounds;
        if (where is not { } r) return null;
        var centre = new Point(r.Left + r.Width / 2, r.Top + r.Height / 2);
        return monitors.FirstOrDefault(m => m.Bounds.Contains(centre))
               ?? monitors.OrderBy(m => Distance(m.Bounds, centre)).First();
    }

    /// <summary>
    /// A monitor's ear for By Monitor. Displays are grouped into columns by left-to-right position: the
    /// leftmost column is Left, the rightmost Right, any between both ears (Center), and a single column
    /// Center. Stacked displays share a column. (The first version compared against the primary display,
    /// which made a leftmost primary Center: found on a Mac, 2026-11-09.)
    /// </summary>
    public AudioSide SideOf(MonitorInfo monitor)
    {
        var columns = Columns(_engine.Monitors.Select(m => m.Bounds).ToList());
        if (columns.Count <= 1) return AudioSide.Center;
        int middle = monitor.Bounds.Left + monitor.Bounds.Width / 2;
        int col = columns.FindIndex(cl => cl.Left <= middle && middle < cl.Right);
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
            var now = DateTime.UtcNow;
            if (_outputsChanged)
            {
                _outputsChanged = false;
                _outputChangedAt = now; // wait for the burst of device events to end
                Changed?.Invoke(); // Settings shows the default output's name
            }
            if (_outputChangedAt is { } changedAt && now - changedAt >= Settle)
            {
                _outputChangedAt = null;
                OnOutputsChanged();
                Changed?.Invoke();
            }
            else if (_active && _troubleSince != null && now >= _nextTry && _outputChangedAt == null)
            {
                // Nothing plays, or the chosen device wouldn't open: try again.
                bool wasPlaying = _output != null;
                if (_output == null) OpenOutput();
                else if (TryPlay(PlayTarget())) NoteTrouble(true);
                else NoteTrouble(false);
                if (wasPlaying != (_output != null) || _troubleSince == null) Changed?.Invoke();
            }
            if (_active && _output == null && _troubleSince is { } lost && !_lostNotified && now - lost >= LostNotice)
            {
                _lostNotified = true;
                Log.Write($"Client audio has had no output for {LostNotice.TotalSeconds:0} s.");
                OutputLost?.Invoke("No speakers or headset could be opened for a minute. LandMark keeps trying and plays again as soon as one opens.");
            }
            if (!_active)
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
            UpdateMix(); // By Monitor: a window that moved to another display takes that display's balance and pitch
            if (changed) Changed?.Invoke();
        }
        catch (Exception ex) { Log.Write(ex); }
    }

    /// <summary>Starts capturing new clients and stops ones that closed. True if the set changed.</summary>
    private bool SyncClients()
    {
        var pids = _engine.Clients.Select(c => c.Pid).ToHashSet();
        bool changed = _failedCaptures.RemoveWhere(pid => !pids.Contains(pid)) > 0;
        foreach (var pid in pids.Where(p => !_captures.ContainsKey(p) && !_failedCaptures.Contains(p)))
        {
            if (!_audio.Route(pid))
            {
                Log.Write($"Couldn't route client pid {pid}; leaving playback alone.");
                _failedCaptures.Add(pid);
                changed = true;
                continue;
            }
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
                _failedCaptures.Add(pid);
                changed = true;
            }
        }
        foreach (var pid in _captures.Keys.Where(p => !pids.Contains(p) || _captures[p] is ICaptureStatus { Failed: true }).ToList())
        {
            if (pids.Contains(pid))
            {
                _audio.Unroute(pid);
                _failedCaptures.Add(pid);
            }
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
            : $"EVE's output was changed to {elsewhere} in {_audio.SoundSettingsName}, so it isn't going through LandMark.";
        if (warning == _warning) return false;
        _warning = warning;
        return true;
    }

    /// <summary>
    /// Applies gains, balances and pitches. Nothing on screen shows a client's effective balance or pitch (the
    /// list, Settings › Characters and the monitor preview show what's set), so a change here doesn't refresh
    /// the window.
    /// </summary>
    private void UpdateMix()
    {
        var s = _store.Settings;
        float background = s.BackgroundAudio switch
        {
            BackgroundAudio.Muted => 0f,
            BackgroundAudio.Quieter => (float)Math.Pow(10, s.AudioQuieterDb / 20),
            _ => 1f,
        };
        foreach (var c in _engine.Clients)
        {
            if (!_captures.ContainsKey(c.Pid)) continue;
            var name = c.Character;
            float gain = c.Pid == FocusedPid ? 1f : background;
            if (name != null && For(name).Mute) gain = 0;
            if (name == null) _mixer.Set(c.Pid, gain, AudioSide.Center, 0);
            else _mixer.Set(c.Pid, gain, EffectiveSide(name), EffectivePitch(name));
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        Stop();
    }
}
