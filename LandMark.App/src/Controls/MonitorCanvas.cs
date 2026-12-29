using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Rectangle = System.Drawing.Rectangle;

namespace LandMark.Controls;

/// <summary>
/// Shows monitors as arranged in the OS display settings. Characters are dropped onto a 3×3 target:
/// corners give quadrants, edges give halves, and the center gives full.
/// </summary>
internal sealed class MonitorCanvas : Control
{
    private sealed class Tile
    {
        public string Id = "";
        /// <summary><see cref="Pill"/>: Show / Hide taskbar or Forget. <see cref="Cycle"/>: Cycle together / separately. Empty when not drawn.</summary>
        public Rect Rect, Header, Body, Pill, Cycle;
        public bool Ghost;
        public MonitorInfo? Info;
        public Rectangle MonitorBounds;
        public bool HasTaskbar;
    }

    /// <summary>A drawn block: its names, and where each name is drawn (so one name can be dragged on its own). <paramref name="Stack"/> is true for a stack.</summary>
    private sealed record Block(Rect Rect, List<string> Names, string MonitorId, List<(Rect Rect, string Name)> Rows, bool Stack);

    private static readonly Zone[,] Grid =
    {
        { Zone.TopLeft, Zone.TopHalf, Zone.TopRight },
        { Zone.LeftHalf, Zone.Full, Zone.RightHalf },
        { Zone.BottomLeft, Zone.BottomHalf, Zone.BottomRight },
    };

    private readonly Engine _engine;
    private readonly List<Tile> _tiles = new();
    private readonly List<Block> _blocks = new();
    private bool _dragActive;
    private string? _hoverTile;
    private Zone _hoverZone;
    private bool _hoverFullOnly;

    /// <summary>Tooltip for fixed window characters on a Mac (map blocks and the Spot column).</summary>
    public const string FullscreenTip = "LandMark doesn't move clients in EVE's Fullscreen mode. EVE opens them on the display picked in its own display settings. To place this client with LandMark, switch it to Fixed Window or Windowed.";
    public const string FullOnlyTip = "Fixed window clients always fill their display: macOS doesn't let LandMark resize them. To use halves or corners, switch EVE to Windowed.";
    private bool _actual;

    /// <summary>A character to outline (from a "New character seen" Assign).</summary>
    public string? Highlight { get; set; }
    /// <summary>How a character's name is shown (its nickname while in use). Names stay the keys for dragging and menus.</summary>
    public Func<string, string> Display { get; set; } = n => n;

    /// <summary>A disconnected display's Forget pill was clicked.</summary>
    public event Action<string>? ForgetRequested;

    /// <summary>A name's right-click menu item was chosen: (character, "stack-front" / "stack-up" / "stack-down" / "unassign").</summary>
    public event Action<string, string>? NameAction;

    /// <summary>The names being dragged (set by the window while a drag is on), so a stack can show where a name would go.</summary>
    public IReadOnlyList<string>? DragNames { get; set; }

    /// <summary>While dragging a stacked name over its own stack: the block and the insertion point (0 = before the first).</summary>
    private (Block Block, int Insert)? _reorder;
    private string? _hoverName;

    public MonitorCanvas(Engine engine)
    {
        _engine = engine;
        ClipToBounds = true;
    }

    private static bool Mac => PlatformFactory.IsMac;
    private static double Small => Palette.FontSize * 0.88;

    /// <summary>When on, the map shows monitors at true scale and dragging is paused.</summary>
    public bool ActualSizes
    {
        get => _actual;
        set { _actual = value; InvalidateVisual(); }
    }

    // ───────────────────────────── Layout ─────────────────────────────
    //
    // Every monitor is drawn at the same size (shorter side 169, so a 16:9 screen is 300 × 169),
    // whatever its resolution, so drop targets never shrink. Monitors keep their real neighbors: left,
    // right, above, below, and edges that line up stay lined up. "Actual sizes" redraws the same space
    // to true scale, view only.

    private const double ShortSide = 169, Gap = 10, Pad = 16, NoticeHeight = 22, HeaderHeight = 26, Inset = 5;

    private sealed class Entry
    {
        public string Id = "";
        public Rectangle B;
        public bool Ghost;
        public bool Primary;
        public MonitorInfo? Info;
        public double X, Y, W, H;
        public int Order;
    }

    private List<Entry> Entries()
    {
        var list = new List<Entry>();
        foreach (var m in _engine.Monitors)
            list.Add(new Entry { Id = m.Id, B = m.Bounds, Info = m, Primary = m.Primary });

        // Disconnected displays keep their last position, nudged aside if something now sits there.
        foreach (var k in _engine.GetGhosts())
        {
            var b = k.Bounds;
            if (b.Width <= 0 || b.Height <= 0) continue;
            int guard = 0;
            while (list.Any(x => x.B.IntersectsWith(b)) && guard++ < 20)
            {
                var union = list.Select(x => x.B).Aggregate(Rectangle.Union);
                b = new Rectangle(union.Right, b.Y, b.Width, b.Height);
            }
            list.Add(new Entry { Id = k.Id, B = b, Ghost = true });
        }
        return list;
    }

    private static double Overlap(double a1, double a2, double b1, double b2) => Math.Min(a2, b2) - Math.Max(a1, b1);

    private static double AlignY(Entry m, Entry p) =>
        Math.Abs(m.B.Top - p.B.Top) <= 2 ? p.Y
        : Math.Abs(m.B.Bottom - p.B.Bottom) <= 2 ? p.Y + p.H - m.H
        : p.Y + (m.B.Top - p.B.Top) / (double)p.B.Height * p.H;

    private static double AlignX(Entry m, Entry p) =>
        Math.Abs(m.B.Left - p.B.Left) <= 2 ? p.X
        : Math.Abs(m.B.Right - p.B.Right) <= 2 ? p.X + p.W - m.W
        : p.X + (m.B.Left - p.B.Left) / (double)p.B.Width * p.W;

