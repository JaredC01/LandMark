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
/// client takes damage, and the one 1 away is neuted.
/// </summary>
internal static class DemoCombat
{
    public static string Snapshot(string path, CombatAlertSettings settings) =>
        Render(path, settings, new HashSet<CombatEffect> { CombatEffect.Damage, CombatEffect.Neut }, [],
        [
            new StackColumn("PvP Main", 0, 2, [CombatEffect.Damage]),
            new StackColumn("Logi Alt", 1, 2, [CombatEffect.Neut]),
            new StackColumn("Scout", 2, 2, []),
        ]);

    /// <summary>Writes a game log line for a demo character into the demo's own log folder (never EVE's).</summary>
    public static string WriteLogLine(string character, string line)
    {
        var folder = GameLogReader.FolderOverride ?? throw new InvalidOperationException("Not in demo mode.");
        var now = DateTime.UtcNow;
        var file = Path.Combine(folder, $"{now:yyyyMMdd}_000000_{Math.Abs(character.GetHashCode()) % 100000}.txt");
        if (!File.Exists(file))
            File.WriteAllText(file, "------------------------------------------------------------\r\n  Gamelog\r\n"
                + $"  Listener: {character}\r\n  Session Started: {now:yyyy.MM.dd HH:mm:ss}\r\n"
                + "------------------------------------------------------------\r\n");
        File.AppendAllText(file, $"[ {now:yyyy.MM.dd HH:mm:ss} ] {line}\r\n");
        return $"Wrote to {Path.GetFileName(file)}: {line}";
    }

    /// <summary>Renders the first overlay the app would show right now (demo mode draws no real overlay windows).</summary>
    public static string Overlay(string path, CombatAlertSettings settings, IReadOnlyList<(IReadOnlySet<CombatEffect> Effects, IReadOnlyList<CombatTag> Tags, IReadOnlyList<StackColumn> Columns)> plans)
    {
        if (plans.Count == 0) return "No overlay to show right now.";
        var (effects, tags, columns) = plans[0];
        return Render(path, settings, effects, tags, columns);
    }

    private static string Render(string path, CombatAlertSettings settings, IReadOnlySet<CombatEffect> effects, IReadOnlyList<CombatTag> tags, IReadOnlyList<StackColumn> columns)
    {
        const double w = 960, h = 540;
        var border = new CombatBorder
        {
            Zones = BorderZones.For(effects, settings.SpareEdges, settings.Spots),
            ColorOf = e => Color.Parse(settings.ColorOf(e)),
            BorderPx = settings.BorderWidth,
            Hot = true,
            Glow = settings.Glow,
            CornerRadius = PlatformFactory.IsMac ? 16 : 0,
            Tags = tags,
            Columns = columns,
            // As the real overlay: effect names along the top when there are no character tags.
            Names = tags.Count == 0 && columns.Count == 0 && settings.ShowNames ? CombatEffects.All.Where(effects.Contains).ToList() : Array.Empty<CombatEffect>(),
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
        return $"Saved the overlay picture to {path}.";
    }
}
#endif
