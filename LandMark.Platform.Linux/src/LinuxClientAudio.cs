using System.Runtime.InteropServices;
using System.Text.Json;
using static LandMark.Platform.Linux.PipeWire;

namespace LandMark.Platform.Linux;

/// <summary>
/// Client audio on Linux, through PipeWire's own library (in LandMark's process, like WASAPI on Windows and
/// Core Audio on the Mac). Each EVE client (Wine through pipewire-pulse) is a Stream/Output/Audio node whose
/// info carries the client's pid. While client audio is on:
/// <list type="bullet">
/// <item>LandMark owns a silent sink (support.null-audio-sink, object.linger=false) on its own PipeWire
/// connection and sends every EVE stream there (target.object in the "default" metadata), so the original is
/// silent. The sink belongs to LandMark's connection, so if LandMark ends (a crash included) PipeWire removes it
/// and WirePlumber puts EVE back on the speakers by itself: no guard process is needed.</item>
/// <item>Each client is captured straight from its own stream node (so it's that client alone), and LandMark's
/// mix plays as one stream on the chosen output.</item>
/// </list>
/// WirePlumber remembers a stream's target per app name ("exefile.exe", every client) when target.object is set
/// to a node's serial, and points every new stream of that app there from the moment it appears. So LandMark
/// routes by the sink's serial: a newly started client never reaches the speakers, not even for the ~100 ms
/// before LandMark would move it (seen 2026-12-12). If LandMark ends, the saved target names a sink that no
/// longer exists, and WirePlumber plays new clients on the default as usual. Setting target.object to -1 and
/// deleting it removes that memory, so turning audio off does that (and the start-up cleanup after a crash,
/// through <see cref="IsRouted"/>). A client may close its stream and open a new
/// one (seen at character select), so streams are tracked per pid and captures follow the newest.
/// Probe on CachyOS / PipeWire 1.6.12 (2026-12-12): capture alone, silenced original, ~21 ms added delay at a
/// 1024-frame (21 ms) quantum, crash-safe sink, a new client's sound never reached the speakers.
/// </summary>
public sealed unsafe class LinuxClientAudio : IClientAudioPlatform
{
    private const string SinkName = "landmark_client_audio";

    private static LinuxClientAudio? _instance;

    private readonly object _gate = new();
    private nint _loop, _context, _core, _registry, _metadata, _sink;
    private nint _coreHook, _registryHook, _metadataHook;
    private nint _coreEvents, _registryEvents, _metadataEvents, _nodeEvents;
    private bool _started, _failed;
    private int _syncSeq;
    private readonly ManualResetEventSlim _synced = new();

    private sealed class Node
    {
        public uint Id;
        public string Serial = "", Class = "", Name = "", Description = "";
        public uint Pid;            // from the node's info (streams only); 0 until it arrives
        public nint Proxy, Hook;    // bound to read the info (streams only)
    }

    private readonly Dictionary<uint, Node> _nodes = new();
    private readonly Dictionary<uint, Dictionary<string, string>> _meta = new();
    private string? _defaultSink;
    private readonly HashSet<uint> _routed = new();
    private readonly List<ClientCapture> _captures = new();
    private Action? _outputsChanged;

    public event Action? OutputsChanged { add => _outputsChanged += value; remove => _outputsChanged -= value; }

    public LinuxClientAudio() => _instance = this;

    // ───────────────────────────── Connection ─────────────────────────────