    private static bool TryPlaceNextTo(Entry m, Entry p, double gap)
    {
        const int tol = 2;
        bool vert = Overlap(m.B.Top, m.B.Bottom, p.B.Top, p.B.Bottom) > 0;
        bool horz = Overlap(m.B.Left, m.B.Right, p.B.Left, p.B.Right) > 0;
        if (vert && Math.Abs(m.B.Left - p.B.Right) <= tol) { m.X = p.X + p.W + gap; m.Y = AlignY(m, p); return true; }
        if (vert && Math.Abs(m.B.Right - p.B.Left) <= tol) { m.X = p.X - m.W - gap; m.Y = AlignY(m, p); return true; }
        if (horz && Math.Abs(m.B.Top - p.B.Bottom) <= tol) { m.Y = p.Y + p.H + gap; m.X = AlignX(m, p); return true; }
        if (horz && Math.Abs(m.B.Bottom - p.B.Top) <= tol) { m.Y = p.Y - m.H - gap; m.X = AlignX(m, p); return true; }
        return false;
    }

    /// <summary>
    /// The layout preview's equal-size arrangement of the connected monitors, for smaller monitor drawings elsewhere
    /// (Settings › Client Audio): each monitor's rect, from 0,0, and the size of the whole arrangement.
    /// </summary>
    public static (List<(MonitorInfo Monitor, Rect Rect)> Tiles, Size Size) EqualTiles(IEnumerable<MonitorInfo> monitors, double shortSide, double gap)
    {
        var es = monitors.Select(m => new Entry { Id = m.Id, B = m.Bounds, Info = m, Primary = m.Primary }).ToList();
        if (es.Count == 0) return ([], default);
        var size = LayoutEqual(es, shortSide, gap);
        return (es.Select(e => (e.Info!, new Rect(e.X, e.Y, e.W, e.H))).ToList(), size);
    }

    /// <summary>Places equal-size tiles. Returns the size of the arrangement.</summary>
    private static Size LayoutEqual(List<Entry> es, double shortSide = ShortSide, double gap = Gap)
    {
        foreach (var e in es)
        {
            if (e.B.Width >= e.B.Height) { e.H = shortSide; e.W = shortSide * e.B.Width / e.B.Height; }
            else { e.W = shortSide; e.H = shortSide * e.B.Height / e.B.Width; }
        }

        var first = es.FirstOrDefault(e => e.Primary) ?? es[0];
        first.X = 0;
        first.Y = 0;
        var placed = new List<Entry> { first };
        for (int pass = 0; pass < es.Count * 2 && placed.Count < es.Count; pass++)
        {
            foreach (var m in es)
            {
                if (placed.Contains(m)) continue;
                foreach (var p in placed)
                {
                    if (!TryPlaceNextTo(m, p, gap)) continue;
                    placed.Add(m);
                    break;
                }
            }
        }
        // Anything that doesn't touch another display goes to the right.
        foreach (var m in es.Where(e => !placed.Contains(e)).ToList())
        {
            m.X = placed.Max(p => p.X + p.W) + gap;
            m.Y = 0;
            placed.Add(m);
        }
        for (int i = 0; i < placed.Count; i++) placed[i].Order = i;

        // Equal sizes can make neighbors collide; push later ones apart.
        for (int round = 0; round < 6; round++)
        {
            foreach (var a in placed)
            {
                foreach (var b in placed)
                {
                    if (b.Order <= a.Order) continue;
                    double ox = Overlap(a.X, a.X + a.W, b.X, b.X + b.W);
                    double oy = Overlap(a.Y, a.Y + a.H, b.Y, b.Y + b.H);
                    if (ox > -gap + 0.5 && oy > -gap + 0.5)
                    {
                        if (ox < oy) b.X += (b.X >= a.X ? 1 : -1) * (ox + gap);
                        else b.Y += (b.Y >= a.Y ? 1 : -1) * (oy + gap);
                    }
                }
            }
        }

        double minX = es.Min(e => e.X), minY = es.Min(e => e.Y);
        foreach (var e in es) { e.X -= minX; e.Y -= minY; }
        return new Size(es.Max(e => e.X + e.W), es.Max(e => e.Y + e.H));
    }

    /// <summary>The size the map needs to show every monitor at full tile size.</summary>
    public Size PreferredMapSize()
    {
        var es = Entries();
        if (es.Count == 0) return new Size(400, 200);
        var size = LayoutEqual(es);
        return new Size(Math.Ceiling(size.Width) + 2 * Pad, Math.Ceiling(size.Height) + 2 * Pad);
    }

    private void Compute()
    {
        _tiles.Clear();
        var es = Entries();
        if (es.Count == 0) return;
        double w = Bounds.Width, h = Bounds.Height;

        if (!_actual)
        {
            var size = LayoutEqual(es);
            double ox = (w - size.Width) / 2, oy = Math.Max(Pad, (h - size.Height) / 2);
            foreach (var e in es) AddTile(e, new Rect(Math.Round(ox + e.X), Math.Round(oy + e.Y), Math.Round(e.W), Math.Round(e.H)));
        }
        else
        {
            var all = es.Select(e => e.B).Aggregate(Rectangle.Union);
            double availW = w - 2 * Pad, availH = h - 2 * Pad - NoticeHeight;
            double scale = Math.Min(availW / all.Width, availH / all.Height);
            if (scale <= 0) return;
            double ox = (w - all.Width * scale) / 2 - all.X * scale;
            double oy = Pad + NoticeHeight + (availH - all.Height * scale) / 2 - all.Y * scale;
            const double g = 3;
            foreach (var e in es)
            {
                var r = new Rect(new Point(e.B.Left * scale + ox + g, e.B.Top * scale + oy + g),
                                 new Point(e.B.Right * scale + ox - g, e.B.Bottom * scale + oy - g));
                AddTile(e, r);
            }
        }
    }

