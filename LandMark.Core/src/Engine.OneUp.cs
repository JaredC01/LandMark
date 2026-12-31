using LandMark.Platform;

namespace LandMark;

// One client up per stack. EVE keeps drawing at full speed behind another client, so a stack of six costs the graphics
// card nearly as much as six clients side by side; minimized, a client costs next to nothing. Where the system doesn't
// stop covered windows from drawing by itself (IWindowPlatform.CoveredClientsKeepDrawing), only the client in front of
// each stack stays up, and the ones behind it are minimized.
//
// One rule does it for every way a client can come forward (the hotkey, Macro Deck, the taskbar, Alt+Tab, a login,
// Show All, Apply Layout): TendStacks looks at what's up and puts away whatever is behind its stack's front.
public sealed partial class Engine
{
    private bool OneUp => _os.CoveredClientsKeepDrawing;

    /// <summary>
    /// How long after the last change the clients behind are minimized. Longer than a switch takes with its aftermath, and
    /// quick presses never wait for it: a client they come back to is still up.
    /// </summary>
    private const int TendAfterMs = 400;

    /// <summary>The newest waiting look at the stacks; a later request replaces it.</summary>
    private object? _tend;

    /// <summary>Clients the user asked LandMark to close, and until when that counts: the next in their stacks doesn't come up as each one goes.</summary>
    private readonly Dictionary<nint, DateTime> _closing = new();

    private bool Closing(TrackedClient c) => _closing.TryGetValue(c.Handle, out var until) && DateTime.UtcNow < until;

    private void TendStacksSoon()
    {
        if (!OneUp) return;
        var asked = _tend = new object();
        Delay(TendAfterMs, () =>
        {
            if (_tend == asked) TendStacks();
        });
    }

    /// <summary>Minimizes every client that's up behind the front of its stack in the active layout, skipped ones too.</summary>
    private void TendStacks()
    {
        _tend = null;
        // Not while clients are being brought forward or displays settle: both ask again when they're done.
        if (!OneUp || _settling || _toFront != null) return;
        NotePressSeen();
        if (BringBackInUse()) return;
        var focused = FocusedClient();
        bool again = false, changed = false;
        Func<nint, IReadOnlyList<CoveringWindow>?>? above = null;   // asked for once, and only if a front isn't known
        foreach (var (monitorId, zone, members) in Stacks(ActiveLayout).ToList())
        {
            var key = StackKey(monitorId, zone);
            // Not one a character just logged in to: it's still where it was before, and about to move here.
            var up = members.Select(StackClient).Where(c => c is { LoginPending: false } && IsUp(c)).Select(c => c!).ToList();
            if (up.Count == 1)
            {
                up[0].PutAway = false;   // asked to minimize, but it was in use by then
                changed |= NoteOnlyOneUp(key, up[0]);
            }
            if (up.Count < 2) continue;
            if (UpFront(key, up, focused, () => above ??= _os.CaptureVisibility()) is not { } front) continue;   // on its way back, or unknown
            // With the front moved away, the others can still be behind each other: from the top down, whoever isn't behind
            // one that stays up stays up too. All looked at before the first one goes.
            var staying = new List<TrackedClient> { front };
            var beside = up.Where(c => c != front && !IsBehind(c, front)).ToList();
            if (FromTheTop(beside, () => above ??= _os.CaptureVisibility()) is { } ordered)
            {
                foreach (var c in ordered)
                    if (!staying.Any(o => IsBehind(c, o))) staying.Add(c);
                foreach (var c in staying) c.PutAway = false;   // asked to minimize, but it was in use by then
            }
            else
            {
                front.PutAway = false;
                staying.AddRange(beside);   // one of them may be in plain view: the next look decides
            }
            foreach (var c in up.Except(staying).ToList())
                if (!c.AwaitingLogin && !c.RestoringForPlacement
                    && ResolveMode(c) is ClientMode.Windowed or ClientMode.FixedWindow
                    && (c == focused || !PutAway(c)))
                    again = true;   // it still has focus: right after a press that can be about to change
        }
        if (again && RecentCycle) TendStacksSoon();
        if (changed) ShownChanged?.Invoke();
    }