    /// <summary>Connects to PipeWire once (lazily). False if PipeWire isn't there.</summary>
    private bool EnsureStarted()
    {
        lock (_gate) if (_started || _failed) return _started;
        try
        {
            if (!Init()) { lock (_gate) _failed = true; return false; }
            fixed (byte* name = Utf8("landmark-audio")) _loop = pw_thread_loop_new(name, 0);
            if (_loop == 0) throw new InvalidOperationException("no PipeWire loop");
            _context = pw_context_new(pw_thread_loop_get_loop(_loop), 0, 0);
            if (_context == 0) throw new InvalidOperationException("no PipeWire context");
            _core = pw_context_connect(_context, Properties("application.name=LandMark"), 0);
            if (_core == 0) throw new InvalidOperationException("couldn't connect to PipeWire");

            _coreEvents = Alloc(8 + 8 * 9);
            *(nint*)(_coreEvents + 8 + 8 * 1) = (nint)(delegate* unmanaged<nint, uint, int, void>)&OnCoreDone;
            *(nint*)(_coreEvents + 8 + 8 * 3) = (nint)(delegate* unmanaged<nint, uint, int, int, nint, void>)&OnCoreError;
            _coreHook = Alloc(HookSize);
            CoreAddListener(_core, _coreHook, _coreEvents, 0);

            _registryEvents = Alloc(8 + 8 * 2);
            *(nint*)(_registryEvents + 8) = (nint)(delegate* unmanaged<nint, uint, uint, nint, uint, nint, void>)&OnGlobal;
            *(nint*)(_registryEvents + 16) = (nint)(delegate* unmanaged<nint, uint, void>)&OnGlobalRemove;
            _metadataEvents = Alloc(8 + 8);
            *(nint*)(_metadataEvents + 8) = (nint)(delegate* unmanaged<nint, uint, nint, nint, nint, int>)&OnMetadata;
            _nodeEvents = Alloc(8 + 8 * 2);
            *(nint*)(_nodeEvents + 8) = (nint)(delegate* unmanaged<nint, nint, void>)&OnNodeInfo;

            _registry = CoreGetRegistry(_core);
            _registryHook = Alloc(HookSize);
            RegistryAddListener(_registry, _registryHook, _registryEvents, 0);

            if (pw_thread_loop_start(_loop) != 0) throw new InvalidOperationException("couldn't start the PipeWire loop");
            lock (_gate) _started = true;
            // Two round trips: the first delivers every object, the second the stream nodes' info (their pids).
            Roundtrip();
            Roundtrip();
            Log.Write("Connected to PipeWire for client audio.");
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("Client audio can't use PipeWire: " + ex.Message);
            lock (_gate) _failed = true;
            return false;
        }
    }

    private void Roundtrip()
    {
        _synced.Reset();
        pw_thread_loop_lock(_loop);
        try { _syncSeq = CoreSync(_core, 0); }
        finally { pw_thread_loop_unlock(_loop); }
        _synced.Wait(1000);
    }

    /// <summary>Runs PipeWire calls with the loop locked (PipeWire's lock first, then LandMark's, everywhere).</summary>
    private T Locked<T>(Func<T> f)
    {
        pw_thread_loop_lock(_loop);
        try { lock (_gate) return f(); }
        finally { pw_thread_loop_unlock(_loop); }
    }

    private void Locked(Action f) => Locked(() => { f(); return 0; });

    [UnmanagedCallersOnly]
    private static void OnCoreDone(nint data, uint id, int seq)
    {
        if (_instance is { } me && id == 0 && seq == me._syncSeq) me._synced.Set();
    }

    [UnmanagedCallersOnly]
    private static void OnCoreError(nint data, uint id, int seq, int res, nint message)
    {
        try
        {
            // After a chosen output is unplugged, WirePlumber removes LandMark's playback node while the stream still
            // sends a few updates to it ("unknown resource"): expected, and the stream error is already logged.
            var text = Str(message);
            if (text?.StartsWith("unknown resource", StringComparison.Ordinal) == true) return;
            Log.Write($"PipeWire error on object {id}: {text} ({res}).");
        }
        catch { }
    }

    [UnmanagedCallersOnly]
    private static void OnGlobal(nint data, uint id, uint permissions, nint type, uint version, nint props)
    {
        try { _instance?.Added(id, Str(type), ReadDict(props)); }
        catch (Exception ex) { Log.Write(ex); }
    }

    [UnmanagedCallersOnly]
    private static void OnGlobalRemove(nint data, uint id)
    {
        try { _instance?.Removed(id); }
        catch (Exception ex) { Log.Write(ex); }
    }

