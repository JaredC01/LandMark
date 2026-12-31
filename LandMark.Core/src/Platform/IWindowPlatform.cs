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

    /// <summary>
    /// True where a client behind another one keeps drawing at full speed (Windows and KWin with EVE, measured
    /// 2026-12-30). Then only the front client of each stack stays up and the others are minimized. macOS stops drawing
    /// covered windows by itself, so there they stay up.
    /// </summary>
    bool CoveredClientsKeepDrawing => false;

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

    /// <summary>
    /// Minimizes a client that's behind another one: nothing else gets focus or changes place, a client in use is left
    /// alone, and the caller never waits for the client. A later <see cref="FocusSoon"/> or <see cref="Restore"/> of it wins.
    /// False if it was seen to be in use, so nothing was asked.
    /// </summary>
    bool PutAway(nint window, ClientMode mode)
    {
        Minimize(window, mode);
        return true;
    }

    /// <summary>
    /// Whether a client was asked to minimize behind its stack (<see cref="PutAway"/>) and hasn't yet: it counts as
    /// minimized, but the user still sees it and can go to it.
    /// </summary>
    bool StillToMinimize(nint window) => false;

    /// <summary>Brings a minimized (or hidden) client back without activating it.</summary>
    void Restore(nint window);

    /// <summary>The same where the user didn't ask for it just now, so nothing may wait for a client that doesn't answer.</summary>
    void RestoreSoon(nint window) => Restore(window);

    /// <summary>Lifts a window above other normal windows without taking focus.</summary>
    void Raise(nint window);

    /// <summary>Makes the window the focused one, so typing goes to it. Returns false if the OS refused.</summary>
    bool Focus(nint window);

    /// <summary>
    /// Gives a window focus (and so brings it to the front) as fast as the OS allows, without making the caller
    /// wait for the client to answer. If requests pile up, only the newest runs. For the Cycle stacked clients hotkey.
    /// A minimized (or, on a Mac, hidden) window is restored first, as part of the same request.
    /// <paramref name="alongside"/>: clients beside it that come forward (restored too, if needed) with it, without
    /// focus, right after it.
    /// </summary>
    void FocusSoon(nint window, IReadOnlyList<nint> alongside);

    /// <summary>
    /// Whether asking for the pointer's position makes the caller wait for another program (KWin). Then Cycle Stacked
    /// Clients uses <see cref="PointerSoon"/>, and <see cref="FocusSideSoon"/> picks the side.
    /// </summary>
    bool PointerIsRemote => false;

    /// <summary><see cref="CursorPosition"/> without waiting: <paramref name="then"/> runs on the UI thread once it's known.</summary>
    void PointerSoon(Action<Point?> then) => then(CursorPosition());

    /// <summary>
    /// <see cref="FocusSoon"/> for a monitor that cycles together, where <see cref="PointerIsRemote"/>: of all the
    /// windows, the one whose area (first match) the pointer is in gets focus instead of <paramref name="window"/>.
    /// </summary>
    void FocusSideSoon(nint window, IReadOnlyList<nint> alongside, IReadOnlyList<(nint Window, Rectangle Area)> sides) => FocusSoon(window, alongside);

    /// <summary>
    /// The user is hiding these windows: a <see cref="FocusSoon"/> or <see cref="RestoreBehind"/> of one of them that
    /// hasn't finished must not show it or give it focus any more. <see cref="Minimize"/> follows right after for each that
    /// is showing or coming back.
    /// </summary>
    void CancelFocusSoon(IReadOnlyCollection<nint> windows);

    /// <summary>
    /// Show All or Apply Layout is about to bring clients forward: a <see cref="FocusSoon"/> that hasn't finished must not
    /// take focus or change the order any more. Its clients aren't hidden. Nothing to do where commands run in the order
    /// they were sent (KWin).
    /// </summary>
    void EndFocusSoon() { }

    /// <summary>
    /// Clients were just hidden. Where the system then gives focus to a window without bringing it forward (KWin goes by
    /// which was used last, not by which is in front), a client it picked comes to the front.
    /// </summary>
    void HidingDone() { }

    /// <summary>
    /// Restores a minimized (or, on a Mac, hidden) window behind <paramref name="front"/>, without giving it focus
    /// and without making the caller wait for the client to answer.
    /// </summary>
    void RestoreBehind(nint window, nint front);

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
    /// instant (the pre-drawn stack names).
    /// </summary>
    void SetOverlayShown(nint overlay, bool shown);

    /// <summary>
    /// Puts an overlay back on top if it has sunk under a normal window. Only Windows lets that happen: it can keep
    /// calling a window always on top while other apps' windows are over it.
    /// </summary>
    void KeepOverlayOnTop(nint overlay) { }

    /// <summary>The overlay is about to close: a change of names or covers that's still waiting leaves it out.</summary>
    void ForgetOverlay(nint overlay) { }

    /// <summary>
    /// Makes one of LandMark's own windows a cover: a plain dark window over a side with nobody to show. Like
    /// <see cref="PrepareOverlay"/> (never takes focus, left out of the taskbar and switching), but not always on top:
    /// other apps go over it. While it's shown, clicks on it do nothing: passed through, they'd bring up the client the
    /// user can't see there. While it's hidden, they pass through.
    /// </summary>
    void PrepareCover(nint cover);

    /// <summary>
    /// Cycle Stacked Clients: makes <paramref name="change"/> in the same step as the next <see cref="FocusSoon"/> or
    /// <see cref="Focus"/> of <paramref name="client"/>, so the names and the client change together. A newer call
    /// replaces one that hasn't run yet. Names are always on top, so this only changes which ones are visible;
    /// covers are also brought forward, once the client is in front, but never over a client the same press brings
    /// forward (one stack's spot can lie inside another's). Platforms keep it in an <see cref="OverlaySwap"/>.
    /// </summary>
    void ShowOverlayWithFocus(nint client, OverlayChange change);

    /// <summary>
    /// Whether that change isn't finished although the client may already have focus: the platform waits for the client
    /// to be in front as well. Until then the overlays are its to change.
    /// </summary>
    bool OverlaysChanging => false;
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
