using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace LandMark.Controls;

/// <summary>
/// Settings › Client Audio's small monitor preview, shown while Balance or Pitch is on By Monitor. The monitors sit
/// as on the layout page (equal sizes), each drawn in the layout page's blue with its ear (Left Ear, Both Ears, Right
/// Ear: plain text, not a control) while Balance is on By Monitor, and a pitch stepper while Pitch is on By Monitor.
/// It's rebuilt only when the monitors or what it shows change; otherwise values update in place, so a stepper is
/// never swapped out from under the pointer.
/// </summary>
internal sealed class AudioMonitorMap : Border
{
    private const double ShortSide = 78, MapMaxWidth = 500, Gap = 8, Pad = 10;
    // The least room inside a monitor's blue block: a stepper (66 px wide, 22 high), the ear line (16 high).
    private const double ContentWidth = 72, StepperHeight = 22, EarHeight = 16, Spacing = 5, BlockInsets = 16 + 5 + 2 + 4;
    private readonly Canvas _canvas = new();
    private readonly Dictionary<string, (TextBlock? Ear, PitchStepper? Stepper)> _parts = new();
    private string _key = "";

    /// <summary>(monitor id, new pitch).</summary>
    public event Action<string, int>? PitchChanged;

    public AudioMonitorMap()
    {
        Background = Palette.CanvasBack;
        BorderBrush = Palette.Border;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(6);
        HorizontalAlignment = HorizontalAlignment.Left;
        // Wider than the page (many monitors side by side): it scrolls sideways rather than squeezing the controls.
        Child = new ScrollViewer
        {
            Content = _canvas,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };
    }

    public static string EarName(AudioSide side) => side switch
    {
        AudioSide.Left => "Left Ear",
        AudioSide.Right => "Right Ear",
        _ => "Both Ears",
    };

    public void Update(IReadOnlyList<MonitorInfo> monitors, bool showEar, bool showPitch, Func<MonitorInfo, AudioSide> side, Func<string, int> pitch)
    {
        string key = $"{showEar}|{showPitch}|" + string.Join(";", monitors.Select(m => $"{m.Id}@{m.Bounds}#{m.Number}{(m.Primary ? "p" : "")}"));
        if (key != _key)
        {
            _key = key;
            Build(monitors, showEar, showPitch);
        }
        foreach (var m in monitors)
        {
            if (!_parts.TryGetValue(m.Id, out var p)) continue;
            if (p.Ear != null) p.Ear.Text = EarName(side(m));
            if (p.Stepper != null) p.Stepper.Value = pitch(m.Id);
        }
    }

    private void Build(IReadOnlyList<MonitorInfo> monitors, bool showEar, bool showPitch)
    {
        _canvas.Children.Clear();
        _parts.Clear();
        // Smaller tiles for a wide row of monitors, so the preview fits the smallest window, but never so small that
        // a monitor's ear and stepper don't fit (then it scrolls sideways). Portrait monitors may need larger ones.
        var (tiles, size) = MonitorCanvas.EqualTiles(monitors, ShortSide, Gap);
        if (tiles.Count > 0)
        {
            double needH = BlockInsets + (showPitch ? StepperHeight : 0) + (showEar ? EarHeight : 0) + (showEar && showPitch ? Spacing : 0);
            double needW = ContentWidth + 12;
            double least = Math.Max(needW / tiles.Min(t => t.Rect.Width), needH / tiles.Min(t => t.Rect.Height));
            double scale = Math.Max(least, Math.Min(1, MapMaxWidth / size.Width));
            if (Math.Abs(scale - 1) > 0.001) (tiles, size) = MonitorCanvas.EqualTiles(monitors, ShortSide * scale, Gap);
        }
        _canvas.Width = Math.Ceiling(size.Width) + 2 * Pad;
        _canvas.Height = Math.Ceiling(size.Height) + 2 * Pad;
        foreach (var (m, r) in tiles)
        {
            TextBlock? ear = null;
            PitchStepper? stepper = null;
            var middle = new StackPanel { Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            if (showEar)
            {
                ear = new TextBlock { Foreground = Palette.AccentText, FontSize = Palette.FontSize - 1, VerticalAlignment = VerticalAlignment.Center };
                middle.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children = { new Glyph((ctx, b) => Draw.Headphones(ctx, b, Palette.AccentText)) { Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center }, ear },
                });
                ToolTip.SetTip(middle, "Clients on this monitor are heard here. It follows where the monitor sits: the leftmost monitors in the left ear, the rightmost in the right.");
            }
            if (showPitch)
            {
                string id = m.Id;
                stepper = new PitchStepper(0, $"Pitch for clients on monitor {m.Number}, in semitones (−12 to +12). The same in every layout.")
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Background = Palette.Surface,
                };
                stepper.Changed += p => PitchChanged?.Invoke(id, p);
                middle.Children.Add(stepper);
            }
            var tile = new Border
            {
                Width = Math.Round(r.Width),
                Height = Math.Round(r.Height),
                Background = Palette.Surface,
                BorderBrush = Palette.Border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Child = new Panel
                {
                    Children =
                    {
                        new TextBlock
                        {
                            Text = m.Primary ? $"{m.Number} · primary" : m.Number.ToString(),
                            Foreground = Palette.Muted,
                            FontSize = Palette.FontSize - 2,
                            Margin = new Thickness(6, 2, 0, 0),
                        },
                        new Border
                        {
                            Margin = new Thickness(5, 16, 5, 5),
                            Background = Palette.AccentFill,
                            BorderBrush = Palette.AccentBorder,
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(4),
                            Child = middle,
                        },
                    },
                },
            };
            Canvas.SetLeft(tile, Math.Round(Pad + r.X));
            Canvas.SetTop(tile, Math.Round(Pad + r.Y));
            _canvas.Children.Add(tile);
            _parts[m.Id] = (ear, stepper);
        }
    }
}

/// <summary>A small drawn icon.</summary>
internal sealed class Glyph(Action<DrawingContext, Rect> draw) : Control
{
    public override void Render(DrawingContext ctx) => draw(ctx, new Rect(Bounds.Size));
}