    private void AddTile(Entry e, Rect r)
    {
        double header = Math.Min(HeaderHeight, r.Height / 2);
        _tiles.Add(new Tile
        {
            Id = e.Id,
            Rect = r,
            Header = new Rect(r.X, r.Y, r.Width, header),
            Body = new Rect(new Point(r.Left + Inset, r.Top + header), new Point(r.Right - Inset, r.Bottom - Inset)),
            Ghost = e.Ghost,
            Info = e.Info,
            MonitorBounds = e.B,
            HasTaskbar = e.Info?.HasTaskbar ?? false,
        });
    }

    private const double StripHeight = 8, MenuBarHeight = 5;

    /// <summary>macOS: menu bar and Dock insets of a display, in tile pixels (top, bottom, left, right).</summary>
    private static (double Top, double Bottom, double Left, double Right) MacInsets(Tile t)
    {
        if (t.Info is not { } m || t.Ghost) return (0, 0, 0, 0);
        double top = m.WorkArea.Top > m.Bounds.Top ? MenuBarHeight : 0;
        double bottom = m.WorkArea.Bottom < m.Bounds.Bottom - 2 ? StripHeight : 0;
        double left = m.WorkArea.Left > m.Bounds.Left + 2 ? StripHeight : 0;
        double right = m.WorkArea.Right < m.Bounds.Right - 2 ? StripHeight : 0;
        return (top, bottom, left, right);
    }

    private Rect BlockRect(Tile t, Spot spot)
    {
        var body = t.Body;
        if (spot.Exact is { } ex && t.MonitorBounds.Width > 0 && t.MonitorBounds.Height > 0)
        {
            double sx = body.Width / t.MonitorBounds.Width, sy = body.Height / t.MonitorBounds.Height;
            return new Rect(body.X + ex.X * sx, body.Y + ex.Y * sy, Math.Max(6, ex.Width * sx), Math.Max(6, ex.Height * sy));
        }
        var area = body;
        if (Mac)
        {
            // Below the menu bar and clear of the Dock (macOS caps window height above it).
            var (top, bottom, left, right) = MacInsets(t);
            area = new Rect(new Point(body.Left + left, body.Top + top), new Point(body.Right - right, body.Bottom - bottom));
        }
        else if (!t.Ghost && t.HasTaskbar && _engine.EffectiveTaskbar(spot, t.Id))
        {
            area = new Rect(body.X, body.Y, body.Width, body.Height - StripHeight);
        }
        return ZoneRect(area, spot.Zone).Deflate(1);
    }

    private static Rect ZoneRect(Rect a, Zone z)
    {
        double hw = a.Width / 2, hh = a.Height / 2;
        return z switch
        {
            Zone.LeftHalf => new Rect(a.X, a.Y, hw, a.Height),
            Zone.RightHalf => new Rect(a.X + hw, a.Y, a.Width - hw, a.Height),
            Zone.TopHalf => new Rect(a.X, a.Y, a.Width, hh),
            Zone.BottomHalf => new Rect(a.X, a.Y + hh, a.Width, a.Height - hh),
            Zone.TopLeft => new Rect(a.X, a.Y, hw, hh),
            Zone.TopRight => new Rect(a.X + hw, a.Y, a.Width - hw, hh),
            Zone.BottomLeft => new Rect(a.X, a.Y + hh, hw, a.Height - hh),
            Zone.BottomRight => new Rect(a.X + hw, a.Y + hh, a.Width - hw, a.Height - hh),
            _ => a,
        };
    }

    // ───────────────────────────── Painting ─────────────────────────────

