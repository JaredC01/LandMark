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

    /// <summary>The note for a drop a full spot turned away.</summary>
    public static string StackFullNote(int monitorNumber, Zone zone) => zone == Zone.Full
        ? $"Monitor {monitorNumber} is full: a monitor holds up to {MaxStackFor(zone)} characters."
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

    /// <summary>Raise order for <see cref="BringAllToFront"/>: unstacked clients first, then each stack from the back, its front client last.</summary>
    private int RaiseRank(TrackedClient c, bool stackOneInFront)
    {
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
        foreach (var (monitorId, zone, members) in Stacks(ActiveLayout))
            if (FirstRunning(members) is { } front) _stackFront[StackKey(monitorId, zone)] = front;
    }

    /// <summary>
    /// For combat alerts: the running clients of the stack a client is in (active layout), in cycle order starting
    /// with the Active one (the one in front), so index 1 is "1 away". Null when the client isn't in a stack with
    /// another running client.
    /// </summary>
    public IReadOnlyList<(nint Handle, string Name)>? StackRun(nint handle)
    {
        if (!_clients.TryGetValue(handle, out var c) || c.Character is not { } name) return null;
        var layout = ActiveLayout;
        if (StackFor(layout, name) is not { } members || StackKeyFor(layout, name) is not { } key) return null;
        var running = members.Select(n => (Name: n, Client: StackClient(n)))
            .Where(x => x.Client != null).Select(x => (x.Client!.Handle, x.Name)).ToList();
        if (running.Count < 2) return null;
        int start = 0;
        if (_stackFront.TryGetValue(key, out var front))
            start = Math.Max(0, running.FindIndex(r => string.Equals(r.Name, front, StringComparison.OrdinalIgnoreCase)));
        return running.Skip(start).Concat(running.Take(start)).ToList();
    }

    /// <summary>The tracked client with keyboard focus, if focus is in an EVE client.</summary>
    private TrackedClient? FocusedClient()
    {
        uint pid = _os.ForegroundProcessId();
        return pid == 0 ? null : _clients.Values.FirstOrDefault(c => c.Pid == pid && _os.Exists(c.Handle));
    }

    /// <summary>Remembers a stacked client the user clicked into as that stack's front (run from the poll).</summary>
    private void NoteStackFront()
    {
        if (FocusedClient() is not { Character: { } name }) return;
        if (StackKeyFor(ActiveLayout, name) is { } key) _stackFront[key] = name;
    }

    /// <summary>
    /// The stack under the mouse pointer: of the stacks on the monitor it's over, the smallest spot that contains it
    /// (so a quarter wins over a half, and a half over Full).
    /// </summary>
    private (string MonitorId, Zone Zone)? StackUnderPointer(Layout layout)
    {
        if (_os.CursorPosition() is not { } p || Monitors.FirstOrDefault(m => m.Bounds.Contains(p)) is not { } mon) return null;
        return Stacks(layout)
            .Where(s => s.MonitorId == mon.Id && ZoneRect(mon.Bounds, s.Zone).Contains(p))
            .OrderBy(s => ZoneRect(mon.Bounds, s.Zone).Width * (long)ZoneRect(mon.Bounds, s.Zone).Height)
            .Select(s => ((string, Zone)?)(s.MonitorId, s.Zone))
            .FirstOrDefault();
    }

    /// <summary>Cycle stacked clients brought this client (window, character) to the front of its stack.</summary>
    public event Action<nint, string>? StackCycled;

    /// <summary>
    /// Cycle stacked clients: in the stack holding the focused EVE client (or, failing that, the stack under the
    /// mouse pointer), brings the next running client in stack order to the front and gives it focus. A minimized
    /// (or, on a Mac, hidden) one is restored first. Returns the status message.
    /// </summary>
    public string CycleStack()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var layout = ActiveLayout;
        (string MonitorId, Zone Zone)? target = null;
        var focused = FocusedClient();
        if (focused?.Character is { } fc && StackFor(layout, fc) != null && layout.Spots.TryGetValue(fc, out var fs) && StackZone(fc, fs) is { } fz)
            target = (fs.MonitorId, fz);
        else
            target = StackUnderPointer(layout);

        string message;
        if (target is not { } t)
        {
            message = "Cycle stacked clients: there's no stack here. Click into a stacked client, or point at a stack.";
            Status?.Invoke(message, false);
            return message;
        }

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
        bool recent = _lastCycle.Key == key && (DateTime.UtcNow - _lastCycle.At).TotalMilliseconds < 1500;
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
        StackCycled?.Invoke(client.Handle, next);
        long picked = sw.ElapsedMilliseconds;
        if (_os.IsMinimized(client.Handle))
        {
            _os.Restore(client.Handle);
            client.Minimized = false;
            Delay(350, () =>
            {
                if (!_clients.ContainsKey(client.Handle)) return;
                if (!_os.Focus(client.Handle)) _os.Raise(client.Handle);
            });
        }
        else
        {
            // Focus brings the window to the front by itself. On Windows it runs off the UI thread, newest press wins.
            _os.FocusSoon(client.Handle);
        }
        long switched = sw.ElapsedMilliseconds;
        message = $"{placeTitle}: {next} in front ({IndexOf(members, next) + 1} of {members.Count}).";
        // No window refresh here: nothing in the window changes, and a refresh rebuilds every row.
        Status?.Invoke(message, false);
        if (sw.ElapsedMilliseconds > 20)
            Log.Write($"Cycle: {next} took {sw.ElapsedMilliseconds} ms on the UI thread (choose {picked}, focus {switched - picked}, note {sw.ElapsedMilliseconds - switched}).");
        return message;
    }
}
