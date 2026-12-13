using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;

namespace LandMark.Controls;

internal enum HAlign { Left, Center, Right }

/// <summary>Text drawing helpers for the custom-drawn controls.</summary>
internal static class Draw
{
    /// <summary>
    /// Corner radius of controls, tags and selected-row highlights (5; large boxes use 6, small squares 4). The same
    /// value is Fluent's ControlCornerRadius (App), so LandMark's own controls match Fluent's.
    /// </summary>
    public const double ControlRadius = 5;

    public static FormattedText Text(string s, double size, IBrush brush, bool bold = false) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, bold ? Palette.Bold : Palette.Typeface, size, brush);

    public static Size Measure(string s, double size, bool bold = false)
    {
        var ft = Text(s, size, Brushes.Black, bold);
        return new Size(ft.WidthIncludingTrailingWhitespace, ft.Height);
    }

    /// <summary>Draws one line of text inside <paramref name="r"/>, vertically centered, cut short with "…" if needed.</summary>
    public static void TextIn(DrawingContext ctx, string s, double size, IBrush brush, Rect r,
        HAlign align = HAlign.Left, bool bold = false, bool ellipsis = true)
    {
        if (r.Width <= 1 || string.IsNullOrEmpty(s)) return;
        var ft = Text(s, size, brush, bold);
        ft.MaxLineCount = 1;
        if (ellipsis)
        {
            ft.MaxTextWidth = r.Width;
            ft.Trimming = TextTrimming.CharacterEllipsis;
        }
        double w = ft.Width;
        double x = align switch
        {
            HAlign.Center => r.X + (r.Width - w) / 2,
            HAlign.Right => r.Right - w,
            _ => r.X,
        };
        ctx.DrawText(ft, new Point(x, r.Y + (r.Height - ft.Height) / 2));
    }

    public static IPen Pen(IBrush brush, double thickness = 1, bool dashed = false) =>
        new Pen(brush, thickness, dashed ? new DashStyle(new double[] { 4, 3 }, 0) : null);

    public static Cursor Hand { get; } = new(StandardCursorType.Hand);
    public static Cursor Move { get; } = new(StandardCursorType.SizeAll);
}

/// <summary>A labeled on/off switch, drawn in the app's colors.</summary>
internal sealed class LmSwitch : Control
{
    private bool _on;
    private string _label = "";

    public event Action<bool>? Toggled;

    public LmSwitch()
    {
        Cursor = Draw.Hand;
        Focusable = true;
    }

    public bool IsOn
    {
        get => _on;
        set { _on = value; InvalidateVisual(); }
    }

    public string Label
    {
        get => _label;
        set { _label = value; InvalidateMeasure(); InvalidateVisual(); }
    }

    /// <summary>When true the label is drawn after (to the right of) the switch.</summary>
    public bool LabelAfter { get; init; } = true;

    protected override Size MeasureOverride(Size availableSize)
    {
        var t = Draw.Measure(_label, Palette.FontSize);
        return new Size(t.Width + 44, Math.Max(t.Height, 18) + 6);
    }

    public override void Render(DrawingContext ctx)
    {
        double w = Bounds.Width, h = Bounds.Height;
        const double trackW = 32, trackH = 17;
        Rect track;
        if (LabelAfter)
        {
            track = new Rect(2, (h - trackH) / 2, trackW, trackH);
            Draw.TextIn(ctx, _label, Palette.FontSize, _on ? Palette.Text : Palette.Muted, new Rect(track.Right + 8, 0, Math.Max(1, w - track.Right - 8), h));
        }
        else
        {
            track = new Rect(w - trackW - 2, (h - trackH) / 2, trackW, trackH);
            Draw.TextIn(ctx, _label, Palette.FontSize, Palette.Text, new Rect(0, 0, Math.Max(1, track.X - 6), h), HAlign.Right);
        }
        ctx.DrawRectangle(_on ? Palette.AccentBorder : Palette.Border, null, track, trackH / 2, trackH / 2);
        double knob = trackH - 4;
        double kx = _on ? track.Right - knob - 2 : track.X + 2;
        ctx.DrawEllipse(Brushes.White, null, new Rect(kx, track.Y + 2, knob, knob));
        if (IsFocused) ctx.DrawRectangle(null, Draw.Pen(Palette.AccentBorder, 1, dashed: true), new Rect(0.5, 0.5, w - 1, h - 1));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        e.Handled = true;
        Flip();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        e.Handled = true; // a click on the switch isn't the start of a row drag
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Space) return;
        e.Handled = true;
        Flip();
    }

    private void Flip()
    {
        _on = !_on;
        InvalidateVisual();
        Toggled?.Invoke(_on);
    }
}

