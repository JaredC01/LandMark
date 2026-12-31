#if DEBUG
using System.Drawing;
using LandMark.Platform;

namespace LandMark.Demo;

/// <summary>
/// Developer-only demo mode (<c>LandMark --demo</c>, Debug builds only) for README screenshots. It runs beside a real
/// LandMark without touching it: its own settings folder (rebuilt from <see cref="DemoData"/> each start), its own
/// single-instance lock and command pipe, a pretend window layer (<see cref="DemoPlatform"/>: three generic monitors
/// and generic characters, never the real EVE windows), a shell that changes nothing on the system (no Start with
/// Windows, no hotkeys, no notifications), and pretend client audio. Screenshots are taken with the usual pipe
/// commands (snapshot, settings) on the demo pipe, plus <c>demo-combat</c> for a combat alert on a stand-in client.
/// </summary>
internal static class DemoMode
{
    public static bool Active { get; private set; }
    /// <summary>Light or Dark from --demo-appearance=…, for test scripts; System otherwise.</summary>
    public static AppearanceMode Appearance { get; private set; } = AppearanceMode.System;

    /// <summary>Turns demo mode on if the arguments ask for it. Call before anything reads settings or the pipe.</summary>
    public static bool Start(string[] args)
    {
        if (!args.Any(a => a.Equals("--demo", StringComparison.OrdinalIgnoreCase))) return false;
        Active = true;
        var look = args.FirstOrDefault(a => a.StartsWith("--demo-appearance=", StringComparison.OrdinalIgnoreCase));
        var wanted = look?[(look.IndexOf('=') + 1)..];
        if (wanted != null && !int.TryParse(wanted, out _) && Enum.TryParse<AppearanceMode>(wanted, true, out var mode) && Enum.IsDefined(mode))
            Appearance = mode;
        var folder = Path.Combine(Path.GetTempPath(), "LandMark-Debug-Demo");
        Directory.CreateDirectory(folder);
        SettingsStore.UseFolder(folder);
        CommandChannel.PipeSuffix = ".Debug.Demo";
        // Never read the real EVE game logs: an empty folder of the demo's own.
        var logs = Path.Combine(folder, "Gamelogs");
        Directory.CreateDirectory(logs);
        LandMark.Combat.GameLogReader.FolderOverride = logs;
        return true;
    }
}

/// <summary>A shell that leaves the system alone: no Start with Windows / login item, hotkeys or notifications.</summary>
internal sealed class DemoShell : IAppShell
{
    public event Action? DisplaysChanged { add { } remove { } }
    public event Action? WorkAreaChanged { add { } remove { } }
    public event Action<HotkeyId>? HotkeyPressed { add { } remove { } }
    public event Action<string?>? NotificationActivated { add { } remove { } }
    public void Start() { }
    public string StartAtLoginLabel => PlatformFactory.IsMac ? "Open at login" : PlatformFactory.IsLinux ? "Start at login" : "Start with Windows";
    public void SetStartAtLogin(bool enabled) { }
    public bool? TakeInstallerStartChoice() => null;
    public bool SetHotkey(HotkeyId id, HotkeySetting? hotkey, string name) => true;
    public void SuspendHotkeys() { }
    public bool Notify(string title, string text, string? assignCharacter = null) => true;
    public void ClearNotifications() { }
    public void OpenFolder(string path) { }
    public bool HasWindowAccess(bool prompt) => true;
    public void OpenWindowAccessSettings() { }
    public void OpenDockSettings() { }
    public void SetShownInDock(bool shown) { }
    public void Dispose() { }
}

