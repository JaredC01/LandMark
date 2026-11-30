namespace LandMark.Combat;

/// <summary>
/// Warns when two alert colors may look alike: CIEDE2000 difference under normal vision and simulated
/// protanopia, deuteranopia and tritanopia (Machado et al. 2009, full severity). Under about 12 starts to blur.
/// The defaults were chosen with the same check.
/// </summary>
public static class ColorCheck
{
    public const double Threshold = 12;

    private static readonly (string Who, double[,]? M)[] Visions =
    {
        ("everyone", null),
        ("people with protanopia (red-blind)", new[,] { { 0.152286, 1.052583, -0.204868 }, { 0.114503, 0.786281, 0.099216 }, { -0.003882, -0.048116, 1.051998 } }),
        ("people with deuteranopia (green-blind)", new[,] { { 0.367322, 0.860646, -0.227968 }, { 0.280085, 0.672501, 0.047413 }, { -0.011820, 0.042940, 0.968881 } }),
        ("people with tritanopia (blue-blind)", new[,] { { 1.255528, -0.076749, -0.178779 }, { -0.078411, 0.930809, 0.147602 }, { 0.004733, 0.691367, 0.303900 } }),
    };

    /// <summary>One sentence per pair that may look alike; empty when all are easy to tell apart.</summary>
    public static List<string> Problems(IReadOnlyList<(string Name, string Hex)> colors)
    {
        var problems = new List<string>();
        for (int i = 0; i < colors.Count; i++)
            for (int j = i + 1; j < colors.Count; j++)
                foreach (var (who, m) in Visions)
                {
                    var d = DeltaE2000(Lab(Simulate(Rgb(colors[i].Hex), m)), Lab(Simulate(Rgb(colors[j].Hex), m)));
                    if (d < Threshold)
                    {
                        problems.Add($"{colors[i].Name} and {colors[j].Name} may look alike for {who}.");
                        break;
                    }
                }
        return problems;
    }

    private static double[] Rgb(string hex) =>
        new[] { 1, 3, 5 }.Select(i => Convert.ToInt32(hex.Substring(i, 2), 16) / 255.0).ToArray();

    private static double Lin(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

    private static double Unlin(double c)
    {
        c = Math.Clamp(c, 0, 1);
        return c <= 0.0031308 ? 12.92 * c : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055;
    }

    private static double[] Simulate(double[] c, double[,]? m)
    {
        if (m == null) return c;
        var l = c.Select(Lin).ToArray();
        return Enumerable.Range(0, 3).Select(i => Unlin(m[i, 0] * l[0] + m[i, 1] * l[1] + m[i, 2] * l[2])).ToArray();
    }

    private static (double L, double A, double B) Lab(double[] c)
    {
        double r = Lin(c[0]), g = Lin(c[1]), b = Lin(c[2]);
        static double F(double t) => t > 0.008856 ? Math.Cbrt(t) : 7.787 * t + 16.0 / 116;
        double x = F((0.4124 * r + 0.3576 * g + 0.1805 * b) / 0.95047), y = F(0.2126 * r + 0.7152 * g + 0.0722 * b), z = F((0.0193 * r + 0.1192 * g + 0.9505 * b) / 1.08883);
        return (116 * y - 16, 500 * (x - y), 200 * (y - z));
    }

    private static double DeltaE2000((double L, double A, double B) p, (double L, double A, double B) q)
    {
        const double Rad = Math.PI / 180;
        double c1 = Math.Sqrt(p.A * p.A + p.B * p.B), c2 = Math.Sqrt(q.A * q.A + q.B * q.B), cb = (c1 + c2) / 2;
        double g = 0.5 * (1 - Math.Sqrt(Math.Pow(cb, 7) / (Math.Pow(cb, 7) + Math.Pow(25, 7))));
        double a1 = p.A * (1 + g), a2 = q.A * (1 + g);
        double c1p = Math.Sqrt(a1 * a1 + p.B * p.B), c2p = Math.Sqrt(a2 * a2 + q.B * q.B);
        double h1 = (Math.Atan2(p.B, a1) / Rad + 360) % 360, h2 = (Math.Atan2(q.B, a2) / Rad + 360) % 360;
        double dh = h2 - h1;
        if (c1p * c2p == 0) dh = 0; else if (dh > 180) dh -= 360; else if (dh < -180) dh += 360;
        double dL = q.L - p.L, dC = c2p - c1p, dH = 2 * Math.Sqrt(c1p * c2p) * Math.Sin(dh / 2 * Rad);
        double lb = (p.L + q.L) / 2, cbp = (c1p + c2p) / 2;
        double hb = c1p * c2p == 0 ? h1 + h2 : Math.Abs(h1 - h2) > 180 ? (h1 + h2 + 360) / 2 : (h1 + h2) / 2;
        double t = 1 - 0.17 * Math.Cos((hb - 30) * Rad) + 0.24 * Math.Cos(2 * hb * Rad) + 0.32 * Math.Cos((3 * hb + 6) * Rad) - 0.2 * Math.Cos((4 * hb - 63) * Rad);
        double dth = 30 * Math.Exp(-Math.Pow((hb - 275) / 25, 2));
        double rc = 2 * Math.Sqrt(Math.Pow(cbp, 7) / (Math.Pow(cbp, 7) + Math.Pow(25, 7)));
        double sl = 1 + 0.015 * Math.Pow(lb - 50, 2) / Math.Sqrt(20 + Math.Pow(lb - 50, 2)), sc = 1 + 0.045 * cbp, sh = 1 + 0.015 * cbp * t;
        double rt = -Math.Sin(2 * dth * Rad) * rc;
        return Math.Sqrt(Math.Pow(dL / sl, 2) + Math.Pow(dC / sc, 2) + Math.Pow(dH / sh, 2) + rt * (dC / sc) * (dH / sh));
    }
}