/// <summary>
/// A narrow dropdown: the chosen item and a small chevron in a framed box, opening a menu of the items with the
/// chosen one ticked. Used where a Fluent ComboBox (with its wide arrow area) doesn't fit, like the Taskbar column.
/// </summary>
internal sealed class CompactDropdown : Border
{
    private readonly TextBlock _text = new() { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
    private string[] _items = Array.Empty<string>();
    private int _selected;

    public event Action<int>? Changed;

    public CompactDropdown(string[] items, int selected)
    {
        _items = items;
        _selected = selected;
        Cursor = Draw.Hand;
        Background = Palette.Surface;
        BorderBrush = Palette.Muted;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(Draw.ControlRadius);
        Padding = new Thickness(7, 2, 6, 2);
        MinHeight = 24;
        _text.FontSize = Palette.FontSize - 1;
        _text.Foreground = Palette.Text;
        var chevron = new TextBlock
        {
            Text = "⌄",
            FontSize = Palette.FontSize - 1,
            Foreground = Palette.Muted,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Margin = new Thickness(0, -5, 0, 0),
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        row.Children.Add(_text);
        Grid.SetColumn(chevron, 1);
        row.Children.Add(chevron);
        Child = row;
        Refresh();
    }

    private void Refresh() => _text.Text = _selected >= 0 && _selected < _items.Length ? _items[_selected] : "";

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Handled = true; // not the start of a row drag
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        for (int i = 0; i < _items.Length; i++)
        {
            int index = i;
            var item = new MenuItem { Header = _items[i], ToggleType = MenuItemToggleType.Radio, IsChecked = i == _selected };
            item.Click += (_, _) =>
            {
                if (index == _selected) return;
                _selected = index;
                Refresh();
                Changed?.Invoke(index);
            };
            menu.Items.Add(item);
        }
        menu.ShowAt(this);
    }
}

/// <summary>Evenly sized segments, such as Default · Show · Hide.</summary>
internal sealed class Segmented : Control
{
    private string[] _items = Array.Empty<string>();
    private int _selected;

    public event Action<int>? Changed;

    public Segmented()
    {
        Cursor = Draw.Hand;
        Focusable = true;
        Height = 26;
    }

    public string[] Items
    {
        get => _items;
        set { _items = value; InvalidateVisual(); }
    }

    public int SelectedIndex
    {
        get => _selected;
        set { _selected = value; InvalidateVisual(); }
    }

    /// <summary>Relative segment widths (equal when null).</summary>
    public double[]? Weights { get; set; }

    /// <summary>Text size; the app's size minus half a point when null.</summary>
    public double? TextSize { get; set; }

    /// <summary>Each segment's left edge and width.</summary>
    private (double X, double W)[] Segments()
    {
        int n = Math.Max(1, _items.Length);
        var weights = Weights is { } w && w.Length == _items.Length ? w : Enumerable.Repeat(1.0, n).ToArray();
        double total = weights.Sum(), x = 0;
        var result = new (double, double)[n];
        for (int i = 0; i < n; i++)
        {
            double width = Bounds.Width * weights[i] / total;
            result[i] = (x, width);
            x += width;
        }
        return result;
    }

