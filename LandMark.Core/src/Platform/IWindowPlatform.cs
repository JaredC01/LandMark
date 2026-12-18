namespace LandMark.Platform;

/// <summary>Window events the engine reacts to. Raised on the UI thread.</summary>
/// <remarks><see cref="WindowEvent.Foreground"/>: another window came to the front (raised where <see cref="IWindowPlatform.CoveringEndsFullscreen"/> is true).</remarks>
public enum WindowEvent { Shown, Destroyed, Moved, TitleChanged, MinimizeStart, MinimizeEnd, Foreground }

public enum MoveOutcome { Moved, Failed, AccessDenied }

/// <summary>A window above a client that might hide it, already filtered by the platform (see <see cref="IWindowPlatform.WindowsAbove"/>).</summary>
public sealed record CoveringWindow(nint Handle, uint ProcessId, Rectangle Rect);

/// <summary>
/// Everything the engine needs from the OS to find, read, and move EVE client windows. Windows uses
/// Win32 (window handles); macOS uses the Accessibility API (window IDs). Handles are opaque to the
/// engine. All rectangles are in global screen coordinates with a top-left origin.
///
/// "Raw" rectangles are what the OS moves; "visible" rectangles exclude invisible borders (Windows 11
/// windowed mode). Where there are no invisible borders, the two are the same.
/// </summary>
public interface IWindowPlatform : IDisposable
{
    /// <summary>Raised for any window that might be a client; the engine filters to the ones it tracks.</summary>
    event Action<nint, WindowEvent>? WindowChanged;

    /// <summary>Starts delivering <see cref="WindowChanged"/>.</summary>
    void StartEvents();

    /// <summary>
    /// True where covering an app that runs in exclusive fullscreen makes it give up fullscreen (Windows: EVE then
    /// minimizes, tested 2026-12-11), even with a click-through overlay. Overlays then stay off its display.
    /// macOS and KDE composite full screen, so nothing is lost there.
    /// </summary>
    bool CoveringEndsFullscreen { get; }

    /// <summary>The bounds of the display where the app in front runs in exclusive fullscreen, or null.</summary>
    Rectangle? ExclusiveFullscreenArea();

    /// <summary>
    /// True where Fixed Window clients can't be resized from outside (macOS): they always fill their
    /// display, so zones, exact sizes and the taskbar setting don't apply to them.
    /// </summary>
    bool FixedWindowFillsDisplay { get; }

    /// <summary>
    /// The client mode the per-character taskbar setting (Default / Show / Hide) applies to: Fixed Window on
    /// Windows (Hide covers the taskbar). Null on macOS, which has no such setting: macOS caps a window's
    /// height at the space above the Dock. Other modes always keep clear of it, except where they fill the display.
    /// </summary>
    ClientMode? TaskbarSettingMode { get; }

    /// <summary>Connected displays (unordered, unnumbered; the engine sorts and numbers them).</summary>
    List<MonitorInfo> GetMonitors();

    /// <summary>All top-level windows that could be EVE clients (the engine checks title and process).</summary>
    IReadOnlyList<nint> CandidateWindows();

    /// <summary>A visible, top-level, unowned window that could be a client.</summary>
    bool IsCandidate(nint window);

    bool Exists(nint window);
    uint ProcessId(nint window);
    string Title(nint window);
    bool IsMinimized(nint window);
    bool IsMaximized(nint window);

    /// <summary>The raw window rectangle, or <see cref="Rectangle.Empty"/> if unknown.</summary>
    Rectangle GetRect(nint window);

    /// <summary>The visible frame without invisible borders, or null where the OS can't say.</summary>
    Rectangle? GetVisibleRect(nint window);

    /// <summary>
    /// Height of the window's title bar at the top of its visible frame, in the same units as <see cref="GetRect"/>;
    /// 0 when it has none (Fixed Window, Fullscreen). Read from the window itself, so scaling and system versions
    /// are already in it.
    /// </summary>
    int TitleBarHeight(nint window);

    /// <summary>
    /// Where EVE writes its game logs (Documents/EVE/logs/Gamelogs as EVE sees it): Windows follows a Documents
    /// folder moved to OneDrive, macOS uses ~/Documents, Linux the Documents folder inside EVE's Proton prefix.
    /// </summary>
    string GameLogFolder();

    /// <summary>Windowed, Fixed Window, or Fullscreen; Unknown when it can't be told (for example, minimized and borderless).</summary>
    ClientMode DetectMode(nint window);

    /// <summary>Moves and resizes to a raw rectangle without activating or restacking.</summary>
    MoveOutcome SetRect(nint window, Rectangle raw);