    /// <summary>Clients of a stack from the top one down, or null if that matters and the system can't say.</summary>
    private IReadOnlyList<TrackedClient>? FromTheTop(List<TrackedClient> clients, Func<Func<nint, IReadOnlyList<CoveringWindow>?>> look)
    {
        if (!clients.Any(c => clients.Any(o => o != c && IsBehind(c, o)))) return clients;   // apart: none is over another
        var over = new Dictionary<TrackedClient, int>();
        foreach (var c in clients)
        {
            if (look()(c.Handle) is not { } windows) return null;
            over[c] = clients.Count(o => o != c && windows.Any(w => w.Handle == o.Handle));
        }
        return clients.OrderBy(c => over[c]).ToList();
    }

    /// <summary>
    /// The only client up in a stack is its front, whatever was remembered: after LandMark starts nothing is, and names
    /// and combat alerts go by it. Not while the remembered one is still coming back.
    /// </summary>
    private bool NoteOnlyOneUp(string key, TrackedClient c)
    {
        if (c.AwaitingLogin) return false;
        if (_stackFront.TryGetValue(key, out var name) && (string.Equals(name, c.Character, StringComparison.OrdinalIgnoreCase)
                || (StackClient(name) is { } known && LooksUp(known.Handle)))) return false;
        _stackFront[key] = c.Character!;
        return true;
    }

    /// <summary>
    /// The user went to a client at the very moment it was being minimized behind its stack: it went down and has the
    /// keyboard all the same. It comes back up, as the front.
    /// </summary>
    private bool BringBackInUse()
    {
        if (!OneUp || FocusedClient() is not { PutAway: true, Character: { } name } c || !_os.IsMinimized(c.Handle) || Restoring(c)
            || ResolveMode(c) is not (ClientMode.Windowed or ClientMode.FixedWindow)) return false;
        Log.Write($"{name} is in use, so it's brought back up.");
        _lastCycle = default;   // newer than the last press
        NoteStackFront();
        c.PutAway = false;
        NoteRestoring(c);
        _os.FocusSoon(c.Handle, []);
        TendStacksSoon();
        return true;
    }

    private bool IsUp(TrackedClient c) => _os.Exists(c.Handle) && !_os.IsMinimized(c.Handle);

    /// <summary>
    /// The front of a stack with these clients up: the one in use, else the one LandMark last saw or put there. Null while
    /// that one is still coming back. If it's gone or was minimized by hand, whichever of them is on top.
    /// </summary>
    private TrackedClient? UpFront(string key, IReadOnlyList<TrackedClient> up, TrackedClient? focused, Func<Func<nint, IReadOnlyList<CoveringWindow>?>> look)
    {
        // Right after a press, focus may still be on the client before it.
        if (!RecentCycle && focused != null && up.Contains(focused)) return focused;
        if (_stackFront.TryGetValue(key, out var name) && StackClient(name) is { } known)
        {
            if (up.Contains(known)) return known;
            if (LooksUp(known.Handle)) return null;
        }
        var above = look();
        foreach (var c in up)
        {
            if (above(c.Handle) is not { } windows) return null;   // the system couldn't say: next time
            if (windows.Any(w => up.Any(o => o != c && o.Handle == w.Handle))) continue;
            _stackFront[key] = c.Character!;
            return c;
        }
        return null;
    }

    /// <summary>
    /// Whether a client really is behind another on screen, or would be if both were up. One the user moved somewhere else
    /// isn't. <paramref name="unknown"/>: the answer if it can't be told where they are.
    /// </summary>
    private bool IsBehind(TrackedClient c, TrackedClient front, bool unknown = false)
    {
        Rectangle rect = ShownRect(c), other = ShownRect(front);
        if (rect.Width <= 0 || rect.Height <= 0 || other.Width <= 0 || other.Height <= 0) return unknown;
        var over = Rectangle.Intersect(rect, other);
        return over.Width * (long)over.Height >= rect.Width * (long)rect.Height * 0.75;
    }

    /// <summary>Where a client is on screen; where it comes back if it's minimized (its invisible borders included: this is for rough comparison).</summary>
    private Rectangle ShownRect(TrackedClient c)
    {
        if (!_os.IsMinimized(c.Handle) && VisibleRect(c.Handle, ResolveMode(c)) is { Width: > 0, Height: > 0, X: > -32000 } rect) return rect;
        return _os.GetRestoreRect(c.Handle, out bool maximized) is { IsEmpty: false } back && !maximized ? back : c.LastNormalRect;
    }

