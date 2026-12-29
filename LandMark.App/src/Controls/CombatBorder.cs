using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using LandMark.Combat;

namespace LandMark.Controls;

/// <summary>The tag of an attacked client that isn't stacked: its name in white, then its effects' names.</summary>
internal sealed record CombatTag(string Text, IReadOnlyList<CombatEffect> Effects);

/// <summary>
/// Draws a combat-alert border: one effect per edge and one as brackets on the corners, as the user's layout
/// puts them (see <see cref="BorderZones"/>). Used full size in the overlay over a
/// client, and small in Settings as the map of where each effect shows. Sizes are given in device pixels.
/// </summary>
internal sealed class CombatBorder : Control
{
    private static readonly IBrush TagText = new SolidColorBrush(Color.Parse("#0B0D12"));
    private static readonly IBrush CaptionBack = new SolidColorBrush(Color.Parse("#E60B0D12"));
    private static readonly IBrush CaptionText = Brushes.White;
    private static readonly IBrush CaptionMuted = new SolidColorBrush(Color.Parse("#B0B6C0"));

    public BorderZones Zones { get; set; }
    public Func<CombatEffect, Color> ColorOf { get; set; } = e => Color.Parse(CombatEffects.DefaultColor(e));
    /// <summary>Border width in device pixels.</summary>
    public double BorderPx { get; set; } = 8;
    /// <summary>Length of each corner bracket's legs in device pixels (capped to the window's size).</summary>
    public double CornerPx { get; set; } = 180;
    /// <summary>Flashing: full strength (and glow, if on). Otherwise the border is drawn dimmer.</summary>
    public bool Hot { get; set; }
    public bool Glow { get; set; }
    /// <summary>Strength when not <see cref="Hot"/>.</summary>
    public double RestOpacity { get; set; } = 0.62;
    /// <summary>Names along the top, in this order.</summary>
    public IReadOnlyList<CombatEffect> Names { get; set; } = Array.Empty<CombatEffect>();
    /// <summary>The client's name tag and its effects along the top (instead of <see cref="Names"/>).</summary>
    public IReadOnlyList<CombatTag> Tags { get; set; } = Array.Empty<CombatTag>();
    /// <summary>A stack's clients along the top (instead of <see cref="Tags"/> and <see cref="Names"/>).</summary>
    public IReadOnlyList<StackColumn> Columns { get; set; } = Array.Empty<StackColumn>();
    /// <summary>Draw the names of <see cref="Columns"/>. Off where another window has them.</summary>
    public bool ShowNames { get; set; } = true;
    /// <summary>Draw the alerts of <see cref="Columns"/>.</summary>
    public bool ShowAlerts { get; set; } = true;
    public (string Title, string Detail)? Caption { get; set; }
    /// <summary>Map mode: the name of each edge drawn inside it, in its color.</summary>
    public bool MapLabels { get; set; }
    /// <summary>Map mode: the size of those names.</summary>
    public double MapLabelSize { get; set; } = Palette.FontSize - 2;
    /// <summary>
    /// Height of the client's title bar in device-independent units (0 without one). The border still frames the
    /// whole window; tags and names start below the title bar so they never cover the client's title.
    /// </summary>
    public double TitleBar { get; set; }
    /// <summary>Corner radius of the client's window in device-independent units (macOS rounds window corners; 0 elsewhere).</summary>
    public double CornerRadius { get; set; }
    /// <summary>Map mode: where each effect's name is drawn.</summary>
    public CombatLayout Layout { get; set; } = CombatLayout.Default;
    /// <summary>Map mode: only this effect at full strength.</summary>
    public CombatEffect? Highlight { get; set; }

    private double Scale => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    public override void Render(DrawingContext ctx)
    {
        double s = Scale;
        double w = Bounds.Width, h = Bounds.Height;
        if (w <= 0 || h <= 0) { DrawCaption(ctx, s); return; }
        double t = Math.Max(1, BorderPx / s);
        if (Zones.IsEmpty)
        {
            // Nothing attacking anyone: just a stack's names, or a system change under them.
            DrawNames(ctx, s, t);
            DrawCaption(ctx, s);
            return;
        }
        double c = Math.Min(CornerPx / s, Math.Min(w * 0.2, h * 0.3));

        double r = Math.Min(CornerRadius, Math.Min(w, h) / 2);
        bool glowing = Hot && Glow && Highlight == null;
        var outer = new Rect(0, 0, w, h);
        if (r <= 0)
        {
            if (glowing) DrawGlow(ctx, Bars(w, h, t, c), s);
            FillBars(ctx, Bars(w, h, t, c));
        }
        else
        {
            // Rounded windows (macOS): bars thick enough to cover the curve, clipped to a ring that follows the
            // window's corners. The glow is drawn first, clipped only to the window's rounded outline.
            using (ctx.PushClip(new RoundedRect(outer, r)))
            {
                if (glowing) DrawGlow(ctx, Bars(w, h, t, c), s);
                double ri = Math.Max(0, r - t);
                var ring = new CombinedGeometry(GeometryCombineMode.Exclude,
                    new RectangleGeometry(outer, r, r),
                    new RectangleGeometry(outer.Deflate(t), ri, ri));
                using (ctx.PushGeometryClip(ring))
                    FillBars(ctx, Bars(w, h, Math.Max(t, r), c));
            }
        }

        if (MapLabels) DrawMapLabels(ctx, w, h, t);
        DrawNames(ctx, s, t);
        DrawCaption(ctx, s);
    }

