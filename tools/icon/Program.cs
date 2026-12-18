// Draws LandMark's icons from one drawing, so Windows and macOS can't drift apart:
//   Windows: assets/LandMark.ico and LandMarkPaused.ico (16, 20, 24, 32, 40, 48, 64, 128, 256 px), and
//            LandMark.png (256 px, the app's window icon on both systems), and the installer's wizard images
//            (installer/wizard-large-*.bmp, wizard-small-*.bmp).
//   macOS: assets/LandMark-mac.png (1024 px on Apple's icon grid) and LandMark-mac-16/32.png.
//
// Every size uses one layout on a 16-unit grid (DrawMonitor), so proportions match from 16 to 1024 px:
// green gradient tile, monitor, mint horizon over green ground, an orange pin inside the screen with a
// dark center dot (hand-placed at 16 and 20 px), a guide star from 32 px, a short stand.
// Paused icons keep the frame and stand, with two light bars instead of the pin and sky. Parts are whole pixels, so it stays
// crisp. Windows: a rounded square filling the canvas. macOS: Apple's grid (inset squircle with a soft shadow).
//
// Run from the repo root on Windows or a Mac:
//   dotnet run --project tools/icon                    writes both .ico files
//   dotnet run --project tools/icon -- --png <folder>  also writes each size as a PNG, for checking
using SkiaSharp;

var args0 = Environment.GetCommandLineArgs().Skip(1).ToArray();
string? pngDir = Arg("--png");
string Arg(string name) => Array.IndexOf(args0, name) is var i and >= 0 && i + 1 < args0.Length ? args0[i + 1] : null!;

var root = FindRoot();
int[] sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
foreach (var paused in new[] { false, true })
{
    var images = sizes.Select(n => (n, Png(DrawWindows(n, paused)))).ToList();
    var name = paused ? "LandMarkPaused" : "LandMark";
    WriteIco(Path.Combine(root, "assets", name + ".ico"), images);
    // The app's window icon (title bar and taskbar while the window is open) is the 256 px PNG.
    if (!paused) File.WriteAllBytes(Path.Combine(root, "assets", "LandMark.png"), images.Last().Item2);
    if (pngDir != null)
    {
        Directory.CreateDirectory(pngDir);
        foreach (var (n, png) in images) File.WriteAllBytes(Path.Combine(pngDir, $"{name}-{n}.png"), png);
    }
    Console.WriteLine($"wrote {name}.ico ({string.Join(", ", sizes)})");
}
// Installer wizard images (Inno Setup wants 24-bit BMPs at each DPI): the big side picture and the small corner icon.
foreach (var (w, h) in new[] { (164, 314), (246, 471), (328, 628) })
    WriteBmp(Path.Combine(root, "installer", $"wizard-large-{w}.bmp"), DrawWizardLarge(w, h));
foreach (var n in new[] { 55, 64, 69, 83, 92, 110, 119, 138 })
    WriteBmp(Path.Combine(root, "installer", $"wizard-small-{n}.bmp"), DrawWizardSmall(n));
Console.WriteLine("wrote the installer wizard images");
// The Mac's small icon sizes (Finder lists, menus): the same pixels as Windows' 16 and 32 px (an inset tile leaves
// too little room at these sizes). build.sh uses these
// for icon_16x16, icon_16x16@2x and icon_32x32 instead of shrinking the 1024 px art.
foreach (var n in new[] { 16, 32 })
    File.WriteAllBytes(Path.Combine(root, "assets", $"LandMark-mac-{n}.png"), Png(DrawSmall(n, mac: false)));
Console.WriteLine("wrote the Mac small sizes");
File.WriteAllBytes(Path.Combine(root, "assets", "LandMark-mac.png"), Png(DrawMac()));
Console.WriteLine("wrote the Mac app icon (assets/LandMark-mac.png)");
if (pngDir != null) File.WriteAllBytes(Path.Combine(pngDir, "LandMark-mac-1024.png"), Png(DrawMac()));

