#if DEBUG
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using LandMark.Combat;
using LandMark.Controls;

namespace LandMark.Demo;

/// <summary>
/// The README's combat alert picture: LandMark's real alert border (<see cref="CombatBorder"/>) on a plain stand-in
/// for an EVE client (a dark sky, no game screen), as a stack shows it when a client behind is attacked: the Active
/// client takes damage, and the one 1 away is neuted and has its turn.
/// </summary>
internal static class DemoCombat
{
    public static string Snapshot(string path, CombatAlertSettings settings)
    {
        const double w = 960, h = 540;
        var neut = new HashSet<CombatEffect> { CombatEffect.Neut };
        var border = new CombatBorder
        {
            Zones = BorderZones.For(neut, settings.SpareEdges, settings.Spots),
            ColorOf = e => Color.Parse(settings.ColorOf(e)),
            BorderPx = settings.BorderWidth,
            Hot = true,
            Glow = settings.Glow,
            CornerRadius = PlatformFactory.IsMac ? 16 : 0,
            Tags =
            [
                new CombatTag("PvP Main · Active", CombatEffect.Damage, [CombatEffect.Damage], Dim: true),
                new CombatTag("Logi Alt · 1 away", CombatEffect.Neut, [CombatEffect.Neut], Dim: false),
            ],
        };
        var sky = new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#1c2a2a"), 0), new GradientStop(Color.Parse("#0b1010"), 1) },
            },
            CornerRadius = new CornerRadius(PlatformFactory.IsMac ? 16 : 0),
        };
        var stars = new Canvas();
        var rnd = new Random(7);
        for (int i = 0; i < 60; i++)
        {
            double r = rnd.NextDouble() * 1.4 + 0.6;
            var dot = new Avalonia.Controls.Shapes.Ellipse { Width = r * 2, Height = r * 2, Fill = new SolidColorBrush(Color.FromArgb((byte)rnd.Next(60, 170), 207, 216, 212)) };
            Canvas.SetLeft(dot, rnd.NextDouble() * w);
            Canvas.SetTop(dot, rnd.NextDouble() * h * 0.8);
            stars.Children.Add(dot);
        }
        var root = new Panel { Width = w, Height = h, Children = { sky, stars, border } };
        var window = new Window
        {
            Width = w, Height = h, Content = root, ShowInTaskbar = false, WindowDecorations = WindowDecorations.None,
            Position = new PixelPoint(-20000, -20000), CanResize = false,
        };
        window.Show();
        window.UpdateLayout();
        double scale = window.RenderScaling;
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)(w * scale), (int)(h * scale)), new Vector(96 * scale, 96 * scale));
        bitmap.Render(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        bitmap.Save(path, new PngBitmapEncoderOptions());
        window.Close();
        return $"Saved the demo combat alert to {path}.";
    }
}
#endif
