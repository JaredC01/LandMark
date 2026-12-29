namespace LandMark.Platform;

/// <summary>
/// OS services the app shell needs besides window control: the global hotkey, start at login,
/// notifications, display-change events, and (macOS) the Accessibility permission. Events are
/// raised on the UI thread.
/// </summary>
public interface IAppShell : IDisposable
{
    /// <summary>Displays were connected, disconnected, or rearranged.</summary>
    event Action? DisplaysChanged;

    /// <summary>The usable area changed (Windows taskbar, macOS menu bar or Dock).</summary>
    event Action? WorkAreaChanged;

    /// <summary>A global hotkey was pressed (Reapply Layout, Cycle Stacked Clients, or a layout's own).</summary>
    event Action<HotkeyId>? HotkeyPressed;

    /// <summary>A notification was clicked: a character name for "Assign", or null to open the window.</summary>
    event Action<string?>? NotificationActivated;

    /// <summary>Starts listening for the events above.</summary>
    void Start();

    /// <summary>"Start with Windows" or "Open at login".</summary>
    string StartAtLoginLabel { get; }

    void SetStartAtLogin(bool enabled);

    /// <summary>
    /// Windows installer handoff: the "Start with Windows" choice made in Setup, read once and then
    /// cleared. Null when there is none (always null on macOS).
    /// </summary>
    bool? TakeInstallerStartChoice();

    /// <summary>
    /// Registers (or, with null, clears) one of the global hotkeys. False if another app owns it. The name is what
    /// the hotkey does; KDE lists it in its shortcut settings.
    /// </summary>
    bool SetHotkey(HotkeyId id, HotkeySetting? hotkey, string name);

    /// <summary>Releases every hotkey while a new one is being recorded (the app sets them again afterwards).</summary>
    void SuspendHotkeys();

    /// <summary>Shows a notification. <paramref name="assignCharacter"/> adds an Assign button for that character. False if it couldn't be shown.</summary>
    bool Notify(string title, string text, string? assignCharacter = null);

    /// <summary>Removes LandMark's notifications when it exits.</summary>
    void ClearNotifications();

    /// <summary>Opens a folder in Explorer or Finder.</summary>
    void OpenFolder(string path);

    /// <summary>Whether LandMark may move other apps' windows (macOS Accessibility). Always true on Windows.</summary>
    bool HasWindowAccess(bool prompt);

    /// <summary>Opens the OS settings page where that permission is granted.</summary>
    void OpenWindowAccessSettings();

    /// <summary>Opens the Dock settings (macOS: System Settings > Desktop & Dock). Does nothing on Windows.</summary>
    void OpenDockSettings();

    /// <summary>macOS: show LandMark in the Dock and app switcher while its window is open. No-op on Windows.</summary>
    void SetShownInDock(bool shown);
}
