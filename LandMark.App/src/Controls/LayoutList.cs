using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace LandMark.Controls;

/// <summary>
/// The layout list on the left of the window (replaces the tab strip). One row per layout, in the shared order
/// (A–Z or custom). The viewed layout is a blue row; the active one has a green bar and an "Active" label. A
/// layout with its own hotkey shows it in a gray bubble under its name.
/// Click views, Enter (or the ⋮ menu's Apply layout) applies, ↑ / ↓ move, ⋮ or right-click opens the row menu. In Custom
/// order, rows can be dragged into place. A filter box appears from <see cref="FilterFrom"/> layouts.
/// </summary>
internal sealed class LayoutList : Border
{
    /// <summary>The filter box shows once there are this many layouts.</summary>
    public const int FilterFrom = 8;
    private const double RowHeight = 30;
    /// <summary>A row with a hotkey bubble on its second line.</summary>
    private const double TallRowHeight = 48;
    private const double RowGap = 1;
    private const double DragThreshold = 4;

    private readonly TextBox _filter = new();
    private readonly StackPanel _rows = new() { Spacing = RowGap };
    private readonly Canvas _dropLayer = new() { IsHitTestVisible = false };
    private readonly Border _dropLine = new() { Height = 2, IsVisible = false, CornerRadius = new CornerRadius(1) };
    private readonly ScrollViewer _scroll = new();
    private readonly Segmented _sort = new() { Items = ["A–Z", "Custom"], Width = 122, Height = 22 };
    private readonly TextBlock _count = new();
    private readonly Border _settingsItem = new();
    private readonly TextBlock _settingsText = new() { Text = "⚙  Settings", VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _updateItem = new() { IsVisible = false };
    private readonly TextBlock _updateText = new() { FontSize = Palette.FontSize - 1, Foreground = Palette.AccentText, Opacity = 0.8 };
    private bool _settingsOpen;

    private IReadOnlyList<Layout> _layouts = [];
    private List<Layout> _shown = [];
    private Layout? _viewed;
    private Layout? _active;
    private LayoutSort _sortMode;

    // Dragging a row (Custom order only).
    private Layout? _pressed;
    private Point _pressPoint;
    private bool _rowDragging;
    private int _dropIndex = -1;

    /// <summary>A layout was clicked or chosen with ↑ / ↓: view it.</summary>
    public event Action<Layout>? Viewed;
    /// <summary>Enter: make it active. (No double-click: too easy to do by accident, user decision 2026-11-09.)</summary>
    public event Action<Layout>? ApplyRequested;
    /// <summary>⋮ or right-click: show the row menu at this control.</summary>
    public event Action<Layout, Control>? MenuRequested;
    public event Action? NewRequested;
    public event Action<LayoutSort>? SortChanged;
    /// <summary>A row was dropped at this position in the custom order (0 = first).</summary>
    public event Action<Layout, int>? MoveRequested;
    /// <summary>⚙ Settings (at the foot of the list) was clicked.</summary>
    public event Action? SettingsRequested;
    /// <summary>The Update Available row (above ⚙ Settings) was clicked.</summary>
    public event Action? UpdateRequested;

    /// <summary>The newer LandMark to show above ⚙ Settings, such as 0.8.0, or null for no row.</summary>
    public string? Update
    {
        set
        {
            _updateItem.IsVisible = value != null;
            _updateText.Text = $"LandMark v{value}";
        }
    }

    /// <summary>
    /// True while the Settings page is showing: ⚙ Settings is highlighted and no layout row is (the active
    /// layout keeps its green bar). Clicking a layout goes back to it.
    /// </summary>
    public bool SettingsOpen
    {
        get => _settingsOpen;
        set
        {
            if (_settingsOpen == value) return;
            _settingsOpen = value;
            UpdateSettingsItem(hover: false);
            Rebuild();
        }
    }

    public LayoutList()
    {
        Background = Palette.CanvasBack;
        Padding = new Thickness(8, 10, 8, 8);
        Focusable = true;

        var title = new TextBlock { Text = "Layouts", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        // A small blue button: the list's main action, so it stands out from the plain buttons elsewhere.
        var addHover = Palette.IsDark ? new SolidColorBrush(Color.FromRgb(36, 72, 108)) : new SolidColorBrush(Color.FromRgb(214, 232, 249));
        var add = new Border
        {
            Background = Palette.AccentFill,
            BorderBrush = Palette.AccentBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(Draw.ControlRadius),
            Padding = new Thickness(9, 3),
            Cursor = Draw.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "+ New Layout", Foreground = Palette.AccentText },
        };
        add.PointerEntered += (_, _) => add.Background = addHover;
        add.PointerExited += (_, _) => add.Background = Palette.AccentFill;
        add.PointerPressed += (_, e) => { e.Handled = true; NewRequested?.Invoke(); };
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(4, 0, 2, 6) };
        head.Children.Add(title);
        Grid.SetColumn(add, 1);
        head.Children.Add(add);

        _filter.PlaceholderText = "Filter layouts…";
        _filter.Margin = new Thickness(0, 0, 0, 6);
        _filter.IsVisible = false;
        _filter.TextChanged += (_, _) => Rebuild();
        _filter.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { _filter.Text = ""; e.Handled = true; }
        };

