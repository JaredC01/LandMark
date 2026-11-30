using System.Diagnostics;
using System.Runtime.InteropServices;
using static LandMark.Platform.Mac.Native;

namespace LandMark.Platform.Mac;

/// <summary>
/// macOS services for the app shell: display changes (CoreGraphics), the reapply hotkey (Carbon),
/// Open at login (SMAppService), notifications (osascript), Finder, Accessibility permission and the
/// Dock icon. Events are raised on the main thread.
/// </summary>
public sealed unsafe class MacShell : IAppShell
{
    private const uint HotkeySignature = 0x4C644D6B; // 'LdMk'

    private GCHandle _self;
    private bool _displayCallback;
    private int _displayChangePending;
    private nint _hotkeyHandler;
    /// <summary>Carbon hotkey refs by action; the EventHotKeyID's Id is the HotkeyAction value.</summary>
    private readonly Dictionary<HotkeyAction, nint> _hotkeyRefs = new();
    private bool _disposed;

    public event Action? DisplaysChanged;
    public event Action? WorkAreaChanged;
    public event Action<HotkeyAction>? HotkeyPressed;

    /// <summary>Raised when a native notification (or its Assign button) is clicked; osascript ones can't report clicks.</summary>
    public event Action<string?>? NotificationActivated;

    public MacShell()
    {
        EnsureAppKit();
        _self = GCHandle.Alloc(this);
    }

    private nint Self => GCHandle.ToIntPtr(_self);

    // ───────────────────────────── Display changes ─────────────────────────────

    /// <summary>
    /// Listens for display reconfiguration. Dock and menu-bar changes that only alter the usable area
    /// aren't reported by CoreGraphics; the engine's 2-second poll compares work areas and catches those.
    /// </summary>
    public void Start()
    {
        if (_displayCallback || _disposed) return;
        MacNotifier.Start(name => NotificationActivated?.Invoke(name));
        int e = CGDisplayRegisterReconfigurationCallback(&OnDisplayReconfigured, Self);
        if (e == 0) _displayCallback = true;
        else Log.Write($"CGDisplayRegisterReconfigurationCallback failed: {e}");
    }