    /// <summary>The parts of the border at thickness <paramref name="t"/>, with the effect each one shows.</summary>
    private List<(Rect Rect, CombatEffect Effect)> Bars(double w, double h, double t, double c)
    {
        var bars = new List<(Rect, CombatEffect)>();
        void Bar(double x, double y, double bw, double bh, CombatEffect? e)
        {
            if (e is { } effect && bw > 0 && bh > 0) bars.Add((new Rect(x, y, bw, bh), effect));
        }
        var z = Zones;
        if (z.Corners != null || MapLabels)
        {
            // Corner brackets (two legs each), then the four edges between them.
            foreach (var (x, y) in new[] { (0.0, 0.0), (w - c, 0.0), (0.0, h - t), (w - c, h - t) }) Bar(x, y, c, t, z.Corners);
            foreach (var (x, y) in new[] { (0.0, 0.0), (w - t, 0.0), (0.0, h - c), (w - t, h - c) }) Bar(x, y, t, c, z.Corners);
            Bar(c, 0, w - 2 * c, t, z.Top);
            Bar(c, h - t, w - 2 * c, t, z.Bottom);
            Bar(0, c, t, h - 2 * c, z.Left);
            Bar(w - t, c, t, h - 2 * c, z.Right);
        }
        else
        {
            // No damage: the top and bottom edges run into the corners.
            Bar(0, 0, w, t, z.Top);
            Bar(0, h - t, w, t, z.Bottom);
            Bar(0, t, t, h - 2 * t, z.Left);
            Bar(w - t, t, t, h - 2 * t, z.Right);
        }
        return bars;
    }

    private double AlphaOf(CombatEffect e) => Highlight is { } f ? (f == e ? 1 : 0.18) : Hot ? 1 : RestOpacity;

    private void FillBars(DrawingContext ctx, List<(Rect Rect, CombatEffect Effect)> bars)
    {
        foreach (var (rect, e) in bars) ctx.FillRectangle(new SolidColorBrush(ColorOf(e), AlphaOf(e)), rect);
    }

    private void DrawGlow(DrawingContext ctx, List<(Rect Rect, CombatEffect Effect)> bars, double s)
    {
        foreach (var (rect, e) in bars)
        {
            var color = ColorOf(e);
            ctx.DrawRectangle(new SolidColorBrush(color, AlphaOf(e)), null, new RoundedRect(rect),
                new BoxShadows(new BoxShadow { Blur = 16 / s, Spread = 5 / s, Color = color }));
        }
    }

    private void DrawMapLabels(DrawingContext ctx, double w, double h, double t)
    {
        double size = MapLabelSize, pad = t + 4;
        void Label(CombatEffect e, string text, double x, double y, HAlign align)
        {
            double alpha = Highlight is { } f && f != e ? 0.35 : 1;
            var brush = new SolidColorBrush(ColorOf(e), alpha);
            var m = Draw.Measure(text, size);
            double left = align switch { HAlign.Center => x - m.Width / 2, HAlign.Right => x - m.Width, _ => x };
            ctx.DrawText(Draw.Text(text, size, brush), new Point(left, y - m.Height / 2));
        }
        foreach (var e in CombatEffects.All)
        {
            var name = CombatEffects.MapName(e);
            switch (Layout.SpotOf(e))
            {
                case BorderSpot.Top: Label(e, name, w / 2, pad + 6, HAlign.Center); break;
                case BorderSpot.Bottom: Label(e, name, w / 2, h - pad - 6, HAlign.Center); break;
                case BorderSpot.Left: Label(e, name, pad, h / 2, HAlign.Left); break;
                case BorderSpot.Right: Label(e, name, w - pad, h / 2, HAlign.Right); break;
                default: Label(e, name, pad, pad + 6, HAlign.Left); break;
            }
        }
    }

    /// <summary>Map mode: the part of the border nearest to <paramref name="p"/> (corners within the bracket length).</summary>
    public BorderSpot SpotAt(Point p)
    {
        double w = Bounds.Width, h = Bounds.Height, s = Scale;
        double c = Math.Min(CornerPx / s, Math.Min(w * 0.2, h * 0.3));
        bool nearX = p.X < c || p.X > w - c, nearY = p.Y < c || p.Y > h - c;
        if (nearX && nearY) return BorderSpot.Corners;
        var d = new[] { (BorderSpot.Top, p.Y / h), (BorderSpot.Bottom, (h - p.Y) / h), (BorderSpot.Left, p.X / w), (BorderSpot.Right, (w - p.X) / w) };
        return d.MinBy(x => x.Item2).Item1;
    }

