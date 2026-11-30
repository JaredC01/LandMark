using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace LandMark.Controls;

/// <summary>Receives a drag of character names that started in a row or on the monitor map.</summary>
internal interface IDragHost
{
    void DragBegin(IReadOnlyList<string> names);
    void DragMove(PointerEventArgs e);
    void DragEnd(PointerEventArgs e);
    void DragCancel();
}

/// <summary>
/// Turns press-and-move on a control into an in-app drag of character names. LandMark's drags never leave
/// the window, so this uses pointer capture rather than the OS drag-and-drop service, which keeps it the
/// same on Windows and macOS.
/// </summary>
internal sealed class DragTracker
{
    private const double Threshold = 4;

    private readonly Control _source;
    private readonly Func<Point, IReadOnlyList<string>?> _namesAt;
    private readonly IDragHost _host;
    private Point _press;
    private IReadOnlyList<string>? _pending;
    private bool _dragging;

    public DragTracker(Control source, Func<Point, IReadOnlyList<string>?> namesAt, IDragHost host)
    {
        _source = source;
        _namesAt = namesAt;
        _host = host;
        source.AddHandler(InputElement.PointerPressedEvent, OnPressed);
        source.AddHandler(InputElement.PointerMovedEvent, OnMoved);
        source.AddHandler(InputElement.PointerReleasedEvent, OnReleased);
        source.AddHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost);
    }

    /// <summary>When false (Actual sizes on the map), presses don't start drags.</summary>
    public bool Enabled { get; set; } = true;

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || !Enabled || !e.GetCurrentPoint(_source).Properties.IsLeftButtonPressed) return;
        _press = e.GetPosition(_source);
        _pending = _namesAt(_press);
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_dragging)
        {
            _host.DragMove(e);
            return;
        }
        if (_pending == null || !e.GetCurrentPoint(_source).Properties.IsLeftButtonPressed) return;
        var p = e.GetPosition(_source);
        if (Math.Abs(p.X - _press.X) <= Threshold && Math.Abs(p.Y - _press.Y) <= Threshold) return;
        _dragging = true;
        e.Pointer.Capture(_source);
        _host.DragBegin(_pending);
        _host.DragMove(e);
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        _pending = null;
        if (!_dragging) return;
        _dragging = false;
        e.Pointer.Capture(null);
        _host.DragEnd(e);
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _pending = null;
        if (!_dragging) return;
        _dragging = false;
        _host.DragCancel();
    }
}