static string FindRoot()
{
    for (var d = new DirectoryInfo(Directory.GetCurrentDirectory()); d != null; d = d.Parent)
        if (File.Exists(Path.Combine(d.FullName, "assets", "LandMark.ico"))) return d.FullName;
    throw new InvalidOperationException("Run this from inside the LandMark repo.");
}

static SKColor Hex(uint rgb, float a = 1) => new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, (byte)Math.Round(a * 255));

static byte[] Png(SKBitmap bmp)
{
    using var img = SKImage.FromBitmap(bmp);
    using var data = img.Encode(SKEncodedImageFormat.Png, 100);
    return data.ToArray();
}

// An .ico holding a PNG per size (Windows Vista and later read PNG entries at every size).
static void WriteIco(string path, List<(int Size, byte[] Png)> images)
{
    using var f = File.Create(path);
    using var w = new BinaryWriter(f);
    w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)images.Count);
    int offset = 6 + 16 * images.Count;
    foreach (var (n, png) in images)
    {
        w.Write((byte)(n >= 256 ? 0 : n)); w.Write((byte)(n >= 256 ? 0 : n));
        w.Write((byte)0); w.Write((byte)0); w.Write((ushort)1); w.Write((ushort)32);
        w.Write(png.Length); w.Write(offset);
        offset += png.Length;
    }
    foreach (var (_, png) in images) w.Write(png);
}

static void VGradient(SKCanvas c, SKPath clip, float y0, float y1, params (float Pos, SKColor Color)[] stops)
{
    using var p = new SKPaint { IsAntialias = true };
    p.Shader = SKShader.CreateLinearGradient(new SKPoint(0, y0), new SKPoint(0, y1),
        stops.Select(s => s.Color).ToArray(), stops.Select(s => s.Pos).ToArray(), SKShaderTileMode.Clamp);
    c.DrawPath(clip, p);
}

static SKPath RoundRect(float x, float y, float w, float h, float r)
{
    var p = new SKPath();
    p.AddRoundRect(new SKRect(x, y, x + w, y + h), r, r);
    return p;
}

static SKPath Pin()
{
    var pin = new SKPath();
    pin.MoveTo(512, 330);
    pin.CubicTo(452, 330, 408, 376, 408, 432);
    pin.CubicTo(408, 508, 512, 600, 512, 600);
    pin.CubicTo(512, 600, 616, 508, 616, 432);
    pin.CubicTo(616, 376, 572, 330, 512, 330);
    pin.Close();
    return pin;
}

/// <summary>
/// One icon size on its tile: Windows fills the canvas (corner radius 20 %); mac is inset about 10 % (Apple's grid)
/// for the small Finder sizes. The monitor is drawn by DrawMonitor.
/// </summary>
static SKBitmap DrawSmall(int n, bool mac, bool paused = false)
{
    var bmp = new SKBitmap(new SKImageInfo(n, n, SKColorType.Rgba8888, SKAlphaType.Premul));
    using var c = new SKCanvas(bmp);
    c.Clear(SKColors.Transparent);
    int m = mac ? (int)Math.Round(n * 0.1) : 0, T = n - 2 * m;
    using var tile = RoundRect(m, m, T, T, T * 0.2f);
    if (paused)
    {
        using var background = new SKPaint { Color = Hex(0x293031), IsAntialias = true };
        c.DrawPath(tile, background);
    }
    else VGradient(c, tile, m, m + T, (0, Hex(0x2a3a34)), (1, Hex(0x151e1b)));

    DrawMonitor(c, m, T, paused);
    c.Flush();
    return bmp;
}