    private bool PutAway(TrackedClient c)
    {
        bool was = c.PutAway;
        c.PutAway = true;   // first: a system may answer at once
        if (_os.PutAway(c.Handle, ResolveMode(c)))
        {
            _restoring.Remove(c.Handle);
            c.ComingBack = c.AskedUp = false;
            return true;
        }
        c.PutAway = was;
        return false;
    }

    /// <summary>A stacked client's stack in the active layout, with its key; null if it isn't stacked or is in exclusive Fullscreen.</summary>
    private (string Key, IReadOnlyList<string> Members)? ActiveStackOf(TrackedClient c) =>
        c.Character is { } name && StackClient(name) == c && StackFor(ActiveLayout, name) is { } members && StackKeyFor(ActiveLayout, name) is { } key
            ? (key, members) : null;

    /// <summary>The client in front of one that's minimized behind it, or null if this one is simply minimized.</summary>
    private TrackedClient? FrontOver(TrackedClient c)
    {
        if (!OneUp || !c.PutAway || ActiveStackOf(c) is not { } stack) return null;
        var up = stack.Members.Select(StackClient).Where(o => o != null && o != c && IsUp(o) && IsBehind(c, o, unknown: true)).ToList();
        return up.FirstOrDefault(o => _stackFront.TryGetValue(stack.Key, out var front) && string.Equals(o!.Character, front, StringComparison.OrdinalIgnoreCase)) ?? up.FirstOrDefault();
    }

    /// <summary>A client came back: the others in its stack that are minimized are behind it now, rather than hidden.</summary>
    private void NoteCameUp(TrackedClient c)
    {
        c.PutAway = false;
        if (!OneUp || ActiveStackOf(c) is not { } stack) return;
        foreach (var name in stack.Members)
            if (StackClient(name) is { Minimized: true } o && o != c && FollowsShowAll(o) && IsBehind(o, c, unknown: true)) o.PutAway = true;
        TendStacksSoon();
    }

    /// <summary>A client was minimized. If the user did that, whoever isn't behind another one that's up is hidden with it.</summary>
    private void NoteWentDown(TrackedClient c)
    {
        if (!BringBackInUse() && !c.PutAway) NoteNotOver(c);
    }

    /// <summary>A client isn't up anymore: those in its stack that aren't behind another one that's up are hidden, rather than behind.</summary>
    private void NoteNotOver(TrackedClient c)
    {
        if (!OneUp || ActiveStackOf(c) is not { } stack) return;
        var clients = stack.Members.Select(StackClient).Where(o => o != null).Select(o => o!).ToList();
        // Not itself (LandMark may have brought it back only just now), nor one that's still on its way down.
        var up = clients.Where(o => o != c && !o.PutAway && LooksUp(o.Handle)).ToList();
        foreach (var o in clients.Where(o => o.PutAway && !up.Any(u => IsBehind(o, u, unknown: true))).ToList()) o.PutAway = false;
    }

    /// <summary>A client was just placed at its spot (a login, Move Now): it's its stack's front, unless another one there is in use.</summary>
    private void NoteJoined(TrackedClient c)
    {
        if (!OneUp || ActiveStackOf(c) is not { } stack || !IsUp(c)) return;
        if (FocusedClient() is not { Character: { } used } || IndexOf(stack.Members, used) < 0) _stackFront[stack.Key] = c.Character!;
        TendStacksSoon();
    }

    /// <summary>
    /// A client is gone. If it was the one up in its stack, the next one there comes up in its place, without focus: it was
    /// only minimized because of the one in front. A moment later, as a window can be replaced by a new one.
    /// </summary>
    private void NoteGone(TrackedClient gone)
    {
        bool asked = Closing(gone);
        _closing.Remove(gone.Handle);
        if (!asked && !gone.Minimized && gone.Character is { } name) NoteLeft(name);
    }