    public override void Render(DrawingContext ctx)
    {
        var bounds = new Rect(Bounds.Size);
        ctx.DrawRectangle(Palette.CanvasBack, Draw.Pen(Palette.Border), bounds.Deflate(0.5), 6, 6);
        Compute();
        _blocks.Clear();

        if (_tiles.Count == 0)
        {
            Draw.TextIn(ctx, "No displays found", Palette.FontSize, Palette.Muted, bounds, HAlign.Center);
            return;
        }

        if (_actual)
            Draw.TextIn(ctx, "Actual sizes: view only. Turn it off to drag characters.", Small, Palette.WarnText,
                new Rect(Pad, 6, Math.Max(1, bounds.Width - 2 * Pad), NoticeHeight));

        foreach (var t in _tiles.Where(t => t.Ghost)) DrawTile(ctx, t);
        foreach (var t in _tiles.Where(t => !t.Ghost)) DrawTile(ctx, t);

        // Characters with the same spot (Full, a half or a quarter; on a Mac every fixed window character is Full)
        // are one block, drawn as a stack in stack order when there are two or more. Exact positions group as before.
        var layout = _engine.ViewedLayout;
        var groups = layout.Spots
            .GroupBy(kv => (kv.Value.MonitorId, Key: _engine.StackZone(kv.Key, kv.Value) is { } z ? z.ToString() : "exact:" + kv.Value.Exact))
            // Full blocks first, so halves, quarters and exact spots on the same monitor are drawn (and hit) on top of them.
            .OrderBy(g => g.Key.Key == nameof(Zone.Full) ? 0 : 1)
            .ToList();
        var behindStrips = new List<Action>();
        foreach (var grp in groups)
        {
            var tile = _tiles.FirstOrDefault(t => t.Id == grp.Key.MonitorId);
            if (tile == null) continue;
            var first = grp.First();
            if (_engine.StackZone(first.Key, first.Value) is not { } zone)
            {
                var names = grp.Select(kv => kv.Key).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
                var r = BlockRect(tile, first.Value);
                _blocks.Add(new Block(r, names, tile.Id, DrawBlock(ctx, tile, r, r, names, false, false), false));
                continue;
            }

            var members = _engine.StackMembers(layout, tile.Id, zone).ToList();
            bool fullOnly = zone == Zone.Full && members.All(_engine.AlwaysFull);
            var spot = grp.FirstOrDefault(kv => !_engine.AlwaysFull(kv.Key)).Value ?? first.Value;
            // A fixed window client (Mac) covers the whole display, menu bar included.
            var rect = fullOnly ? tile.Body.Deflate(1) : BlockRect(tile, new Spot { MonitorId = spot.MonitorId, Zone = zone, Taskbar = spot.Taskbar });

            // A Full spot under halves or quarters: its names go to the part nothing covers, or along the bottom
            // ("Behind: …") when everything is covered, so no character is ever hidden.
            var content = rect;
            bool covered = false, behind = false;
            if (zone == Zone.Full)
            {
                int mask = layout.Spots.Where(kv => kv.Value.MonitorId == tile.Id && kv.Value.Exact == null
                                                     && _engine.StackZone(kv.Key, kv.Value) is { } z && z != Zone.Full)
                    .Aggregate(0, (m, kv) => m | Engine.ZoneMask(kv.Value.Zone));
                covered = mask != 0;
                if (covered && LargestFree(15 & ~mask) is { } free)
                    content = BlockRect(tile, new Spot { MonitorId = spot.MonitorId, Zone = free, Taskbar = spot.Taskbar }).Deflate(1);
                else if (covered) behind = true;
            }

            if (behind)
            {
                DrawFrame(ctx, tile, rect, members, dashed: true);
                var stripRows = BehindRows(rect, members);
                behindStrips.Add(() => DrawBehind(ctx, tile, rect, stripRows));
                _blocks.Add(new Block(rect, members, tile.Id, stripRows, false));
                continue;
            }
            var rows = members.Count > 1
                ? DrawStack(ctx, tile, rect, content, members, zone, fullOnly, covered)
                : DrawBlock(ctx, tile, rect, content, members, fullOnly, covered);
            _blocks.Add(new Block(rect, members, tile.Id, rows, members.Count > 1));
        }
        foreach (var strip in behindStrips) strip();

        if (!_dragActive) return;
        if (_reorder is { } ro)
        {
            var rows = ro.Block.Rows;
            var at = ro.Insert < rows.Count ? rows[ro.Insert].Rect : rows[^1].Rect;
            double y = ro.Insert < rows.Count ? at.Top : at.Bottom;
            ctx.DrawRectangle(Palette.IsDark ? Brushes.White : Palette.Text, null, new Rect(at.X, y - 1, at.Width, 2));
            return;
        }
        if (_hoverFullOnly)
        {
            // Fixed window characters (Mac): no zone grid; the whole display lights up.
            if (_tiles.FirstOrDefault(t => t.Id == _hoverTile) is { } full)
            {
                var z = full.Body;
                ctx.DrawRectangle(Palette.HoverFill, Draw.Pen(Palette.AccentBorder, 2), z.Deflate(1));
                const string label = "Fills the display";
                var size = Draw.Measure(label, Small);
                var box = new Rect(z.Center.X - size.Width / 2 - 8, z.Center.Y - size.Height / 2 - 3, size.Width + 16, size.Height + 6);
                ctx.DrawRectangle(Palette.WindowBack, Draw.Pen(Palette.AccentBorder), box, Draw.ControlRadius, Draw.ControlRadius);
                Draw.TextIn(ctx, label, Small, Palette.AccentText, box, HAlign.Center);
            }
            return;
        }
        var dash = Draw.Pen(Palette.Border, 1, dashed: true);
        foreach (var t in _tiles.Where(t => !t.Ghost))
        {
            var b = t.Body;
            for (int i = 1; i < 3; i++)
            {
                double x = b.X + b.Width * i / 3, y = b.Y + b.Height * i / 3;
                ctx.DrawLine(dash, new Point(x, b.Top), new Point(x, b.Bottom));
                ctx.DrawLine(dash, new Point(b.Left, y), new Point(b.Right, y));
            }
        }
        var hover = _tiles.FirstOrDefault(t => t.Id == _hoverTile);
        if (hover != null)
        {
            var z = ZoneRect(hover.Body, _hoverZone);
            ctx.DrawRectangle(Palette.HoverFill, Draw.Pen(Palette.AccentBorder, 2), z.Deflate(1));
        }
    }

