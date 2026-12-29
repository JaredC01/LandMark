using System.Runtime.InteropServices;
using Microsoft.Toolkit.Uwp.Notifications;
using Microsoft.Win32;

namespace LandMark.Platform.Windows;

/// <summary>
/// LandMark's Windows OS services: a hidden top-level window that receives display changes, work-area
/// changes and the hotkey; the "Start with Windows" Run key; the installer handoff; and toast notifications.
/// (These lived in the WinForms app's TrayApp.cs as HostWindow, StartupManager and Notifier.)
/// </summary>
public sealed class WindowsShell : IAppShell
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "LandMark";
    private const string ClassName = "LandMark.Host";

    private readonly WndProc _wndProc;
    private IntPtr _hwnd;
    private SynchronizationContext? _ui;

    public event Action? DisplaysChanged;
    public event Action? WorkAreaChanged;
    public event Action<HotkeyId>? HotkeyPressed;
    public event Action<string?>? NotificationActivated;

    public WindowsShell()
    {
        _wndProc = HostProc;
    }

    public string StartAtLoginLabel => "Start with Windows";

    // ───────────────────────────── Hidden host window ─────────────────────────────

    public void Start()
    {
        _ui = SynchronizationContext.Current;
        if (_hwnd != IntPtr.Zero) return;
        var hInstance = GetModuleHandle(null);
        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = ClassName,
        };
        RegisterClassEx(ref wc);
        // A hidden top-level window (not message-only), so it receives broadcasts like WM_DISPLAYCHANGE.
        _hwnd = CreateWindowEx(0, ClassName, "LandMark host", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) Log.Write($"Couldn't create LandMark's host window (error {Marshal.GetLastWin32Error()}).");

        try
        {
            ToastNotificationManagerCompat.OnActivated += toastArgs =>
            {
                var args = ToastArguments.Parse(toastArgs.Argument);
                string? name = args.TryGetValue("action", out var action) && action == "assign" && args.TryGetValue("char", out var c) ? c : null;
                Post(() => NotificationActivated?.Invoke(name));
            };
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }

    private void Post(Action action)
    {
        if (_ui != null) _ui.Post(_ => action(), null);
        else action();
    }

    private IntPtr HostProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            switch (msg)
            {
                case (uint)Native.WM_DISPLAYCHANGE:
                    DisplaysChanged?.Invoke();
                    break;
                case (uint)Native.WM_SETTINGCHANGE when (int)(long)wParam == Native.SPI_SETWORKAREA:
                    WorkAreaChanged?.Invoke();
                    break;
                case (uint)Native.WM_HOTKEY:
                    // wParam is the ID it was registered with, which is the HotkeyId's number.
                    if (_hotkeys.Contains((int)(long)wParam)) HotkeyPressed?.Invoke(new HotkeyId((int)(long)wParam));
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    // ───────────────────────────── Start with Windows ─────────────────────────────

    public void SetStartAtLogin(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled && Environment.ProcessPath is { } path)
                key.SetValue(RunValue, $"\"{path}\" --tray");
            else
                key.DeleteValue(RunValue, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }

    /// <summary>Setup records the "Start with Windows" choice for LandMark to pick up once.</summary>
    public bool? TakeInstallerStartChoice()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\LandMark", writable: true);
            if (key?.GetValue("InstallerStartWithWindows") is int choice)
            {
                key.DeleteValue("InstallerStartWithWindows", throwOnMissingValue: false);
                return choice != 0;
            }
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
        return null;
    }

    // ───────────────────────────── Hotkey ─────────────────────────────

    /// <summary>The IDs registered now.</summary>
    private readonly HashSet<int> _hotkeys = [];

    public bool SetHotkey(HotkeyId id, HotkeySetting? hotkey, string name)
    {
        if (_hwnd == IntPtr.Zero) return hotkey == null;
        if (_hotkeys.Remove(id.Value)) Native.UnregisterHotKey(_hwnd, id.Value);
        if (hotkey == null) return true;
        if (!Native.RegisterHotKey(_hwnd, id.Value, hotkey.Modifiers | Native.MOD_NOREPEAT, hotkey.Key)) return false;
        _hotkeys.Add(id.Value);
        return true;
    }

    public void SuspendHotkeys()
    {
        if (_hwnd == IntPtr.Zero) return;
        foreach (int id in _hotkeys) Native.UnregisterHotKey(_hwnd, id);
        _hotkeys.Clear();
    }

    // ───────────────────────────── Notifications ─────────────────────────────

    public bool Notify(string title, string text, string? assignCharacter = null)
    {
        try
        {
            var builder = new ToastContentBuilder();
            if (assignCharacter != null)
            {
                // "New character seen" as a reminder: Windows shows reminders through Do Not Disturb (which can turn
                // on by itself while a game or full-screen app has focus) and keeps them up until they're answered.
                // The same as Linux's critical notification; the Mac would need Apple signing for it.
                builder.SetToastScenario(ToastScenario.Reminder)
                    .AddArgument("action", "assign").AddArgument("char", assignCharacter)
                    .AddText(title).AddText(text)
                    .AddButton(new ToastButton().SetContent("Assign").AddArgument("action", "assign").AddArgument("char", assignCharacter))
                    .AddButton(new ToastButton().SetContent("Dismiss").SetDismissActivation());
            }
            else
            {
                builder.AddArgument("action", "open").AddText(title).AddText(text);
            }
            builder.Show();
            return true;
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            return false;
        }
    }

    public void ClearNotifications()
    {
        try { ToastNotificationManagerCompat.History.Clear(); } catch { }
    }

    // ───────────────────────────── Folders and permissions ─────────────────────────────

    public void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{path}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }

    /// <summary>Windows needs no permission to move other apps' windows (unless they run as administrator).</summary>
    public bool HasWindowAccess(bool prompt) => true;

    public void OpenWindowAccessSettings() { }

    public void OpenDockSettings() { }

    public void SetShownInDock(bool shown) { }

    public void Dispose()
    {
        if (_hwnd == IntPtr.Zero) return;
        SuspendHotkeys();
        DestroyWindow(_hwnd);
        _hwnd = IntPtr.Zero;
    }

    // ───────────────────────────── Win32 ─────────────────────────────

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);
}