    [UnmanagedCallersOnly]
    private static void OnNodeInfo(nint data, nint info)
    {
        try
        {
            // struct pw_node_info: id, max ports, change_mask, port counts, state, error, then props at 48.
            var props = *(nint*)(info + 48);
            if (props != 0) _instance?.NodeInfo((uint)data, ReadDict(props));
        }
        catch (Exception ex) { Log.Write(ex); }
    }

    [UnmanagedCallersOnly]
    private static int OnMetadata(nint data, uint subject, nint key, nint type, nint value)
    {
        try { _instance?.MetadataChanged(subject, Str(key), Str(value)); }
        catch (Exception ex) { Log.Write(ex); }
        return 0;
    }

    // These run on PipeWire's loop thread, which holds its own lock.

    private void Added(uint id, string? type, Dictionary<string, string> props)
    {
        bool outputs = false;
        lock (_gate)
        {
            if (type == TypeNode)
            {
                var n = new Node
                {
                    Id = id,
                    Serial = props.GetValueOrDefault("object.serial", ""),
                    Class = props.GetValueOrDefault("media.class", ""),
                    Name = props.GetValueOrDefault("node.name", ""),
                    Description = props.GetValueOrDefault("node.description", ""),
                };
                _nodes[id] = n;
                if (n.Class == "Stream/Output/Audio")
                {
                    // The registry doesn't carry the pid (the client is pipewire-pulse); the node's info does.
                    n.Proxy = RegistryBind(_registry, id, TypeNode, 3);
                    if (n.Proxy != 0)
                    {
                        n.Hook = Alloc(HookSize);
                        ProxyAddListener(n.Proxy, n.Hook, _nodeEvents, (nint)id);
                    }
                }
                outputs = n.Class == "Audio/Sink" && n.Name != SinkName;
                // LandMark's own sink is in the registry now: route by its serial (see SetTarget).
                if (n.Name == SinkName && n.Serial.Length > 0)
                    foreach (var s in _nodes.Values.Where(s => s.Pid != 0 && _routed.Contains(s.Pid) && s.Class == "Stream/Output/Audio"))
                        SetTarget(s);
            }
            else if (type == TypeMetadata && props.GetValueOrDefault("metadata.name") == "default" && _metadata == 0)
            {
                _metadata = RegistryBind(_registry, id, TypeMetadata, 3);
                if (_metadata != 0)
                {
                    _metadataHook = Alloc(HookSize);
                    ProxyAddListener(_metadata, _metadataHook, _metadataEvents, 0);
                }
            }
        }
        if (outputs) _outputsChanged?.Invoke();
    }

    private void Removed(uint id)
    {
        bool outputs = false;
        lock (_gate)
        {
            if (!_nodes.Remove(id, out var n)) return;
            if (n.Proxy != 0)
            {
                RemoveHook(n.Hook);
                pw_proxy_destroy(n.Proxy);
                Marshal.FreeHGlobal(n.Hook);
            }
            _meta.Remove(id);
            outputs = n.Class == "Audio/Sink" && n.Name != SinkName;
            if (n.Pid != 0) foreach (var c in _captures) c.Retarget();
        }
        if (outputs) _outputsChanged?.Invoke();
    }

    private void NodeInfo(uint id, Dictionary<string, string> props)
    {
        lock (_gate)
        {
            if (!_nodes.TryGetValue(id, out var n) || n.Pid != 0) return;
            if (!uint.TryParse(props.GetValueOrDefault("application.process.id"), out var pid) || pid == 0) return;
            n.Pid = pid;
            if (_routed.Contains(pid)) SetTarget(n);
            foreach (var c in _captures) c.Retarget();
        }
    }

    private void MetadataChanged(uint subject, string? key, string? value)
    {
        bool outputs = false;
        lock (_gate)
        {
            if (key == null) { _meta.Remove(subject); return; }
            if (!_meta.TryGetValue(subject, out var m)) _meta[subject] = m = new Dictionary<string, string>();
            if (value == null) m.Remove(key); else m[key] = value;
            if (subject == 0 && key == "default.audio.sink")
            {
                _defaultSink = value == null ? null : SinkFromJson(value);
                outputs = true;
            }
        }
        if (outputs) _outputsChanged?.Invoke();
    }