    private void DrawTile(DrawingContext ctx, Tile t)
    {
        if (t.Ghost) ctx.DrawRectangle(null, Draw.Pen(Palette.Muted, 1, dashed: true), t.Rect.Deflate(0.5), 5, 5);
        else ctx.DrawRectangle(Palette.Surface, Draw.Pen(Palette.Border), t.Rect.Deflate(0.5), 5, 5);

        // Header: label on the left, buttons on the right: Show taskbar / Hide taskbar (Windows; none on macOS), or
        // Forget for a disconnected display; before it, Cycle together / Cycle separately where stacks are side by side.
        string? pillText = null;
        bool pillOn = false, pillClickable = true;
        if (t.Ghost) pillText = "Forget";
        else if (Mac) { }
        else if (!t.HasTaskbar) { pillText = $"No {Words.Taskbar}"; pillClickable = false; }
        else { pillOn = _engine.MonitorTaskbarDefault(t.Id); pillText = $"{(pillOn ? "Show" : "Hide")} {Words.Taskbar}"; }

        double labelRight = t.Header.Right - 5;
        t.Pill = t.Cycle = default;
        string? cycleText = null;
        bool together = false;
        if (!t.Ghost && _engine.SplitStacks(_engine.ViewedLayout, t.Id).Count > 0)
        {
            together = _engine.CyclesTogether(_engine.ViewedLayout, t.Id);
            cycleText = together ? "Cycle together" : "Cycle separately";
        }
        // The resolution and scale show with Actual sizes on, and come first there: a button only shows if it still fits.
        string main = t.Info is { } info ? $"{info.Number}{(info.Primary ? " · primary" : "")}" : "";
        string? sub = _actual && t.Info is { } i ? $"{i.Bounds.Width}×{i.Bounds.Height} · {i.ScalePercent}%" : null;
        if (sub != null)
        {
            double room = labelRight - (t.Header.X + 7 + Draw.Measure(main, Small).Width + 6 + Draw.Measure(sub, Small).Width);
            double Wide(string? text) => text == null ? 0 : Draw.Measure(text, Small).Width + 18;
            if (Wide(pillText) > room) pillText = null;
            if (Wide(pillText) + Wide(cycleText) > room) cycleText = null;
        }
        if (pillText != null)
        {
            var size = Draw.Measure(pillText, Small);
            double pw = size.Width + 12, ph = size.Height + 6;
            var pill = new Rect(t.Header.Right - 5 - pw, t.Header.Y + (t.Header.Height - ph) / 2 + 1, pw, ph);
            if (pillClickable)
            {
                t.Pill = pill;
                ctx.DrawRectangle(pillOn ? Palette.AccentFill : null, Draw.Pen(pillOn ? Palette.AccentBorder : Palette.Border), pill.Deflate(0.5), Draw.ControlRadius - 0.5, Draw.ControlRadius - 0.5);
            }
            Draw.TextIn(ctx, pillText, Small, pillOn ? Palette.AccentText : pillClickable ? Palette.Text : Palette.Muted, pill, HAlign.Center, ellipsis: false);
            labelRight = pill.X - 6;
        }
        if (cycleText != null)
        {
            var size = Draw.Measure(cycleText, Small);
            double pw = size.Width + 12, ph = size.Height + 6;
            var pill = new Rect(labelRight - pw, t.Header.Y + (t.Header.Height - ph) / 2 + 1, pw, ph);
            t.Cycle = pill;
            ctx.DrawRectangle(together ? Palette.AccentFill : null, Draw.Pen(together ? Palette.AccentBorder : Palette.Border), pill.Deflate(0.5), Draw.ControlRadius - 0.5, Draw.ControlRadius - 0.5);
            Draw.TextIn(ctx, cycleText, Small, together ? Palette.AccentText : Palette.Text, pill, HAlign.Center, ellipsis: false);
            labelRight = pill.X - 6;
        }

        var labelRect = new Rect(new Point(t.Header.X + 7, t.Header.Y + 1), new Point(Math.Max(t.Header.X + 8, labelRight), t.Header.Bottom));
        if (labelRect.Width > 4)
        {
            if (t.Ghost)
            {
                Draw.TextIn(ctx, "Disconnected", Small, Palette.WarnText, labelRect);
            }
            else if (t.Info != null)
            {
                var mainW = Draw.Measure(main, Small).Width;
                Draw.TextIn(ctx, main, Small, Palette.Text, labelRect);
                if (sub != null)
                    Draw.TextIn(ctx, sub, Small, Palette.Muted, new Rect(labelRect.X + mainW + 6, labelRect.Y, Math.Max(1, labelRect.Width - mainW - 6), labelRect.Height));
            }
        }

        if (t.Ghost) return;
        var body = t.Body;
        if (Mac)
        {
            // Each display's menu bar, and the Dock where it is.
            var (top, bottom, left, right) = MacInsets(t);
            if (top > 0) ctx.DrawRectangle(Palette.TaskbarStrip, null, new Rect(body.X, body.Y, body.Width, top));
            if (bottom > 0) ctx.DrawRectangle(Palette.TaskbarStrip, null, new Rect(body.X + body.Width / 4, body.Bottom - bottom, body.Width / 2, bottom), 3, 3);
            if (left > 0) ctx.DrawRectangle(Palette.TaskbarStrip, null, new Rect(body.X, body.Y + body.Height / 4, left, body.Height / 2), 3, 3);
            if (right > 0) ctx.DrawRectangle(Palette.TaskbarStrip, null, new Rect(body.Right - right, body.Y + body.Height / 4, right, body.Height / 2), 3, 3);
        }
        else if (t.HasTaskbar && _engine.MonitorTaskbarDefault(t.Id))
        {
            ctx.DrawRectangle(Palette.TaskbarStrip, null, new Rect(body.X, body.Bottom - StripHeight, body.Width, StripHeight));
        }
    }

    /// <summary>The largest zone made only of free quarters (mask bits), preferring side-by-side halves, or null.</summary>
    private static Zone? LargestFree(int free)
    {
        Zone? best = null;
        foreach (var z in Enum.GetValues<Zone>())
        {
            int m = Engine.ZoneMask(z);
            if ((m & ~free) != 0) continue;
            if (best == null) { best = z; continue; }
            int q = System.Numerics.BitOperations.PopCount((uint)m), bq = System.Numerics.BitOperations.PopCount((uint)Engine.ZoneMask(best.Value));
            bool sideBySide = q == bq && z is Zone.LeftHalf or Zone.RightHalf && best.Value is not (Zone.LeftHalf or Zone.RightHalf);
            if (q > bq || sideBySide) best = z;
        }
        return best;
    }

    /// <summary>A block's fill and edge; dashed when other spots on the monitor sit on top of it.</summary>
    private void DrawFrame(DrawingContext ctx, Tile t, Rect r, List<string> names, bool dashed)
    {
        bool ghost = t.Ghost;
        bool highlighted = Highlight != null && names.Contains(Highlight, StringComparer.OrdinalIgnoreCase);
        double thick = highlighted ? 2 : 1;
        ctx.DrawRectangle(ghost ? Palette.WarnFill : Palette.AccentFill,
            Draw.Pen(ghost ? Palette.WarnBorder : Palette.AccentBorder, thick, dashed && !highlighted), r.Deflate(thick / 2));
    }

