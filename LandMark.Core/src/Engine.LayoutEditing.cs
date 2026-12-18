using LandMark.Platform;

namespace LandMark;

public sealed partial class Engine
{
    /// <summary>Saves where the running EVE clients are on screen right now into the viewed layout.</summary>
    public int Capture() => Capture(ViewedLayout);

    public int Capture(Layout layout)
    {
        int n = 0;
        foreach (var c in _clients.Values)
        {
            if (c.Character == null || _os.IsMinimized(c.Handle)) continue;
            var mode = DetectMode(c.Handle);
            if (mode == ClientMode.Fullscreen) continue;   // where EVE put it, not a spot; keep the saved one
            var vis = VisibleRect(c.Handle, mode);
            var mon = MonitorContaining(Monitors, vis);
            if (mon == null) continue;

            var spot = layout.Spots.TryGetValue(c.Character, out var old) ? old : new Spot();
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
            layout.Spots[c.Character] = spot;
            PendingNewCharacters.RemoveAll(p => string.Equals(p, c.Character, StringComparison.OrdinalIgnoreCase));
            n++;
        }
        TidyStacks(layout);
        _store.Save();
        Changed?.Invoke();
        return n;
    }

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

        // A spot holds at most MaxStackFor(zone) characters. Characters already in that stack don't count twice.
        {
            var already = StackMembers(target, monitorId, zone);
            var newcomers = dropped.Where(n => !already.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
            int room = MaxStackFor(zone) - already.Count;
            if (newcomers.Count > room)
            {
                refused = newcomers.Skip(Math.Max(0, room)).ToList();
                var drop = refused;
                dropped.RemoveAll(n => drop.Contains(n, StringComparer.OrdinalIgnoreCase));
                if (dropped.Count == 0) return moved;
            }
        }
        var stackBefore = StackMembers(target, monitorId, zone).ToList();

        foreach (var kv in target.Spots)
        {
            if (dropped.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)) continue;
            var other = kv.Value;
            if (other.MonitorId != monitorId || other.Exact != null) continue;
            var newZone = MakeRoom(other.Zone, zone);
            if (newZone != other.Zone)
            {
                other.Zone = newZone;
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