    /// <summary>default.audio.sink is JSON: {"name":"alsa_output…"}.</summary>
    private static string? SinkFromJson(string json)
    {
        try { return JsonDocument.Parse(json).RootElement.GetProperty("name").GetString(); }
        catch { return null; }
    }

    // ───────────────────────────── Setup and devices ─────────────────────────────

    public AudioSetup CheckSetup() => EnsureStarted() ? AudioSetup.Ready : AudioSetup.NotSupported;

    public string SetupNote => "";

    public string SoundSettingsName => "your sound settings";

    private IEnumerable<Node> Sinks() => _nodes.Values.Where(n => n.Class == "Audio/Sink" && n.Name != SinkName && n.Name.Length > 0);

    public IReadOnlyList<AudioDevice> OutputDevices()
    {
        if (!EnsureStarted()) return Array.Empty<AudioDevice>();
        lock (_gate)
            return Sinks().OrderBy(n => n.Description).Select(n => new AudioDevice(n.Name, n.Description.Length > 0 ? n.Description : n.Name)).ToList();
    }

    public string? DefaultOutputId()
    {
        if (!EnsureStarted()) return null;
        lock (_gate) return Sinks().Any(n => n.Name == _defaultSink) ? _defaultSink : null;
    }

    public string DefaultOutputName()
    {
        if (!EnsureStarted()) return "the default output";
        lock (_gate)
        {
            var n = Sinks().FirstOrDefault(s => s.Name == _defaultSink);
            return n == null ? "the default output" : n.Description.Length > 0 ? n.Description : n.Name;
        }
    }

    // ───────────────────────────── Routing: EVE's streams to LandMark's silent sink ─────────────────────────────

    /// <summary>Creates LandMark's silent sink if it isn't there. Call with both locks held.</summary>
    private bool EnsureSink()
    {
        if (_sink != 0) return true;
        var props = Properties(
            $"factory.name=support.null-audio-sink node.name={SinkName} node.description=\"LandMark (EVE clients)\" " +
            "media.class=Audio/Sink object.linger=false audio.position=[FL FR] priority.session=0");
        try { _sink = CoreCreateObject(_core, "adapter", TypeNode, 3, props); }
        finally { pw_properties_free(props); }
        if (_sink == 0) { Log.Write("Couldn't create LandMark's silent sink."); return false; }
        Log.Write("Created LandMark's silent sink for EVE clients.");
        return true;
    }

    /// <summary>
    /// Points one EVE stream at LandMark's sink. By the sink's serial once the registry has it (WirePlumber then
    /// saves the target for every EVE client); by name until then. Both locks held.
    /// </summary>
    private void SetTarget(Node n)
    {
        if (_metadata == 0 || _sink == 0) return;
        var sink = _nodes.Values.FirstOrDefault(s => s.Name == SinkName && s.Serial.Length > 0);
        if (sink != null) MetadataSet(_metadata, n.Id, "target.object", "Spa:Id", sink.Serial);
        else MetadataSet(_metadata, n.Id, "target.object", null, SinkName);
    }

    /// <summary>
    /// Forgets where a stream was sent: WirePlumber plays it on the default and drops the saved target. -1 first,
    /// so the saved target is cleared even if the stream has no target.object of its own any more.
    /// </summary>
    private void ClearTarget(Node n)
    {
        if (_metadata == 0) return;
        MetadataSet(_metadata, n.Id, "target.object", "Spa:Id", "-1");
        MetadataSet(_metadata, n.Id, "target.object", null, null);
        MetadataSet(_metadata, n.Id, "target.node", null, null);
    }

    private IEnumerable<Node> StreamsOf(uint pid) => _nodes.Values.Where(n => n.Pid == pid && n.Class == "Stream/Output/Audio");