/// <summary>Pretend client audio: ready, every client "routed", silent capture and playback.</summary>
internal sealed class DemoAudio : IClientAudioPlatform
{
    private sealed class Nothing : IDisposable { public void Dispose() { } }
    public AudioSetup CheckSetup() => AudioSetup.Ready;
    public string SetupNote => "";
    public IReadOnlyList<AudioDevice> OutputDevices() => [new("demo", "Speakers")];
    public string DefaultOutputName() => "Speakers";
    public string? DefaultOutputId() => null;
    public bool Route(uint pid) => true;
    public void Unroute(uint pid) { }
    public bool IsRouted(uint pid) => true;
    public string? RoutedElsewhere(uint pid) => null;
    public IDisposable Capture(uint pid, Action<float[], int> samples) => new Nothing();
    public event Action? OutputsChanged { add { } remove { } }
    public IDisposable Play(string? deviceId, Action<float[], int> fill) => new Nothing();
    public void StartGuard() { }
    public void StopGuard() { }
    public void Dispose() { }
}

/// <summary>
/// Pretend EVE clients on three generic 2560 × 1440 monitors (left, primary in the middle, right). Moving, showing and
/// hiding only change these records; nothing on the real screen moves.
/// </summary>
internal sealed class DemoPlatform : IWindowPlatform
{
    private sealed class Client
    {
        public required string Name;
        public required uint Pid;
        public ClientMode Mode = ClientMode.FixedWindow;
        public bool Minimized;
        public Rectangle Rect;
    }

    private readonly Dictionary<nint, Client> _clients = new();
    private readonly List<MonitorInfo> _monitors;
    private uint _focusedPid;
    private static bool Mac => PlatformFactory.IsMac;

    public DemoPlatform()
    {
        // Windows: a 48 px taskbar on each monitor. Mac: a 30 pt menu bar (and the Dock on the primary).
        MonitorInfo Mon(string id, int x, bool primary) => new()
        {
            Id = id,
            DeviceName = id,
            Model = "Monitor",
            Bounds = new Rectangle(x, 0, 2560, 1440),
            WorkArea = Mac ? new Rectangle(x, 30, 2560, primary ? 1340 : 1410) : new Rectangle(x, 0, 2560, 1392),
            Primary = primary,
        };
        _monitors = [Mon(DemoData.Left, -2560, false), Mon(DemoData.Middle, 0, true), Mon(DemoData.Right, 2560, false)];

        uint pid = 41000;
        nint handle = 0x5000;
        foreach (var (name, mode, minimized, monitor, zone) in DemoData.Running)
        {
            var mon = _monitors.First(m => m.Id == monitor);
            var area = Mac || mode == ClientMode.Windowed ? mon.WorkArea : mon.Bounds;
            _clients[handle] = new Client
            {
                Name = name,
                Pid = pid,
                Mode = mode,
                Minimized = minimized,
                Rect = Mac && mode == ClientMode.FixedWindow ? mon.Bounds : Engine.ZoneRect(area, zone),
            };
            if (name == DemoData.Focused) _focusedPid = pid;
            handle += 0x10;
            pid++;
        }
    }

    public event Action<nint, WindowEvent>? WindowChanged { add { } remove { } }
    public void StartEvents() { }
    public bool FixedWindowFillsDisplay => Mac;
    public bool CoveredClientsKeepDrawing => !Mac;

    /// <summary>Full screen is composited here: an overlay over it costs nothing.</summary>
    public bool CoveringEndsFullscreen => false;

    public Rectangle? ExclusiveFullscreenArea() => null;
    public ClientMode? TaskbarSettingMode => Mac ? null : ClientMode.FixedWindow;
    public List<MonitorInfo> GetMonitors() => _monitors.Select(m => new MonitorInfo
    {
        Id = m.Id, DeviceName = m.DeviceName, Model = m.Model, Bounds = m.Bounds, WorkArea = m.WorkArea, Primary = m.Primary,
    }).ToList();
    public IReadOnlyList<nint> CandidateWindows() => _clients.Keys.ToList();
    public bool IsCandidate(nint window) => _clients.ContainsKey(window);
    public bool Exists(nint window) => _clients.ContainsKey(window);
    public uint ProcessId(nint window) => _clients.TryGetValue(window, out var c) ? c.Pid : 0;
    public string Title(nint window) => _clients.TryGetValue(window, out var c) ? "EVE - " + c.Name : "";
    public bool IsMinimized(nint window) => _clients.TryGetValue(window, out var c) && c.Minimized;
    public bool IsMaximized(nint window) => false;
    public Rectangle GetRect(nint window) => _clients.TryGetValue(window, out var c) ? c.Rect : Rectangle.Empty;
    public Rectangle? GetVisibleRect(nint window) => _clients.TryGetValue(window, out var c) ? c.Rect : null;
    public int TitleBarHeight(nint window) => 0;
    public string GameLogFolder() => LandMark.Combat.GameLogReader.FolderOverride ?? "";
    public ClientMode DetectMode(nint window) => _clients.TryGetValue(window, out var c) ? c.Mode : ClientMode.Unknown;