    /// <summary>Where each name goes in a "Behind: a, b" line along the bottom of a fully covered Full block.</summary>
    private List<(Rect Rect, string Name)> BehindRows(Rect r, List<string> names)
    {
        var rows = new List<(Rect, string)>();
        double lineH = Draw.Measure("Ag", Small).Height;
        double y = r.Bottom - lineH - 3;
        double x = r.X + 6 + Draw.Measure("Behind: ", Small).Width;
        foreach (var n in names)
        {
            double w = Draw.Measure(Display(n), Small).Width;
            if (x + w > r.Right - 4) break;
            rows.Add((new Rect(x, y, w, lineH), n));
            x += w + Draw.Measure(", ", Small).Width;
        }
        return rows;
    }

    private void DrawBehind(DrawingContext ctx, Tile t, Rect r, List<(Rect Rect, string Name)> rows)
    {
        double lineH = Draw.Measure("Ag", Small).Height;
        var bar = new Rect(r.X + 1, r.Bottom - lineH - 5, r.Width - 2, lineH + 4);
        ctx.DrawRectangle(t.Ghost ? Palette.WarnFill : Palette.AccentFill, null, bar);
        Draw.TextIn(ctx, "Behind:", Small, Palette.Muted, new Rect(r.X + 6, bar.Y + 2, 60, lineH), ellipsis: false);
        for (int i = 0; i < rows.Count; i++)
        {
            var (rect, n) = rows[i];
            if (n == _hoverName && !_dragActive) ctx.DrawRectangle(Palette.HoverFill, null, rect.Inflate(new Thickness(2, 0)), 2, 2);
            var color = _engine.IsRunning(n) ? (t.Ghost ? Palette.WarnText : Palette.AccentText) : Palette.Muted;
            Draw.TextIn(ctx, Display(n) + (i < rows.Count - 1 ? "," : ""), Small, color, new Rect(rect.X, rect.Y, rect.Width + 6, rect.Height), ellipsis: false);
        }
    }

    private List<(Rect Rect, string Name)> DrawBlock(DrawingContext ctx, Tile t, Rect frame, Rect r, List<string> names, bool fullOnly, bool dashed)
    {
        var rows = new List<(Rect, string)>();
        bool ghost = t.Ghost;
        DrawFrame(ctx, t, frame, names, dashed);

        using (ctx.PushClip(r.Deflate(2)))
        {
            double lineH = Draw.Measure("Ag", Small).Height;
            double y = r.Y + 3;
            foreach (var n in names)
            {
                if (y + lineH > r.Bottom) break;
                var row = new Rect(r.X + 3, y, Math.Max(1, r.Width - 6), lineH);
                if (names.Count > 1 && n == _hoverName && !_dragActive) ctx.DrawRectangle(Palette.HoverFill, null, row, 2, 2);
                var color = _engine.IsRunning(n) ? (ghost ? Palette.WarnText : Palette.AccentText) : Palette.Muted;
                Draw.TextIn(ctx, Display(n), Small, color, new Rect(r.X + 5, y, Math.Max(1, r.Width - 8), lineH));
                rows.Add((row, n));
                y += lineH;
            }
            if (names.Count == 1 && _engine.IsFullscreenCharacter(names[0]) && y + lineH <= r.Bottom)
                Draw.TextIn(ctx, "Fullscreen · not moved", Small, Palette.Muted, new Rect(r.X + 5, y + 2, Math.Max(1, r.Width - 8), lineH));
            else if (fullOnly && y + lineH <= r.Bottom)
                Draw.TextIn(ctx, "Fixed window · whole display", Small, Palette.Muted, new Rect(r.X + 5, y + 2, Math.Max(1, r.Width - 8), lineH));
        }
        return rows;
    }

    /// <summary>
    /// A stack: a caption ("Stack · N characters" on a Full spot, "Stack · N" on a smaller one, "· full" at the
    /// most), then one numbered row per character in stack order, 1 in bold. A column holds six on a Full spot or a
    /// left / right half, three on a top / bottom half or a quarter; more go in a second column (down the first, then
    /// the second), with names cut short at half the width. A character that isn't running has a hollow number.
    /// </summary>
    private List<(Rect Rect, string Name)> DrawStack(DrawingContext ctx, Tile t, Rect frame, Rect r, List<string> names, Zone zone, bool fullOnly, bool dashed)
    {
        var rows = new List<(Rect, string)>();
        bool ghost = t.Ghost;
        DrawFrame(ctx, t, frame, names, dashed);

        using (ctx.PushClip(r.Deflate(2)))
        {
            double lineH = Draw.Measure("Ag", Small).Height;
            var caption = $"Stack · {names.Count}{(zone == Zone.Full ? " characters" : "")}"
                          + (names.Count >= Engine.MaxStackFor(zone) ? " · full" : "")
                          + (fullOnly && Mac ? " · fixed window" : "");
            double rowH = Math.Max(lineH, 14) + 3;
            int perColMax = zone is Zone.Full or Zone.LeftHalf or Zone.RightHalf ? 6 : 3;
            int perCol = Math.Max(1, Math.Min(names.Count, perColMax));
            int cols = (names.Count + perCol - 1) / perCol;
            bool two = cols > 1;
            const double gap = 6;
            double colW = two ? (r.Width - 8 - gap * (cols - 1)) / cols : r.Width - 8;
            // The caption gives way when the rows wouldn't all fit under it (three in a quarter above the taskbar strip).
            double top = r.Y + 3 + lineH + 3;
            if (top + perCol * rowH > r.Bottom + 1) top = r.Y + Math.Max(2, (r.Height - perCol * rowH) / 2);
            else Draw.TextIn(ctx, caption, Small, Palette.Muted, new Rect(r.X + 6, r.Y + 3, Math.Max(1, r.Width - 10), lineH));
            var runningFill = Palette.IsDark ? new SolidColorBrush(Color.FromRgb(47, 95, 143)) : new SolidColorBrush(Color.FromRgb(127, 169, 214));
            var hollowPen = Draw.Pen(Palette.IsDark ? new SolidColorBrush(Color.FromRgb(109, 143, 179)) : new SolidColorBrush(Color.FromRgb(127, 169, 214)));
            for (int i = 0; i < names.Count; i++)
            {
                int col = i / perCol, line = i % perCol;
                var row = new Rect(r.X + 4 + col * (colW + gap), top + line * rowH, Math.Max(1, colW), rowH);
                if (row.Bottom > r.Bottom + 1) continue;
                var n = names[i];
                rows.Add((row, n));
                if (n == _hoverName && !_dragActive) ctx.DrawRectangle(Palette.HoverFill, null, row, 2, 2);

                bool running = _engine.IsRunning(n), first = i == 0;
                double d = rowH - 4;
                var circle = new Rect(row.X + 2, row.Y + 2, d, d);
                if (running) ctx.DrawEllipse(first ? Palette.AccentBorder : runningFill, null, circle);
                else ctx.DrawEllipse(null, hollowPen, circle.Deflate(0.5));
                Draw.TextIn(ctx, (i + 1).ToString(), Small * 0.78, running ? Brushes.White : Palette.Muted, circle, HAlign.Center, ellipsis: false);

                var nameColor = ghost ? Palette.WarnText
                    : !running ? Palette.Muted
                    : first ? (Palette.IsDark ? Palette.Text : Palette.AccentText)
                    : Palette.AccentText;
                Draw.TextIn(ctx, Display(n), Small, nameColor, new Rect(circle.Right + 5, row.Y, Math.Max(1, row.Right - circle.Right - 7), rowH), bold: first && running);
            }
        }
        return rows;
    }