    private string? TargetOf(Node n) =>
        _meta.TryGetValue(n.Id, out var m) ? m.GetValueOrDefault("target.object") ?? m.GetValueOrDefault("target.node") : null;

    /// <summary>Whether a target names LandMark's sink (by name, or by the serial / id it has now).</summary>
    private bool IsOurs(string target)
    {
        if (target == SinkName) return true;
        var sink = _nodes.Values.FirstOrDefault(n => n.Name == SinkName);
        return sink != null && (target == sink.Serial || target == sink.Id.ToString());
    }

    public bool Route(uint pid)
    {
        if (!EnsureStarted()) return false;
        return Locked(() =>
        {
            if (!EnsureSink()) return false;
            _routed.Add(pid);
            foreach (var n in StreamsOf(pid)) SetTarget(n);
            return true;
        });
    }

    public void Unroute(uint pid)
    {
        if (!EnsureStarted()) return;
        Locked(() =>
        {
            _routed.Remove(pid);
            foreach (var n in StreamsOf(pid)) ClearTarget(n);
        });
    }

    public bool IsRouted(uint pid)
    {
        if (!EnsureStarted()) return false;
        lock (_gate) return StreamsOf(pid).Any(n => TargetOf(n) is { } t && IsOurs(t));
    }

    public string? RoutedElsewhere(uint pid)
    {
        if (!EnsureStarted()) return null;
        lock (_gate)
        {
            if (!_routed.Contains(pid)) return null;
            foreach (var n in StreamsOf(pid))
            {
                if (TargetOf(n) is not { } t || IsOurs(t)) continue;
                var dev = _nodes.Values.FirstOrDefault(s => s.Class == "Audio/Sink" && (s.Name == t || s.Serial == t || s.Id.ToString() == t));
                return dev == null ? "another output" : dev.Description.Length > 0 ? dev.Description : dev.Name;
            }
            return null;
        }
    }

    /// <summary>Client audio turned on: the silent sink is made now (routing makes it too).</summary>
    public void StartGuard()
    {
        if (EnsureStarted()) Locked(() => EnsureSink());
    }

    /// <summary>Client audio turned off: the silent sink goes away.</summary>
    public void StopGuard()
    {
        if (!_started) return;
        Locked(() =>
        {
            if (_sink == 0) return;
            pw_proxy_destroy(_sink);
            _sink = 0;
            Log.Write("Removed LandMark's silent sink.");
        });
    }

    // ───────────────────────────── Capture: one stream per client, from its own node ─────────────────────────────

    public IDisposable Capture(uint pid, Action<float[], int> samples)
    {
        if (!EnsureStarted()) throw new InvalidOperationException("PipeWire isn't available");
        var c = new ClientCapture(this, pid, samples);
        Locked(() => { _captures.Add(c); c.Retarget(); });
        return c;
    }

    private sealed class ClientCapture : IDisposable
    {
        private readonly LinuxClientAudio _owner;
        private readonly uint _pid;
        private readonly Action<float[], int> _samples;
        private Stream? _stream;
        private uint _target;
        private bool _waitLogged, _disposed;

        public ClientCapture(LinuxClientAudio owner, uint pid, Action<float[], int> samples)
        {
            _owner = owner;
            _pid = pid;
            _samples = samples;
        }

        /// <summary>Follows the client's newest stream (it may close one and open another). Both locks held.</summary>
        public void Retarget()
        {
            if (_disposed) return;
            var newest = _owner.StreamsOf(_pid).OrderByDescending(n => uint.TryParse(n.Serial, out var s) ? s : 0).FirstOrDefault();
            if (newest == null)
            {
                if (_stream != null && !_owner._nodes.ContainsKey(_target)) Close();
                if (!_waitLogged) Log.Write($"Client pid {_pid} hasn't opened audio yet; LandMark will capture it when it does.");
                _waitLogged = true;
                return;
            }
            if (_stream != null && _target == newest.Id) return;
            Close();
            _target = newest.Id;
            _stream = new Stream(_owner._core, false, newest.Serial, $"LandMark capture {_pid}", (buf, n) => _samples(buf, n), null);
            Log.Write($"Capturing client pid {_pid} (stream {newest.Serial}).");
        }

