using Avalonia;
using Avalonia.Media;
using LandMark.Combat;

namespace LandMark.Controls;

/// <summary>
/// One client in a stack's row of names. <paramref name="Away"/>: presses until it's in front (0: it is, a white tag);
/// <paramref name="Farthest"/>: the most that number can be, so the column keeps its width. Under the name: its
/// combat effects, then <paramref name="Jump"/>, a recent system change (<paramref name="JumpShort"/> when that's too
/// wide). <paramref name="Outline"/> rings the name in an effect's color, when effect names are off.
/// </summary>
internal sealed record StackColumn(string Name, int Away, int Farthest, IReadOnlyList<CombatEffect> Effects,
    string? Jump = null, string? JumpShort = null, CombatEffect? Outline = null)
{
    public string Suffix => Away == 0 ? " · Active" : $" · {Away} away";
}

/// <summary>
/// Draws a stack's names along the top of its client: one column per client, always in the stack's order and in the
/// same place whoever is in front, with a client's alerts stacked under its name. The names and the alerts can be
/// drawn by two windows: the names change together with the client in front, the alerts whenever something happens.
/// </summary>
internal static class StackRow
{
    private const double Size = 13, PadX = 8, PadY = 4, Gap = 5, LineGap = 4, MinColumn = 104;

    private static readonly IBrush White = Brushes.White;
    private static readonly IBrush DarkText = new SolidColorBrush(Color.Parse("#0B0D12"));
    private static readonly IBrush AwayBack = new SolidColorBrush(Color.Parse("#E02B2B2B"));
    private static readonly IBrush AwayText = new SolidColorBrush(Color.Parse("#D6D6D3"));
    private static readonly IPen AwayEdge = new Pen(new SolidColorBrush(Color.Parse("#6A6A6A")), 1);

    private static double Width(string text, bool bold) => Draw.Measure(text, Size, bold).Width + 2 * PadX;

    /// <summary>Height of the row of names.</summary>
    public static double NameHeight => Draw.Measure("Ag", Size, bold: true).Height + 2 * PadY;

    /// <summary>
    /// Each column's place in a client <paramref name="width"/> wide. A column fits its name in every state and any
    /// alert, so nothing moves; when they don't all fit, the widest ones are narrowed first and their names cut short.
    /// </summary>
    public static IReadOnlyList<Rect> Place(IReadOnlyList<StackColumn> columns, double width, double top)
    {
        if (columns.Count == 0) return [];
        double alert = CombatEffects.All.Max(e => Width(CombatEffects.Tag(e), bold: true));
        var widths = columns.Select(c => Math.Ceiling(Math.Max(MinColumn, Math.Max(alert,
            Math.Max(Width(c.Name + " · Active", bold: true), Width($"{c.Name} · {c.Farthest} away", bold: false)))))).ToArray();
        double room = Math.Max(20, width - 16 - Gap * (columns.Count - 1));
        if (widths.Sum() > room)
        {
            // The width that uses the room exactly when nothing is wider than it.
            double left = room;
            int count = widths.Length;
            double cap = room / count;
            foreach (var w in widths.OrderBy(w => w))
            {
                cap = left / count;
                if (w > cap) break;
                left -= w;
                count--;
            }
            widths = widths.Select(w => Math.Min(w, Math.Floor(cap))).ToArray();
        }
        double x = Math.Round((width - widths.Sum() - Gap * (columns.Count - 1)) / 2), h = NameHeight;
        var places = new List<Rect>();
        foreach (var w in widths)
        {
            places.Add(new Rect(x, top, Math.Max(1, w), h));
            x += w + Gap;
        }
        return places;
    }

    public static void DrawNames(DrawingContext ctx, IReadOnlyList<StackColumn> columns, double width, double top)
    {
        var places = Place(columns, width, top);
        for (int i = 0; i < columns.Count; i++)
        {
            var (c, r) = (columns[i], places[i]);
            bool active = c.Away == 0;
            ctx.DrawRectangle(active ? White : AwayBack, active ? null : AwayEdge, active ? r : r.Deflate(0.5), Draw.ControlRadius, Draw.ControlRadius);
            // The name gives way, never the part that says where it is.
            double suffix = Draw.Measure(c.Suffix, Size, active).Width, inner = r.Width - 2 * PadX;
            string text = Draw.Measure(c.Name, Size, active).Width + suffix <= inner + 0.5 ? c.Name + c.Suffix : Cut(c.Name, inner - suffix, active) + c.Suffix;
            Draw.TextIn(ctx, text, Size, active ? DarkText : AwayText, r, HAlign.Center, bold: active, ellipsis: false);
        }
    }

    public static void DrawAlerts(DrawingContext ctx, IReadOnlyList<StackColumn> columns, double width, double top, Func<CombatEffect, Color> colorOf)
    {
        var places = Place(columns, width, top);
        for (int i = 0; i < columns.Count; i++)
        {
            var (c, r) = (columns[i], places[i]);
            if (c.Outline is { } ring)
                ctx.DrawRectangle(null, new Pen(new SolidColorBrush(colorOf(ring)), 2), r.Inflate(1), Draw.ControlRadius + 1, Draw.ControlRadius + 1);
            var at = r;
            void Tag(string text, IBrush back, IBrush fore)
            {
                at = at.Translate(new Vector(0, at.Height + LineGap));
                ctx.DrawRectangle(back, null, at, Draw.ControlRadius, Draw.ControlRadius);
                Draw.TextIn(ctx, text, Size, fore, at.Deflate(new Thickness(4, 0)), HAlign.Center, bold: true);
            }
            foreach (var e in c.Effects)
            {
                var color = colorOf(e);
                Tag(CombatEffects.Tag(e), new SolidColorBrush(color), CombatBorder.TextOn(color));
            }
            if (c.Jump is { } jump) Tag(Width(jump, bold: true) <= r.Width ? jump : c.JumpShort ?? jump, White, DarkText);
        }
    }

    /// <summary>As much of a name as fits, with "…".</summary>
    private static string Cut(string name, double width, bool bold)
    {
        for (int n = name.Length - 1; n > 0; n--)
        {
            var cut = name[..n].TrimEnd() + "…";
            if (Draw.Measure(cut, Size, bold).Width <= width) return cut;
        }
        return "…";
    }
}
