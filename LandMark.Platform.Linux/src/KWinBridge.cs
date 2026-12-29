using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tmds.DBus.Protocol;

namespace LandMark.Platform.Linux;

/// <summary>What KWin last reported about a window that could be an EVE client.</summary>
internal sealed class KWindow
{
    public required string Id { get; init; }
    public uint Pid;
    public string Class = "";
    public string Title = "";
    public RectD Frame;
    public RectD Client;
    public bool Minimized;
    public bool FullScreen;
    public int MaximizeMode;
}

/// <summary>A rectangle in KWin's logical coordinates, which can be fractional when a display is scaled.</summary>
internal readonly record struct RectD(double X, double Y, double W, double H)
{
    public static RectD From(JsonNode? n) =>
        n is JsonArray a && a.Count == 4 ? new RectD((double)a[0]!, (double)a[1]!, (double)a[2]!, (double)a[3]!) : default;

    /// <summary>Whole numbers, keeping the edges where they are (so neighbors still touch).</summary>
    public Rectangle Round()
    {
        int l = (int)Math.Round(X), t = (int)Math.Round(Y);
        return new Rectangle(l, t, (int)Math.Round(X + W) - l, (int)Math.Round(Y + H) - t);
    }
}

internal sealed record KScreen(string Name, string Make, string Model, string Serial, RectD Bounds, RectD Work, double Scale);

/// <summary>
/// LandMark's link to KWin, the KDE Plasma window manager. On Wayland only the compositor can move other
/// apps' windows, and KWin offers that to scripts, not over D-Bus. So LandMark loads a KWin script
/// (kwin-bridge.js) and serves a small D-Bus object the script calls: it reports windows that could be
/// EVE clients as they change, and fetches LandMark's commands with a long poll ("Next"), which LandMark
/// answers as soon as it has one. A watchdog reloads the script if its polls stop (KWin restarted).
///
/// D-Bus calls arrive on the connection's own thread; state is guarded by a lock and events are passed
/// to the UI thread through the poster given to <see cref="Start"/>.
/// </summary>
internal sealed class KWinBridge : IDisposable
{
    private const string ScriptName = "landmark-bridge";
    private const string BridgePath = "/LandMark";

    /// <summary>Answer an idle poll after this long, well inside D-Bus's 25 s call timeout.</summary>
    private static readonly TimeSpan PollIdle = TimeSpan.FromSeconds(15);

    /// <summary>Reload the script when it hasn't polled for this long.</summary>
    private static readonly TimeSpan PollLost = TimeSpan.FromSeconds(35);

    private static KWinBridge? _shared;
    private static readonly object SharedLock = new();

