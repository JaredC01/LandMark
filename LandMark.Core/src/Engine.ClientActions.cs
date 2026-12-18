using LandMark.Platform;

namespace LandMark;

public sealed partial class Engine
{
    /// <summary>Hide All: minimizes every included EVE client (on macOS, Fixed Window clients are hidden instead).</summary>
    public string MinimizeAll()
    {
        int n = 0;
        foreach (var c in _clients.Values.ToList())
        {
            if (!_os.Exists(c.Handle) || _os.IsMinimized(c.Handle) || !FollowsShowAll(c)) continue;
            _os.Minimize(c.Handle, ResolveMode(c));
            c.Minimized = true;
            n++;
        }
        var message = n == 0 ? "All clients were already hidden." : $"{n} client{Plural(n)} hidden.";
        message += SkippedNote();
        Status?.Invoke(message, false);
        return message;
    }

    /// <summary>
    /// Restores minimized clients to where they were and brings every client to the front, including
    /// ones that were only behind other windows. Doesn't take focus. A client that was in exclusive
    /// Fullscreen (or whose mode is unknown) isn't forced to restore.
    /// </summary>
    public string RestoreAll()
    {
        int restored = 0, skipped = 0;
        foreach (var c in _clients.Values.ToList())
        {
            if (!_os.Exists(c.Handle) || !_os.IsMinimized(c.Handle) || !FollowsShowAll(c)) continue;
            if (ResolveMode(c) is ClientMode.Windowed or ClientMode.FixedWindow)
            {
                _os.Restore(c.Handle);
                restored++;
            }
            else
            {
                skipped++;
            }
        }

        // Give restores a moment (and the restore guard its chance), then raise everything.
        Delay(restored > 0 ? 450 : 1, () => BringAllToFront(stackOneInFront: false));

        int total = _clients.Values.Count(c => _os.Exists(c.Handle) && FollowsShowAll(c)) - skipped;
        var message = $"{total} client{Plural(total)} brought to the front";
        message += restored > 0 ? $", {restored} restored from minimized." : ".";
        if (skipped > 0)
            message += $" {skipped} minimized client{Plural(skipped)} in Fullscreen (or with an unknown mode) {(skipped == 1 ? "was" : "were")} left minimized.";
        message += SkippedNote();
        Status?.Invoke(message, false);
        return message;
    }

    /// <summary>The clients BringAllToFront raises: included, visible, and not in exclusive Fullscreen.</summary>
    private IEnumerable<TrackedClient> RaisableClients() =>
        _clients.Values.ToList().Where(c => _os.Exists(c.Handle) && !_os.IsMinimized(c.Handle) && FollowsShowAll(c)
                                            && ResolveMode(c) != ClientMode.Fullscreen);

    /// <summary>
    /// Raises every included, visible client above other windows without activating it. In a stack the
    /// client meant to be in front is raised last: number 1 (the first running one) after applying a layout,
    /// otherwise the one already in front, so Show All doesn't reshuffle a stack.
    /// </summary>
    private void BringAllToFront(bool stackOneInFront)
    {
        foreach (var c in RaisableClients().OrderBy(c => RaiseRank(c, stackOneInFront)).ToList()) _os.Raise(c.Handle);
        if (stackOneInFront) ResetStackFronts();
        Changed?.Invoke();
    }

    /// <summary>
    /// After applying a layout: gives focus to the raised client on the primary display. With several
    /// there, picks in reading order: topmost first, and among top edges within a few pixels, leftmost.
    /// With none there, focus stays where it was. Skipped clients never get focus.
    /// </summary>
    private void FocusPrimaryClient()
    {
        if (PickFocusClient() is not { } c) return;
        if (!_os.Focus(c.Handle)) Log.Write($"Couldn't give {c.Character ?? "a client"} focus after applying a layout.");
    }

    private TrackedClient? PickFocusClient()
    {
        if (Primary is not { } primary) return null;
        var onPrimary = RaisableClients()
            .OrderBy(c => c.Character is { } n ? Math.Max(0, StackIndex(ActiveLayout, n)) : 0)
            .Select(c => (Client: c, Rect: VisibleRect(c.Handle, ResolveMode(c))))
            .Where(x => !x.Rect.IsEmpty && primary.Bounds.Contains(Center(x.Rect)))
            .ToList();
        return PickReadingOrder(onPrimary.Select(x => (x.Client, x.Rect)));
    }

    /// <summary>The top-left item in English reading order: lowest top edge (within <paramref name="tolerance"/> px), then lowest left edge.</summary>
    public static T? PickReadingOrder<T>(IEnumerable<(T Item, Rectangle Rect)> items, int tolerance = 4) where T : class
    {
        var list = items.ToList();
        if (list.Count == 0) return null;
        int top = list.Min(x => x.Rect.Top);
        return list.Where(x => x.Rect.Top <= top + tolerance).OrderBy(x => x.Rect.Left).ThenBy(x => x.Rect.Top).First().Item;
    }

    private string SkippedNote()
    {
        var skipped = _clients.Values.Where(c => _os.Exists(c.Handle) && !FollowsShowAll(c)).Select(c => c.Character!).ToList();
        return skipped.Count == 0 ? "" : $" Skipped: {string.Join(", ", skipped)}.";
    }

    /// <summary>Running clients, for the Close clients window: window handle and character name.</summary>
    public IReadOnlyList<(nint Handle, string Name)> RunningClients() =>
        _clients.Values
            .Where(c => _os.Exists(c.Handle))
            .OrderBy(c => c.Character ?? "~", StringComparer.OrdinalIgnoreCase)
            .Select(c => (c.Handle, c.Character ?? "EVE (not logged in)"))
            .ToList();

    /// <summary>
    /// Asks clients to close, the same as clicking each window's X (never force-closed). About 10 seconds
    /// later, any still open are reported, for example when EVE is waiting at a quit prompt.
    /// </summary>
    public string CloseClients(IReadOnlyList<(nint Handle, string Name)> clients)
    {
        int n = 0;
        foreach (var (handle, _) in clients)
        {
            if (!_os.Exists(handle)) continue;
            _os.RequestClose(handle);
            n++;
        }
        Delay(10_000, () =>
        {
            var still = clients.Where(x => _os.Exists(x.Handle)).Select(x => x.Name).ToList();
            if (still.Count > 0)
                Status?.Invoke($"{string.Join(", ", still)} {(still.Count == 1 ? "is" : "are")} still open. EVE may be waiting at a quit prompt.", true);
        });
        var message = $"Asked {n} client{Plural(n)} to close.";
        Status?.Invoke(message, false);
        return message;
    }

    /// <summary>Minimizes everything when all clients are in front; otherwise restores and raises them all.</summary>
    public string ToggleClients(Func<nint, IReadOnlyList<CoveringWindow>?>? lookup = null) => SummarizeClients(lookup).State == "active" ? MinimizeAll() : RestoreAll();
}
