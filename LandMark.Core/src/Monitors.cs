namespace LandMark;

public sealed class MonitorInfo
{
    /// <summary>Stable hardware identity, so a KVM reconnecting in a different order doesn't matter.</summary>
    public string Id { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public string Model { get; init; } = "";
    /// <summary>Full monitor area, in screen coordinates (real pixels on Windows, points on macOS).</summary>
    public Rectangle Bounds { get; init; }
    /// <summary>Monitor area minus the taskbar (Windows) or menu bar and Dock (macOS).</summary>
    public Rectangle WorkArea { get; init; }
    public bool Primary { get; init; }
    public int ScalePercent { get; init; } = 100;
    /// <summary>Display number shown in LandMark (primary is 1).</summary>
    public int Number { get; set; }

    private Rectangle? _coveredArea;

    /// <summary>
    /// The area a client gets when it covers the taskbar (Windows): the whole display. Defaults to
    /// <see cref="Bounds"/>. Not used on macOS, which has no Dock setting.
    /// </summary>
    public Rectangle CoveredArea
    {
        get => _coveredArea ?? Bounds;
        init => _coveredArea = value;
    }

    /// <summary>Whether the display has a taskbar to keep clear of (Windows; on macOS, the menu bar or Dock).</summary>
    public bool HasTaskbar => WorkArea != CoveredArea;
}

public static class MonitorList
{
    /// <summary>Makes IDs unique, orders displays (primary first, then left to right, top to bottom) and numbers them.</summary>
    public static List<MonitorInfo> Normalize(List<MonitorInfo> list)
    {
        // Make IDs unique even in unusual setups (cloned outputs, missing hardware IDs).
        var seen = new HashSet<string>();
        var result = new List<MonitorInfo>();
        foreach (var m in list)
        {
            var id = m.Id;
            int n = 2;
            while (!seen.Add(id)) id = $"{m.Id}#{n++}";
            result.Add(id == m.Id ? m : new MonitorInfo
            {
                Id = id, DeviceName = m.DeviceName, Model = m.Model, Bounds = m.Bounds,
                WorkArea = m.WorkArea, CoveredArea = m.CoveredArea, Primary = m.Primary, ScalePercent = m.ScalePercent,
            });
        }

        var ordered = result
            .OrderByDescending(m => m.Primary)
            .ThenBy(m => m.Bounds.X)
            .ThenBy(m => m.Bounds.Y)
            .ToList();
        for (int i = 0; i < ordered.Count; i++) ordered[i].Number = i + 1;
        return ordered;
    }

    public static bool SameIds(List<MonitorInfo> a, List<MonitorInfo> b) =>
        a.Select(m => m.Id).OrderBy(x => x).SequenceEqual(b.Select(m => m.Id).OrderBy(x => x));

    public static bool SameGeometry(List<MonitorInfo> a, List<MonitorInfo> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var m in a)
        {
            var o = b.FirstOrDefault(x => x.Id == m.Id);
            if (o == null || o.Bounds != m.Bounds || o.WorkArea != m.WorkArea || o.CoveredArea != m.CoveredArea || o.ScalePercent != m.ScalePercent || o.Primary != m.Primary)
                return false;
        }
        return true;
    }
}