    public override void Render(DrawingContext ctx)
    {
        double w = Bounds.Width, h = Bounds.Height;
        var segments = Segments();
        var border = Draw.Pen(Palette.Border);
        // Rounded like the other controls: the fills are clipped to the outline, so the end segments keep its corners.
        using (ctx.PushClip(new RoundedRect(new Rect(0, 0, w, h), Draw.ControlRadius)))
        {
            ctx.DrawRectangle(Palette.Surface, null, new Rect(0, 0, w, h));
            for (int i = 0; i < _items.Length; i++)
            {
                var r = new Rect(segments[i].X, 0, segments[i].W, h);
                if (i == _selected) ctx.DrawRectangle(Palette.AccentFill, null, r);
                Draw.TextIn(ctx, _items[i], TextSize ?? Palette.FontSize - 0.5, i == _selected ? Palette.AccentText : Palette.Text, r.Deflate(new Thickness(3, 0)), HAlign.Center);
                if (i > 0) ctx.DrawLine(border, new Point(r.X + 0.5, 0), new Point(r.X + 0.5, h));
            }
        }
        ctx.DrawRectangle(null, border, new Rect(0.5, 0.5, w - 1, h - 1), Draw.ControlRadius - 0.5, Draw.ControlRadius - 0.5);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        double px = e.GetPosition(this).X;
        var segments = Segments();
        int hit = Array.FindLastIndex(segments, s => px >= s.X);
        Choose(Math.Clamp(hit, 0, segments.Length - 1));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Left) { Choose(Math.Max(0, _selected - 1)); e.Handled = true; }
        else if (e.Key == Key.Right) { Choose(Math.Min(_items.Length - 1, _selected + 1)); e.Handled = true; }
    }

    private void Choose(int i)
    {
        if (i == _selected) return;
        _selected = i;
        InvalidateVisual();
        Changed?.Invoke(i);
    }
}

/// <summary>
/// Line 1: the status dot, character name and (client audio on) a green Focused tag right after the name.
/// Line 2: the window status tag, then the spot (amber when it needs attention).
/// </summary>
internal sealed class NameCell : Control
{
    public string CharName { get; init; } = "";
    public string TagText { get; init; } = "";
    public IBrush DotColor { get; init; } = Palette.Muted;
    public IBrush TagBack { get; init; } = Palette.NeutralTag;
    public IBrush TagFore { get; init; } = Palette.Muted;
    public string SpotText { get; init; } = "";
    public bool SpotWarning { get; init; }
    public bool Focused { get; init; }
    /// <summary>The character's real name, shown in a small outlined box after <see cref="CharName"/> when that's a nickname.</summary>
    public string? RealName { get; init; }

    private const string FocusedText = "Focused";

