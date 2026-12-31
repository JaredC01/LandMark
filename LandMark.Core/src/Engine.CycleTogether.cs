namespace LandMark;

/// <summary>
/// A stack as its names show over it: its running clients in the layout's order, and which one is in front.
/// </summary>
/// <param name="Key">The stack's monitor and spot; the same stack keeps its key while clients come and go.</param>
/// <param name="MonitorId">Its monitor.</param>
/// <param name="Together">The monitor cycles its side-by-side stacks together, and this is one of them.</param>
/// <param name="Steps">How many presses go around: the number of clients, or of rows where the monitor cycles together.</param>
/// <param name="Front">The client in front (or, with <paramref name="Covered"/>, the one under the dark cover).</param>
/// <param name="Covered">The monitor cycles together and this side has nobody for the current step.</param>
/// <param name="Step">The current step.</param>
public sealed record StackView(string Key, string MonitorId, bool Together, IReadOnlyList<StackView.Entry> Clients, int Steps, StackView.Entry Front, bool Covered, int Step)
{
    /// <summary><paramref name="Step"/>: which press around the cycle brings it to the front.</summary>
    public readonly record struct Entry(nint Handle, string Name, int Step);

    /// <summary>How many presses bring a client to the front when <paramref name="fromStep"/> is showing (0: it's in front).</summary>
    public int Away(Entry client, int fromStep) => ((client.Step - fromStep) % Steps + Steps) % Steps;
}

/// <summary>Cycle Stacked Clients brought these windows forward: <paramref name="Focus"/> gets focus (or another of them, where the platform picks the side by the pointer), <paramref name="Shown"/> are all of them (one per side where a monitor cycles together).</summary>
public sealed record StackSwitch(nint Focus, IReadOnlyList<nint> Shown);

public sealed partial class Engine
{
    /// <summary>
    /// Sides of a monitor that cycles together with nobody for the current step, by stack key: a dark cover hides the
    /// client that was there. The value is the step (the place in the stack). Only says what a press asked for:
    /// <see cref="StackViews"/> decides whether the cover still has a reason to show.
    /// </summary>
    private readonly Dictionary<string, int> _covered = new();

    /// <summary>The places in a monitor's side-by-side stacks where at least one side has a running client.</summary>
    private List<int> RunningSteps(IReadOnlyList<(Zone Zone, IReadOnlyList<string> Members)> sides)
    {
        int count = sides.Count == 0 ? 0 : sides.Max(s => s.Members.Count);
        return Enumerable.Range(0, count).Where(i => sides.Any(s => i < s.Members.Count && StackClient(s.Members[i]) != null)).ToList();
    }

    /// <summary>The active layout's stacks with something to cycle through right now.</summary>
    public IReadOnlyList<StackView> StackViews()
    {
        var layout = ActiveLayout;
        var views = new List<StackView>();
        var asked = new Dictionary<string, int>();
        foreach (var (monitorId, zone, members) in Stacks(layout))
        {
            var key = StackKey(monitorId, zone);
            var steps = zone != Zone.Full && CyclesTogether(layout, monitorId) ? RunningSteps(SplitStacks(layout, monitorId)) : null;
            var clients = new List<StackView.Entry>();
            for (int i = 0; i < members.Count; i++)
                if (StackClient(members[i]) is { } c) clients.Add(new(c.Handle, members[i], steps?.IndexOf(i) ?? clients.Count));
            int count = steps?.Count ?? clients.Count;
            if (clients.Count == 0 || count < 2) continue;
            int at = _stackFront.TryGetValue(key, out var name) ? clients.FindIndex(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) : 0;
            var front = clients[Math.Max(0, at)];
            views.Add(new StackView(key, monitorId, steps != null, clients, count, front, false, front.Step));
            // Nobody there for the step, and not since either; and a client is showing that would be in the way.
            if (steps != null && !_settling && _covered.TryGetValue(key, out var place) && steps.IndexOf(place) is >= 0 and var step
                && clients.All(c => c.Step != step) && clients.Any(c => LooksUp(c.Handle)))
                asked[key] = step;
        }
        // A side is only covered beside one that shows the step it has nobody for: not once that client was hidden,
        // minimized or replaced by another.
        for (int i = 0; i < views.Count; i++)
            if (asked.TryGetValue(views[i].Key, out int step) && views.Any(o => o.Together && o.MonitorId == views[i].MonitorId
                    && o.Front.Step == step && LooksUp(o.Front.Handle)))
                views[i] = views[i] with { Covered = true, Step = step };
        return views;
    }

    /// <summary>Whether a client is showing or on its way back, from what's been noted: never asks the OS, which can wait for EVE.</summary>
    private bool LooksUp(nint window) =>
        _clients.TryGetValue(window, out var c) && (!c.Minimized || (_restoring.TryGetValue(window, out var until) && DateTime.UtcNow < until));