        _dropLine.Background = Palette.AccentBorder;
        _dropLayer.Children.Add(_dropLine);
        _scroll.Content = new Panel { Children = { _rows, _dropLayer } };
        _scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;

        _sort.Changed += i => SortChanged?.Invoke(i == 1 ? LayoutSort.Custom : LayoutSort.Alphabetical);
        ToolTip.SetTip(_sort, "A–Z sorts by name. Custom lets you drag layouts into your own order.");
        _count.Foreground = Palette.Muted;
        _count.VerticalAlignment = VerticalAlignment.Center;
        var foot = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(2, 8, 2, 0) };
        foot.Children.Add(_sort);
        _count.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(_count, 1);
        foot.Children.Add(_count);
        var footer = new Border { BorderBrush = Palette.Border, BorderThickness = new Thickness(0, 1, 0, 0), Child = foot };

        // ⚙ Settings: a row like a layout's, between the list and the footer.
        _settingsItem.Height = RowHeight;
        _settingsItem.CornerRadius = new CornerRadius(Draw.ControlRadius);
        _settingsItem.Padding = new Thickness(12, 0, 2, 0);
        _settingsItem.Margin = new Thickness(0, 6, 0, 6);
        _settingsItem.Cursor = Draw.Hand;
        _settingsItem.Child = _settingsText;
        _settingsItem.PointerEntered += (_, _) => UpdateSettingsItem(hover: true);
        _settingsItem.PointerExited += (_, _) => UpdateSettingsItem(hover: false);
        _settingsItem.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_settingsItem).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            SettingsRequested?.Invoke();
        };
        ToolTip.SetTip(_settingsItem, "Appearance, hotkey, layouts & windows, client audio, and version info.");
        UpdateSettingsItem(hover: false);
        _updateItem.Background = Palette.AccentFill;
        _updateItem.BorderBrush = Palette.AccentBorder;
        _updateItem.BorderThickness = new Thickness(1);
        _updateItem.CornerRadius = new CornerRadius(Draw.ControlRadius);
        _updateItem.Padding = new Thickness(11, 5);
        _updateItem.Margin = new Thickness(0, 6, 0, 0);
        _updateItem.Cursor = Draw.Hand;
        _updateItem.Child = new StackPanel
        {
            Children = { new TextBlock { Text = "Update Available", FontWeight = FontWeight.SemiBold, Foreground = Palette.AccentText }, _updateText },
        };
        _updateItem.PointerPressed += (_, e) => { e.Handled = true; UpdateRequested?.Invoke(); };
        var bottom = new StackPanel { Children = { new Border { Height = 1, Background = Palette.Border, Margin = new Thickness(2, 6, 2, 0) }, _updateItem, _settingsItem, footer } };
        _settingsItem.Margin = new Thickness(0, 6, 0, 0);
        footer.Margin = new Thickness(0, 6, 0, 0);

        var dock = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(_filter, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        dock.Children.Add(head);
        dock.Children.Add(_filter);
        dock.Children.Add(bottom);
        dock.Children.Add(_scroll);
        Child = dock;

        KeyDown += OnKeyDown;
    }

    private void UpdateSettingsItem(bool hover)
    {
        _settingsItem.Background = _settingsOpen ? Palette.AccentFill : hover ? Palette.Surface : Brushes.Transparent;
        _settingsText.Foreground = _settingsOpen ? Palette.AccentText : Palette.Text;
    }

    /// <summary>Shows the layouts in their shared order. The viewed row is scrolled into view when it changes.</summary>
    public void SetLayouts(IReadOnlyList<Layout> ordered, Layout viewed, Layout active, LayoutSort sort)
    {
        bool viewedChanged = !ReferenceEquals(viewed, _viewed);
        _layouts = ordered;
        _viewed = viewed;
        _active = active;
        _sortMode = sort;
        _sort.SelectedIndex = sort == LayoutSort.Custom ? 1 : 0;
        _count.Text = $"{ordered.Count} layout{(ordered.Count == 1 ? "" : "s")}";
        _filter.IsVisible = ordered.Count >= FilterFrom || !string.IsNullOrEmpty(_filter.Text);
        Rebuild();
        if (viewedChanged) RevealViewed();
    }

    /// <summary>Scrolls the viewed row into view (also used when the window opens).</summary>
    public void RevealViewed()
    {
        int i = _shown.IndexOf(_viewed!);
        if (i >= 0 && i < _rows.Children.Count) _rows.Children[i].BringIntoView();
    }

    private bool Filtering => !string.IsNullOrWhiteSpace(_filter.Text);

    private void Rebuild()
    {
        var filter = _filter.Text?.Trim() ?? "";
        _shown = filter.Length == 0
            ? _layouts.ToList()
            : _layouts.Where(l => l.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase)).ToList();
        _rows.Children.Clear();
        foreach (var layout in _shown) _rows.Children.Add(MakeRow(layout));
        if (_shown.Count == 0)
        {
            _rows.Children.Add(new TextBlock { Text = "No layouts match.", Foreground = Palette.Muted, Margin = new Thickness(10, 6) });
        }
    }

    // ───────────────────────────── Rows ─────────────────────────────

    private static double HeightOf(Layout layout) => layout.Hotkey == null ? RowHeight : TallRowHeight;

    private Control MakeRow(Layout layout)
    {
        bool viewed = !_settingsOpen && ReferenceEquals(layout, _viewed);
        bool active = ReferenceEquals(layout, _active);
        bool custom = _sortMode == LayoutSort.Custom && !Filtering;

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), VerticalAlignment = VerticalAlignment.Center };
        if (custom)
        {
            var grip = new TextBlock { Text = "⋮⋮", Foreground = Palette.Muted, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(grip, "Drag to reorder.");
            grid.Children.Add(grip);
        }

        var name = new TextBlock
        {
            Text = layout.Name,
            Foreground = viewed ? Palette.AccentText : Palette.Text,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);

        if (active)
        {
            var tag = new Border
            {
                Background = Palette.ActiveFill,
                CornerRadius = new CornerRadius(Draw.ControlRadius),
                Padding = new Thickness(6, 1),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "Active", FontSize = Palette.FontSize * 0.86, Foreground = Palette.ActiveText },
            };
            Grid.SetColumn(tag, 2);
            grid.Children.Add(tag);
        }

        // Its hotkey, on a second line under the name (user, 2026-12-28: gray, with Active staying on the right).
        if (layout.Hotkey is { } hotkey)
        {
            grid.RowDefinitions = new RowDefinitions("Auto,Auto");
            var keys = new Border
            {
                Background = Palette.NeutralTag,
                CornerRadius = new CornerRadius(Draw.ControlRadius),
                Padding = new Thickness(6, 1),
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = new TextBlock { Text = hotkey.Display, FontSize = Palette.FontSize * 0.86, TextTrimming = TextTrimming.CharacterEllipsis },
            };
            Grid.SetRow(keys, 1);
            Grid.SetColumn(keys, 1);
            Grid.SetColumnSpan(keys, 3);
            grid.Children.Add(keys);
        }

        // The menu button: ⋮ in a 24 × 24 square. The transparent background makes the whole square clickable
        // (a bare TextBlock only takes clicks on the drawn dots), and it highlights on hover.
        var more = new Border
        {
            Width = 24,
            Height = 24,
            Margin = new Thickness(4, 0, 0, 0),
            CornerRadius = new CornerRadius(Draw.ControlRadius),
            Background = Brushes.Transparent,
            Cursor = Draw.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = viewed ? 1 : 0,
            Child = new TextBlock
            {
                Text = "⋮",
                FontWeight = FontWeight.Bold,
                FontSize = Palette.FontSize + 3,
                Foreground = viewed ? Palette.AccentText : Palette.Muted,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        more.PointerEntered += (_, _) => more.Background = Palette.HoverFill;
        more.PointerExited += (_, _) => more.Background = Brushes.Transparent;
        ToolTip.SetTip(more, "Apply, hotkey, rename, duplicate or delete");
        Grid.SetColumn(more, 3);
        grid.Children.Add(more);

        // The active layout's green bar, along the row's left edge.
        var bar = new Border
        {
            Width = 3,
            CornerRadius = new CornerRadius(2),
            Background = Palette.SuccessDot,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(-9, 6, 0, 6),
            IsVisible = active,
        };

        var idle = viewed ? Palette.AccentFill : Brushes.Transparent;
        var row = new Border
        {
            Height = HeightOf(layout),
            CornerRadius = new CornerRadius(Draw.ControlRadius),
            Padding = new Thickness(12, 0, 2, 0),
            Background = idle,
            Child = new Panel { Children = { bar, grid } },
        };
        ToolTip.SetTip(row, layout.Name);
        ToolTip.SetShowDelay(row, 700);

        row.PointerEntered += (_, _) =>
        {
            if (!viewed) row.Background = Palette.Surface;
            more.Opacity = 1;
        };
        row.PointerExited += (_, _) =>
        {
            row.Background = idle;
            more.Opacity = viewed ? 1 : 0;
        };
        more.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            MenuRequested?.Invoke(layout, more);
        };
        row.PointerPressed += (_, e) => OnRowPressed(layout, row, e);
        row.PointerMoved += (_, e) => OnRowMoved(layout, e);
        row.PointerReleased += (_, e) => OnRowReleased(layout, e);
        row.PointerCaptureLost += (_, _) => EndRowDrag(apply: false);
        return row;
    }

    // ───────────────────────────── Clicking and dragging ─────────────────────────────

    private void OnRowPressed(Layout layout, Control row, PointerPressedEventArgs e)
    {
        Focus();
        var point = e.GetCurrentPoint(row);
        if (point.Properties.IsRightButtonPressed)
        {
            e.Handled = true;
            MenuRequested?.Invoke(layout, row);
            return;
        }

        if (!point.Properties.IsLeftButtonPressed) return;
        _pressed = layout;
        _pressPoint = e.GetPosition(_rows);
        _rowDragging = false;
        if (_sortMode == LayoutSort.Custom && !Filtering) e.Pointer.Capture(row);
    }

    private void OnRowMoved(Layout layout, PointerEventArgs e)
    {
        if (_pressed == null || _sortMode != LayoutSort.Custom || Filtering) return;
        var p = e.GetPosition(_rows);
        if (!_rowDragging)
        {
            if (Math.Abs(p.Y - _pressPoint.Y) < DragThreshold) return;
            _rowDragging = true;
            Cursor = new Cursor(StandardCursorType.SizeNorthSouth);
        }

        // Drop position: before the row whose middle is below the pointer.
        double top = 0;
        _dropIndex = 0;
        foreach (var shown in _shown)
        {
            double height = HeightOf(shown) + RowGap;
            if (p.Y < top + height / 2) break;
            top += height;
            _dropIndex++;
        }
        _dropLine.Width = Math.Max(0, _rows.Bounds.Width - 4);
        Canvas.SetLeft(_dropLine, 2);
        Canvas.SetTop(_dropLine, Math.Max(0, top - 1.5));
        _dropLine.IsVisible = true;
    }

    private void OnRowReleased(Layout layout, PointerReleasedEventArgs e)
    {
        if (_pressed == null) return;
        bool dragged = _rowDragging;
        EndRowDrag(apply: dragged);
        e.Pointer.Capture(null);
        if (!dragged)
        {
            Viewed?.Invoke(layout);
        }
    }

    private void EndRowDrag(bool apply)
    {
        var layout = _pressed;
        int drop = _dropIndex;
        _pressed = null;
        _dropIndex = -1;
        _dropLine.IsVisible = false;
        if (_rowDragging) Cursor = Cursor.Default;
        bool wasDragging = _rowDragging;
        _rowDragging = false;
        if (!apply || !wasDragging || layout == null || drop < 0) return;

        // The drop index counts the dragged row too; moving it down shifts everything below up by one.
        int from = _shown.IndexOf(layout);
        int to = drop > from ? drop - 1 : drop;
        if (from >= 0 && to != from) MoveRequested?.Invoke(layout, to);
    }

    // ───────────────────────────── Keyboard ─────────────────────────────

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source == _filter || _shown.Count == 0) return;
        int i = _shown.IndexOf(_viewed!);
        switch (e.Key)
        {
            case Key.Up:
                Viewed?.Invoke(_shown[Math.Max(0, i - 1)]);
                e.Handled = true;
                break;
            case Key.Down:
                Viewed?.Invoke(_shown[Math.Min(_shown.Count - 1, i + 1)]);
                e.Handled = true;
                break;
            case Key.Enter when i >= 0:
                ApplyRequested?.Invoke(_shown[i]);
                e.Handled = true;
                break;
        }
    }
}