    [UnmanagedCallersOnly]
    private static void OnDisplayReconfigured(uint display, uint flags, nint userInfo)
    {
        try
        {
            if ((flags & kCGDisplayBeginConfigurationFlag) != 0) return;
            if (GCHandle.FromIntPtr(userInfo).Target is not MacShell shell) return;
            // One callback arrives per display per change: raise the events once, on the main thread.
            if (Interlocked.Exchange(ref shell._displayChangePending, 1) == 1) return;
            Post(shell.RaiseDisplayChange);
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }

    private void RaiseDisplayChange()
    {
        Interlocked.Exchange(ref _displayChangePending, 0);
        if (_disposed) return;
        try { DisplaysChanged?.Invoke(); } catch (Exception ex) { Log.Write(ex); }
        try { WorkAreaChanged?.Invoke(); } catch (Exception ex) { Log.Write(ex); }
    }

    // ───────────────────────────── Open at login ─────────────────────────────

    public string StartAtLoginLabel => "Open at login";

    /// <summary>
    /// Registers the app bundle as a login item with SMAppService (macOS 13+). Fails, and is logged, when
    /// LandMark isn't running from an .app bundle (for example `dotnet run`).
    /// </summary>
    public void SetStartAtLogin(bool enabled)
    {
        try
        {
            NativeLibrary.Load("/System/Library/Frameworks/ServiceManagement.framework/ServiceManagement");
            var pool = objc_autoreleasePoolPush();
            try
            {
                var cls = Class("SMAppService");
                if (cls == 0)
                {
                    Log.Write("Open at login: SMAppService isn't available (needs macOS 13 or later).");
                    return;
                }
                var service = Send(cls, Sel("mainAppService"));
                if (service == 0) return;
                // SMAppServiceStatus: 0 not registered, 1 enabled, 2 requires approval, 3 not found.
                long status = Send(service, Sel("status"));
                if (enabled ? status is 1 or 2 : status is 0 or 3) return; // already in the wanted state

                nint error = 0;
                bool ok = SendBool(service, Sel(enabled ? "registerAndReturnError:" : "unregisterAndReturnError:"), (nint)(&error)) != 0;
                if (!ok)
                {
                    string? reason = error != 0 ? Str(Send(error, Sel("localizedDescription"))) : null;
                    Log.Write($"Open at login: {(enabled ? "register" : "unregister")} failed (status {status}): {reason ?? "unknown error"}");
                }
            }
            finally { objc_autoreleasePoolPop(pool); }
        }
        catch (Exception ex)
        {
            Log.Write("Open at login failed: " + ex.Message);
        }
    }

    public bool? TakeInstallerStartChoice() => null;

    // ───────────────────────────── Hotkey ─────────────────────────────

    /// <summary>
    /// Registers the reapply hotkey with Carbon's RegisterEventHotKey. <see cref="HotkeySetting.Modifiers"/>
    /// is a Carbon modifier mask (cmdKey 0x100, shiftKey 0x200, optionKey 0x800, controlKey 0x1000) and
    /// <see cref="HotkeySetting.Key"/> a kVK virtual key code.
    /// </summary>
    public bool SetHotkey(HotkeyAction action, HotkeySetting? hotkey)
    {
        try
        {
            Unregister(action);
            if (hotkey == null) return true;
            if (!InstallHandler()) return false;
            var id = new EventHotKeyID { Signature = HotkeySignature, Id = (uint)action };
            int e = RegisterEventHotKey(hotkey.Key, hotkey.Modifiers, id, GetApplicationEventTarget(), 0, out var hotkeyRef);
            if (e == 0)
            {
                _hotkeyRefs[action] = hotkeyRef;
                return true;
            }
            Log.Write($"Couldn't register the hotkey {hotkey.Display} (OSStatus {e}{(e == -9878 ? ", already in use" : "")}).");
            return false;
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            return false;
        }
    }

    public void SuspendHotkeys()
    {
        try
        {
            foreach (var a in _hotkeyRefs.Keys.ToList()) Unregister(a);
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }

    private void Unregister(HotkeyAction action)
    {
        if (!_hotkeyRefs.Remove(action, out var hotkeyRef) || hotkeyRef == 0) return;
        UnregisterEventHotKey(hotkeyRef);
    }

    private bool InstallHandler()
    {
        if (_hotkeyHandler != 0) return true;
        var spec = new EventTypeSpec { EventClass = kEventClassKeyboard, EventKind = kEventHotKeyPressed };
        int e = InstallEventHandler(GetApplicationEventTarget(), &OnHotkeyEvent, 1, &spec, Self, out _hotkeyHandler);
        if (e == 0) return true;
        _hotkeyHandler = 0;
        Log.Write($"Couldn't install the hotkey handler (OSStatus {e}).");
        return false;
    }

    [UnmanagedCallersOnly]
    private static int OnHotkeyEvent(nint callRef, nint evt, nint userData)
    {
        try
        {
            EventHotKeyID id;
            if (GetEventParameter(evt, kEventParamDirectObject, typeEventHotKeyID, out _, (nuint)sizeof(EventHotKeyID), out _, &id) != 0
                || id.Signature != HotkeySignature || !Enum.IsDefined(typeof(HotkeyAction), (int)id.Id))
                return eventNotHandledErr;
            var action = (HotkeyAction)(int)id.Id;
            if (GCHandle.FromIntPtr(userData).Target is MacShell shell && !shell._disposed)
                OnMain(() => shell.HotkeyPressed?.Invoke(action));
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            return eventNotHandledErr;
        }
    }

    // ───────────────────────────── Notifications ─────────────────────────────

    /// <summary>
    /// Shows a notification: natively (with Assign and Dismiss for a new character, and click-through)
    /// when LandMark runs from its .app bundle, otherwise through osascript, which shows it as coming
    /// from Script Editor with no buttons.
    /// </summary>
    public bool Notify(string title, string text, string? assignCharacter = null)
    {
        if (MacNotifier.Available) return MacNotifier.Post(title, text, assignCharacter);
        try
        {
            var script = $"display notification {Quote(text)} with title {Quote(title)}";
            var psi = new ProcessStartInfo("/usr/bin/osascript") { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add(script);
            using var p = Process.Start(psi);
            return p != null;
        }
        catch (Exception ex)
        {
            Log.Write("Notification failed: " + ex.Message);
            return false;
        }
    }

    /// <summary>An AppleScript string literal.</summary>
    private static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    public void ClearNotifications() => MacNotifier.Clear();

    // ───────────────────────────── Finder, permission, Dock ─────────────────────────────

    public void OpenFolder(string path) => Open(path);

    public bool HasWindowAccess(bool prompt)
    {
        try { return IsTrusted(prompt); }
        catch (Exception ex)
        {
            Log.Write(ex);
            return false;
        }
    }

    public void OpenWindowAccessSettings() =>
        Open("x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility");

    /// <summary>Desktop & Dock, where "Automatically hide and show the Dock" shows without scrolling.</summary>
    public void OpenDockSettings() => Open("x-apple.systempreferences:com.apple.Desktop-Settings.extension");

    private static void Open(string target)
    {
        try
        {
            var psi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add(target);
            using var _ = Process.Start(psi);
        }
        catch (Exception ex)
        {
            Log.Write($"Couldn't open {target}: {ex.Message}");
        }
    }

    /// <summary>Regular (Dock icon, app switcher) while the window is open; Accessory (menu bar only) otherwise.</summary>
    public void SetShownInDock(bool shown)
    {
        OnMain(() =>
        {
            var pool = objc_autoreleasePoolPush();
            try
            {
                var app = Send(Class("NSApplication"), Sel("sharedApplication"));
                if (app != 0) SendBool(app, Sel("setActivationPolicy:"), shown ? 0 : 1);
            }
            finally { objc_autoreleasePoolPop(pool); }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_displayCallback) CGDisplayRemoveReconfigurationCallback(&OnDisplayReconfigured, Self);
            _displayCallback = false;
            SuspendHotkeys();
            if (_hotkeyHandler != 0) RemoveEventHandler(_hotkeyHandler);
            _hotkeyHandler = 0;
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
        // Freeing the handle could race a display callback already queued; it's harmless to keep it
        // for the life of the process, since the shell is disposed only at exit.
    }
}
