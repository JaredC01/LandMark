namespace LandMark;

/// <summary>
/// The few words each system names differently, in one place: KDE calls the taskbar a panel. Everything else
/// reads the same on every system (the tray / menu bar menu ends with "Quit" everywhere).
/// </summary>
public static class Words
{
    /// <summary>"taskbar" (Windows) or "panel" (Linux), for the middle of a sentence. The Mac has no such setting.</summary>
    public static string Taskbar => PlatformFactory.IsLinux ? "panel" : "taskbar";

    /// <summary>
    /// The two points under Settings › Combat Alerts (and its checkbox's tooltip) about alerts being always on top.
    /// Windows differs: covering an app in exclusive Fullscreen makes it leave fullscreen, so alerts stay off its display.
    /// </summary>
    public static string[] AlertsOnTop => OperatingSystem.IsWindows()
        ? ["Alerts are always shown on top, including over other application windows.",
           "Apps in exclusive Fullscreen, including EVE's Fullscreen mode, block alerts on their display while they're in front. A minimized Fullscreen client still shows its alerts."]
        : ["Alerts are always shown on top, including over other application windows.",
           "This includes fullscreen apps and EVE's Fullscreen mode."];

    /// <summary><see cref="Taskbar"/> starting with a capital, for headings and labels.</summary>
    public static string TaskbarTitle => PlatformFactory.IsLinux ? "Panel" : "Taskbar";
}