    /// <summary>
    /// Cycle Stacked Clients on a monitor that cycles together: every side's client with the next number comes to the
    /// front at once. A number nobody running has is skipped; a side without anyone for it is covered. Focus goes to
    /// the side the mouse pointer is on, or stays on the side in use when the pointer is somewhere else.
    /// </summary>
    private string CycleTogetherNow(Layout layout, string monitorId, Zone inUse, TrackedClient? focused)
    {
        var sides = SplitStacks(layout, monitorId);
        var steps = RunningSteps(sides);
        string place = $"Monitor {MonitorById(monitorId)?.Number.ToString() ?? "?"}", message;
        if (steps.Count == 0)
        {
            message = $"{place}: no client in its stacks is running.";
            Status?.Invoke(message, false);
            return message;
        }

        // Where the cycle is now: the last press if it was just now (focus may lag behind it), else the client in use.
        var group = $"{monitorId}|together";
        var side = sides.FirstOrDefault(s => s.Zone == inUse, sides[0]);
        var sideKey = StackKey(monitorId, side.Zone);
        int current = _lastCycle.Key == group && RecentCycle ? _togetherAt
            : focused?.Character is { } f && IndexOf(side.Members, f) is >= 0 and var at ? at
            : _covered.TryGetValue(sideKey, out var covered) ? covered
            : _stackFront.TryGetValue(sideKey, out var front) ? IndexOf(side.Members, front) : -1;
        int next = steps.FirstOrDefault(p => p > current, steps[0]);

        var shown = new List<(Zone Zone, TrackedClient Client)>();
        foreach (var s in sides)
        {
            var key = StackKey(monitorId, s.Zone);
            if (next < s.Members.Count && StackClient(s.Members[next]) is { } c)
            {
                shown.Add((s.Zone, c));
                _stackFront[key] = s.Members[next];
                _covered.Remove(key);
            }
            else if (FirstRunning(s.Members) != null) _covered[key] = next;
            else _covered.Remove(key);
        }
        bool remote = _os.PointerIsRemote;
        var pointed = !remote && StackUnderPointer(layout) is { } p1 && p1.MonitorId == monitorId ? p1.Zone : inUse;
        var focus = (shown.Any(s => s.Zone == pointed) ? shown.First(s => s.Zone == pointed)
            : shown.Any(s => s.Zone == inUse) ? shown.First(s => s.Zone == inUse) : shown[0]).Client;

        _togetherAt = next;
        _lastCycle = (group, DateTime.UtcNow);
        NotePressed(shown.Select(s => s.Client.Handle).ToList());
        var minimized = shown.Where(s => AskingUp(s.Client)).ToList();
        StackCycled?.Invoke(new StackSwitch(focus.Handle, shown.Select(s => s.Client.Handle).ToList()));
        // Each comes over the ones before it, so where spots overlap the smaller one goes last (as in BringAllToFront).
        var beside = shown.Where(s => s.Client != focus).OrderByDescending(s => Quarters(ZoneMask(s.Zone))).Select(s => s.Client.Handle).ToList();
        if (remote && MonitorById(monitorId) is { } mon)
            _os.FocusSideSoon(focus.Handle, beside, shown.Select(s => (s.Client.Handle, Area: ZoneRect(mon.Bounds, s.Zone)))
                .OrderBy(s => s.Area.Width * (long)s.Area.Height).ToList());
        else _os.FocusSoon(focus.Handle, beside);
        if (!OneUp)
            foreach (var (zone, client) in minimized) RestoreRestSoon(layout, monitorId, zone, client);
        TendStacksSoon();

        message = $"{place}: {string.Join(", ", shown.Select(s => s.Client.Character))} in front ({next + 1} of {sides.Max(s => s.Members.Count)}).";
        Status?.Invoke(message, false);
        return message;
    }

    /// <summary>The place in the stacks the last press on a monitor that cycles together went to.</summary>
    private int _togetherAt;

    /// <summary>
    /// Whether Cycle Stacked Clients ran a moment ago: the OS may not report the new focus yet. Where the clients behind
    /// are minimized, that ends once focus has arrived and settled: a client the user goes to next must not be taken for
    /// one behind.
    /// </summary>
    private bool RecentCycle => (DateTime.UtcNow - _lastCycle.At).TotalMilliseconds is var age && age < (OneUp && _pressSeen ? 400 : 1500);

    /// <summary>The clients the last press brought forward, and whether one of them was seen with focus since.</summary>
    private IReadOnlyList<nint> _pressed = [];
    private bool _pressSeen;

    private void NotePressed(IReadOnlyList<nint> clients)
    {
        _pressed = clients;
        _pressSeen = false;
        if (!OneUp) return;
        Delay(200, NotePressSeen);
        Delay(420, () => NoteStackFront());   // whoever the user went to while focus was still settling
    }

    private void NotePressSeen()
    {
        if (OneUp && !_pressSeen && FocusedClient() is { } c && _pressed.Contains(c.Handle)) _pressSeen = true;
    }
}