/// <summary>
/// The monitor, horizon, stars, pin and stand inside a T-pixel tile at offset m. Every part is a
/// whole number of pixels, so edges stay crisp. The pin sits inside the screen, its tip in the mint horizon line, and
/// is 3 : 4 (wide : tall) at every size, with a dark center dot. The stand always has a neck row between the monitor
/// and its base, so they read as separate.
///   16 px: hand-placed rows (frame at row 2, 1-row gap, 6×7 pin ending just above the line, line, frame, neck,
///          base); no dark ground, for room.
///   20 px: hand-placed rows (frame at row 3, so the screen is wider than tall) with a 6×9 pin and one row of ground.
///   24 px and up: a widescreen monitor (about 3 : 2) using nearly the whole width, scaled from the tile size.
/// </summary>
static void DrawMonitor(SKCanvas c, int m, int T, bool paused)
{
    int R(double v) => (int)Math.Round(v, MidpointRounding.AwayFromZero);
    int One(double v) => Math.Max(1, R(v));
    // Nearest width to want with the tile's parity, so a centered shape lands on pixel edges (ties: the narrower).
    int Parity(double want) { int a = (int)Math.Floor(want); if ((a - T) % 2 != 0) a--; return want - a <= a + 2 - want ? Math.Max(2, a) : a + 2; }

    int side, frameT, frameTop, frameBottom, line, ground, gap, neck, baseH, neckW, baseW;
    string[]? mask = null;
    if (T == 16)
    {
        side = 1; frameT = 1; frameTop = 2; line = 1; ground = 0; neck = 1; baseH = 1; neckW = 2; baseW = 6;
        // 6×7 pin, hand-placed: 2×2 dot, a 4-wide row with softened outer pixels ('a') then a
        // 2-wide tip, ending one row above the mint line, with a one-row gap above it.
        mask = [".XXXX.", "XXXXXX", "XXooXX", "XXooXX", ".XXXX.", ".aXXa.", "..XX.."];
        gap = 1;
        frameBottom = frameTop + frameT + 1 + 8 - 1 + line + ground + frameT;
    }
    else if (T == 20)
    {
        side = 1; frameT = 1; frameTop = 3; gap = 1; line = 1; ground = 1; neck = 1; baseH = 1; neckW = 2; baseW = 8;
        mask = [".XXXX.", "XXXXXX", "XXooXX", "XXooXX", "XXXXXX", ".XXXX.", ".XXXX.", "..XX..", "..XX.."];
        frameBottom = frameTop + frameT + gap + mask.Length - 1 + line + ground + frameT;
    }
    else
    {
        side = One(T * 0.04);
        int w = T - 2 * side, h = R(w * 0.66);
        frameT = One(T / 18.0); neck = One(T / 24.0); baseH = One(T / 18.0);
        neckW = Parity(T * 0.14); baseW = Parity(T * 0.42);
        line = One(T / 24.0); ground = One(T / 24.0); gap = One(T / 20.0);
        frameTop = m + side + (w - (h + neck + baseH)) / 2;
        frameBottom = frameTop + h;
    }
    if (mask != null) { frameTop += m; frameBottom += m; }
    int left = m + side, right = m + T - side;

    using var fill = new SKPaint { IsAntialias = true, Color = paused ? Hex(0xb6bdbb) : Hex(0xd9d6cc) };
    float corner = Math.Max(1, frameT * 0.75f);
    c.DrawRoundRect(new SKRect(left, frameTop, right, frameBottom), corner, corner, fill);
    var screen = new SKRect(left + frameT, frameTop + frameT, right - frameT, frameBottom - frameT);
    var screenColor = Hex(0x172424);
    using var dark = new SKPaint { Color = screenColor };
    c.DrawRect(screen, dark);
    float cx = m + T / 2f;
    // Stand: a neck row (or more) under the monitor, then the base.
    float neckLeft = cx - neckW / 2f, baseLeft = cx - baseW / 2f;
    c.DrawRect(new SKRect(neckLeft, frameBottom, neckLeft + neckW, frameBottom + neck), fill);
    float baseR = baseH / 2f;
    c.DrawRoundRect(new SKRect(baseLeft, frameBottom + neck, baseLeft + baseW, frameBottom + neck + baseH), baseR, baseR, fill);

    if (paused)
    {
        // Integer edges keep the bars visibly separated even in a 16 px tray slot.
        int bar = Math.Max(2, R(T * 0.098)), halfGap = Math.Max(1, R(T * 0.051));
        int inset = T <= 20 ? 2 : One(screen.Height * 0.18);
        using var paint = new SKPaint { Color = Hex(0xe6e9e5) };
        foreach (float x in new[] { cx - halfGap - bar, cx + halfGap })
            c.DrawRect(x, screen.Top + inset, bar, screen.Height - 2 * inset, paint);
        return;
    }

    static SKColor Blend(SKColor a, SKColor b, double f) =>
        new((byte)(b.Red + (a.Red - b.Red) * f), (byte)(b.Green + (a.Green - b.Green) * f), (byte)(b.Blue + (a.Blue - b.Blue) * f));
    float lineTop = screen.Bottom - ground - line;
    using var groundPaint = new SKPaint { Color = Hex(0x15463b) };
    if (ground > 0) c.DrawRect(new SKRect(screen.Left, lineTop + line, screen.Right, screen.Bottom), groundPaint);
    using var rim = new SKPaint { Color = Hex(0x6fd6b0) };
    c.DrawRect(new SKRect(screen.Left, lineTop, screen.Right, lineTop + line), rim);

    // One four-point guide star and three quieter points. Keep tiny tray icons clear.
    if (T >= 32)
    {
        using var star = new SKPaint { Color = Hex(0xb6ccc5), IsAntialias = true };
        using var guide = new SKPath();
        guide.MoveTo(0, -15);
        guide.QuadTo(2, -1, 14, 0);
        guide.QuadTo(2, 2, 0, 15);
        guide.QuadTo(-2, 2, -14, 0);
        guide.QuadTo(-2, -1, 0, -15);
        guide.Close();
        c.Save();
        c.Translate(m + T * 57f / 256, m + T * 82f / 256);
        float scale = Math.Max(T / 256f, 0.15f);
        c.Scale(scale, scale);
        c.DrawPath(guide, star);
        c.Restore();

        star.Color = Hex(0x9eadab);
        foreach (var (x, y, radius) in new[] { (194, 80, 5), (181, 119, 4), (74, 125, 4) })
            c.DrawCircle(m + T * x / 256f, m + T * y / 256f, Math.Max(0.75f, T * radius / 256f), star);
    }

    // Pin: from the gap below the screen's top to its tip inside the horizon line.
    float pinTop = screen.Top + gap, tipY = lineTop + line;
    SKColor Orange(double f) => new((byte)(0xff + (0xef - 0xff) * f), (byte)(0xb8 + (0x8f - 0xb8) * f), (byte)(0x4a + (0x1a - 0x4a) * f));
    if (mask != null)
    {
        int w = mask[0].Length, x0 = (int)(cx - w / 2f);
        using var px = new SKPaint();
        for (int r = 0; r < mask.Length; r++)
            for (int col = 0; col < w; col++)
            {
                if (mask[r][col] == '.') continue;
                var o = Orange(r / (double)(mask.Length - 1));
                px.Color = mask[r][col] switch
                {
                    'o' => screenColor,
                    'a' => Blend(o, screenColor, 0.6),
                    _ => o,
                };
                c.DrawRect(new SKRect(x0 + col, pinTop + r, x0 + col + 1, pinTop + r + 1), px);
            }
    }
    else
    {
        float ph = tipY - pinTop;
        int pw = Parity(ph * 0.75);
        float r = pw / 2f, cy = pinTop + r, d = tipY - cy;
        float sinA = Math.Min(0.99f, r / d), cosA = MathF.Sqrt(1 - sinA * sinA);
        using var head = new SKPath();
        head.AddCircle(cx, cy, r);
        using var tail = new SKPath();
        tail.MoveTo(cx, tipY);
        tail.LineTo(cx - r * cosA, cy + r * sinA);
        tail.LineTo(cx + r * cosA, cy + r * sinA);
        tail.Close();
        using var pin = head.Op(tail, SKPathOp.Union);
        using (var orange = new SKPaint { IsAntialias = true })
        {
            orange.Shader = SKShader.CreateLinearGradient(new SKPoint(0, pinTop), new SKPoint(0, tipY),
                new[] { Orange(0), Orange(1) }, SKShaderTileMode.Clamp);
            c.DrawPath(pin, orange);
        }
        // The dot is the screen's own color, so it reads as a hole in the pin.
        using var dot = new SKPaint { IsAntialias = true, Color = screenColor };
        c.DrawCircle(cx, cy, r * 0.36f, dot);
    }
}

