namespace LandMark;

/// <summary>
/// Stacks: two or more characters with exactly the same spot (Full, a half or a quarter) on the same monitor in a
/// layout. Exact positions never stack. Each layout keeps an order per spot (<see cref="Layout.StackOrder"/>, keyed
/// "monitorId|Zone", 1 = front). Applying a layout puts 1 in front, and the Cycle stacked clients hotkey brings the
/// next running one to the front and gives it focus.
/// </summary>
public sealed partial class Engine
{
    /// <summary>Which stacked character is in front, per stack key (active layout), as far as LandMark knows.</summary>
    private readonly Dictionary<string, string> _stackFront = new();

    /// <summary>The last cycle: which stack and when. Presses close together step on from it rather than from focus, which may lag.</summary>
    private (string Key, DateTime At) _lastCycle;

    /// <summary>
    /// The most characters a spot can hold, by the room it has on the map: Full 12 (two columns of six), a half 6
    /// (one column of six, or two of three), a quarter 3.
    /// </summary>
    public static int MaxStackFor(Zone zone) => zone switch
    {
        Zone.Full => 12,
        Zone.LeftHalf or Zone.RightHalf or Zone.TopHalf or Zone.BottomHalf => 6,
        _ => 3,
    };

    /// <summary>The most characters a monitor can hold, over all of its spots.</summary>
    public const int MaxPerMonitor = 12;

    /// <summary>The note for a drop that was turned away: the spot is full, or else the monitor is.</summary>
    public string FullNote(int monitorNumber, string monitorId, Zone zone) =>
        StackFullNote(monitorNumber, StackMembers(ViewedLayout, monitorId, zone).Count >= MaxStackFor(zone) ? zone : Zone.Full);

    /// <summary>The note for a drop a full spot turned away.</summary>
    public static string StackFullNote(int monitorNumber, Zone zone) => zone == Zone.Full
        ? $"Monitor {monitorNumber} is full: a monitor holds up to {MaxPerMonitor} characters."
        : $"The {SpotName(zone)} of monitor {monitorNumber} is full: it holds up to {MaxStackFor(zone)} characters.";

    /// <summary>"left half", "top-left quarter" (lowercase, for sentences); "full screen" for Full.</summary>
    public static string SpotName(Zone zone) => zone switch
    {
        Zone.Full => "full screen",
        Zone.TopLeft or Zone.TopRight or Zone.BottomLeft or Zone.BottomRight => $"{ZoneName(zone).ToLowerInvariant()} quarter",
        _ => ZoneName(zone).ToLowerInvariant(),
    };

    /// <summary>AssignSpot without the list of characters a full spot turned away (the legacy WinForms app).</summary>
    public List<(string Name, Zone Zone)> AssignSpot(IEnumerable<string> names, string monitorId, Zone zone) =>
        AssignSpot(names, monitorId, zone, out _);

    private static Dictionary<string, List<string>> CopyStacks(Layout source) =>
        source.StackOrder.ToDictionary(kv => kv.Key, kv => new List<string>(kv.Value));

    private static string StackKey(string monitorId, Zone zone) => $"{monitorId}|{zone}";

    /// <summary>
    /// The spot a character stacks in: its zone (Full for a Mac fixed window client, which always fills its display),
    /// or null for an exact position, which never stacks.
    /// </summary>
    public Zone? StackZone(string name, Spot spot) =>
        AlwaysFull(name) ? Zone.Full : spot.Exact == null ? spot.Zone : null;