    /// <summary>Dark text on light colors, white on dark ones.</summary>
    public static IBrush TextOn(Color c) => 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B > 150 ? TagText : Brushes.White;

    /// <summary>A client's tags in one centered row; one that doesn't fit goes on the next line.</summary>
    private void DrawTags(DrawingContext ctx, double t)
    {
        double size = 13, padX = 8, padY = 4, gap = 6, radius = Draw.ControlRadius;
        var items = new List<(FormattedText Ft, IBrush Fill)>();
        foreach (var tag in Tags)
        {
            items.Add((Draw.Text(tag.Text, size, TagText, bold: true), Brushes.White));
            foreach (var fx in tag.Effects)
            {
                var c = ColorOf(fx);
                items.Add((Draw.Text(CombatEffects.Tag(fx), size, TextOn(c), bold: true), new SolidColorBrush(c)));
            }
        }
        double room = Math.Max(100, Bounds.Width - 2 * (t + 8)), y = TagTop(t);
        for (int start = 0; start < items.Count;)
        {
            int end = start;
            double w = 0;
            while (end < items.Count && (end == start || w + gap + items[end].Ft.Width + 2 * padX <= room))
            {
                w += (end > start ? gap : 0) + items[end].Ft.Width + 2 * padX;
                end++;
            }
            double x = (Bounds.Width - w) / 2, lineH = 0;
            for (; start < end; start++)
            {
                var (ft, fill) = items[start];
                var r = new Rect(x, y, ft.Width + 2 * padX, ft.Height + 2 * padY);
                ctx.DrawRectangle(fill, null, new RoundedRect(r, radius));
                ctx.DrawText(ft, new Point(x + padX, y + padY));
                x += r.Width + gap;
                lineH = r.Height;
            }
            y += lineH + 6;
        }
    }

    /// <summary>Where the row of tags or names starts: just inside the border, or just below the title bar.</summary>
    private double TagTop(double t) => Math.Max(t, TitleBar) + 8;

    /// <summary>The same, for a window that isn't open yet (<paramref name="scale"/>: device pixels per unit).</summary>
    public double RowTop(double scale) => TagTop(Math.Max(1, BorderPx / scale));

    /// <summary>The part of this control a stack's names take up (<see cref="Columns"/>).</summary>
    public Rect RowBounds
    {
        get
        {
            var places = StackRow.Place(Columns, Bounds.Width, RowTop(Scale));
            return places.Count == 0 ? default : places[0].Union(places[^1]);
        }
    }

    private void DrawNames(DrawingContext ctx, double s, double t)
    {
        if (Columns.Count > 0)
        {
            if (ShowNames) StackRow.DrawNames(ctx, Columns, Bounds.Width, TagTop(t));
            if (ShowAlerts) StackRow.DrawAlerts(ctx, Columns, Bounds.Width, TagTop(t), ColorOf);
            return;
        }
        if (Tags.Count > 0)
        {
            DrawTags(ctx, t);
            return;
        }
        if (Names.Count == 0) return;
        double size = 13, padX = 8, padY = 4, gap = 6, radius = 4;
        var items = Names.Select(e => (e, ft: Draw.Text(CombatEffects.Tag(e), size, TagText, bold: true))).ToList();
        double total = items.Sum(i => i.ft.Width + 2 * padX) + gap * (items.Count - 1);
        double x = (Bounds.Width - total) / 2, y = TagTop(t);
        foreach (var (e, ft) in items)
        {
            var r = new Rect(x, y, ft.Width + 2 * padX, ft.Height + 2 * padY);
            ctx.DrawRectangle(new SolidColorBrush(ColorOf(e)), null, new RoundedRect(r, radius));
            ctx.DrawText(ft, new Point(x + padX, y + padY));
            x += r.Width + gap;
        }
    }

    private void DrawCaption(DrawingContext ctx, double s)
    {
        if (Caption is not { } cap) return;
        var title = Draw.Text(cap.Title, 18, CaptionText, bold: true);
        var detail = Draw.Text(cap.Detail, 13, CaptionMuted);
        double bw = Math.Max(title.Width, detail.Width) + 36, bh = title.Height + detail.Height + 24;
        var r = new Rect((Bounds.Width - bw) / 2, (Bounds.Height - bh) / 2, bw, bh);
        ctx.DrawRectangle(CaptionBack, null, new RoundedRect(r, 8));
        ctx.DrawText(title, new Point(r.X + (bw - title.Width) / 2, r.Y + 10));
        ctx.DrawText(detail, new Point(r.X + (bw - detail.Width) / 2, r.Y + 12 + title.Height));
    }
}