    /// <summary>Tells the client a move finished so it adopts the new display (Windows: WM_EXITSIZEMOVE).</summary>
    void NotifyMoveFinished(nint window);

    /// <summary>Takes a maximized window out of maximized state.</summary>
    void Unmaximize(nint window);

    /// <summary>A minimized window's restore position (raw, screen coordinates), or null if unavailable.</summary>
    Rectangle? GetRestoreRect(nint window, out bool restoresMaximized);

    /// <summary>Changes where a minimized window will restore. It stays minimized and nothing is activated.</summary>
    bool SetRestoreRect(nint window, Rectangle raw);

    /// <summary>Puts a client away. Where the OS can't minimize a mode from outside (macOS Fixed Window), it's hidden instead.</summary>
    void Minimize(nint window, ClientMode mode);

    /// <summary>Brings a minimized (or hidden) client back without activating it.</summary>
    void Restore(nint window);

    /// <summary>Lifts a window above other normal windows without taking focus.</summary>
    void Raise(nint window);

    /// <summary>Makes the window the focused one, so typing goes to it. Returns false if the OS refused.</summary>
    bool Focus(nint window);

    /// <summary>
    /// Gives a window focus (and so brings it to the front) as fast as the OS allows, without making the caller
    /// wait for the client to answer. If requests pile up, only the newest runs. For the Cycle stacked clients hotkey.
    /// </summary>
    void FocusSoon(nint window);

    /// <summary>Asks the window to close, like clicking its close button. Never forces it.</summary>
    void RequestClose(nint window);

    /// <summary>
    /// Windows stacked above this one that can hide it: visible, not minimized, not on another desktop
    /// or Space, not always-on-top, not click-through, and not nearly see-through.
    /// </summary>
    IReadOnlyList<CoveringWindow>? WindowsAbove(nint window);

    // Called on a command worker. The returned lookup runs on the UI thread.
    // A null result means the compositor could not establish visibility.
    Func<nint, IReadOnlyList<CoveringWindow>?> CaptureVisibility() => WindowsAbove;

    /// <summary>A one-line description of any window, for the log.</summary>
    string Describe(nint window);

    /// <summary>The process that has keyboard focus (the foreground window's process), or 0 if unknown.</summary>
    uint ForegroundProcessId();

    /// <summary>The mouse pointer's position in global screen coordinates, or null if unknown.</summary>
    Point? CursorPosition();

    /// <summary>Whether a process is an EVE client, when the platform knows better than its process name (the demo mode's pretend clients); null to check the name.</summary>
    bool? IsEveProcess(uint pid) => null;

    /// <summary>
    /// Makes one of LandMark's own windows a combat-alert overlay: always on top (over every app's windows, the
    /// active EVE client included; only exclusive fullscreen covers it), clicks pass through it, it never takes
    /// focus, and it's left out of the taskbar / Dock and window switching. <paramref name="overlay"/> is the
    /// UI toolkit's native handle (Windows: HWND; macOS: NSWindow or its NSView).
    /// </summary>
    void PrepareOverlay(nint overlay);

    /// <summary>
    /// Moves an overlay over <paramref name="rect"/> (screen coordinates). Overlays are always on top, so it keeps
    /// its place in the window order.
    /// </summary>
    void PlaceOverlay(nint overlay, Rectangle rect);

    /// <summary>
    /// Shows or hides an overlay at once without closing it: its picture stays drawn, so showing it again is
    /// instant (the pre-drawn Cycle stacked clients bubbles).
    /// </summary>
    void SetOverlayShown(nint overlay, bool shown);

    /// <summary>
    /// Cycle stacked clients: shows <paramref name="show"/> and hides <paramref name="hide"/> in the same step as
    /// the next <see cref="FocusSoon"/> or <see cref="Focus"/> of <paramref name="client"/>, so the "Name · Active"
    /// bubble and the client appear together. A newer call replaces one that hasn't run yet. The bubbles are
    /// always on top, so this only changes which one is visible. Platforms keep it in an <see cref="OverlaySwap"/>.
    /// </summary>
    void ShowOverlayWithFocus(nint client, nint show, IReadOnlyList<nint> hide);
}

/// <summary>Timers that fire on the UI thread.</summary>
public interface IScheduler
{
    IUiTimer CreateTimer(int intervalMs, Action tick);

    /// <summary>Runs an action once on the UI thread after a delay. Exceptions are logged.</summary>
    void Delay(int ms, Action action);
}

public interface IUiTimer : IDisposable
{
    void Start();
    void Stop();
}
