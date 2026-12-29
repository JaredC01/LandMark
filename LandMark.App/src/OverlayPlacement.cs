using System.Drawing;
using LandMark.Platform;

namespace LandMark;

/// <summary>Where LandMark's overlays may go: over a client's frame, clear of the taskbar, and never over exclusive fullscreen.</summary>
internal sealed class OverlayPlacement
{
    private readonly IWindowPlatform _os;
    private readonly Engine _engine;

    /// <summary>
    /// Where covering exclusive fullscreen ends it (Windows): something came to the front or back from minimized, so
    /// overlays must be checked now, before it takes the display again (EVE took ~450 ms to give up; events take a few ms).
    /// </summary>
    public event Action? CheckNow;

    public OverlayPlacement(IWindowPlatform os, Engine engine)
    {
        _os = os;
        _engine = engine;
        _os.WindowChanged += (h, e) =>
        {
            if (!_os.CoveringEndsFullscreen || e is not (WindowEvent.MinimizeEnd or WindowEvent.Foreground)) return;
            // Windows reports a Fullscreen client coming to the front a little before it's restored: block its display from then.
            if (LooksFullscreen(h)) _rising = (h, DateTime.UtcNow.AddSeconds(3));
            else if (e == WindowEvent.Foreground) _rising = null;   // you went elsewhere (Alt+Tab, another app)
            CheckNow?.Invoke();
        };
    }

    /// <summary>
    /// Displays an overlay must stay off (Windows): where the app in front runs in exclusive fullscreen, and where a
    /// client in EVE's Fullscreen mode isn't minimized. Covering either would make it give up fullscreen.
    /// </summary>
    public List<Rectangle> BlockedAreas()
    {
        var list = new List<Rectangle>();
        if (!_os.CoveringEndsFullscreen) return list;
        if (_os.ExclusiveFullscreenArea() is { } area) list.Add(area);
        uint front = _os.ForegroundProcessId();
        foreach (var c in _engine.Clients.ToList())
        {
            var h = c.Handle;
            if (!_os.Exists(h) || !LooksFullscreen(h)) continue;
            bool min = _os.IsMinimized(h);
            if (!min) list.Add(_os.GetRect(h));
            else if (_os.ProcessId(h) == front) list.Add(_engine.LastShownRect(h));   // in front, still restoring
        }
        if (_rising is { } r && DateTime.UtcNow < r.Until && _os.Exists(r.Client)) list.Add(_engine.LastShownRect(r.Client));
        return list;
    }

    /// <summary>More than a sliver of <paramref name="rect"/> is in a blocked area (a window's shadow or a rounding pixel doesn't count).</summary>
    public static bool IsBlocked(List<Rectangle> blocked, Rectangle rect) => blocked.Any(a => Overlaps(a, rect));

    public static bool Overlaps(Rectangle a, Rectangle b)
    {
        var i = Rectangle.Intersect(a, b);
        return i.Width > 16 && i.Height > 16;
    }

    /// <summary>When each client was last seen in EVE's Fullscreen mode.</summary>
    private readonly Dictionary<nint, DateTime> _fullscreenSeen = new();

    /// <summary>
    /// In EVE's Fullscreen mode now, or within the last 5 s: while EVE restores a Fullscreen client, Windows briefly
    /// shows it as an ordinary borderless window (it read as Fixed Window for ~0.3 s in testing, 2026-12-12).
    /// </summary>
    private bool LooksFullscreen(nint h)
    {
        var now = DateTime.UtcNow;
        if (_engine.IsFullscreen(h)) { _fullscreenSeen[h] = now; return true; }
        if (!_fullscreenSeen.TryGetValue(h, out var seen)) return false;
        if ((now - seen).TotalSeconds < 5) return true;
        _fullscreenSeen.Remove(h);
        return false;
    }

    /// <summary>A Fullscreen client that just came to the front (Windows), until it's restored or 3 s pass.</summary>
    private (nint Client, DateTime Until)? _rising;

    /// <summary>
    /// The frame an overlay over a client uses, or empty when there's nothing to put it on. A client counts as in
    /// front when it or one of <paramref name="stack"/> (the others in its stack) has focus.
    ///
    /// A client that isn't in front keeps its overlay inside its display's work area: the taskbar (or menu bar,
    /// panel) shows over it then, and Windows 11's taskbar takes no clicks through a window on top of it, click-through
    /// or not (found 2026-12-12). The one in front gets its whole frame (the taskbar hides behind a full-display client).
    /// </summary>
    public Rectangle Frame(nint client, IEnumerable<nint> stack)
    {
        if (!_os.Exists(client)) return Rectangle.Empty;
        // EVE minimizes a Fullscreen client as soon as it loses focus, so its alert shows where it fills its display.
        var rect = _os.IsMinimized(client)
            ? LooksFullscreen(client) ? _engine.LastShownRect(client) : Rectangle.Empty
            : _os.GetVisibleRect(client) ?? _os.GetRect(client);
        if (rect.Width < 50 || rect.Height < 50) return Rectangle.Empty;
        uint front = _os.ForegroundProcessId();
        if (stack.Prepend(client).Any(h => _os.ProcessId(h) == front)) return rect;
        var center = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
        if (_engine.Monitors.FirstOrDefault(m => m.Bounds.Contains(center)) is not { } mon) return rect;
        var clipped = Rectangle.Intersect(rect, mon.WorkArea);
        return clipped.Width >= 50 && clipped.Height >= 50 ? clipped : rect;
    }
}