    public MoveOutcome SetRect(nint window, Rectangle raw)
    {
        if (!_clients.TryGetValue(window, out var c)) return MoveOutcome.Failed;
        c.Rect = raw;
        return MoveOutcome.Moved;
    }

    public void NotifyMoveFinished(nint window) { }
    public void Unmaximize(nint window) { }

    public Rectangle? GetRestoreRect(nint window, out bool restoresMaximized)
    {
        restoresMaximized = false;
        return _clients.TryGetValue(window, out var c) ? c.Rect : null;
    }

    public bool SetRestoreRect(nint window, Rectangle raw) => SetRect(window, raw) == MoveOutcome.Moved;
    public void Minimize(nint window, ClientMode mode) { if (_clients.TryGetValue(window, out var c)) c.Minimized = true; }
    public void Restore(nint window) { if (_clients.TryGetValue(window, out var c)) c.Minimized = false; }
    public void Raise(nint window) { }
    // Pretend focus follows LandMark's own focus calls, as a real window would.
    public bool Focus(nint window)
    {
        if (_clients.TryGetValue(window, out var c)) _focusedPid = c.Pid;
        return true;
    }
    public void FocusSoon(nint window, IReadOnlyList<nint> alongside)
    {
        foreach (var w in alongside.Append(window)) Restore(w);
        Focus(window);
    }
    public void CancelFocusSoon(IReadOnlyCollection<nint> windows) { }
    public void RestoreBehind(nint window, nint front) => Restore(window);

    /// <summary>Puts pretend focus in a demo character's client (pipe command demo-focus).</summary>
    public bool FocusCharacter(string name)
    {
        var hit = _clients.Values.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        if (hit == null) return false;
        _focusedPid = hit.Pid;
        return true;
    }
    public void RequestClose(nint window) { }
    public IReadOnlyList<CoveringWindow> WindowsAbove(nint window) => [];
    public string Describe(nint window) => Title(window);
    public uint ForegroundProcessId() => _focusedPid;
    public Point? CursorPosition() => _cursor;
    private Point? _cursor;

    /// <summary>Puts the pretend mouse pointer at "x,y" (pipe command demo-pointer), or removes it ("none"); "none-focus" also clears focus.</summary>
    public string SetPointer(string text)
    {
        if (text.StartsWith("none", StringComparison.OrdinalIgnoreCase))
        {
            _cursor = null;
            if (text.EndsWith("focus", StringComparison.OrdinalIgnoreCase)) _focusedPid = 0;
            return "Pointer removed.";
        }
        var p = text.Split(',');
        if (p.Length != 2 || !int.TryParse(p[0], out var x) || !int.TryParse(p[1], out var y)) return "Use \"x,y\".";
        _cursor = new Point(x, y);
        _focusedPid = 0;
        return $"Pointer at {x},{y}; no client focused.";
    }
    public bool? IsEveProcess(uint pid) => _clients.Values.Any(c => c.Pid == pid);
    public void PrepareOverlay(nint overlay) { }
    public void PlaceOverlay(nint overlay, Rectangle rect) { }
    public void SetOverlayShown(nint overlay, bool shown) { }
    public void PrepareCover(nint cover) { }
    public void ShowOverlayWithFocus(nint client, OverlayChange change) { }
    public void Dispose() { }
}
#endif
