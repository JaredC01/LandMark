using Avalonia.Media;

namespace LandMark;

/// <summary>LandMark's colors, light and dark (decided once at startup, like the WinForms app).</summary>
internal static class Palette
{
    public static bool IsDark { get; private set; }

    public static IBrush Text { get; private set; } = Brushes.Black;
    public static IBrush AccentText { get; private set; } = Brushes.Black;
    public static IBrush AccentFill { get; private set; } = Brushes.White;
    public static IBrush AccentBorder { get; private set; } = Brushes.Blue;
    public static IBrush WarnText { get; private set; } = Brushes.Black;
    public static IBrush WarnFill { get; private set; } = Brushes.White;
    public static IBrush WarnBorder { get; private set; } = Brushes.Orange;
    public static IBrush SuccessDot { get; private set; } = Brushes.Green;
    public static IBrush Muted { get; private set; } = Brushes.Gray;
    public static IBrush Border { get; private set; } = Brushes.Gray;
    public static IBrush CanvasBack { get; private set; } = Brushes.White;
    public static IBrush TaskbarStrip { get; private set; } = Brushes.Gray;
    public static IBrush NeutralTag { get; private set; } = Brushes.LightGray;
    /// <summary>Background for lists, tiles, and switches.</summary>
    public static IBrush Surface { get; private set; } = Brushes.White;
    public static IBrush WindowBack { get; private set; } = Brushes.White;
    public static IBrush ActiveFill { get; private set; } = Brushes.LightGreen;
    public static IBrush ActiveText { get; private set; } = Brushes.DarkGreen;
    public static IBrush HoverFill { get; private set; } = Brushes.LightBlue;
    public static IBrush ErrorText { get; private set; } = Brushes.Red;
    /// <summary>Behind something muted (a muted character's speaker, Background Clients: Muted).</summary>
    public static IBrush ErrorFill { get; private set; } = Brushes.MistyRose;

    public static Color AccentBorderColor { get; private set; }

    // Character list: darker rows with a stripe on every other
    // client, a flat darker color for not-running rows in the Running sort, and faint lines between rows.
    public static IBrush ListRow { get; private set; } = Brushes.Black;
    public static IBrush ListStripe { get; private set; } = Brushes.Black;
    public static IBrush ListDull { get; private set; } = Brushes.Black;
    public static IBrush ListLine { get; private set; } = Brushes.Black;
    public static IBrush ListFrame { get; private set; } = Brushes.Black;
    public static IBrush ListHeader { get; private set; } = Brushes.Black;

    private static SolidColorBrush B(byte r, byte g, byte b) => new(Color.FromRgb(r, g, b));

    public static void Init(bool dark)
    {
        IsDark = dark;
        AccentBorderColor = Color.FromRgb(55, 138, 221);
        AccentBorder = new SolidColorBrush(AccentBorderColor);
        HoverFill = new SolidColorBrush(Color.FromArgb(45, 55, 138, 221));
        ErrorText = B(226, 75, 74);
        ErrorFill = dark ? B(58, 23, 23) : B(252, 232, 232);
        if (dark)
        {
            Text = B(232, 232, 230);
            AccentText = B(181, 212, 244);
            AccentFill = B(29, 58, 87);
            WarnText = B(250, 199, 117);
            WarnFill = B(74, 53, 16);
            WarnBorder = B(186, 117, 23);
            SuccessDot = B(151, 196, 89);
            Muted = B(160, 160, 155);
            Border = B(72, 72, 72);
            CanvasBack = B(28, 28, 28);
            TaskbarStrip = B(95, 95, 92);
            NeutralTag = B(58, 58, 58);
            Surface = B(43, 43, 43);
            WindowBack = B(32, 32, 32);
            ActiveFill = B(39, 80, 10);
            ActiveText = B(192, 221, 151);
            ListRow = B(22, 22, 22);
            ListStripe = B(26, 26, 26);
            ListDull = B(11, 11, 11);
            ListLine = B(38, 38, 38);
            ListFrame = B(58, 58, 58);
            ListHeader = B(38, 38, 38);
        }
        else
        {
            Text = B(27, 27, 27);
            AccentText = B(12, 68, 124);
            AccentFill = B(230, 241, 251);
            WarnText = B(133, 79, 11);
            WarnFill = B(250, 238, 218);
            WarnBorder = B(239, 159, 39);
            SuccessDot = B(99, 153, 34);
            Muted = B(128, 127, 120);
            Border = B(206, 204, 196);
            CanvasBack = B(244, 243, 239);
            TaskbarStrip = B(160, 159, 152);
            NeutralTag = B(236, 235, 230);
            Surface = Brushes.White;
            WindowBack = B(243, 243, 243);
            ActiveFill = B(234, 243, 222);
            ActiveText = B(59, 109, 17);
            ListRow = Brushes.White;
            ListStripe = B(246, 246, 243);
            ListDull = B(233, 232, 227);
            ListLine = B(236, 235, 230);
            ListFrame = B(206, 204, 196);
            ListHeader = B(236, 235, 230);
        }
    }

    /// <summary>The base UI font size: Windows' 9 pt, or macOS's 13 pt system size.</summary>
    public static double FontSize => OperatingSystem.IsMacOS() ? 13 : 12;

    public static Typeface Typeface { get; } = new(FontFamily.Default);
    public static Typeface Bold { get; } = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);
}
