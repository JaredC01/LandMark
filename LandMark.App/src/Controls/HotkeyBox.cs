using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace LandMark.Controls;

/// <summary>A read-only box that records a key combination when asked.</summary>
internal sealed class HotkeyBox : TextBox
{
    protected override Type StyleKeyOverride => typeof(TextBox);

    public bool Recording { get; private set; }

    /// <summary>Raised with the key and modifiers pressed, or null when recording was cancelled.</summary>
    public event Action<Key, KeyModifiers>? Captured;
    public event Action? Cancelled;

    public HotkeyBox()
    {
        IsReadOnly = true;
        Focusable = true;
        VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center;
        Padding = new Avalonia.Thickness(8, 2);
        MinHeight = 26;
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    public void StartRecording()
    {
        Recording = true;
        Text = "Press a key combination";
        Focus();
    }

    public void StopRecording(string text)
    {
        Recording = false;
        Text = text;
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (!Recording) return;
        e.Handled = true;
        if (Hotkeys.IsModifierKey(e.Key)) return;
        Recording = false;
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None) Cancelled?.Invoke();
        else Captured?.Invoke(e.Key, e.KeyModifiers);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        if (!Recording) return;
        Recording = false;
        Cancelled?.Invoke();
    }
}
