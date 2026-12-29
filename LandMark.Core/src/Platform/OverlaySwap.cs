namespace LandMark.Platform;

/// <summary>Overlays to show, hide, and bring forward (dark covers, see <see cref="IWindowPlatform.PrepareCover"/>) with a client's focus.</summary>
public sealed record OverlayChange(IReadOnlyList<nint> Show, IReadOnlyList<nint> Hide, IReadOnlyList<nint> Covers)
{
    /// <summary>Covers to hide. Apart from <see cref="Hide"/>, because covers change when the client is really in front.</summary>
    public IReadOnlyList<nint> Uncover { get; init; } = [];
}

/// <summary>
/// The change of names waiting for a client's next focus (see <see cref="IWindowPlatform.ShowOverlayWithFocus"/>).
/// Each platform takes it in the same step as it focuses that client. A newer one replaces one that hasn't been
/// taken, and still hides what that one would have. Safe to use from any thread.
/// Names may be hidden again a moment after the press, so a client that takes longer to come back than
/// <paramref name="lifetimeMs"/> shows none here: shown later, they might never be hidden. Covers have no such limit.
/// </summary>
public sealed class OverlaySwap(int lifetimeMs = 1300)
{
    private readonly object _lock = new();
    private (nint Client, OverlayChange Change, long At)? _next;
    private int _version;
    /// <summary>While a change is being made: overlays their owner has hidden meanwhile.</summary>
    private HashSet<nint>? _hiddenMeanwhile;
    /// <summary>While a change is being made: overlays that have closed meanwhile. Nothing is done with those any more.</summary>
    private HashSet<nint>? _closedMeanwhile;
    /// <summary>While a change is being made: overlays their owner has shown meanwhile.</summary>
    private HashSet<nint>? _shownMeanwhile;

    /// <summary>Whether a change is waiting for its client or being made: until it's done, the overlays aren't as they should be yet.</summary>
    public bool Busy
    {
        get { lock (_lock) return _next != null || _closedMeanwhile != null; }
    }

    /// <summary>Counts the changes: whether the one waiting is still the one a request came with (see <see cref="Drop"/>).</summary>
    public int Version
    {
        get { lock (_lock) return _version; }
    }

    public void Set(nint client, OverlayChange change)
    {
        lock (_lock)
        {
            _version++;
            if (_next is { } old)
                change = change with
                {
                    Hide = change.Hide.Concat(old.Change.Hide).Except(change.Show).Except(change.Covers).ToList(),
                    Uncover = change.Uncover.Concat(old.Change.Uncover).Except(change.Covers).ToList(),
                };
            _next = (client, change, Environment.TickCount64);
        }
    }

    /// <summary>
    /// Drops the change if it's waiting for one of these windows (the user is hiding them, or it won't come back). The
    /// names it would have hidden still are: nothing else would hide the previous client's any more. With
    /// <paramref name="version"/>, only if no newer change has been set since.
    /// </summary>
    public void Drop(IReadOnlyCollection<nint> clients, Action<nint, bool> setShown, int? version = null)
    {
        IReadOnlyList<nint> hide;
        lock (_lock)
        {
            if (_next is not { } s || !clients.Contains(s.Client) || (version ?? _version) != _version) return;
            _next = null;
            hide = [.. s.Change.Hide, .. s.Change.Uncover];
        }
        foreach (var o in hide) setShown(o, false);
    }

    /// <summary>
    /// The owner has decided about an overlay by itself (or is closing it, <paramref name="shown"/> null): the newest
    /// word counts, so a change still waiting doesn't undo it. Called before the overlay is shown, hidden or closed.
    /// </summary>
    public void Decided(nint overlay, bool? shown)
    {
        lock (_lock)
        {
            if (_hiddenMeanwhile is { } meanwhile)
            {
                if (shown == false) meanwhile.Add(overlay);
                else meanwhile.Remove(overlay);
                if (shown == true) _shownMeanwhile!.Add(overlay);
                else _shownMeanwhile!.Remove(overlay);
                if (shown == null) _closedMeanwhile!.Add(overlay);
            }
            if (_next is not { } s) return;
            var change = s.Change;
            if (shown != false) change = change with { Hide = change.Hide.Where(o => o != overlay).ToList(), Uncover = change.Uncover.Where(o => o != overlay).ToList() };
            if (shown != true) change = change with { Show = change.Show.Where(o => o != overlay).ToList(), Covers = change.Covers.Where(o => o != overlay).ToList() };
            _next = (s.Client, change, s.At);
        }
    }

    /// <summary>Takes the change waiting for <paramref name="client"/>, or null. Nothing is in Show when it came too late.</summary>
    public OverlayChange? Take(nint client)
    {
        lock (_lock)
        {
            if (_next is not { } s || s.Client != client) return null;
            _next = null;
            return Environment.TickCount64 - s.At <= lifetimeMs ? s.Change : s.Change with { Show = [] };
        }
    }

    /// <summary>
    /// Takes the change waiting for <paramref name="client"/> and applies it: the names, then the covers.
    /// <paramref name="beforeCovers"/> runs in between if there are any, and may wait for the client to be in front:
    /// a cover that changes before the client does draws the eye. What the owner decides meanwhile counts, and a cover
    /// that a newer change waiting by then decides about is left to that one. It returns false when no cover should
    /// come up any more (the user hid the clients).
    /// </summary>
    public void Apply(nint client, Action<nint, bool> setShown, Action<nint> bringCover, Func<bool>? beforeCovers = null)
    {
        OverlayChange change;
        lock (_lock)
        {
            if (Take(client) is not { } taken) return;
            change = taken;
            (_hiddenMeanwhile, _closedMeanwhile, _shownMeanwhile) = ([], [], []);
        }
        bool Open(nint overlay) { lock (_lock) return _closedMeanwhile?.Contains(overlay) != true; }
        bool Hidden(nint overlay) { lock (_lock) return _hiddenMeanwhile?.Contains(overlay) == true; }
        bool Shown(nint overlay) { lock (_lock) return _shownMeanwhile?.Contains(overlay) == true; }
        bool Newer(nint overlay)
        {
            lock (_lock)
                return _next?.Change is { } n && (n.Covers.Contains(overlay) || n.Uncover.Contains(overlay) || n.Show.Contains(overlay) || n.Hide.Contains(overlay));
        }
        List<nint> late = [];
        try
        {
            foreach (var o in change.Hide.Where(Open)) setShown(o, false);
            foreach (var o in change.Show.Where(Open)) setShown(o, true);
            bool cover = change.Covers.Count + change.Uncover.Count == 0 || beforeCovers?.Invoke() != false;
            foreach (var o in change.Uncover.Where(o => Open(o) && !Shown(o) && !Newer(o))) setShown(o, false);
            foreach (var o in change.Covers.Where(o => Open(o) && !Hidden(o) && !Newer(o)))
                if (cover) bringCover(o);
                else setShown(o, false);
        }
        finally
        {
            lock (_lock)
            {
                late = _hiddenMeanwhile?.ToList() ?? [];
                (_hiddenMeanwhile, _closedMeanwhile, _shownMeanwhile) = (null, null, null);
            }
        }
        foreach (var o in late) setShown(o, false);
    }
}
