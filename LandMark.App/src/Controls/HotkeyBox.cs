using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace LandMark.Controls;

/// <summary>
/// A hotkey: a flat panel that shows the keys as plain text, joined to its Record button. It isn't a text box
/// (nothing to click into or type in); it only takes keys while recording. "Not set" shows in gray italics. While
/// recording: a red dot and "Press a key combination…", and Record becomes a blue Cancel.
/// </summary>
internal sealed class HotkeyBox : Border
{
    private const string RecordingPrompt = "Press a key combination…";
    private readonly Border _value = new() { MinWidth = 170, Padding = new Thickness(10, 4), CornerRadius = new CornerRadius(4, 0, 0, 4) };
    private readonly TextBlock _text = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Ellipse _dot = new() { Width = 8, Height = 8, Fill = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D)), IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
    // Record / Cancel is part of the panel (a flat segment with a divider), not a separate rounded button.
    private readonly TextBlock _buttonText = new() { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Border _button = new() { Padding = new Thickness(12, 0), BorderThickness = new Thickness(1, 0, 0, 0), CornerRadius = new CornerRadius(0, 4, 4, 0), Cursor = new Cursor(StandardCursorType.Hand) };

    // The preview's colors: dark / light.
    private static IBrush C(string dark, string light) => new SolidColorBrush(Color.Parse(Palette.IsDark ? dark : light));
    private static IBrush Outline => C("#4A4A4A", "#C8C6BE");
    private static IBrush ValueBack => C("#262626", "#FFFFFF");
    private static IBrush ButtonBack => C("#2D2D2D", "#ECECEA");
    private static IBrush ButtonHover => C("#383838", "#E0E0DD");
    private static IBrush RecordingBack => C("#1D2A3A", "#E6F0FB");
    private static IBrush RecordingText => C("#CFE3FB", "#0C447C");
    private string _shown = "Not set";
    private readonly TextBlock _shownSizer = new();

    public bool Recording { get; private set; }

    /// <summary>
    /// The Clear button beside the panel, in the same flat style (outlined, no fill change), grayed while recording.
    /// </summary>
    public Border ClearButton { get; } = new()
    {
        Height = 28, Padding = new Thickness(12, 0), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5),
        Cursor = new Cursor(StandardCursorType.Hand), Child = new TextBlock { Text = "Clear", VerticalAlignment = VerticalAlignment.Center },
    };

    /// <summary>Clear was clicked (not while recording).</summary>
    public event Action? ClearRequested;

    /// <summary>Record was clicked: the owner suspends hotkeys and calls <see cref="StartRecording"/>.</summary>
    public event Action? RecordRequested;
    /// <summary>Raised with the key and modifiers pressed.</summary>
    public event Action<Key, KeyModifiers>? Captured;
    /// <summary>Recording ended without a key (Cancel, Esc, or clicking elsewhere).</summary>
    public event Action? Cancelled;
    /// <summary>Recording started or stopped (the owner grays Clear while recording).</summary>
    public event Action<bool>? RecordingChanged;

    public HotkeyBox()
    {
        Focusable = true;
        FocusAdorner = null;
        CornerRadius = new CornerRadius(5);
        BorderThickness = new Thickness(1);
        HorizontalAlignment = HorizontalAlignment.Left;
        // The segment is as wide as the widest of the recording prompt, a typical long hotkey (so both hotkey rows
        // line up) and the saved keys, in this system's font (13 px on a Mac, 12 on Windows), and keeps that width
        // while recording: invisible copies size it. A fixed 170 px let the prompt run into Record on the Mac.
        var dotSpace = new Border { Width = 8 + 7 };
        DockPanel.SetDock(dotSpace, Dock.Left);
        var sizer = new DockPanel { Opacity = 0, IsHitTestVisible = false, Children = { dotSpace, new TextBlock { Text = RecordingPrompt } } };
        var typical = new TextBlock { Text = PlatformFactory.IsMac ? "Control + Option + Shift + F12" : "Ctrl + Alt + Shift + F12",
            FontWeight = FontWeight.SemiBold, Opacity = 0, IsHitTestVisible = false };
        _shownSizer.Opacity = 0;
        _shownSizer.IsHitTestVisible = false;
        _shownSizer.FontWeight = FontWeight.SemiBold;
        DockPanel.SetDock(_dot, Dock.Left);
        _dot.Margin = new Thickness(0, 0, 7, 0);
        _value.Child = new Grid { Children = { sizer, typical, _shownSizer, new DockPanel { Children = { _dot, _text } } } };
        Height = 28;
        _button.Child = _buttonText;
        _button.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            if (Recording) Cancel();
            else RecordRequested?.Invoke();
        };
        ClearButton.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            if (!Recording) ClearRequested?.Invoke();
        };
        ClearButton.PointerEntered += (_, _) => Show();
        ClearButton.PointerExited += (_, _) => Show();
        _button.PointerEntered += (_, _) => Show();
        _button.PointerExited += (_, _) => Show();
        var row = new DockPanel();
        DockPanel.SetDock(_button, Dock.Right);
        row.Children.Add(_button);
        row.Children.Add(_value);
        Child = row;
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        Show();
    }

    /// <summary>The keys shown while not recording ("Ctrl + Shift + 0", or "Not set").</summary>
    public string Text
    {
        get => _shown;
        set { _shown = value; if (!Recording) Show(); }
    }

    public void StartRecording()
    {
        Recording = true;
        Show();
        Focus();
        RecordingChanged?.Invoke(true);
    }

    public void StopRecording(string text)
    {
        bool was = Recording;
        Recording = false;
        _shown = text;
        Show();
        if (was) RecordingChanged?.Invoke(false);
    }

    /// <summary>Ends a recording without a key, as Cancel does. Does nothing when not recording.</summary>
    public void CancelRecording() => Cancel();

    private void Cancel()
    {
        if (!Recording) return;
        Recording = false;
        Show();
        RecordingChanged?.Invoke(false);
        Cancelled?.Invoke();
    }

    private void Show()
    {
        bool unset = !Recording && _shown == "Not set";
        _dot.IsVisible = Recording;
        _text.Text = Recording ? RecordingPrompt : _shown;
        _shownSizer.Text = _shown;
        _text.FontStyle = unset ? FontStyle.Italic : FontStyle.Normal;
        _text.FontWeight = Recording || unset ? FontWeight.Normal : FontWeight.SemiBold;
        _text.Foreground = Recording ? RecordingText : unset ? Palette.Muted : Palette.Text;
        _value.Background = Recording ? RecordingBack : ValueBack;
        BorderBrush = Recording ? Palette.AccentBorder : Outline;
        _buttonText.Text = Recording ? "Cancel" : "Record";
        _buttonText.Foreground = Recording ? Brushes.White : Palette.Text;
        _button.Background = Recording ? Palette.AccentBorder : _button.IsPointerOver ? ButtonHover : ButtonBack;
        _button.BorderBrush = Recording ? Palette.AccentBorder : Outline;
        ClearButton.Background = !Recording && ClearButton.IsPointerOver ? ButtonHover : ButtonBack;
        ClearButton.BorderBrush = Outline;
        ClearButton.Opacity = Recording ? 0.45 : 1;
        ClearButton.Cursor = Recording ? Cursor.Default : new Cursor(StandardCursorType.Hand);
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (!Recording) return;
        e.Handled = true;
        if (Hotkeys.IsModifierKey(e.Key)) return;
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None) { Cancel(); return; }
        Recording = false;
        RecordingChanged?.Invoke(false);
        Captured?.Invoke(e.Key, e.KeyModifiers);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        // Clicking Cancel moves focus to the button first; that click cancels on its own.
        if (Recording && !_button.IsPointerOver) Cancel();
    }
}
