using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace LandMark;

/// <summary>
/// macOS menu bar icons: LandMark's monitor with the pin (running) or pause bars (paused), drawn in one
/// color so macOS can show them white or black to match the menu bar ("template" images).
/// </summary>
internal static class MenuBarIcons
{
    public static WindowIcon Running() => Render(pinned: true);
    public static WindowIcon Paused() => Render(pinned: false);

    private static WindowIcon Render(bool pinned)
    {
        // 18 × 18 points at 2× for Retina menu bars.
        var bitmap = new RenderTargetBitmap(new PixelSize(36, 36), new Vector(192, 192));
        using (var ctx = bitmap.CreateDrawingContext())
        {
            var ink = Brushes.Black;
            var pen = new Pen(ink, 1.4);
            ctx.DrawRectangle(null, pen, new Rect(1.5, 2.5, 15, 10.5), 1.6, 1.6);
            ctx.DrawLine(pen, new Point(9, 13), new Point(9, 16));
            ctx.DrawLine(pen, new Point(6, 16), new Point(12, 16));
            if (pinned)
            {
                ctx.DrawGeometry(ink, null, Geometry.Parse(
                    "M9 3.6 A2.9 2.9 0 0 0 6.1 6.5 C6.1 8.6 9 11.4 9 11.4 C9 11.4 11.9 8.6 11.9 6.5 A2.9 2.9 0 0 0 9 3.6 Z " +
                    "M9 5.5 A1 1 0 1 1 9 7.5 A1 1 0 1 1 9 5.5 Z"));
            }
            else
            {
                ctx.DrawRectangle(ink, null, new Rect(6.8, 5, 1.6, 5.5));
                ctx.DrawRectangle(ink, null, new Rect(9.6, 5, 1.6, 5.5));
            }
        }
        return new WindowIcon(bitmap);
    }
}