    /// <summary>The one bridge, shared by the window platform and the shell. Started on first use.</summary>
    public static KWinBridge Shared
    {
        get { lock (SharedLock) return _shared ??= new KWinBridge(); }
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, KWindow> _windows = new();
    private List<KScreen> _screens = new();
    private uint _activePid;
    private (double X, double Y) _cursor;

    private readonly List<JsonObject> _queue = new();
    /// <summary>The script's open poll. Kept undisposed until answered, or the library answers it with an error.</summary>
    private MethodContext? _pendingPoll;
    private DateTime _pendingSince;
    private DateTime _lastPoll = DateTime.UtcNow;
    private int _nextQuery;
    private readonly Dictionary<string, TaskCompletionSource<JsonNode?>> _queries = new();
    private readonly TaskCompletionSource _hello = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private DBusConnection? _conn;
    private Timer? _timer;
    private Action<Action> _post = a => a();
    private bool _started;
    private volatile bool _disposed;
    private string? _scriptPath;

    /// <summary>A window was reported or changed (old state, or null when new), on the UI thread.</summary>
    public event Action<KWindow?, KWindow>? WindowChanged;

    /// <summary>A reported window closed, or stopped looking like a possible client, on the UI thread.</summary>
    public event Action<KWindow>? WindowGone;

    /// <summary>The displays changed, on the UI thread.</summary>
    public event Action? ScreensChanged;

    /// <summary>The script was loaded again and has forgotten everything it was told, on the UI thread.</summary>
    public event Action? Reloaded;

    /// <summary>True once KWin answered.</summary>
    public bool Connected { get; private set; }

    /// <summary>Connects to D-Bus, loads the script, and waits briefly for its first report. Safe to call again.</summary>
    public void Start(Action<Action> post)
    {
        lock (_lock)
        {
            if (_started) return;
            _started = true;
            _post = post;
        }
        try
        {
            Task.Run(ConnectAndLoadAsync).GetAwaiter().GetResult();
            if (!_hello.Task.Wait(TimeSpan.FromSeconds(3)))
                Log.Write("KWin bridge: the script hasn't reported yet. Is this a KDE Plasma session?");
        }
        catch (Exception ex)
        {
            Log.Write("KWin bridge: couldn't start. LandMark needs KDE Plasma 6 to move windows on Linux.");
            Log.Write(ex);
        }
        _timer = new Timer(_ => Watchdog(), null, 1000, 1000);
    }

    // ───────────────────────────── Reading ─────────────────────────────

    public List<KWindow> Windows()
    {
        lock (_lock) return _windows.Values.ToList();
    }

    public KWindow? Window(string id)
    {
        lock (_lock) return _windows.GetValueOrDefault(id);
    }

    public List<KScreen> Screens()
    {
        lock (_lock) return _screens.ToList();
    }

    public uint ActivePid
    {
        get { lock (_lock) return _activePid; }
    }

    // ───────────────────────────── Commands ─────────────────────────────

    /// <summary>
    /// Queues a command for the script. With <paramref name="replaceOp"/>, an unsent command of that op is dropped first,
    /// if nothing it would have done is lost (<see cref="FocusCommands.Replaces"/>).
    /// </summary>
    public void Send(JsonObject command, bool replaceOp = false)
    {
        lock (_lock)
        {
            if (replaceOp)
            {
                string op = (string)command["op"]!;
                _queue.RemoveAll(c => (string?)c["op"] == op && c["q"] == null && FocusCommands.Replaces(command, c));
            }
            _queue.Add(command);
            FlushLocked();
        }
    }

    /// <summary>Sends a command that answers with a result, and waits for it (null on timeout).</summary>
    public JsonNode? Query(JsonObject command) => Task.Run(() => QueryAsync(command)).Result;

    private async Task<JsonNode?> QueryAsync(JsonObject command, int timeoutMs = 400)
    {
        if (!Connected || _disposed) return null;
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        string q;
        lock (_lock)
        {
            q = (++_nextQuery).ToString();
            _queries[q] = tcs;
        }
        command["q"] = q;
        Send(command);
        try { return await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false); }
        catch (TimeoutException) { return null; }
        finally { lock (_lock) _queries.Remove(q); }
    }

    /// <summary>Reads the whole state again (windows, screens, focus, pointer). False if KWin didn't answer.</summary>
    public bool Refresh() => Refreshed(Query(new JsonObject { ["op"] = "state" }));

    private bool Refreshed(JsonNode? answer)
    {
        if (answer is not JsonObject r || r["state"] is not JsonObject s) return false;
        ApplyState(s, fromHello: false);
        return true;
    }

    public (double X, double Y)? Cursor()
    {
        if (!Refresh()) return null;
        lock (_lock) return _cursor;
    }

    /// <summary><see cref="Cursor"/> without waiting for KWin. <paramref name="then"/> runs on the UI thread.</summary>
    public void CursorSoon(Action<(double X, double Y)?> then)
    {
        _ = QueryAsync(new JsonObject { ["op"] = "state" }).ContinueWith(t => _post(() =>
        {
            (double X, double Y)? at = null;
            if (t.IsCompletedSuccessfully && Refreshed(t.Result))
                lock (_lock) at = _cursor;
            then(at);
        }), TaskScheduler.Default);
    }

    private void FlushLocked()
    {
        if (_pendingPoll is not { } poll || _queue.Count == 0) return;
        var json = new JsonArray(_queue.Select(c => (JsonNode)c).ToArray()).ToJsonString();
        _queue.Clear();
        _pendingPoll = null;
        Answer(poll, json);
    }