        private void Close()
        {
            _stream?.Dispose();
            _stream = null;
            _target = 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _owner.Locked(() =>
            {
                _disposed = true;
                _owner._captures.Remove(this);
                Close();
            });
        }
    }

    // ───────────────────────────── Playback ─────────────────────────────

    public IDisposable Play(string? deviceId, Action<float[], int> fill)
    {
        if (!EnsureStarted()) throw new InvalidOperationException("PipeWire isn't available");
        return Locked(() =>
        {
            if (deviceId != null && Sinks().All(n => n.Name != deviceId))
                throw new InvalidOperationException("The output isn't connected");
            var s = new Stream(_core, true, deviceId, "LandMark client audio", null, fill);
            var name = deviceId == null ? null : Sinks().FirstOrDefault(n => n.Name == deviceId) is { } d && d.Description.Length > 0 ? d.Description : deviceId;
            Log.Write($"Client audio plays on {name ?? "the default output"}.");
            return (IDisposable)new Player(this, s, deviceId);
        });
    }

    /// <summary>
    /// LandMark's playback stream, closed with PipeWire's lock held (it's disposed from the UI thread). On the
    /// default output WirePlumber moves it to a new default by itself; on a chosen device it stays put
    /// (node.dont-reconnect), so <see cref="DeviceId"/> is the chosen device or the current default.
    /// </summary>
    private sealed class Player(LinuxClientAudio owner, Stream stream, string? deviceId) : IAudioOutput
    {
        private bool _closed;