    /// <summary>
    /// The characters with a spot in a layout, front (1) first: the saved order, then anyone not in it by name. May
    /// hold just one, which isn't a stack.
    /// </summary>
    public IReadOnlyList<string> StackMembers(Layout layout, string monitorId, Zone zone)
    {
        var members = layout.Spots.Where(kv => kv.Value.MonitorId == monitorId && StackZone(kv.Key, kv.Value) == zone)
            .Select(kv => kv.Key).ToList();
        if (members.Count == 0) return members;
        var saved = layout.StackOrder.TryGetValue(StackKey(monitorId, zone), out var o) ? o : new List<string>();
        var ordered = saved.Where(n => members.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Select(n => members.First(m => string.Equals(m, n, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        ordered.AddRange(members.Where(m => !ordered.Contains(m, StringComparer.OrdinalIgnoreCase))
            .OrderBy(m => m, NaturalNameComparer.Instance));
        return ordered;
    }

    /// <summary>Every stack in a layout (two or more), with its monitor and spot.</summary>
    public IEnumerable<(string MonitorId, Zone Zone, IReadOnlyList<string> Members)> Stacks(Layout layout) =>
        layout.Spots
            .Select(kv => (kv.Value.MonitorId, Zone: StackZone(kv.Key, kv.Value)))
            .Where(x => x.Zone != null)
            .Distinct()
            .Select(x => (x.MonitorId, x.Zone!.Value, StackMembers(layout, x.MonitorId, x.Zone!.Value)))
            .Where(x => x.Item3.Count > 1);

    public bool HasStacks(Layout layout) => Stacks(layout).Any();

    /// <summary>A monitor's side-by-side stacks (on halves or quarters, reading order) when it has two or more; otherwise none.</summary>
    public IReadOnlyList<(Zone Zone, IReadOnlyList<string> Members)> SplitStacks(Layout layout, string monitorId)
    {
        var split = Stacks(layout).Where(s => s.MonitorId == monitorId && s.Zone != Zone.Full)
            .OrderBy(s => System.Numerics.BitOperations.TrailingZeroCount(ZoneMask(s.Zone)))
            .Select(s => (s.Zone, s.Members)).ToList();
        return split.Count > 1 ? split : [];
    }

    /// <summary>Whether Cycle Stacked Clients moves a monitor's side-by-side stacks on together (it needs two or more).</summary>
    public bool CyclesTogether(Layout layout, string monitorId) =>
        layout.CycleTogether.Contains(monitorId) && SplitStacks(layout, monitorId).Count > 0;

    /// <summary>The monitor header's Cycle together / Cycle separately button (viewed layout).</summary>
    public void SetCycleTogether(string monitorId, bool on)
    {
        var list = ViewedLayout.CycleTogether;
        if (on == list.Contains(monitorId)) return;
        if (on) list.Add(monitorId);
        else list.RemoveAll(id => id == monitorId);
        if (ViewedLayout == ActiveLayout)
        {
            _lastCycle = default;
            if (!on) Uncover(monitorId);
        }
        _store.Save();
        Changed?.Invoke();
    }

    /// <summary>Drops a monitor's dark covers.</summary>
    private void Uncover(string monitorId)
    {
        foreach (var key in _covered.Keys.Where(k => k.StartsWith(monitorId + "|", StringComparison.Ordinal)).ToList()) _covered.Remove(key);
    }

    /// <summary>The stack a character is in (front first), or null if nobody else shares its spot.</summary>
    public IReadOnlyList<string>? StackFor(Layout layout, string name)
    {
        if (!layout.Spots.TryGetValue(name, out var spot) || StackZone(name, spot) is not { } zone) return null;
        var members = StackMembers(layout, spot.MonitorId, zone);
        return members.Count > 1 ? members : null;
    }

    /// <summary>A character's stack key, or null if it isn't stacked.</summary>
    private string? StackKeyFor(Layout layout, string name) =>
        StackFor(layout, name) != null && layout.Spots.TryGetValue(name, out var spot) && StackZone(name, spot) is { } zone
            ? StackKey(spot.MonitorId, zone)
            : null;

    /// <summary>A character's place in its stack (0 = front), or −1 if it isn't stacked.</summary>
    public int StackIndex(Layout layout, string name)
    {
        var members = StackFor(layout, name);
        return members == null ? -1 : IndexOf(members, name);
    }

    private static int IndexOf(IReadOnlyList<string> list, string name)
    {
        for (int i = 0; i < list.Count; i++)
            if (string.Equals(list[i], name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>Saves every spot's order as it stands (gaps closed) and drops orders for spots nobody uses any more.</summary>
    private void TidyStacks(Layout layout)
    {
        var used = new Dictionary<string, List<string>>();
        foreach (var (monitorId, zone) in layout.Spots
                     .Select(kv => (kv.Value.MonitorId, Zone: StackZone(kv.Key, kv.Value)))
                     .Where(x => x.Zone != null).Select(x => (x.MonitorId, x.Zone!.Value)).Distinct())
            used[StackKey(monitorId, zone)] = StackMembers(layout, monitorId, zone).ToList();
        layout.StackOrder = used;
        // A spot that stopped being one of its monitor's stacks starts afresh if it becomes one again.
        if (layout == ActiveLayout && _covered.Count > 0)
        {
            var split = layout.Spots.Values.Select(s => s.MonitorId).Distinct()
                .SelectMany(id => SplitStacks(layout, id).Select(s => StackKey(id, s.Zone))).ToHashSet();
            foreach (var key in _covered.Keys.Where(k => !split.Contains(k)).ToList()) _covered.Remove(key);
        }
    }

    /// <summary>
    /// After characters were dropped on a spot: newcomers to its stack go to the end, in the order dropped, and
    /// (Windows) take the stack's taskbar choice so they line up exactly with the others.
    /// </summary>
    private void JoinStack(Layout layout, string monitorId, Zone zone, IReadOnlyList<string> before, IReadOnlyList<string> dropped)
    {
        var order = before.ToList();
        foreach (var n in dropped)
            if (IndexOf(order, n) < 0 && layout.Spots.TryGetValue(n, out var s) && StackZone(n, s) == zone && s.MonitorId == monitorId)
                order.Add(n);
        layout.StackOrder[StackKey(monitorId, zone)] = order;
        TidyStacks(layout);

        if (before.Count == 0 || !layout.Spots.TryGetValue(before[0], out var first)) return;
        foreach (var n in dropped)
            if (IndexOf(before, n) < 0 && layout.Spots.TryGetValue(n, out var s) && StackZone(n, s) == zone && s.MonitorId == monitorId)
                s.Taskbar = first.Taskbar;
    }

    /// <summary>Moves a character within its stack in the viewed layout (0 = front). Returns the note to show, or null.</summary>
    public string? MoveInStack(string name, int index)
    {
        var layout = ViewedLayout;
        if (StackFor(layout, name) is not { } members || StackKeyFor(layout, name) is not { } key) return null;
        var order = members.ToList();
        int from = IndexOf(order, name);
        index = Math.Clamp(index, 0, order.Count - 1);
        if (from < 0 || index == from) return null;
        var actual = order[from];
        order.RemoveAt(from);
        order.Insert(index, actual);
        layout.StackOrder[key] = order;
        _store.Save();
        Changed?.Invoke();
        return $"{actual} is now {index + 1} of {order.Count} in its stack ({StackPlace(layout.Spots[name].MonitorId, StackZone(name, layout.Spots[name])!.Value)}).";
    }

    /// <summary>"monitor 1" for a Full stack, "monitor 1, left half" for a smaller one.</summary>
    private string StackPlace(string monitorId, Zone zone)
    {
        var number = MonitorById(monitorId)?.Number.ToString() ?? "?";
        return zone == Zone.Full ? $"monitor {number}" : $"monitor {number}, {SpotName(zone)}";
    }

    /// <summary>
    /// How much of its monitor a client's spot takes (1: all of it, or no spot). Where spots overlap, the smaller one
    /// goes in front: a stack too big for the space left stays Full behind the client that was dropped there.
    /// </summary>
    private double SpotShare(TrackedClient c)
    {
        if (c.Character is not { } name || SpotFor(name) is not { } spot) return 1;
        if (StackZone(name, spot) is { } zone) return Quarters(ZoneMask(zone)) / 4.0;
        return spot.Exact is { } e && MonitorById(spot.MonitorId) is { } mon ? Math.Min(1, e.Width * (double)e.Height / (mon.Bounds.Width * (double)mon.Bounds.Height)) : 1;
    }

    /// <summary>Raise order for <see cref="BringAllToFront"/>, among clients whose spots are as big: unstacked clients first, then each stack from the back, its front client last (<paramref name="used"/>, if it's in this one).</summary>
    private int RaiseRank(TrackedClient c, bool stackOneInFront, TrackedClient? used)
    {
        if (c == used) return 2000;
        if (c.Character == null || StackFor(ActiveLayout, c.Character) is not { } members || StackKeyFor(ActiveLayout, c.Character) is not { } key)
            return 0;
        var front = stackOneInFront ? FirstRunning(members) : (_stackFront.TryGetValue(key, out var f) ? f : FirstRunning(members));
        if (string.Equals(c.Character, front, StringComparison.OrdinalIgnoreCase)) return 1000;
        return 100 + members.Count - IndexOf(members, c.Character);
    }

    private string? FirstRunning(IReadOnlyList<string> members) => members.FirstOrDefault(n => StackClient(n) != null);

    /// <summary>The running client a stacked character uses, unless it's in exclusive Fullscreen (left out of stacks).</summary>
    private TrackedClient? StackClient(string name) =>
        ClientFor(name) is { } c && ResolveMode(c) != ClientMode.Fullscreen ? c : null;

    /// <summary>After applying a layout, each stack's front is its first running client.</summary>
    private void ResetStackFronts()
    {
        _stackFront.Clear();
        ForgetCycle();
        foreach (var (monitorId, zone, members) in Stacks(ActiveLayout))
            if ((BroughtForward(members) ?? FirstRunning(members)) is { } front) _stackFront[StackKey(monitorId, zone)] = front;
    }

    /// <summary>Before Show All and Apply Layout bring clients forward: a press that's still at it has nothing more to say.</summary>
    private void EndPress()
    {
        _restRestores.Clear();   // those clients come back now
        _pointerAsked = new();
        _os.EndFocusSoon();
        PressEnded?.Invoke(null);
    }

    /// <summary>The next Cycle Stacked Clients press starts from what's in front, not from the press before it.</summary>
    private void ForgetCycle()
    {
        _covered.Clear();
        _lastCycle = default;
    }

    /// <summary>The tracked client with keyboard focus, if focus is in an EVE client.</summary>
    private TrackedClient? FocusedClient()
    {
        uint pid = _os.ForegroundProcessId();
        return pid == 0 ? null : _clients.Values.FirstOrDefault(c => c.Pid == pid);
    }

    /// <summary>
    /// Remembers a stacked client the user clicked into as that stack's front (run from the poll, and when another
    /// window comes to the front). Not right after Cycle Stacked Clients: focus may still be on the client before it.
    /// True if that changed anything.
    /// </summary>
    public bool NoteStackFront()
    {
        NotePressSeen();
        if (RecentCycle || FocusedClient() is not { Character: { } name } || StackKeyFor(ActiveLayout, name) is not { } key) return false;
        bool changed = _covered.Remove(key) || !_stackFront.TryGetValue(key, out var old) || !string.Equals(old, name, StringComparison.OrdinalIgnoreCase);
        _stackFront[key] = name;
        if (changed) TendStacksSoon();
        return changed;
    }

    /// <summary>
    /// The stack under the mouse pointer: of the stacks on the monitor it's over, the smallest spot that contains it
    /// (so a quarter wins over a half, and a half over Full).
    /// </summary>
    private (string MonitorId, Zone Zone)? StackUnderPointer(Layout layout) => StackAt(layout, _os.CursorPosition());

    private (string MonitorId, Zone Zone)? StackAt(Layout layout, Point? pointer)
    {
        if (pointer is not { } p || Monitors.FirstOrDefault(m => m.Bounds.Contains(p)) is not { } mon) return null;
        return Stacks(layout)
            .Where(s => s.MonitorId == mon.Id && ZoneRect(mon.Bounds, s.Zone).Contains(p))
            .OrderBy(s => ZoneRect(mon.Bounds, s.Zone).Width * (long)ZoneRect(mon.Bounds, s.Zone).Height)
            .Select(s => ((string, Zone)?)(s.MonitorId, s.Zone))
            .FirstOrDefault();
    }

    /// <summary>Cycle Stacked Clients picked these clients; the platform brings them forward right after this returns.</summary>
    public event Action<StackSwitch>? StackCycled;

    /// <summary>
    /// A press that may not be carried out yet no longer will be: names and covers needn't wait for it. With the clients
    /// being hidden, or null when Show All or Apply Layout ended whatever there was.
    /// </summary>
    public event Action<IReadOnlyCollection<nint>?>? PressEnded;

    /// <summary>
    /// Cycle stacked clients: in the stack holding the focused EVE client (or, failing that, the stack under the
    /// mouse pointer), brings the next running client in stack order to the front and gives it focus. A minimized
    /// (or, on a Mac, hidden) one is restored first. Returns the status message.
    /// </summary>
    public string CycleStack()
    {
        BringAllToFrontNow();
        var layout = ActiveLayout;
        var focused = FocusedClient();
        if (focused?.Character is { } fc && StackFor(layout, fc) != null && layout.Spots.TryGetValue(fc, out var fs) && StackZone(fc, fs) is { } fz)
            return CycleStack(layout, (fs.MonitorId, fz), focused);
        if (!_os.PointerIsRemote) return CycleStack(layout, StackUnderPointer(layout), focused);
        // The answer comes a moment later. Something newer (hiding clients, applying a layout) calls the press off.
        var asked = _pointerAsked;
        _os.PointerSoon(p =>
        {
            if (asked == _pointerAsked) CycleStack(ActiveLayout, StackAt(ActiveLayout, p), FocusedClient());
        });
        return "Cycle Stacked Clients: cycling the stack under the mouse pointer.";
    }

    /// <summary>Replaced when presses still waiting for the pointer's position don't count any more.</summary>
    private object _pointerAsked = new();

    private string CycleStack(Layout layout, (string MonitorId, Zone Zone)? target, TrackedClient? focused)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string message;
        if (target is not { } t)
        {
            message = "Cycle Stacked Clients: there's no stack here. Click into a stacked client, or point at a stack.";
            Status?.Invoke(message, false);
            return message;
        }

        if (t.Zone != Zone.Full && CyclesTogether(layout, t.MonitorId)) return CycleTogetherNow(layout, t.MonitorId, t.Zone, focused);

        var key = StackKey(t.MonitorId, t.Zone);
        var members = StackMembers(layout, t.MonitorId, t.Zone);
        var place = StackPlace(t.MonitorId, t.Zone);
        var placeTitle = char.ToUpperInvariant(place[0]) + place[1..];
        if (FirstRunning(members) == null)
        {
            message = $"{placeTitle}: no client in its stack is running.";
            Status?.Invoke(message, false);
            return message;
        }

        // Right after a press on this stack, step on from the client it brought forward: the OS may not report the
        // new focus yet when presses come quickly.
        bool recent = _lastCycle.Key == key && RecentCycle;
        string? current = recent && _stackFront.TryGetValue(key, out var last) ? last
            : focused?.Character is { } f && IndexOf(members, f) >= 0 ? f
            : _stackFront.TryGetValue(key, out var front) ? front : null;
        int start = current == null ? -1 : IndexOf(members, current);
        string? next = null;
        for (int step = 1; step <= members.Count; step++)
        {
            var candidate = members[((start < 0 ? -1 : start) + step + members.Count) % members.Count];
            if (StackClient(candidate) != null)
            {
                next = candidate;
                break;
            }
        }
        if (next == null || StackClient(next) is not { } client)
        {
            message = $"{placeTitle}: no client in its stack is running.";
            Status?.Invoke(message, false);
            return message;
        }

        _stackFront[key] = next;
        _lastCycle = (key, DateTime.UtcNow);
        NotePressed([client.Handle]);
        StackCycled?.Invoke(new StackSwitch(client.Handle, [client.Handle]));
        long picked = sw.ElapsedMilliseconds;
        bool wasMinimized = client.Minimized;
        if (OneUp) AskingUp(client);   // first: the answer can be quick
        // Focus brings the window to the front by itself, restoring it first if it's minimized. It runs off the UI
        // thread, newest press wins.
        _os.FocusSoon(client.Handle, []);
        // A hidden stack is being brought back: get the rest of it ready behind this client, so the next press is instant.
        // Not where clients behind cost as much as the one in front: there only this one comes back.
        if (!OneUp && wasMinimized) RestoreRestSoon(layout, t.MonitorId, t.Zone, client);
        TendStacksSoon();
        long switched = sw.ElapsedMilliseconds;
        message = $"{placeTitle}: {next} in front ({IndexOf(members, next) + 1} of {members.Count}).";
        // No window refresh here: nothing in the window changes, and a refresh rebuilds every row.
        Status?.Invoke(message, false);
        if (sw.ElapsedMilliseconds > 20)
            Log.Write($"Cycle: {next} took {sw.ElapsedMilliseconds} ms on the UI thread (choose {picked}, focus {switched - picked}, note {sw.ElapsedMilliseconds - switched}).");
        return message;
    }

    /// <summary>A press is bringing back a stack's minimized <paramref name="front"/>: the rest of the stack follows a moment later.</summary>
    private void RestoreRestSoon(Layout layout, string monitorId, Zone zone, TrackedClient front)
    {
        NoteRestoring(front);
        var request = _restRestores[StackKey(monitorId, zone)] = new object();
        Delay(RestStackRestoreMs, () => RestoreRestOfStack(request, layout, monitorId, zone, attemptsLeft: 4));
    }

    /// <summary>How long after a press the rest of a hidden stack is restored: the client in front goes first.</summary>
    private const int RestStackRestoreMs = 300;

    /// <summary>The newest waiting request per stack key: a later press replaces it, and hiding a stack's clients drops its own.</summary>
    private readonly Dictionary<string, object> _restRestores = new();

    /// <summary>Clients Cycle Stacked Clients asked to restore and that may not have answered yet, and until when that counts.</summary>
    private readonly Dictionary<nint, DateTime> _restoring = new();

    /// <summary>
    /// To be called before every press for a client, whatever LandMark believes about it: the system brings it back if it's
    /// minimized by then. Whether it's down now, or will be.
    /// </summary>
    private bool AskingUp(TrackedClient c)
    {
        c.AskedUp = OneUp;
        // The last: hidden while it was still to be minimized behind its stack, so nothing else tells of it yet.
        if (!c.Minimized && !c.PutAway && !_os.StillToMinimize(c.Handle)) return false;
        NoteRestoring(c);
        return true;
    }

    private void NoteRestoring(TrackedClient c)
    {
        _restoring[c.Handle] = DateTime.UtcNow + RestoringFor;
        if (!OneUp) return;
        c.AskedUp = true;
        c.ComingBack = c.Minimized || _os.StillToMinimize(c.Handle);   // not one that's up after all: it would never say it came back
    }

    private static readonly TimeSpan RestoringFor = TimeSpan.FromSeconds(3.5);

    /// <summary>The OS says a client was minimized or came back. Just after it was asked to come back, that can still be about the hide or the restore before.</summary>
    private void NoteAnswered(TrackedClient c, bool up)
    {
        if (up) c.ComingBack = false;
        else if (c.ComingBack) return;   // it was still to be minimized behind its stack, and comes back after that
        if (_restoring.TryGetValue(c.Handle, out var until) && until - DateTime.UtcNow < RestoringFor - TimeSpan.FromSeconds(0.7)) _restoring.Remove(c.Handle);
    }

    /// <summary>Whether hiding a client would do something: it's showing, or it's minimized but on its way back.</summary>
    private bool ShowingOrRestoring(TrackedClient c) =>
        !_os.IsMinimized(c.Handle) || Restoring(c);

    /// <summary>Whether LandMark asked a client to come back a moment ago and hasn't seen it answer.</summary>
    private bool Restoring(TrackedClient c) => _restoring.TryGetValue(c.Handle, out var until) && DateTime.UtcNow < until;

    /// <summary>
    /// Hides clients. The newest request wins, so a Cycle Stacked Clients press that's still restoring clients is
    /// called off: nothing it asked for shows up, or takes focus, after the user hid them. <paramref name="wanted"/> is
    /// everyone that should be hidden now: one that already looks minimized may still be asked to come back.
    /// </summary>
    private void HideClients(IReadOnlyList<TrackedClient> clients, IReadOnlyList<TrackedClient> wanted)
    {
        foreach (var key in wanted.Select(c => c.Character is { } n ? StackKeyFor(ActiveLayout, n) : null)) if (key != null) _restRestores.Remove(key);
        foreach (var c in wanted) c.PutAway = false;
        if (_toFront is { } waiting) waiting.Then = null;
        _pointerAsked = new();
        _os.CancelFocusSoon(wanted.Select(c => c.Handle).ToList());
        // One that looks minimized may have a request to come back waiting: minimizing it again waits behind that.
        var hiding = clients.Union(wanted.Where(c => c.AskedUp)).ToList();
        foreach (var c in hiding)   // all of them first: none counts as coming back when the first one answers
        {
            _restoring.Remove(c.Handle);
            c.ComingBack = c.AskedUp = false;
        }
        foreach (var c in hiding)
        {
            if (c.Character is { } name && SpotFor(name) is { } spot) Uncover(spot.MonitorId);
            _os.Minimize(c.Handle, ResolveMode(c));
            c.Minimized = true;
        }
        foreach (var c in hiding) NoteNotOver(c);   // one that was only on its way back never says it went down
        if (clients.Count > 0) _os.HidingDone();
        PressEnded?.Invoke(wanted.Select(c => c.Handle).ToList());
    }

    /// <summary>
    /// Restores a stack's other minimized clients behind the one in front. Leaves out skipped clients (they're left as
    /// they are, like in Show All) and any not known to be Windowed or Fixed Window (forcing exclusive Fullscreen to
    /// restore can freeze it). Waits a little longer while the front client itself is still restoring.
    /// </summary>
    private void RestoreRestOfStack(object request, Layout layout, string monitorId, Zone zone, int attemptsLeft)
    {
        var key = StackKey(monitorId, zone);
        if (!_restRestores.TryGetValue(key, out var newest) || newest != request) return;
        var members = StackMembers(layout, monitorId, zone);
        bool valid = layout == ActiveLayout && _stackFront.TryGetValue(key, out var name) && IndexOf(members, name) >= 0;
        if (valid && StackClient(_stackFront[key]) is { } waiting && _os.Exists(waiting.Handle) && _os.IsMinimized(waiting.Handle) && attemptsLeft > 0)
        {
            Delay(RestStackRestoreMs, () => RestoreRestOfStack(request, layout, monitorId, zone, attemptsLeft - 1));
            return;
        }
        _restRestores.Remove(key);
        if (!valid || StackClient(_stackFront[key]) is not { } front || !_os.Exists(front.Handle) || _os.IsMinimized(front.Handle)) return;
        foreach (var member in members)
            if (StackClient(member) is { } c && c != front && _os.Exists(c.Handle) && _os.IsMinimized(c.Handle) && FollowsShowAll(c)
                && ResolveMode(c) is ClientMode.Windowed or ClientMode.FixedWindow)
            {
                NoteRestoring(c);
                _os.RestoreBehind(c.Handle, front.Handle);
            }
    }
}
