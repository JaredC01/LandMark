using LandMark.Platform;

namespace LandMark;

public sealed partial class Engine
{
    // ───────────────────────────── Show and minimize all ─────────────────────────────

    /// <summary>
    /// Whether a client is minimized, mostly hidden behind other windows, or in front. Windows of any EVE
    /// process don't count as covering (stacked characters are normal), and neither do always-on-top,
    /// click-through, nearly see-through or hidden windows (overlays, other virtual desktops). A client is "in front"
    /// when at least 80% of it is showing.
    /// </summary>
    public ClientVisibility GetVisibility(TrackedClient c) =>
        GetVisibility(c, _os.CaptureVisibility(), _clients.Values.Select(x => x.Pid).ToHashSet());

    private ClientVisibility GetVisibility(TrackedClient c, Func<nint, IReadOnlyList<CoveringWindow>?> lookup, HashSet<uint> evePids)
    {
        if (_os.IsMinimized(c.Handle))
            // Behind the client in front of its stack, it's as visible as that one, minimized or not.
            return FrontOver(c) is { } front ? GetVisibility(front, lookup, evePids) : Report(c, ClientVisibility.Minimized, null);
        var mode = ResolveMode(c);
        var target = mode == ClientMode.Windowed ? (_os.GetVisibleRect(c.Handle) ?? _os.GetRect(c.Handle)) : _os.GetRect(c.Handle);
        var desktop = Monitors.Count > 0 ? Monitors[0].Bounds : target;
        for (int i = 1; i < Monitors.Count; i++)
            desktop = Rectangle.Union(desktop, Monitors[i].Bounds);
        target.Intersect(desktop);
        if (target.Width <= 0 || target.Height <= 0) return ClientVisibility.Behind;

        // Windows owned by any EVE process never count (extra windows of a client, other clients), nor
        // LandMark's own (combat borders and cycle bubbles sit over clients on every system).
        // The platform already leaves out always-on-top windows (overlays, often invisible, like
        // display-utility snap zones, that no normal window can be raised above), click-through and
        // nearly see-through windows, and windows on other desktops or Spaces.
        var above = lookup(c.Handle);
        if (above == null) return ClientVisibility.Behind;
        uint self = (uint)Environment.ProcessId;
        List<(nint Hwnd, Rectangle Rect)>? covers = null;
        foreach (var w in above)
        {
            if (_clients.ContainsKey(w.Handle) || evePids.Contains(w.ProcessId) || w.ProcessId == self) continue;
            var r = w.Rect;
            r.Intersect(target);
            if (r.Width > 0 && r.Height > 0) (covers ??= []).Add((w.Handle, r));
        }
        if (covers == null) return Report(c, ClientVisibility.InFront, null);

        // Sample a grid of points to measure how much of the client is covered.
        const int cols = 32, rows = 18;
        int covered = 0;
        for (int i = 0; i < cols; i++)
        {
            for (int j = 0; j < rows; j++)
            {
                var p = new Point(target.X + (int)((i + 0.5) * target.Width / cols), target.Y + (int)((j + 0.5) * target.Height / rows));
                foreach (var cover in covers)
                {
                    if (!cover.Rect.Contains(p)) continue;
                    covered++;
                    break; // overlapping windows count a sample only once
                }
            }
        }
        return covered <= cols * rows * 0.2
            ? Report(c, ClientVisibility.InFront, null)
            : Report(c, ClientVisibility.Behind, (covers, 100.0 * covered / (cols * rows)));
    }

    /// <summary>Records a client's visibility, and logs which windows cover it when it first counts as behind.</summary>
    private ClientVisibility Report(TrackedClient c, ClientVisibility v, (List<(nint Hwnd, Rectangle Rect)> Covers, double Percent)? why)
    {
        if (v == ClientVisibility.Behind && c.LastVisibility != ClientVisibility.Behind && why is { } w)
        {
            var details = w.Covers.Select(x => $"{_os.Describe(x.Hwnd)} rect={x.Rect}");
            Log.Write($"{c.Character ?? "A client"} counts as behind other windows ({w.Percent:0}% covered) by: {string.Join("; ", details)}");
        }
        c.LastVisibility = v;
        return v;
    }

    public ClientSummary SummarizeClients(Func<nint, IReadOnlyList<CoveringWindow>?>? lookup = null)
    {
        lookup ??= _os.CaptureVisibility();
        var evePids = _clients.Values.Select(x => x.Pid).ToHashSet();
        int front = 0, behind = 0, minimized = 0;
        foreach (var c in _clients.Values)
        {
            if (!_os.Exists(c.Handle) || !FollowsShowAll(c)) continue;
            switch (GetVisibility(c, lookup, evePids))
            {
                case ClientVisibility.InFront: front++; break;
                case ClientVisibility.Behind: behind++; break;
                default: minimized++; break;
            }
        }
        return new ClientSummary(front, behind, minimized);
    }
}
