namespace LandMark.Platform.Linux;

/// <summary>
/// Tells a client's window mode from what KWin and Wine report, and remembers it per window.
///
/// Wine marks a borderless window that covers a display as full screen, so a Fixed Window client in the Full spot
/// looks like a Fullscreen one to KWin. Wine's own flag on the window tells them apart. When that flag can't be read,
/// the window keeps the mode it was last known to have, and one never known counts as Fullscreen, which LandMark
/// doesn't move.
/// </summary>
internal sealed class WindowModes
{
    private readonly Dictionary<nint, ClientMode> _known = new();

    /// <param name="fullScreen">KWin has the window as full screen.</param>
    /// <param name="borderless">KWin's frame is the client area: no title bar.</param>
    /// <param name="wineExclusive">Asks for Wine's flag; null when it can't be read. Only asked for a full screen window.</param>
    public ClientMode Detect(nint window, bool fullScreen, bool borderless, Func<bool?> wineExclusive)
    {
        ClientMode mode;
        if (!fullScreen) mode = borderless ? ClientMode.FixedWindow : ClientMode.Windowed;
        else if (wineExclusive() is { } exclusive) mode = exclusive ? ClientMode.Fullscreen : ClientMode.FixedWindow;
        else
        {
            // A guess isn't remembered.
            lock (_known) return _known.GetValueOrDefault(window, ClientMode.Fullscreen);
        }
        lock (_known) _known[window] = mode;
        return mode;
    }

    public void Forget(nint window)
    {
        lock (_known) _known.Remove(window);
    }
}