        public string? DeviceId => deviceId ?? owner._defaultSink;
        public bool Alive => !_closed && stream.State > 0;

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            owner.Locked(stream.Dispose);
        }
    }

    /// <summary>
    /// One pw_stream: capture (from a client's stream node) or playback (LandMark's mix), 48 kHz stereo float,
    /// 1024-frame latency (21 ms, the setting the probe measured without dropouts). Create and dispose with
    /// PipeWire's lock held; process runs on PipeWire's real-time thread.
    /// </summary>
    private sealed class Stream : IDisposable
    {
        private static readonly nint Events;
        private static readonly nint Format = StereoFloatFormat();

        private readonly bool _playback;
        private readonly Action<float[], int>? _capture;
        private readonly Action<float[], int>? _fill;
        private float[] _buf = new float[8192];
        /// <summary>pw_stream_state: -1 error, 0 unconnected, 1 connecting, 2 paused, 3 streaming.</summary>
        public volatile int State = 1;
        private nint _stream, _hook;
        private GCHandle _self;

        static Stream()
        {
            // pw_stream_events (version 2): destroy, state_changed, control_info, io_changed, param_changed,
            // add_buffer, remove_buffer, process, drained, command, trigger_done.
            Events = Alloc(8 + 8 * 11);
            *(uint*)Events = 2;
            *(nint*)(Events + 8 + 8 * 1) = (nint)(delegate* unmanaged<nint, int, int, nint, void>)&OnState;
            *(nint*)(Events + 8 + 8 * 7) = (nint)(delegate* unmanaged<nint, void>)&OnProcess;
        }

        public Stream(nint core, bool playback, string? target, string name, Action<float[], int>? capture, Action<float[], int>? fill)
        {
            _playback = playback;
            _capture = capture;
            _fill = fill;
            var props = playback
                ? "media.type=Audio media.category=Playback media.role=Game node.name=landmark-playback " +
                  "node.description=\"LandMark client audio\" node.latency=1024/48000"
                : "media.type=Audio media.category=Capture media.role=Game node.name=landmark-capture " +
                  "node.description=\"LandMark client capture\" node.latency=1024/48000 node.dont-reconnect=true";
            // A chosen output: WirePlumber would make a stream whose target is the current default follow the
            // default from then on (PulseAudio's rule), so changing the default moved LandMark off the chosen
            // device for a moment. dont-reconnect keeps it there; if the device goes away, the stream stops and
            // LandMark reopens on the default.
            if (target != null) props += $" target.object={target}" + (playback ? " node.dont-reconnect=true" : "");
            fixed (byte* n = Utf8(name)) _stream = pw_stream_new(core, n, Properties(props));
            if (_stream == 0) throw new InvalidOperationException("Couldn't create a PipeWire stream");
            _self = GCHandle.Alloc(this);
            _hook = Alloc(HookSize);
            pw_stream_add_listener(_stream, _hook, Events, GCHandle.ToIntPtr(_self));
            var parameters = stackalloc nint[1];
            parameters[0] = Format;
            int res = pw_stream_connect(_stream, playback ? DirectionOutput : DirectionInput, IdAny,
                FlagAutoconnect | FlagMapBuffers | FlagRtProcess, parameters, 1);
            if (res < 0)
            {
                Dispose();
                throw new InvalidOperationException($"Couldn't connect a PipeWire stream ({res})");
            }
        }

        [UnmanagedCallersOnly]
        private static void OnState(nint data, int old, int state, nint error)
        {
            try
            {
                if (state == -1) Log.Write($"PipeWire stream error: {Str(error)}");
                if (GCHandle.FromIntPtr(data).Target is not Stream s) return;
                s.State = state;
                // Playback that stops on its own (its device went away) counts as an output change, like Windows.
                if (s._playback && state <= 0 && old > 0) _instance?._outputsChanged?.Invoke();
            }
            catch { }
        }

        [UnmanagedCallersOnly]
        private static void OnProcess(nint data)
        {
            try { if (GCHandle.FromIntPtr(data).Target is Stream s) s.Process(); }
            catch (Exception ex) { Log.Write(ex); }
        }

        private void Process()
        {
            var b = pw_stream_dequeue_buffer(_stream);
            if (b == null) return;
            try
            {
                // struct spa_buffer: n_metas, n_datas, metas, datas (at 16).
                var spa = b->Buffer;
                if (spa == 0 || *(uint*)(spa + 4) == 0) return;
                var d = (SpaData*)*(nint*)(spa + 16);
                if (d->Data == 0) return;
                var chunk = (SpaChunk*)d->Chunk;
                if (_playback)
                {
                    int frames = (int)(d->MaxSize / 8);
                    if (b->Requested > 0) frames = (int)Math.Min((ulong)frames, b->Requested);
                    int n = frames * 2;
                    if (_buf.Length < n) _buf = new float[n];
                    _fill!(_buf, n);
                    new ReadOnlySpan<float>(_buf, 0, n).CopyTo(new Span<float>((void*)d->Data, n));
                    chunk->Offset = 0;
                    chunk->Stride = 8;
                    chunk->Size = (uint)(n * 4);
                }
                else
                {
                    uint offset = Math.Min(chunk->Offset, d->MaxSize);
                    uint size = Math.Min(chunk->Size, d->MaxSize - offset);
                    int n = (int)(size / 8) * 2;
                    if (n == 0) return;
                    if (_buf.Length < n) _buf = new float[n];
                    new ReadOnlySpan<float>((void*)(d->Data + (nint)offset), n).CopyTo(_buf);
                    _capture!(_buf, n);
                }
            }
            finally { pw_stream_queue_buffer(_stream, b); }
        }

        public void Dispose()
        {
            if (_stream == 0) return;
            RemoveHook(_hook);
            pw_stream_destroy(_stream);
            _stream = 0;
            Marshal.FreeHGlobal(_hook);
            _hook = 0;
            if (_self.IsAllocated) _self.Free();
        }
    }

    public void Dispose()
    {
        if (!_started) return;
        List<ClientCapture> captures;
        lock (_gate) captures = _captures.ToList();
        foreach (var c in captures) c.Dispose();
        StopGuard();
        pw_thread_loop_stop(_loop);
        pw_core_disconnect(_core);
        pw_context_destroy(_context);
        pw_thread_loop_destroy(_loop);
        _started = false;
    }
}