    /// <summary>The same for a window that another character logged in to, whose spot is somewhere else.</summary>
    private void NoteLeft(string name)
    {
        if (!OneUp || StackKeyFor(ActiveLayout, name) is not { } key) return;
        Delay(500, () =>
        {
            if (StackKeyFor(ActiveLayout, name) != key || StackFor(ActiveLayout, name) is not { } members) return;
            var clients = members.Select(StackClient).ToList();
            var up = clients.Where(c => c is { PutAway: false } && LooksUp(c.Handle)).ToList();
            int at = IndexOf(members, name);
            for (int step = 1; step <= members.Count; step++)
                if (clients[(at + step) % members.Count] is { PutAway: true } next && _os.Exists(next.Handle) && !Closing(next)
                    && !up.Any(o => IsBehind(next, o!, unknown: true))
                    && ResolveMode(next) is ClientMode.Windowed or ClientMode.FixedWindow)
                {
                    _stackFront[key] = next.Character!;
                    NoteRestoring(next);
                    _os.RestoreSoon(next.Handle);
                    return;
                }
        });
    }

    /// <summary>
    /// Who comes forward in each stack for Show All or Apply Layout, by stack key; the others stay (or are put) behind.
    /// A stack where nobody can come forward isn't in it.
    /// </summary>
    /// <param name="stackOneInFront">Apply Layout: the first included one. Otherwise the one that was in front.</param>
    /// <param name="showing">Whether included clients may be restored. If not, only one LandMark put away itself is.</param>
    private Dictionary<string, TrackedClient> StackPicks(bool stackOneInFront, bool showing)
    {
        var picks = new Dictionary<string, TrackedClient>();
        if (!OneUp) return picks;
        var used = UsedInStack();
        foreach (var (monitorId, zone, members) in Stacks(ActiveLayout).ToList())
        {
            var key = StackKey(monitorId, zone);
            var clients = members.Select(StackClient).Where(c => c != null && _os.Exists(c.Handle)).Select(c => c!).ToList();
            bool Known(TrackedClient c) => ResolveMode(c) is ClientMode.Windowed or ClientMode.FixedWindow;
            var remembered = _stackFront.TryGetValue(key, out var name) ? clients.FirstOrDefault(c => string.Equals(c.Character, name, StringComparison.OrdinalIgnoreCase)) : null;
            var pick = (stackOneInFront && showing) || used == null || !clients.Contains(used) ? null : used;
            if (pick == null && showing)
            {
                bool May(TrackedClient? c) => c != null && FollowsShowAll(c) && (!_os.IsMinimized(c.Handle) || Known(c));
                pick = !stackOneInFront && May(remembered) ? remembered : clients.FirstOrDefault(May);
            }
            pick ??= remembered != null && (LooksUp(remembered.Handle) || !_os.IsMinimized(remembered.Handle)) ? remembered : null;
            pick ??= clients.FirstOrDefault(c => !_os.IsMinimized(c.Handle)) ?? clients.FirstOrDefault(c => c.PutAway && Known(c));
            if (pick != null) picks[key] = pick;
        }
        return picks;
    }

    /// <summary>After Apply Layout: the client that was brought forward in a stack (a skipped one never is), where only one is.</summary>
    private string? BroughtForward(IReadOnlyList<string> members) =>
        OneUp ? members.FirstOrDefault(n => StackClient(n) is { } c && FollowsShowAll(c) && (IsUp(c) || LooksUp(c.Handle))) : null;

    /// <summary>
    /// Whether a client stays minimized for Show All or Apply Layout, because another one comes forward in its stack.
    /// </summary>
    /// <param name="where">Show All: only if that one covers it where they are. Apply Layout gives them the same place.</param>
    private bool StaysBehind(TrackedClient c, Dictionary<string, TrackedClient> picks, bool where = false)
    {
        if (picks.Count == 0 || ActiveStackOf(c) is not { } stack || !picks.TryGetValue(stack.Key, out var pick) || pick == c) return false;
        if (!where || IsBehind(c, pick, unknown: true)) return true;
        // The pick was moved away: one of the others comes back too, and the rest stay behind that one.
        return stack.Members.Select(StackClient).Any(o => o is { PutAway: false } && o != c && LooksUp(o.Handle) && IsBehind(c, o, unknown: true));
    }

    /// <summary>Whether LandMark minimized a client itself and can bring it back.</summary>
    private bool PutAwayByUs(TrackedClient c) =>
        OneUp && c.PutAway && ResolveMode(c) is ClientMode.Windowed or ClientMode.FixedWindow;
}
