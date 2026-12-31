using System.Drawing;

namespace LandMark;

// Hide Current Stack (Macro Deck's "Hide current stack", the command line's --hide-stack): minimizes the running,
// followed clients of one stack (of every side where the monitor cycles together), or one client that isn't stacked.
// No toggle: Reapply Layout (with "Bring followed clients to the front…" on) or Show All brings them back.
public sealed partial class Engine
{
    /// <summary>What Hide Current Stack would hide right now: a stack (or the stacks that cycle together with it), or one client.</summary>
    /// <param name="Place">The stacks in words, for the message.</param>
    private sealed record HideTarget(bool IsStack, string? Place, List<TrackedClient> Clients);

    /// <summary>
    /// The target, same rule as Cycle Stacked Clients plus single clients: the focused EVE client's stack (or that
    /// client alone if it isn't stacked); otherwise the stack under the pointer, failing that the running client
    /// whose spot contains the pointer. Holds only running, followed clients (stack members through
    /// <see cref="StackClient"/>, so exclusive Fullscreen stays out of stacks; a lone client may be Fullscreen).
    /// Null when there's nothing there.
    /// </summary>
    private HideTarget? FindHideTarget()
    {
        var layout = ActiveLayout;
        var focused = FocusedClient();
        if (focused?.Character is { } fc)
        {
            if (StackFor(layout, fc) is { } members && layout.Spots.TryGetValue(fc, out var fs) && StackZone(fc, fs) is { } fz)
                return StackTarget(layout, fs.MonitorId, fz, members);
            return new HideTarget(false, null, Follows(layout, fc) ? new List<TrackedClient> { focused } : new List<TrackedClient>());
        }

        if (StackUnderPointer(layout) is { } t)
            return StackTarget(layout, t.MonitorId, t.Zone, StackMembers(layout, t.MonitorId, t.Zone));

        if (_os.CursorPosition() is not { } p) return null;
        var lone = _clients.Values
            .Where(c => c.Character != null && _os.Exists(c.Handle) && layout.Spots.ContainsKey(c.Character))
            .Select(c => (Client: c, Rect: SpotRectFor(c, layout.Spots[c.Character!])))
            .Where(x => x.Rect is { } r && r.Contains(p))
            .OrderByDescending(x => Follows(layout, x.Client.Character!))
            .ThenBy(x => x.Rect!.Value.Width * (long)x.Rect!.Value.Height)
            .Select(x => x.Client)
            .FirstOrDefault();
        if (lone == null) return null;
        return new HideTarget(false, null, Follows(layout, lone.Character!) ? new List<TrackedClient> { lone } : new List<TrackedClient>());
    }

    private HideTarget StackTarget(Layout layout, string monitorId, Zone zone, IReadOnlyList<string> members)
    {
        // Stacks that cycle together go together.
        var sides = CyclesTogether(layout, monitorId) ? SplitStacks(layout, monitorId) : [];
        bool together = sides.Any(s => s.Zone == zone);
        string place = together ? $"the stacks on {StackPlace(monitorId, Zone.Full)}" : $"the stack on {StackPlace(monitorId, zone)}";
        return new(true, place, (together ? sides.SelectMany(s => s.Members) : members)
            .Where(n => Follows(layout, n))
            .Select(StackClient)
            .Where(c => c != null && _os.Exists(c.Handle))
            .Select(c => c!)
            .ToList());
    }

    /// <summary>Where a client's spot is on screen (the whole display for exclusive Fullscreen), or null if its monitor is gone.</summary>
    private Rectangle? SpotRectFor(TrackedClient c, Spot spot)
    {
        if (MonitorById(spot.MonitorId) is not { } mon) return null;
        var mode = ResolveMode(c);
        if (mode == ClientMode.Fullscreen || FillsDisplay(mode)) return mon.Bounds;
        if (spot.Exact is { } ex) return new Rectangle(mon.Bounds.X + ex.X, mon.Bounds.Y + ex.Y, ex.Width, ex.Height);
        return ZoneRect(AreaFor(mon, spot, mode), spot.Zone);
    }

    /// <summary>
    /// For the status reply's stackTarget: "stack" when a press would hide a stack with two or more running,
    /// followed clients; "client" for one client; "none" when nothing there is showing.
    /// </summary>
    public string HideStackTarget()
    {
        if (FindHideTarget() is not { } t || !t.Clients.Any(CountsAsShown)) return "none";
        return t.IsStack && t.Clients.Count >= 2 ? "stack" : "client";
    }

    /// <summary>Up, coming back, or minimized only because it's behind its stack's front (a skipped one, say).</summary>
    private bool CountsAsShown(TrackedClient c) => ShowingOrRestoring(c) || FrontOver(c) != null;

    /// <summary>Hide Current Stack: minimizes the target's running, followed clients (on macOS, Fixed Window clients are hidden). Returns the status message.</summary>
    public string HideStack()
    {
        string message;
        _pointerAsked = new();   // a press still waiting to hear where the pointer is, even with everything hidden
        var t = FindHideTarget();
        var showing = t?.Clients.Where(ShowingOrRestoring).ToList() ?? new List<TrackedClient>();
        var shown = t?.Clients.Where(CountsAsShown).ToList() ?? new List<TrackedClient>();
        if (t == null || shown.Count == 0)
        {
            if (t != null) HideClients([], t.Clients);
            message = "Hide Current Stack: nothing to hide here. Click into a client, or point at a stack.";
            Status?.Invoke(message, false);
            return message;
        }

        int n = shown.Count;
        HideClients(showing, t.Clients);
        message = t.IsStack && t.Clients.Count >= 2
            ? $"Hid {t.Place} ({n} client{Plural(n)})."
            : $"Hid {shown[0].Character ?? "the client"}.";
        Status?.Invoke(message, false);
        return message;
    }
}