static SKBitmap DrawWindows(int n, bool paused) => DrawSmall(n, mac: false, paused: paused);

/// <summary>A 24-bit bottom-up BMP (what Inno Setup's wizard images must be), from an opaque bitmap.</summary>
static void WriteBmp(string path, SKBitmap bmp)
{
    int w = bmp.Width, h = bmp.Height, stride = (w * 3 + 3) & ~3;
    using var f = File.Create(path);
    using var o = new BinaryWriter(f);
    o.Write((byte)'B'); o.Write((byte)'M'); o.Write(54 + stride * h); o.Write(0); o.Write(54);
    o.Write(40); o.Write(w); o.Write(h); o.Write((ushort)1); o.Write((ushort)24); o.Write(0); o.Write(stride * h);
    o.Write(2835); o.Write(2835); o.Write(0); o.Write(0);
    var row = new byte[stride];
    for (int y = h - 1; y >= 0; y--)
    {
        for (int x = 0; x < w; x++)
        {
            var c = bmp.GetPixel(x, y);
            row[x * 3] = c.Blue; row[x * 3 + 1] = c.Green; row[x * 3 + 2] = c.Red;
        }
        o.Write(row);
    }
    bmp.Dispose();
}

/// <summary>
/// The installer's side picture: the icon's night sky and horizon, the orange pin landing on it with a soft ring, in
/// the same colors and depth as the icon. Drawn on a 328 × 628 grid and scaled.
/// </summary>
static SKBitmap DrawWizardLarge(int w, int h)
{
    var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
    using var c = new SKCanvas(bmp);
    c.Scale(w / 328f, h / 628f);
    using var all = new SKPath();
    all.AddRect(new SKRect(0, 0, 328, 628));
    VGradient(c, all, 0, 628, (0, Hex(0x2a3c35)), (1, Hex(0x0f1714)));

    using var star = new SKPaint { IsAntialias = true, Color = Hex(0xcfd8d4, 0.7f) };
    foreach (var (x, y, r) in new (float, float, float)[] { (36, 60, 2), (120, 36, 1.2f), (170, 50, 1.2f), (240, 80, 2.2f), (190, 140, 1.5f), (60, 220, 1.2f), (280, 180, 1.5f), (140, 270, 1.2f), (300, 300, 2), (24, 340, 1.5f), (80, 420, 1.5f), (270, 460, 1.2f), (220, 380, 1.2f) })
        c.DrawCircle(x, y, r, star);

    // Horizon: a wide curve near the bottom, the icon's green ground with its mint rim.
    var earth = new SKRect(164 - 520, 480, 164 + 520, 480 + 560);
    using var ground = new SKPaint { IsAntialias = true, Color = Hex(0x15463b) };
    c.DrawOval(earth, ground);
    using var rim = new SKPaint { IsAntialias = true, Color = Hex(0x6fd6b0), Style = SKPaintStyle.Stroke, StrokeWidth = 4 };
    c.DrawOval(earth, rim);

    // Landing ring under the pin's tip.
    using var ring = new SKPaint { IsAntialias = true, Color = Hex(0x6fd6b0, 0.45f), Style = SKPaintStyle.Stroke, StrokeWidth = 2.5f };
    c.DrawOval(new SKRect(110, 470, 218, 490), ring);

    // The pin, from the icon's shape: 208 wide in art space → 108 here, tip at the ring.
    c.Save();
    c.Translate(164, 480);
    c.Scale(108f / 208f);
    c.Translate(-512, -600);
    using var pin = Pin();
    using (var sh = new SKPaint { IsAntialias = true, Color = Hex(0xef8f1a) })
    {
        sh.ImageFilter = SKImageFilter.CreateDropShadow(0, 12, 14, 14, Hex(0x000000, 0.4f));
        c.DrawPath(pin, sh);
    }
    c.Save();
    c.ClipPath(pin, antialias: true);
    VGradient(c, pin, 330, 600, (0, Hex(0xffb84a)), (1, Hex(0xef8f1a)));
    c.Restore();
    using var dot = new SKPaint { IsAntialias = true, Color = Hex(0x15463b) };
    c.DrawCircle(512, 430, 36, dot);
    c.Restore();

    using var sheen = new SKPaint { IsAntialias = true };
    sheen.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, 250), [Hex(0xffffff, 0.08f), Hex(0xffffff, 0)], [0, 1], SKShaderTileMode.Clamp);
    c.DrawRect(new SKRect(0, 0, 328, 628), sheen);
    c.Flush();
    return bmp;
}

