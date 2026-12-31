using LandMark.Platform;

namespace LandMark;

public sealed partial class Engine
{
    /// <summary>Hide All: minimizes every included EVE client (on macOS, Fixed Window clients are hidden instead).</summary>
    public string MinimizeAll()
    {
        var included = _clients.Values.Where(c => _os.Exists(c.Handle) && FollowsShowAll(c)).ToList();
        var showing = included.Where(ShowingOrRestoring).ToList();
        int n = included.Count(c => showing.Contains(c) || FrontOver(c) != null);
        HideClients(showing, included);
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
        bool pressed = RecentCycle;
        EndPress();
        // The client the press picked may never get focus: from here on, what counts is who has it. Every side comes
        // forward, so nothing stays covered (and names don't show the press's client meanwhile).
        ForgetCycle();
        NoteStackFront();
        var picks = StackPicks(stackOneInFront: false, showing: true);
        foreach (var (key, pick) in picks) _stackFront[key] = pick.Character!;
        foreach (var c in _clients.Values.ToList())
        {
            if (!_os.Exists(c.Handle) || !_os.IsMinimized(c.Handle) || !FollowsShowAll(c)) continue;
            if (StaysBehind(c, picks, where: true))
            {
                c.PutAway = true;
                continue;
            }
            if (ResolveMode(c) is ClientMode.Windowed or ClientMode.FixedWindow)
            {
                NoteRestoring(c);
                _os.Restore(c.Handle);
                restored++;
            }
            else
            {
                skipped++;
            }
        }

        // Give restores a moment (and the restore guard its chance), then raise everything.
        // Right after a press, its client may still be coming back, or the OS hasn't reported its focus yet.
        bool returning = restored > 0 || (pressed && _clients.Values.Any(c => _restoring.TryGetValue(c.Handle, out var until) && DateTime.UtcNow < until));
        BringAllToFrontSoon(returning ? 450 : pressed ? 100 : 1, stackOneInFront: false);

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
    /// otherwise the one already in front, so Show All doesn't reshuffle a stack. Either way the client with keyboard
    /// focus stays its stack's front (also a skipped one, over the others there), or the user would type into one they
    /// can't see; unless focus is given to another right after (<paramref name="focusFollows"/>).
    /// </summary>
    private void BringAllToFront(bool stackOneInFront, bool focusFollows = false)
    {
        var used = focusFollows ? null : UsedInStack();
        var all = RaisableClients().ToList();
        if (used != null && !all.Contains(used)) all.Add(used);
        foreach (var c in all.OrderByDescending(SpotShare).ThenBy(c => RaiseRank(c, stackOneInFront, used)).ToList()) _os.Raise(c.Handle);
        // Each of those can wait for a busy client: long enough for a click on another one.
        if (!focusFollows && UsedInStack() is { } clicked && clicked != used) _os.Raise((used = clicked).Handle);
        if (stackOneInFront) ResetStackFronts();
        else _covered.Clear();   // every side's client was just brought forward
        if (used != null) NoteStackFront();
        TendStacksSoon();
        Changed?.Invoke();
    }

    /// <summary>The client with keyboard focus, if it's in a stack and showing.</summary>
    private TrackedClient? UsedInStack()
        => FocusedClient() is { Character: { } name } c && StackFor(ActiveLayout, name) != null && StackClient(name) == c && !_os.IsMinimized(c.Handle) ? c : null;

    private sealed class WaitingToFront(bool stackOneInFront, long due, Action? then)
    {
        public bool StackOneInFront { get; } = stackOneInFront;
        public long Due { get; } = due;
        /// <summary>What follows (giving focus), or null once the user hid clients or went to another window since.</summary>
        public Action? Then { get; set; } = then;
        /// <summary>The program in front once things had settled after the command: another one later is the user's choice.</summary>
        public uint Seen { get; set; }
    }

    /// <summary>The Show All or Apply Layout that still has to bring clients to the front: the newest one.</summary>
    private WaitingToFront? _toFront;

    /// <summary><see cref="BringAllToFront"/> after a wait, then <paramref name="then"/>; unless a newer press does it first (<see cref="BringAllToFrontNow"/>).</summary>
    private void BringAllToFrontSoon(int ms, bool stackOneInFront, Action? then = null)
    {
        // Show All while an earlier one or Apply Layout still waits: not before that was due (its clients may still be
        // coming back), in the layout's order, and with the focus Apply Layout was about to give.
        long now = Environment.TickCount64;
        uint seen = 0;
        if (then == null && _toFront is { } earlier)
        {
            ms = (int)Math.Max(ms, earlier.Due - now);
            then = earlier.Then;
            seen = earlier.Seen;
        }
        var waiting = _toFront = new WaitingToFront(stackOneInFront || _toFront?.StackOneInFront == true, now + ms, then) { Seen = seen };
        if (then != null && seen == 0 && ms > FrontSettlesMs)
            Delay(FrontSettlesMs, () =>
            {
                if (_toFront == waiting) waiting.Seen = _os.ForegroundProcessId();
            });
        Delay(ms, () =>
        {
            if (_toFront != waiting) return;
            _toFront = null;
            // A wait this long is time enough to click another window: that one keeps focus.
            // Unless it was LandMark's own window and that was closed since: the system picked what's in front now.
            if (waiting.Seen != 0 && _os.ForegroundProcessId() is var front and not 0 && front != waiting.Seen
                && !(waiting.Seen == (uint)Environment.ProcessId && !OwnWindowShowing())) waiting.Then = null;
            BringAllToFront(waiting.StackOneInFront, focusFollows: waiting.Then != null);
            waiting.Then?.Invoke();
        });
    }

    /// <summary>Whether LandMark's own window is open and not minimized.</summary>
    public Func<bool> OwnWindowShowing { get; set; } = () => true;

    /// <summary>How long the OS may still change the window in front by itself: a menu closing, clients minimized or restored just before.</summary>
    private const int FrontSettlesMs = 200;

    /// <summary>
    /// Before Cycle Stacked Clients: what Show All or Apply Layout still had to bring to the front goes first, so it
    /// can't come over the press's clients, or take focus from them, afterwards.
    /// </summary>
    private void BringAllToFrontNow()
    {
        if (_toFront is not { } waiting) return;
        _toFront = null;
        BringAllToFront(waiting.StackOneInFront);
    }

    /// <summary>
    /// After applying a layout: gives focus to the raised client on the primary display. With several
    /// there, picks in reading order: topmost first, and among top edges within a few pixels, leftmost.
    /// With none there, focus stays where it was: in the same stack, though, it goes to the client now in front there.
    /// Skipped clients never get focus.
    /// </summary>
    private void FocusPrimaryClient()
    {
        var c = PickFocusClient();
        if (c == null && FocusedClient() is { Character: { } name } used && StackClient(name) == used && StackFor(ActiveLayout, name) is { } stack)
        {
            c = RaisableClients().Where(r => r.Character is { } n && IndexOf(stack, n) >= 0).MinBy(r => IndexOf(stack, r.Character!));
            if (c == used) return;
        }
        if (c == null) return;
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
        // Not one that would come over a client in front of it (see SpotShare).
        static bool Overlap(Rectangle a, Rectangle b)
        {
            a.Intersect(b);
            return a.Width > 8 && a.Height > 8;   // more than borders side by side
        }
        onPrimary = onPrimary.Where(x => !onPrimary.Any(o => SpotShare(o.Client) < SpotShare(x.Client) && Overlap(x.Rect, o.Rect))).ToList();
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
            _closing[handle] = DateTime.UtcNow.AddMinutes(2);   // a quit prompt can wait for the user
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