    public override void Render(DrawingContext ctx)
    {
        // A transparent fill so the whole cell shows its tooltip.
        ctx.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        double w = Bounds.Width, h = Bounds.Height;
        double small = Palette.FontSize * 0.85;
        var name = Draw.Measure(CharName, Palette.FontSize);
        var tag = Draw.Measure(TagText, small);
        double tagH = tag.Height + 3, gap = 3;
        double y = Math.Max(0, (h - (name.Height + gap + tagH)) / 2);
        const double dot = 7;
        ctx.DrawEllipse(DotColor, null, new Rect(0, y + (name.Height - dot) / 2, dot, dot));
        double tx = dot + 7;

        // Line 1: name (or nickname, then the real name in an outlined box), trimmed so a Focused tag still fits after it.
        double focusW = Focused ? Draw.Measure(FocusedText, small).Width + 10 : 0;
        bool real = !string.IsNullOrEmpty(RealName);
        double realW = real ? Draw.Measure(RealName!, small).Width + 10 : 0;
        double nameRoom = Math.Max(1, w - tx - (Focused ? focusW + 6 : 0) - (real ? realW + 6 : 0));
        double nameW = Math.Min(name.Width, nameRoom);
        Draw.TextIn(ctx, CharName, Palette.FontSize, Palette.Text, new Rect(tx, y, nameRoom, name.Height));
        double after = tx + nameW;
        if (real)
        {
            var rr = new Rect(after + 6, y + (name.Height - tagH) / 2, Math.Min(realW, Math.Max(1, w - after - 6)), tagH);
            ctx.DrawRectangle(null, new Pen(Palette.Muted, 1), rr.Deflate(0.5), Draw.ControlRadius - 0.5, Draw.ControlRadius - 0.5);
            Draw.TextIn(ctx, RealName!, small, Palette.Muted, rr.Deflate(new Thickness(5, 0)), HAlign.Center);
            after = rr.Right;
        }
        if (Focused)
        {
            var fr = new Rect(after + 6, y + (name.Height - tagH) / 2, focusW, tagH);
            ctx.DrawRectangle(Palette.ActiveFill, null, fr, Draw.ControlRadius, Draw.ControlRadius);
            Draw.TextIn(ctx, FocusedText, small, Palette.ActiveText, fr.Deflate(new Thickness(5, 0)), HAlign.Center);
        }

        // Line 2: window status tag, then the spot.
        double y2 = y + name.Height + gap;
        var tagRect = new Rect(tx, y2, Math.Min(tag.Width + 10, Math.Max(1, w - tx)), tagH);
        ctx.DrawRectangle(TagBack, null, tagRect, Draw.ControlRadius, Draw.ControlRadius);
        Draw.TextIn(ctx, TagText, small, TagFore, tagRect.Deflate(new Thickness(5, 0)), HAlign.Center);
        double sx = tagRect.Right + 6;
        if (!string.IsNullOrEmpty(SpotText) && sx < w)
            Draw.TextIn(ctx, SpotText, small, SpotWarning ? Palette.WarnText : Palette.Muted, new Rect(sx, y2, w - sx, tagH));
    }
}

/// <summary>
/// Client audio side: L / C / R in one small control. Editable (blue) in Manual mode; read-only (grey) when
/// the side comes from the client's monitor.
/// </summary>
internal sealed class SideSwitch : Control
{
    private static readonly string[] Labels = { "L", "C", "R" };
    public AudioSide Side { get; set; } = AudioSide.Center;
    public bool ReadOnly { get; init; }
    public event Action<AudioSide>? Changed;

    public SideSwitch()
    {
        Width = 3 * 22 + 2;
        Height = 20;
    }

    public override void Render(DrawingContext ctx)
    {
        var r = new Rect(0.5, 0.5, Bounds.Width - 1, Bounds.Height - 1);
        ctx.FillRectangle(Brushes.Transparent, r);
        double cw = r.Width / 3;
        // L and R fills are clipped to the rounded outline so they keep its corners.
        using (ctx.PushClip(new RoundedRect(new Rect(0, 0, Bounds.Width, Bounds.Height), Draw.ControlRadius)))
            for (int i = 0; i < 3; i++)
            {
                var cell = new Rect(r.X + i * cw, r.Y, cw, r.Height);
                bool on = i == (int)Side;
                if (on) ctx.FillRectangle(ReadOnly ? Palette.NeutralTag : Palette.AccentFill, cell);
                var fore = on ? (ReadOnly ? Palette.Text : Palette.AccentText) : Palette.Muted;
                Draw.TextIn(ctx, Labels[i], Palette.FontSize * 0.9, fore, cell, HAlign.Center, bold: on);
                if (i > 0) ctx.DrawLine(Draw.Pen(Palette.Border), new Point(cell.X, r.Y), new Point(cell.X, r.Bottom));
            }
        ctx.DrawRectangle(null, Draw.Pen(Palette.Border), r, Draw.ControlRadius - 0.5, Draw.ControlRadius - 0.5);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (ReadOnly) return;
        int i = Math.Clamp((int)(e.GetPosition(this).X / (Bounds.Width / 3)), 0, 2);
        e.Handled = true;
        if ((AudioSide)i == Side) return;
        Side = (AudioSide)i;
        InvalidateVisual();
        Changed?.Invoke(Side);
    }
}
