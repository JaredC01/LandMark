using System.Diagnostics;
using Tmds.DBus.Protocol;

namespace LandMark.Platform.Linux;

/// <summary>
/// OS services on Linux (KDE Plasma): display changes from KWin, global hotkeys through KDE's KGlobalAccel,
/// freedesktop notifications, start at login with an XDG autostart entry, and folders opened with xdg-open.
/// Events are raised on the UI thread through the <c>post</c> action.
/// </summary>
public sealed class LinuxShell : IAppShell
{
    private readonly KWinBridge _bridge = KWinBridge.Shared;
    private readonly Action<Action> _post;
    private readonly SessionBus _bus;
    private readonly GlobalHotkeys _hotkeys;
    private readonly DesktopNotifications _notifications;

    public event Action? DisplaysChanged;
    public event Action? WorkAreaChanged;
    public event Action<HotkeyId>? HotkeyPressed;
    public event Action<string?>? NotificationActivated;

    public LinuxShell(Action<Action> post)
    {
        _post = post;
        _bus = new SessionBus();
        _hotkeys = new GlobalHotkeys(_bus, a => _post(() => HotkeyPressed?.Invoke(a)));
        _notifications = new DesktopNotifications(_bus, c => _post(() => NotificationActivated?.Invoke(c)));
    }

    public void Start()
    {
        // KWin reports a display change with the new work areas, so both events follow it.
        _bridge.ScreensChanged += OnScreensChanged;
        _notifications.Start();
        _hotkeys.ReleaseAll();
    }

    private void OnScreensChanged()
    {
        DisplaysChanged?.Invoke();
        WorkAreaChanged?.Invoke();
    }

    // ───────────────────────────── Start at login ─────────────────────────────

    public string StartAtLoginLabel => "Start at login";

    /// <summary>An XDG autostart entry (~/.config/autostart/landmark.desktop) that starts LandMark in the tray.</summary>
    public void SetStartAtLogin(bool enabled)
    {
        try
        {
            string config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } c
                ? c : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            string file = Path.Combine(config, "autostart", "landmark.desktop");
            if (!enabled || Environment.ProcessPath is not { } path)
            {
                if (File.Exists(file)) File.Delete(file);
                return;
            }
            string entry =
                "[Desktop Entry]\n" +
                "Type=Application\n" +
                "Name=LandMark\n" +
                "Comment=Places your EVE clients on your monitors\n" +
                $"Exec={DesktopExecQuote(path)} --tray\n" +
                "Terminal=false\n" +
                "X-GNOME-Autostart-enabled=true\n";
            if (File.Exists(file) && File.ReadAllText(file) == entry) return;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, entry);
        }
        catch (Exception ex)
        {
            Log.Write("Start at login: " + ex.Message);
        }
    }

    /// <summary>Quotes a path for a .desktop Exec line (backslash, double quote, backtick and dollar are escaped).</summary>
    private static string DesktopExecQuote(string path)
    {
        var escaped = path.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("`", "\\`").Replace("$", "\\$");
        // A percent sign starts a field code; %% is a literal one.
        return "\"" + escaped.Replace("%", "%%") + "\"";
    }

    /// <summary>
    /// The install script's "Start LandMark when you log in?" answer (~/.config/LandMark/installer-start-at-login,
    /// 1 or 0), read once and deleted, like the Windows setup's handoff. LandMark rewrites its login entry from
    /// its own setting at every start, so the answer has to reach the setting.
    /// </summary>
    public bool? TakeInstallerStartChoice()
    {
        try
        {
            string config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } c
                ? c : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            string file = Path.Combine(config, "LandMark", "installer-start-at-login");
            if (!File.Exists(file)) return null;
            string answer = File.ReadAllText(file).Trim();
            File.Delete(file);
            return answer == "1" ? true : answer == "0" ? false : null;
        }
        catch (Exception ex)
        {
            Log.Write("Install script's start-at-login answer: " + ex.Message);
            return null;
        }
    }

    // ───────────────────────────── Hotkeys and notifications ─────────────────────────────

    public bool SetHotkey(HotkeyId id, HotkeySetting? hotkey, string name) => _hotkeys.Set(id, hotkey, name);

    public void SuspendHotkeys() => _hotkeys.SuspendAll();

    public bool Notify(string title, string text, string? assignCharacter = null) => _notifications.Show(title, text, assignCharacter);

    public void ClearNotifications() => _notifications.CloseAll();

    // ───────────────────────────── Other ─────────────────────────────

    public void OpenFolder(string path)
    {
        try { Process.Start(new ProcessStartInfo("xdg-open", path) { UseShellExecute = false })?.Dispose(); }
        catch (Exception ex) { Log.Write("Couldn't open " + path + ": " + ex.Message); }
    }

    /// <summary>KWin scripts need no permission.</summary>
    public bool HasWindowAccess(bool prompt) => true;

    public void OpenWindowAccessSettings() { }

    public void OpenDockSettings() { }

    public void SetShownInDock(bool shown) { }

    public void Dispose()
    {
        _bridge.ScreensChanged -= OnScreensChanged;
        _hotkeys.Dispose();
        _bus.Dispose();
    }
}

/// <summary>A lazily connected session-bus connection shared by the shell's services.</summary>
internal sealed class SessionBus : IDisposable
{
    private readonly object _lock = new();
    private Task<DBusConnection>? _connect;

    public Task<DBusConnection> GetAsync()
    {
        lock (_lock)
        {
            if (_connect is { IsFaulted: false, IsCanceled: false }) return _connect;
            return _connect = ConnectAsync();
        }
    }

    private static async Task<DBusConnection> ConnectAsync()
    {
        var conn = new DBusConnection(DBusAddress.Session ?? throw new InvalidOperationException("No session bus."));
        await conn.ConnectAsync().ConfigureAwait(false);
        return conn;
    }

    /// <summary>Runs a bus call synchronously with a timeout; null (logged) if it fails or takes too long.</summary>
    public T? Run<T>(Func<DBusConnection, Task<T>> call, string what, int timeoutMs = 2000)
    {
        try
        {
            var task = Task.Run(async () => await call(await GetAsync().ConfigureAwait(false)).ConfigureAwait(false));
            if (task.Wait(timeoutMs)) return task.Result;
            Log.Write(what + ": no answer from the session bus.");
        }
        catch (Exception ex)
        {
            Log.Write(what + ": " + (ex is AggregateException { InnerException: { } inner } ? inner.Message : ex.Message));
        }
        return default;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_connect is { IsCompletedSuccessfully: true }) _connect.Result.Dispose();
            _connect = null;
        }
    }
}