    private static void Answer(MethodContext poll, string value)
    {
        try
        {
            using (var w = poll.CreateReplyWriter("s"))
            {
                w.WriteString(value);
                poll.Reply(w.CreateMessage());
            }
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
        finally
        {
            poll.Dispose();
        }
    }

    // ───────────────────────────── D-Bus ─────────────────────────────

    private async Task ConnectAndLoadAsync()
    {
        var conn = new DBusConnection(DBusAddress.Session!);
        await conn.ConnectAsync().ConfigureAwait(false);
        conn.AddMethodHandler(new Handler(this));
        _conn = conn;
        await LoadScriptAsync().ConfigureAwait(false);
    }

    private async Task LoadScriptAsync()
    {
        var conn = _conn!;
        string script;
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("kwin-bridge.js")!)
        using (var r = new StreamReader(s))
            script = (await r.ReadToEndAsync().ConfigureAwait(false)).Replace("%SERVICE%", conn.UniqueName);

        string dir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } rt ? rt : Path.GetTempPath();
        _scriptPath = Path.Combine(dir, "landmark-kwin-bridge.js");
        await File.WriteAllTextAsync(_scriptPath, script).ConfigureAwait(false);

        // A copy left behind by an earlier run (or a crash) still polls a connection that's gone.
        await CallKWinAsync("/Scripting", "org.kde.kwin.Scripting", "unloadScript", ScriptName).ConfigureAwait(false);
        int id = await CallKWinIntAsync("/Scripting", "org.kde.kwin.Scripting", "loadScript", _scriptPath, ScriptName).ConfigureAwait(false);
        if (id < 0) throw new InvalidOperationException($"KWin refused to load {_scriptPath}.");
        lock (_lock) _lastPoll = DateTime.UtcNow;
        await CallKWinAsync($"/Scripting/Script{id}", "org.kde.kwin.Script", "run").ConfigureAwait(false);
        Log.Write($"KWin bridge: script loaded (id {id}).");
    }

    private MessageBuffer KWinCall(string path, string iface, string member, string[] args)
    {
        using var w = _conn!.GetMessageWriter();
        w.WriteMethodCallHeader("org.kde.KWin", path, iface, member, args.Length == 0 ? null : new string('s', args.Length), MessageFlags.None);
        foreach (var a in args) w.WriteString(a);
        return w.CreateMessage();
    }

    private Task CallKWinAsync(string path, string iface, string member, params string[] args) =>
        _conn!.CallMethodAsync(KWinCall(path, iface, member, args));

    private Task<int> CallKWinIntAsync(string path, string iface, string member, params string[] args) =>
        _conn!.CallMethodAsync(KWinCall(path, iface, member, args), (Message m, object? _) => m.GetBodyReader().ReadInt32(), null);

    private sealed class Handler(KWinBridge owner) : IPathMethodHandler
    {
        public string Path => BridgePath;
        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            var req = context.Request;
            string member = req.MemberAsString ?? "";
            try
            {
                if (member == "Next")
                {
                    // Answered later, when there's a command (or after a while with none).
                    context.DisposesAsynchronously = true;
                    owner.OnPoll(context);
                    return ValueTask.CompletedTask;
                }
                string arg = req.SignatureAsString == "s" ? req.GetBodyReader().ReadString() : "";
                owner.OnMessage(member, arg);
            }
            catch (Exception ex)
            {
                Log.Write(ex);
            }
            if (!context.NoReplyExpected)
            {
                using var w = context.CreateReplyWriter(null!);
                context.Reply(w.CreateMessage());
            }
            return ValueTask.CompletedTask;
        }
    }

    private void OnPoll(MethodContext poll)
    {
        lock (_lock)
        {
            _lastPoll = DateTime.UtcNow;
            if (_pendingPoll is { } stale) Answer(stale, "[]");
            _pendingPoll = poll;
            _pendingSince = DateTime.UtcNow;
            FlushLocked();
        }
    }

    private void Watchdog()
    {
        if (_disposed) return;
        bool reload = false;
        lock (_lock)
        {
            if (_pendingPoll is { } p && DateTime.UtcNow - _pendingSince > PollIdle)
            {
                _pendingPoll = null;
                Answer(p, "[]");
            }
            if (_pendingPoll == null && DateTime.UtcNow - _lastPoll > PollLost && _conn != null)
            {
                _lastPoll = DateTime.UtcNow;
                reload = true;
            }
        }
        if (reload)
        {
            Log.Write("KWin bridge: the script stopped answering; loading it again.");
            _ = Task.Run(async () =>
            {
                try { await LoadScriptAsync().ConfigureAwait(false); }
                catch (Exception ex) { Log.Write(ex); }
            });
        }
    }

    // ───────────────────────────── Reports from the script ─────────────────────────────

    private void OnMessage(string member, string arg)
    {
        switch (member)
        {
            case "Hello":
                ApplyState(JsonNode.Parse(arg) as JsonObject, fromHello: true);
                break;
            case "Window":
                if (JsonNode.Parse(arg) is JsonObject o) ApplyWindow(o);
                break;
            case "Gone":
            {
                string id = JsonSerializer.Deserialize<string>(arg) ?? "";
                KWindow? old;
                lock (_lock)
                {
                    if (_windows.Remove(id, out old)) { }
                }
                if (old != null) _post(() => WindowGone?.Invoke(old));
                break;
            }
            case "Active":
                lock (_lock) _activePid = JsonSerializer.Deserialize<uint>(arg);
                break;
            case "Screens":
                lock (_lock) _screens = ParseScreens(JsonNode.Parse(arg) as JsonArray);
                _post(() => ScreensChanged?.Invoke());
                break;
            case "Result":
                if (JsonNode.Parse(arg) is JsonObject r && (string?)r["q"] is { } q)
                {
                    TaskCompletionSource<JsonNode?>? tcs;
                    lock (_lock) _queries.TryGetValue(q, out tcs);
                    tcs?.TrySetResult(r);
                }
                break;
            case "Log":
                Log.Write("KWin bridge: " + JsonSerializer.Deserialize<string>(arg));
                break;
        }
    }

    private void ApplyState(JsonObject? s, bool fromHello)
    {
        if (s == null) return;
        var screens = ParseScreens(s["screens"] as JsonArray);
        bool screensChanged;
        lock (_lock)
        {
            screensChanged = !screens.SequenceEqual(_screens);
            _screens = screens;
            _activePid = (uint?)s["active"] ?? 0;
            if (s["cursor"] is JsonArray c && c.Count == 2) _cursor = ((double)c[0]!, (double)c[1]!);
        }
        if (s["windows"] is JsonArray ws)
        {
            var seen = new HashSet<string>();
            foreach (var w in ws.OfType<JsonObject>()) seen.Add(ApplyWindow(w));
            if (fromHello)
            {
                // A reloaded script reports what's open now; anything else closed meanwhile.
                List<KWindow> gone;
                lock (_lock)
                {
                    gone = _windows.Values.Where(w => !seen.Contains(w.Id)).ToList();
                    foreach (var g in gone) _windows.Remove(g.Id);
                }
                foreach (var g in gone) _post(() => WindowGone?.Invoke(g));
            }
        }
        if (fromHello)
        {
            bool again = Connected;
            Connected = true;
            _hello.TrySetResult();
            if (again) _post(() => Reloaded?.Invoke());
        }
        if (screensChanged && !fromHello) _post(() => ScreensChanged?.Invoke());
    }

    private string ApplyWindow(JsonObject o)
    {
        var w = new KWindow
        {
            Id = (string)o["id"]!,
            Pid = (uint?)o["pid"] ?? 0,
            Class = (string?)o["cls"] ?? "",
            Title = (string?)o["title"] ?? "",
            Frame = RectD.From(o["frame"]),
            Client = RectD.From(o["client"]),
            Minimized = (bool?)o["min"] ?? false,
            FullScreen = (bool?)o["full"] ?? false,
            MaximizeMode = (int?)o["max"] ?? 0,
        };
        KWindow? old;
        lock (_lock)
        {
            _windows.TryGetValue(w.Id, out old);
            _windows[w.Id] = w;
        }
        _post(() => WindowChanged?.Invoke(old, w));
        return w.Id;
    }

    private static List<KScreen> ParseScreens(JsonArray? a) =>
        a?.OfType<JsonObject>().Select(o => new KScreen(
            (string?)o["name"] ?? "", (string?)o["make"] ?? "", (string?)o["model"] ?? "", (string?)o["serial"] ?? "",
            RectD.From(o["bounds"]), RectD.From(o["work"]), (double?)o["scale"] ?? 1)).ToList() ?? new();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Dispose();
        try
        {
            if (_conn != null)
            {
                CallKWinAsync("/Scripting", "org.kde.kwin.Scripting", "unloadScript", ScriptName).Wait(1000);
                _conn.Dispose();
            }
            if (_scriptPath != null) File.Delete(_scriptPath);
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }
}
