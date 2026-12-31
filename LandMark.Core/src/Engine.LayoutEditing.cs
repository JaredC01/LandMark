using LandMark.Platform;

namespace LandMark;

public sealed partial class Engine
{
    /// <summary>Saves where the running EVE clients are on screen right now into the viewed layout.</summary>
    public int Capture() => Capture(ViewedLayout, out _);

    /// <param name="full">Characters that keep the spot they had (or none), because the place they're in is full.</param>
    public int Capture(Layout layout, out List<string> full)
    {
        var captured = new List<(string Name, Spot Spot)>();
        foreach (var c in _clients.Values)
        {
            // One that's only minimized behind its stack's front is saved too, where it comes back up.
            var over = _os.IsMinimized(c.Handle) ? FrontOver(c) : null;
            if (c.Character == null || (over == null && _os.IsMinimized(c.Handle))) continue;
            var mode = over == null ? DetectMode(c.Handle) : ResolveMode(c);
            if (mode == ClientMode.Fullscreen) continue;   // where EVE put it, not a spot; keep the saved one
            var vis = over == null ? VisibleRect(c.Handle, mode) : BehindRect(c, over, mode);
            var mon = MonitorContaining(Monitors, vis);
            if (mon == null) continue;

            var spot = layout.Spots.TryGetValue(c.Character, out var old) ? old.Clone() : new Spot();
            spot.MonitorId = mon.Id;
            spot.Exact = null;
            if (mode == ClientMode.Fullscreen || FillsDisplay(mode))
            {
                spot.Zone = Zone.Full;
            }
            else
            {
                var (zoneWork, scoreWork) = BestZone(mon.WorkArea, vis);
                var (zoneFull, scoreFull) = BestZone(mon.CoveredArea, vis);
                bool monDefault = MonitorTaskbarDefault(mon.Id);
                bool applies = mode == _os.TaskbarSettingMode;
                bool taskbar = !applies || (mon.HasTaskbar ? scoreWork >= scoreFull : monDefault);
                spot.Zone = taskbar ? zoneWork : zoneFull;
                if (applies)
                    spot.Taskbar = taskbar == monDefault ? TaskbarPref.Default : (taskbar ? TaskbarPref.Show : TaskbarPref.Hide);
                if (S.CaptureMode == CaptureMode.ExactPosition)
                    spot.Exact = new ExactRect(vis.X - mon.Bounds.X, vis.Y - mon.Bounds.Y, vis.Width, vis.Height);
            }
            captured.Add((c.Character, spot));
        }
        full = OverTheLimit(layout, captured);
        int n = 0;
        foreach (var (name, spot) in captured)
        {
            if (full.Contains(name)) continue;
            layout.Spots[name] = spot;
            PendingNewCharacters.RemoveAll(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
            n++;
        }
        TidyStacks(layout);
        _store.Save();
        Changed?.Invoke();
        return n;
    }

    /// <summary>Where a client that's minimized behind its stack's front shows when it comes back; if that can't be told, where the front is.</summary>
    private Rectangle BehindRect(TrackedClient c, TrackedClient front, ClientMode mode)
    {
        if (_os.GetRestoreRect(c.Handle, out bool maximized) is { } raw && !maximized)
        {
            if (mode != ClientMode.Windowed) return raw;
            if (c.Insets is { } i) return Rectangle.FromLTRB(raw.Left + i.Left, raw.Top + i.Top, raw.Right - i.Right, raw.Bottom - i.Bottom);
        }
        return VisibleRect(front.Handle, ResolveMode(front));
    }

    /// <summary>
    /// Whose new spots don't fit (<see cref="MaxStackFor"/>, <see cref="MaxPerMonitor"/>). Whoever is already in that
    /// spot stays, even in a layout that has more than fit. Someone turned away keeps the old spot, which can take
    /// the room of another, so it starts over with every one found.
    /// </summary>
    private List<string> OverTheLimit(Layout layout, List<(string Name, Spot Spot)> captured)
    {
        var refused = new List<string>();
        while (true)
        {
            var spots = layout.Spots.Where(kv => captured.All(c => !string.Equals(c.Name, kv.Key, StringComparison.OrdinalIgnoreCase)) || refused.Contains(kv.Key, StringComparer.OrdinalIgnoreCase))
                .Select(kv => (Monitor: kv.Value.MonitorId, Zone: StackZone(kv.Key, kv.Value))).ToList();
            var moving = captured.Where(c => !refused.Contains(c.Name)).Select(c => (c.Name, Monitor: c.Spot.MonitorId, Zone: StackZone(c.Name, c.Spot),
                Old: layout.Spots.TryGetValue(c.Name, out var o) ? (o.MonitorId, Zone: StackZone(c.Name, o)) : default)).ToList();
            string? over = null;
            foreach (var m in moving.OrderBy(m => m.Old.MonitorId != m.Monitor ? 2 : m.Old.Zone != m.Zone ? 1 : 0))
            {
                bool sameMonitor = m.Old.MonitorId == m.Monitor, sameSpot = sameMonitor && m.Old.Zone == m.Zone;
                if ((!sameMonitor && spots.Count(s => s.Monitor == m.Monitor) >= MaxPerMonitor)
                    || (!sameSpot && m.Zone is { } zone && spots.Count(s => s.Monitor == m.Monitor && s.Zone == zone) >= MaxStackFor(zone)))
                {
                    over = m.Name;
                    break;
                }
                spots.Add((m.Monitor, m.Zone));
            }
            if (over == null) return refused;
            refused.Add(over);
        }
    }

    /// <summary>" 2 clients weren't saved because…", or nothing.</summary>
    public string NotSavedNote(IReadOnlyList<string> full) => full.Count == 0 ? ""
        : $" Not saved, because the spot or monitor is full: {string.Join(", ", full.Select(S.DisplayName))}.";

    private static (Zone Zone, double Score) BestZone(Rectangle area, Rectangle r)
    {
        var best = Zone.Full;
        double bestScore = -1;
        foreach (var z in Enum.GetValues<Zone>())
        {
            var score = Overlap(ZoneRect(area, z), r);
            if (score > bestScore)
            {
                bestScore = score;
                best = z;
            }
        }
        return (best, bestScore);
    }

    private static double Overlap(Rectangle a, Rectangle b)
    {
        var i = Rectangle.Intersect(a, b);
        if (i.IsEmpty) return 0;
        double inter = (double)i.Width * i.Height;
        double union = (double)a.Width * a.Height + (double)b.Width * b.Height - inter;
        return union <= 0 ? 0 : inter / union;
    }

    /// <summary>Saves a spot for each character. Clients already on that monitor give up the
    /// space the new one takes and keep the largest piece left. Returns who moved and where.</summary>
    public List<(string Name, Zone Zone)> AssignSpot(IEnumerable<string> names, string monitorId, Zone zone, out List<string> refused)
    {
        var target = ViewedLayout;
        var dropped = names.ToList();
        var moved = new List<(string Name, Zone Zone)>();
        refused = new List<string>();

        // A spot holds at most MaxStackFor(zone) characters, and a monitor MaxPerMonitor over all its spots. Characters
        // already there don't count twice.
        {
            var already = StackMembers(target, monitorId, zone);
            int inSpot = already.Count, onMonitor = target.Spots.Count(kv => kv.Value.MonitorId == monitorId);
            foreach (var n in dropped.ToList())
            {
                if (already.Contains(n, StringComparer.OrdinalIgnoreCase)) continue;
                bool here = target.Spots.TryGetValue(n, out var at) && at.MonitorId == monitorId;
                if (inSpot >= MaxStackFor(zone) || (!here && onMonitor >= MaxPerMonitor))
                {
                    refused.Add(n);
                    dropped.Remove(n);
                    continue;
                }
                inSpot++;
                if (!here) onMonitor++;
            }
            if (dropped.Count == 0) return moved;
        }
        var stackBefore = StackMembers(target, monitorId, zone).ToList();

        // Everyone in a spot moves together, and only to a spot that holds them all: a stack too big for what's left
        // stays where it is, behind the new one.
        var others = target.Spots.Where(kv => !dropped.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)
                                              && kv.Value.MonitorId == monitorId && kv.Value.Exact == null).ToList();
        foreach (var group in others.GroupBy(kv => kv.Value.Zone).ToList())
        {
            var newZone = MakeRoom(group.Key, zone);
            if (newZone == group.Key || others.Count(kv => kv.Value.Zone == newZone) + group.Count() > MaxStackFor(newZone)) continue;
            foreach (var kv in group)
            {
                kv.Value.Zone = newZone;
                moved.Add((kv.Key, newZone));
            }
        }

        foreach (var name in dropped)
        {
            var spot = target.Spots.TryGetValue(name, out var old) ? old : new Spot();
            spot.MonitorId = monitorId;
            spot.Zone = zone;
            spot.Exact = null;
            target.Spots[name] = spot;
            PendingNewCharacters.RemoveAll(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
        }
        JoinStack(target, monitorId, zone, stackBefore, dropped);
        _store.Save();
        Changed?.Invoke();
        return moved;
    }

    // Zones as quarters of a monitor: top-left 1, top-right 2, bottom-left 4, bottom-right 8.
    public static int ZoneMask(Zone z) => z switch
    {
        Zone.TopLeft => 1,
        Zone.TopRight => 2,
        Zone.BottomLeft => 4,
        Zone.BottomRight => 8,
        Zone.TopHalf => 3,
        Zone.BottomHalf => 12,
        Zone.LeftHalf => 5,
        Zone.RightHalf => 10,
        _ => 15,
    };

    private static int Quarters(int mask) => System.Numerics.BitOperations.PopCount((uint)mask);

    /// <summary>Where an existing client goes when a new one is dropped onto part of its space.
    /// Dropping on Full shares the monitor, so nothing moves.</summary>
    public static Zone MakeRoom(Zone existing, Zone dropped)
    {
        if (dropped == Zone.Full) return existing;
        int own = ZoneMask(existing), taken = ZoneMask(dropped);
        if ((own & taken) == 0) return existing;
        int remaining = own & ~taken;
        if (remaining == 0) return existing;

        Zone? best = null;
        foreach (var z in Enum.GetValues<Zone>())
        {
            int m = ZoneMask(z);
            if ((m & ~remaining) != 0) continue;
            if (best == null)
            {
                best = z;
                continue;
            }
            int bm = ZoneMask(best.Value);
            bool larger = Quarters(m) > Quarters(bm);
            bool sideBySide = Quarters(m) == Quarters(bm)
                              && (z is Zone.LeftHalf or Zone.RightHalf)
                              && !(best.Value is Zone.LeftHalf or Zone.RightHalf);
            if (larger || sideBySide) best = z;
        }
        return best ?? existing;
    }

    public void Unassign(IEnumerable<string> names)
    {
        foreach (var name in names) ViewedLayout.Spots.Remove(name);
        TidyStacks(ViewedLayout);
        _store.Save();
        Changed?.Invoke();
    }
}
