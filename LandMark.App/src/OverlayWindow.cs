using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using LandMark.Platform;

namespace LandMark;

/// <summary>
/// A borderless, transparent window of LandMark's own over a client: a combat alert or a stack's names (clicks pass
/// through both), or a dark cover (which keeps them from the client under it).
/// </summary>
internal sealed class OverlayWindow : Window
{
    private readonly IWindowPlatform _os;
    private readonly Control _content;
    private nint _handle;
    private System.Drawing.Rectangle? _placed;

    /// <summary>The native handle once the window exists (0 before).</summary>
    public nint Handle => _handle;

    /// <summary>Whether a window opened with <see cref="CreateHidden"/> is (being) shown. Kept by its owner.</summary>
    public bool Shown { get; set; }

    /// <summary>Where it was last put, or null if it hasn't been.</summary>
    public System.Drawing.Rectangle? Placed => _placed;

    /// <summary>Platform units per device-independent unit: Windows places in physical pixels, macOS (points) and KWin (logical) don't.</summary>
    public double Units => OperatingSystem.IsWindows() ? RenderScaling : 1;

    public OverlayWindow(IWindowPlatform os, Control content)
    {
        _os = os;
        _content = content;
        WindowDecorations = WindowDecorations.None;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        ShowInTaskbar = false;
        ShowActivated = false;
        CanResize = false;
        Focusable = false;
        IsHitTestVisible = false;
        Title = "LandMark combat alert";
        Width = 200;
        Height = 200;
    }

    public void ShowOver(System.Drawing.Rectangle rect)
    {
        if (!IsVisible)
        {
            Content = _content;
            Position = new PixelPoint(rect.X, rect.Y);
            Show();
            if (_handle == 0 && TryGetPlatformHandle() is { } h)
            {
                _handle = h.Handle;
                _os.PrepareOverlay(_handle);
            }
        }
        if (_handle == 0) return;
        _os.PlaceOverlay(_handle, rect);
        _os.KeepOverlayOnTop(_handle);
    }

    /// <summary>
    /// Opens the window invisible and out of sight: drawn and ready, shown later by the platform with
    /// <see cref="IWindowPlatform.SetOverlayShown"/> or <see cref="IWindowPlatform.ShowOverlayWithFocus"/>.
    /// Names are always on top like every overlay, so a press only changes which ones are visible: the client EVE
    /// raises a moment after it gets focus can't cover them, and nothing has to be reordered.
    /// </summary>
    public void CreateHidden(bool cover = false)
    {
        Position = new PixelPoint(-32000, -32000);
        Show();
        if (TryGetPlatformHandle() is { } h)
        {
            _handle = h.Handle;
            if (cover) _os.PrepareCover(_handle);
            else _os.PrepareOverlay(_handle);
            _os.SetOverlayShown(_handle, false);
        }
        // Drawn only now that it's invisible, so nothing flashes where the window first opened.
        Content = _content;
    }

    /// <summary>Before the native window goes: nothing may be done to it any more, however late (a slow client's focus, say).</summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_handle != 0) _os.ForgetOverlay(_handle);
        base.OnClosing(e);
        if (!e.Cancel) _handle = 0;
    }

    /// <summary>Keeps the window over <paramref name="rect"/>; nothing is sent while it's already there.</summary>
    public void PlaceAt(System.Drawing.Rectangle rect)
    {
        if (_handle == 0 || _placed == rect) return;
        _placed = rect;
        _os.PlaceOverlay(_handle, rect);
    }
}