/// <summary>The installer's small corner image: the Windows icon on the wizard's white header.</summary>
static SKBitmap DrawWizardSmall(int n)
{
    var bmp = new SKBitmap(new SKImageInfo(n, n, SKColorType.Rgba8888, SKAlphaType.Premul));
    using var c = new SKCanvas(bmp);
    c.Clear(SKColors.White);
    using var icon = DrawWindows(n, paused: false);
    c.DrawBitmap(icon, 0, 0);
    c.Flush();
    return bmp;
}

/// <summary>The macOS app icon: 824 px squircle on Apple's grid (100 px margins, soft shadow), with the same monitor layout as every other size.</summary>
static SKBitmap DrawMac()
{
    var bmp = new SKBitmap(new SKImageInfo(1024, 1024, SKColorType.Rgba8888, SKAlphaType.Premul));
    using var c = new SKCanvas(bmp);
    c.Clear(SKColors.Transparent);
    using var squircle = new SKPath();
    for (int i = 0; i <= 720; i++)
    {
        double t = i / 720.0 * 2 * Math.PI, ct = Math.Cos(t), st = Math.Sin(t);
        float x = (float)(512 + 412 * Math.Sign(ct) * Math.Pow(Math.Abs(ct), 2 / 5.0));
        float y = (float)(512 + 412 * Math.Sign(st) * Math.Pow(Math.Abs(st), 2 / 5.0));
        if (i == 0) squircle.MoveTo(x, y); else squircle.LineTo(x, y);
    }
    squircle.Close();
    using (var shadow = new SKPaint { IsAntialias = true, Color = Hex(0x1a2622) })
    {
        shadow.ImageFilter = SKImageFilter.CreateDropShadow(0, 12, 14, 14, Hex(0x000000, 0.35f));
        c.DrawPath(squircle, shadow);
    }
    c.Save();
    c.ClipPath(squircle, antialias: true);
    VGradient(c, squircle, 100, 924, (0, Hex(0x25352f)), (1, Hex(0x0f1714)));
    DrawMonitor(c, 100, 824, paused: false);
    using var sheen = new SKPaint { IsAntialias = true };
    sheen.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 100), new SKPoint(0, 100 + 824 * 0.4f),
        [Hex(0xffffff, 0.13f), Hex(0xffffff, 0)], [0, 1], SKShaderTileMode.Clamp);
    c.DrawPath(squircle, sheen);
    c.Restore();
    c.Flush();
    return bmp;
}