    // ───────────────────────────── Mouse ─────────────────────────────

    private Tile? TileAt(Point p) => _tiles.LastOrDefault(t => t.Rect.Contains(p) && !t.Ghost)
                                     ?? _tiles.LastOrDefault(t => t.Rect.Contains(p));

    private static Zone ZoneAt(Tile t, Point p)
    {
        int col = Math.Clamp((int)((p.X - t.Body.X) * 3 / Math.Max(1, t.Body.Width)), 0, 2);
        int row = Math.Clamp((int)((p.Y - t.Body.Y) * 3 / Math.Max(1, t.Body.Height)), 0, 2);
        return Grid[row, col];
    }

    /// <summary>
    /// The names to drag from a point: just the name under it when there is one, otherwise everyone in the block
    /// (for example the stack's caption). Null when nothing is there.
    /// </summary>
    public IReadOnlyList<string>? NamesAt(Point p)
    {
        if (_actual) return null;
        if (NameAt(p) is { } name) return new[] { name };
        return _blocks.LastOrDefault(b => b.Rect.Contains(p))?.Names;
    }

    /// <summary>
    /// The name drawn under a point, if any. Names are checked before blocks, because a "Behind: …" line is drawn
    /// over the blocks that cover its Full spot.
    /// </summary>
    private string? NameAt(Point p)
    {
        for (int i = _blocks.Count - 1; i >= 0; i--)
            foreach (var row in _blocks[i].Rows)
                if (row.Rect.Contains(p)) return row.Name;
        return null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!_actual && e.GetCurrentPoint(this).Properties.IsRightButtonPressed && NameAt(e.GetPosition(this)) is { } name)
        {
            e.Handled = true;
            OpenNameMenu(name);
            return;
        }
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var p = e.GetPosition(this);
        if (_tiles.FirstOrDefault(t => t.Cycle != default && t.Cycle.Contains(p)) is { } cycleTile)
        {
            e.Handled = true;
            _engine.SetCycleTogether(cycleTile.Id, !_engine.CyclesTogether(_engine.ViewedLayout, cycleTile.Id));
            return;
        }
        var pillTile = _tiles.FirstOrDefault(t => t.Pill != default && t.Pill.Contains(p));
        if (pillTile == null) return;
        e.Handled = true;
        if (pillTile.Ghost) ForgetRequested?.Invoke(pillTile.Id);
        else _engine.SetMonitorTaskbarDefault(pillTile.Id, !_engine.MonitorTaskbarDefault(pillTile.Id));
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragActive) return;
        var p = e.GetPosition(this);
        bool overCycle = _tiles.Any(t => t.Cycle != default && t.Cycle.Contains(p));
        bool overPill = overCycle || _tiles.Any(t => t.Pill != default && t.Pill.Contains(p));
        if (_actual)
        {
            // Nothing is dragged here, but the header's buttons work.
            Cursor = overPill ? Draw.Hand : Cursor.Default;
            return;
        }
        var block = _blocks.LastOrDefault(b => b.Rect.Contains(p));
        Cursor = overPill ? Draw.Hand : block != null ? Draw.Move : Cursor.Default;
        var name = NameAt(p);
        if (name != _hoverName)
        {
            _hoverName = name;
            InvalidateVisual();
        }
        if (block is { Stack: true } && name != null)
        {
            var members = block.Names;
            var tipText = $"{name}: {members.IndexOf(name) + 1} of {members.Count}. Drag up or down to change the order, or off the stack to move it. Right-click for more.";
            if (!Equals(ToolTip.GetTip(this), tipText)) ToolTip.SetTip(this, tipText);
            return;
        }
        var tip = block != null && block.Names.All(_engine.IsFullscreenCharacter) ? FullscreenTip
            : block != null && block.Names.All(_engine.AlwaysFull) ? FullOnlyTip : null;
        if (!Equals(ToolTip.GetTip(this), tip)) ToolTip.SetTip(this, tip);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoverName == null) return;
        _hoverName = null;
        InvalidateVisual();
    }

    // ───────────────────────────── Dropping ─────────────────────────────

    /// <summary>Shows the drop grid while a drag is anywhere in the window, and the target zone under <paramref name="p"/>.</summary>
    public void SetDragHover(bool active, Point? p, bool fullOnly = false)
    {
        _hoverFullOnly = fullOnly;
        var reorder = active && p is { } rp ? ReorderAt(rp) : null;
        if (!Nullable.Equals(reorder?.Insert, _reorder?.Insert) || reorder?.Block != _reorder?.Block)
        {
            _reorder = reorder;
            InvalidateVisual();
        }
        string? tile = null;
        Zone zone = _hoverZone;
        if (active && p is { } pt && !_actual && TileAt(pt) is { Ghost: false } t)
        {
            tile = t.Id;
            zone = ZoneAt(t, pt);
        }
        if (active == _dragActive && tile == _hoverTile && zone == _hoverZone) return;
        _dragActive = active && !_actual;
        _hoverTile = tile;
        _hoverZone = zone;
        InvalidateVisual();
    }

    /// <summary>A single stacked name dragged over a row of its own stack: where it would go (before the row, or after it in its lower half).</summary>
    private (Block Block, int Insert)? ReorderAt(Point p, IReadOnlyList<string>? names = null)
    {
        if ((names ?? DragNames) is not { Count: 1 } drag || _actual) return null;
        var block = _blocks.LastOrDefault(b => b.Stack && b.Rect.Contains(p));
        if (block == null || !block.Names.Contains(drag[0], StringComparer.OrdinalIgnoreCase)) return null;
        for (int i = 0; i < block.Rows.Count; i++)
        {
            var row = block.Rows[i].Rect;
            if (row.Contains(p)) return (block, p.Y < row.Center.Y ? i : i + 1);
        }
        return null;
    }

    private void OpenNameMenu(string name)
    {
        var layout = _engine.ViewedLayout;
        var items = new List<Control>();
        if (_engine.StackFor(layout, name) is { } members)
        {
            int i = _engine.StackIndex(layout, name);
            items.Add(MenuItem("Move to Front of Stack (1)", () => NameAction?.Invoke(name, "stack-front"), i > 0));
            items.Add(MenuItem("Move Up in Stack", () => NameAction?.Invoke(name, "stack-up"), i > 0));
            items.Add(MenuItem("Move Down in Stack", () => NameAction?.Invoke(name, "stack-down"), i < members.Count - 1));
            items.Add(new Separator());
        }
        items.Add(MenuItem("Unassign", () => NameAction?.Invoke(name, "unassign"), true));
        new ContextMenu { ItemsSource = items }.Open(this);
    }

    private static MenuItem MenuItem(string header, Action click, bool enabled)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        item.Click += (_, _) => click();
        return item;
    }

    /// <summary>Drops characters at a point. Returns the note to show, or null if it wasn't over a display.</summary>
    public string? Drop(IReadOnlyList<string> names, Point p)
    {
        // Inside its own stack, a single name changes places instead of being dropped on a zone.
        // (The window has already ended the drag, so the names come from the drop, not DragNames.)
        if (ReorderAt(p, names) is { } ro && names.Count == 1)
        {
            SetDragHover(false, null);
            int from = ro.Block.Names.FindIndex(n => string.Equals(n, names[0], StringComparison.OrdinalIgnoreCase));
            int to = ro.Insert > from ? ro.Insert - 1 : ro.Insert;
            return _engine.MoveInStack(names[0], to) ?? $"{names[0]} is already {from + 1} of {ro.Block.Names.Count} in this stack.";
        }
        SetDragHover(false, null);
        if (_actual) return null;
        var t = TileAt(p);
        if (t == null || t.Ghost || t.Info == null || names.Count == 0) return null;

        var zone = ZoneAt(t, p);
        // Fixed window characters on a Mac are always saved as Full; the rest get the zone dropped on.
        var full = names.Where(_engine.AlwaysFull).ToList();
        var rest = names.Except(full).ToList();
        var moved = new List<(string Name, Zone Zone)>();
        var refused = new List<string>();
        string fullNote = "";
        if (rest.Count > 0)
        {
            moved.AddRange(_engine.AssignSpot(rest, t.Id, zone, out var r1));
            refused.AddRange(r1);
            if (r1.Count > 0) fullNote = _engine.FullNote(t.Info.Number, t.Id, zone);
        }
        if (full.Count > 0)
        {
            moved.AddRange(_engine.AssignSpot(full, t.Id, Zone.Full, out var r2));
            refused.AddRange(r2);
            if (r2.Count > 0) fullNote = _engine.FullNote(t.Info.Number, t.Id, Zone.Full);
        }
        if (refused.Count == names.Count) return fullNote;
        full.RemoveAll(n => refused.Contains(n, StringComparer.OrdinalIgnoreCase));
        rest.RemoveAll(n => refused.Contains(n, StringComparer.OrdinalIgnoreCase));
        static string Who(List<string> n) => n.Count == 1 ? n[0] : $"{n.Count} characters";
        string msg;
        if (rest.Count == 0)
            msg = $"{Who(full)} saved to monitor {t.Info.Number} · Full. Fixed window clients always fill their display.";
        else if (full.Count == 0)
            msg = $"{Who(rest)} saved to monitor {t.Info.Number} · {Engine.ZoneName(zone)}.";
        else
            msg = $"{Who(rest)} saved to monitor {t.Info.Number} · {Engine.ZoneName(zone)}; {Who(full)} saved as Full (fixed window).";
        if (moved.Count > 0)
            msg += $" {string.Join(", ", moved.Select(m => $"{m.Name} moved to {Engine.ZonePhrase(m.Zone)}"))} to make room.";
        if (refused.Count > 0) msg += $" {Who(refused)} stayed where {(refused.Count == 1 ? "it was" : "they were")}. {fullNote}";
        if (names.Any(_engine.IsRunning)) msg += " Click Move Now or Apply Layout to place running clients.";
        return msg;
    }
}
