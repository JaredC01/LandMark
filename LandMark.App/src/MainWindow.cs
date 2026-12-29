using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LandMark.Controls;
using LandMark.Platform;

namespace LandMark;

/// <summary>
/// LandMark's window: the layout list (with ⚙ Settings at its foot) on the left; on the right, the viewed layout
/// (monitor map and character list) or the Settings page.
/// </summary>
internal sealed partial class MainWindow : Window, IDragHost
{
    private readonly SettingsStore _store;
    private readonly Engine _engine;
    private readonly App _app;

    private readonly LayoutList _layoutList = new();
    private readonly TextBlock _viewName = new();
    private readonly Border _viewTag = new();
    private readonly TextBlock _viewTagText = new();
    private readonly Grid _root = new();
    private readonly Button _applyButton;
    private readonly TextBlock _viewNote = new();
    private readonly Border _permBanner = new();
    private readonly Border _banner = new();
    private readonly TextBlock _bannerText = new();
    private readonly MonitorCanvas _canvas;
    private readonly TextBlock _hint = new();
    private readonly LmSwitch _actualToggle = new() { Label = "Actual sizes", LabelAfter = true };
    /// <summary>The character list: one box per group (By Monitor, Running) with blank space between, or one box (A–Z).</summary>
    private readonly StackPanel _list = new() { Spacing = 10 };
    private readonly List<CharacterRow> _rows = new();
    private readonly Segmented _charSort = new()
    {
        Items = ["A–Z", "By Monitor", "Running"],
        Weights = [0.8, 1.35, 1.1],
        Width = 178,
        Height = 18,
        TextSize = Palette.FontSize - 1.5,
    };
    private Border _stackInfo = new();
    private readonly ContentControl _stackHotkeyLine = new();
    private readonly Border _pool = new();
    private readonly TextBlock _note = new();
    private readonly HotkeyBox _hotkey = new();
    private readonly HotkeyBox _cycleHotkey = new();
    /// <summary>The viewed layout's own hotkey, under the layout buttons.</summary>
    private readonly HotkeyBox _layoutHotkey = new();
    private readonly Segmented _appearance = new();
    private readonly Segmented _stackNames = new();
    private readonly Border _restartNote = new();
    private readonly TextBlock _restartText = new();
    private readonly Canvas _overlay = new() { IsHitTestVisible = false };
    private readonly Border _ghost = new();
    private readonly StackPanel _page = new() { Margin = new Thickness(12) };
    private ScrollViewer _pageScroll = null!;
    private readonly Grid _settingsView = new() { ColumnDefinitions = new ColumnDefinitions("180,*"), IsVisible = false };
    private readonly StackPanel _settingsNav = new() { Spacing = 1, Margin = new Thickness(6, 12, 6, 6) };
    private readonly TextBlock _settingsTitle = new();
    private readonly Control[] _sections = new Control[6];
    private readonly TextBlock _settingsNote = new();
    private readonly TextBlock _applyText = new();
    private int _section;

    private string? _highlight;
    private bool _dragging;
    private bool _refreshPending;
    private IReadOnlyList<string>? _dragNames;

    private static bool Mac => PlatformFactory.IsMac;

    public MainWindow(SettingsStore store, Engine engine, App app)
    {
        _store = store;
        _engine = engine;
        _app = app;
        _canvas = new MonitorCanvas(engine) { Margin = new Thickness(0, 6, 0, 0), Display = n => _store.Settings.DisplayName(n) };

        Title = "LandMark";
        Icon = app.WindowIcon;
        FontSize = Palette.FontSize;
        Background = Palette.WindowBack;
        Width = 980;
        Height = 900;
        MinWidth = 480;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _applyButton = MakeButton("Reapply Layout", ApplyClicked);

        var page = _page;
        page.Children.Add(BuildPermissionBanner());
        page.Children.Add(BuildHeader());
        page.Children.Add(BuildBanner());
        page.Children.Add(_canvas);
        page.Children.Add(BuildHint());
        page.Children.Add(BuildDropRow());
        page.Children.Add(BuildList());
        page.Children.Add(BuildNotes());
        BuildSettingsView();

        _ghost.Background = Palette.AccentFill;
        _ghost.BorderBrush = Palette.AccentBorder;
        _ghost.BorderThickness = new Thickness(1);
        _ghost.Padding = new Thickness(6, 2);
        _ghost.IsVisible = false;
        _overlay.Children.Add(_ghost);

        // Layout list | divider | page. The divider drags the list between 180 and 360 px; the width is remembered.
        double listWidth = Math.Clamp(_store.Settings.LayoutListWidth, ListMinWidth, ListMaxWidth);
        _root.ColumnDefinitions = new ColumnDefinitions
        {
            new ColumnDefinition(listWidth, GridUnitType.Pixel) { MinWidth = ListMinWidth, MaxWidth = ListMaxWidth },
            new ColumnDefinition(SplitterWidth, GridUnitType.Pixel),
            new ColumnDefinition(1, GridUnitType.Star),
        };
        _root.Children.Add(BuildLayoutList());
        // A thin line, with the full column width as the grab area.
        var divider = new Border { Width = 1, Background = Palette.Border, HorizontalAlignment = HorizontalAlignment.Center };
        Grid.SetColumn(divider, 1);
        _root.Children.Add(divider);
        var splitter = new GridSplitter
        {
            ResizeDirection = GridResizeDirection.Columns,
            Background = Brushes.Transparent,
        };
        splitter.DragCompleted += (_, _) =>
        {
            _store.Settings.LayoutListWidth = Math.Round(_root.ColumnDefinitions[0].ActualWidth);
            _store.Save();
        };
        ToolTip.SetTip(splitter, "Drag to make the layout list wider or narrower.");
        Grid.SetColumn(splitter, 1);
        _root.Children.Add(splitter);
        // The page fills the visible width, so long notes wrap instead of widening it, but never gets narrower than
        // the layout preview or the character columns (a small screen, a wide layout list): below that it scrolls
        // sideways instead of cutting them off, like the Settings page.
        _pageScroll = new ScrollViewer { Content = page, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        _pageScroll.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.ViewportProperty) FitPageWidth();
        };
        // The width is rounded to device pixels, so a new scale (another display, or the scaling changed)
        // needs a new fit even when the viewport keeps its size in DIPs.
        ScalingChanged += (_, _) => { FitPageWidth(); FitSettingsWidth(); };
        Grid.SetColumn(_pageScroll, 2);
        _root.Children.Add(_pageScroll);
        Grid.SetColumn(_settingsView, 2);
        _root.Children.Add(_settingsView);

        Content = new Panel { Children = { _root, _overlay } };

        new DragTracker(_canvas, p => _canvas.NamesAt(p), this);
        _canvas.NameAction += (n, a) => _ = OnRowActionAsync(n, a);
        _charSort.SelectedIndex = (int)_store.Settings.CharacterSort;
        _charSort.Width = 196;
        _charSort.Weights = [0.72, 1.25, 1.05];
        _charSort.Changed += i =>
        {
            _store.Settings.CharacterSort = (CharacterSort)i;
            _store.Save();
            RebuildRows();
        };
        ToolTip.SetTip(_charSort, "A–Z: by name. By Monitor: monitor 1, 2, and so on, stacks in their order, then unassigned. Running: running characters first.");
        _canvas.ForgetRequested += id => _ = ForgetDisplayAsync(id);
        Activated += (_, _) => RefreshPermission();
        RefreshAll();
        FitToPage();
        Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            _layoutList.RevealViewed();
            Log.Write($"Window opened at {Bounds.Width:0}×{Bounds.Height:0}; page {_page.Bounds.Height + _page.Margin.Top + _page.Margin.Bottom:0} (predicted {_predictedPage:0}).");
        }, DispatcherPriority.Background);
    }

    private static Button MakeButton(string text, Action click)
    {
        var b = new Button { Content = text, Padding = new Thickness(10, 3), HorizontalContentAlignment = HorizontalAlignment.Center };
        b.Click += (_, _) => click();
        return b;
    }

    private static TextBlock Muted(string text = "") => new()
    {
        Text = text,
        Foreground = Palette.Muted,
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
    };

    // ───────────────────────────── Sections ─────────────────────────────

    private Control BuildPermissionBanner()
    {
        var open = MakeButton("Open System Settings", () => _app.Shell.OpenWindowAccessSettings());
        var text = new TextBlock
        {
            Text = "LandMark needs Accessibility permission to move EVE clients. Turn LandMark on in Privacy & Security > Accessibility, then come back.",
            Foreground = Palette.WarnText,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        grid.Children.Add(text);
        Grid.SetColumn(open, 1);
        grid.Children.Add(open);
        _permBanner.Child = grid;
        _permBanner.Background = Palette.WarnFill;
        _permBanner.BorderBrush = Palette.WarnBorder;
        _permBanner.BorderThickness = new Thickness(3, 0, 0, 0);
        _permBanner.Padding = new Thickness(10, 6, 6, 6);
        _permBanner.Margin = new Thickness(0, 0, 0, 8);
        _permBanner.IsVisible = false;
        return _permBanner;
    }

    private const double ListMinWidth = 180;
    private const double ListMaxWidth = 360;
    /// <summary>The Settings page's narrowest content: the character rows with Balance and Pitch (700) and Background Clients on Quieter (676).</summary>
    private const double SettingsMinWidth = 700;
    private const double SplitterWidth = 5;

    private Control BuildLayoutList()
    {
        _layoutList.Viewed += layout =>
        {
            ShowLayoutPage();
            _engine.ViewLayout(layout);
            SetNote(layout == _engine.ActiveLayout ? "" : $"Viewing \"{layout.Name}\". Nothing moves until you click Apply Layout.");
        };
        _layoutList.ApplyRequested += layout => { ShowLayoutPage(); ApplyLayout(layout); };
        _layoutList.SettingsRequested += () => ShowSettings();
        _layoutList.UpdateRequested += () => ShowSettings(App.AboutSection);
        _layoutList.MenuRequested += ShowLayoutMenu;
        _layoutList.NewRequested += () => _ = NewLayoutAsync();
        _layoutList.SortChanged += sort =>
        {
            _engine.SetLayoutSort(sort);
            SetNote(sort == LayoutSort.Custom
                ? "Custom order: drag layouts by their ⋮⋮ handle. The tray menu and Macro Deck use the same order."
                : "Layouts are sorted A–Z. Your custom order is kept for when you switch back.");
        };
        _layoutList.MoveRequested += (layout, index) => _engine.MoveLayout(layout, index);
        return _layoutList;
    }

    /// <summary>Above the map: the viewed layout's name, whether it's active, and the layout buttons.</summary>
    private Control BuildHeader()
    {
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto") };

        _viewName.FontSize = Palette.FontSize + 3;
        _viewName.FontWeight = FontWeight.SemiBold;
        _viewName.TextTrimming = TextTrimming.CharacterEllipsis;
        _viewName.VerticalAlignment = VerticalAlignment.Center;
        _viewTagText.FontSize = Palette.FontSize * 0.86;
        _viewTag.Child = _viewTagText;
        _viewTag.CornerRadius = new CornerRadius(Draw.ControlRadius);
        _viewTag.Padding = new Thickness(6, 1);
        _viewTag.VerticalAlignment = VerticalAlignment.Center;
        var title = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto"), ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(_viewName);
        Grid.SetColumn(_viewTag, 1);
        title.Children.Add(_viewTag);
        bar.Children.Add(title);

        var save = MakeButton("Save Client Positions", () =>
        {
            int n = _engine.Capture(_engine.ViewedLayout, out var full);
            SetNote((n == 0 && full.Count == 0
                ? "No running EVE clients to save."
                : $"Saved the current positions of {n} EVE client{(n == 1 ? "" : "s")} to \"{_engine.ViewedLayout.Name}\".") + _engine.NotSavedNote(full));
        });
        ToolTip.SetTip(save, "Saves where your running EVE clients are on screen right now into this layout.");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _applyButton.MinWidth = 120;
        buttons.Children.Add(_applyButton);
        buttons.Children.Add(save);
        Grid.SetColumn(buttons, 1);
        bar.Children.Add(buttons);

        _viewNote.Foreground = Palette.Muted;
        _viewNote.VerticalAlignment = VerticalAlignment.Center;
        _viewNote.TextWrapping = TextWrapping.Wrap;
        // Second line: what's being viewed, and this layout's hotkey under the buttons.
        WireHotkey(_layoutHotkey, () => _app.HotkeyBook.IdOf(_engine.ViewedLayout));
        var hotkey = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(12, 0, 0, 0),
            Children =
            {
                new TextBlock { Text = "Hotkey", Foreground = Palette.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2, 0) },
                _layoutHotkey,
                _layoutHotkey.ClearButton,
            },
        };
        ToolTip.SetTip(hotkey, "Applies this layout from anywhere, EVE included.");
        var second = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 6, 0, 0) };
        second.Children.Add(_viewNote);
        Grid.SetColumn(hotkey, 1);
        second.Children.Add(hotkey);
        Grid.SetRow(second, 1);
        Grid.SetColumnSpan(second, 2);
        bar.Children.Add(second);
        return bar;
    }

    private void ApplyClicked() => ApplyLayout(_engine.ViewedLayout);

    /// <summary>Views a layout, makes it active, and places clients (Apply layout, Enter, row menu).</summary>
    private void ApplyLayout(Layout layout)
    {
        bool was = layout == _engine.ActiveLayout;
        _engine.ViewLayout(layout);
        int n = _engine.ApplyViewedLayout();
        if (!was) SetNote($"\"{layout.Name}\" is now the active layout. {n} client{(n == 1 ? "" : "s")} moved.");
    }

    /// <summary>The row menu (⋮ or right-click): Apply Layout (not on the active one), Hotkey…, Rename…, Duplicate, Delete.</summary>
    private void ShowLayoutMenu(Layout layout, Control anchor)
    {
        var items = new List<Control>();
        if (layout != _engine.ActiveLayout)
        {
            var apply = new MenuItem { Header = "Apply Layout" };
            apply.Click += (_, _) => ApplyLayout(layout);
            items.Add(apply);
            items.Add(new Separator());
        }
        // Hotkey…: this layout's page, already recording in its hotkey box.
        // The saved keys show on the right.
        var keys = new TextBlock { Text = layout.Hotkey?.Display, Foreground = Palette.Muted };
        Grid.SetColumn(keys, 1);
        var hotkey = new MenuItem
        {
            Header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 24, Children = { new TextBlock { Text = "Hotkey…" }, keys } },
        };
        hotkey.Click += (_, _) => RecordLayoutHotkey(layout);
        var rename = new MenuItem { Header = "Rename…" };
        rename.Click += (_, _) => _ = RenameLayoutAsync(layout);
        var duplicate = new MenuItem { Header = "Duplicate" };
        duplicate.Click += (_, _) =>
        {
            var copy = _engine.DuplicateLayout(layout);
            SetNote($"Duplicated as \"{copy.Name}\". It isn't active until you apply it.");
        };
        var delete = new MenuItem { Header = "Delete" };
        delete.Click += (_, _) => _ = DeleteLayoutAsync(layout);
        items.AddRange([hotkey, rename, duplicate, delete]);
        var menu = new ContextMenu { ItemsSource = items };
        menu.Open(anchor);
    }

    private Control BuildBanner()
    {
        _bannerText.Foreground = Palette.AccentText;
        _bannerText.TextWrapping = TextWrapping.Wrap;
        _bannerText.VerticalAlignment = VerticalAlignment.Center;
        var assign = MakeButton("Assign", () =>
        {
            if (_engine.PendingNewCharacters.FirstOrDefault() is { } name) HighlightCharacter(name);
        });
        var dismiss = MakeButton("Dismiss", () => _engine.DismissPending());
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6 };
        grid.Children.Add(_bannerText);
        Grid.SetColumn(assign, 1);
        Grid.SetColumn(dismiss, 2);
        grid.Children.Add(assign);
        grid.Children.Add(dismiss);
        _banner.Child = grid;
        _banner.Background = Palette.AccentFill;
        _banner.Padding = new Thickness(10, 4, 6, 4);
        _banner.Margin = new Thickness(0, 8, 0, 0);
        _banner.IsVisible = false;
        return _banner;
    }

    private Control BuildHint()
    {
        _actualToggle.Toggled += on =>
        {
            _canvas.ActualSizes = on;
            RefreshHint();
        };
        _actualToggle.VerticalAlignment = VerticalAlignment.Center;
        _hint.Foreground = Palette.Muted;
        _hint.TextWrapping = TextWrapping.Wrap;
        _hint.VerticalAlignment = VerticalAlignment.Center;
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 6), MinHeight = 26 };
        DockPanel.SetDock(_actualToggle, Dock.Right);
        row.Children.Add(_actualToggle);
        row.Children.Add(_hint);
        return row;
    }

    // The list fills the page's width: the Character column takes what the fixed-width columns leave. Its boxes
    // are added by RebuildRows.
    private Control BuildList() => _list;

    /// <summary>Drop here to unassign, with Close All Clients… beside it, between the map and the list.</summary>
    private Control BuildDropRow()
    {
        var closeAll = MakeButton("Close All Clients…", () => _ = CloseAllClientsAsync());
        closeAll.VerticalAlignment = VerticalAlignment.Stretch;
        closeAll.VerticalContentAlignment = VerticalAlignment.Center;
        var dropRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Margin = new Thickness(0, 0, 0, 8) };
        dropRow.Children.Add(BuildPool());
        Grid.SetColumn(closeAll, 1);
        dropRow.Children.Add(closeAll);
        return dropRow;
    }

    private Control BuildPool()
    {
        _pool.Height = 30;
        _pool.Background = Palette.Surface;
        _pool.BorderBrush = Palette.Border;
        _pool.BorderThickness = new Thickness(1);
        _pool.CornerRadius = new CornerRadius(6);
        _pool.Child = new TextBlock
        {
            Text = "Drop here to unassign",
            Foreground = Palette.Muted,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        return _pool;
    }

    /// <summary>
    /// Under the list: the Stack box (while the viewed layout has a stack), the Show / Hide Client box, the Client
    /// Audio box (while client audio is on), the Combat box (while combat alerts are on), on a Mac the menu bar /
    /// Dock box, then the status line.
    /// </summary>
    private Border _combatInfo = new();

    private Control BuildNotes()
    {
        var menu = CharacterRow.MenuName;
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        panel.Children.Add(InfoBox("Show / Hide Client",
            Bullet($"Show All and Hide All in the {menu} (and on Macro Deck) only act on the included characters."),
            Bullet("Skipped characters are left as they are. Window placement isn't affected."),
            Bullet(Pieces(_applyText, Link("Settings", () => ShowSettings(1), "Opens Settings › Layouts & Windows."), Plain(".")))));
        _combatInfo = InfoBox("Combat",
            Bullet("Which combat alerts each character gets in this layout. Click a square to turn one on or off."),
            Bullet("Turning off Incoming Damage suits a character that's meant to take hits, like a ratting or mining alt."),
            Bullet(Pieces(Plain("An effect unticked in Watch for never shows, whatever is set here. "),
                Link("Combat Alerts settings", () => ShowSettings(4), "Opens Settings › Combat Alerts."), Plain("."))));
        _combatInfo.IsVisible = _store.Settings.CombatAlerts.Enabled;
        _stackInfo = InfoBox("Stack",
            Bullet("Characters with the same spot on a monitor share it as a stack, numbered on each spot. 1 is in front after applying a layout."),
            Bullet(_stackHotkeyLine),
            Bullet("Drag a name up or down in its stack to change the order, or off the stack to move just that character."));
        panel.Children.Insert(0, _stackInfo);
        panel.Children.Add(BuildAudioInfo());
        panel.Children.Add(_combatInfo);
        if (Mac)
        {
            var dock = Pieces(
                Plain("Windowed clients stay below the menu bar and above the Dock. "),
                Link("Turn on Dock auto-hide in Settings", () => _app.Shell.OpenDockSettings(),
                    "Opens System Settings > Desktop & Dock. Turn on Automatically hide and show the Dock."),
                Plain(" to give them the full height."));
            panel.Children.Add(InfoBox("Menu Bar and Dock",
                Bullet("Fixed window clients always fill their display, and the menu bar can show over their top edge while another app is active."),
                Bullet(dock)));
        }
        StyleNote(_note);
        panel.Children.Add(_note);
        RefreshNotes();
        return panel;
    }

    private static void StyleNote(TextBlock note)
    {
        note.Foreground = Palette.AccentText;
        note.TextWrapping = TextWrapping.Wrap;
        note.MinHeight = 22;
    }

    /// <summary>The third Show / Hide Client point: what applying a layout does, by "Show All when applying a layout".</summary>
    /// <summary>The Stack box's hotkey point: names the keys once set, otherwise says it's off.</summary>
    private void RefreshStackInfo()
    {
        var hk = _store.Settings.CycleHotkey;
        _stackHotkeyLine.Content = hk == null
            ? Pieces(Plain("The Cycle Stacked Clients hotkey brings the next running one in the stack you are in to the front and gives it focus. It's off until you "),
                Link("set it in Settings", () => ShowSettings(0), "Opens Settings › General."), Plain("."))
            : Pieces(Plain($"Cycle Stacked Clients ({hk.Display}) brings the next running one in the stack you are in to the front and gives it focus. "),
                Link("Change it in Settings", () => ShowSettings(0), "Opens Settings › General."), Plain("."));
    }

    private void RefreshNotes()
    {
        _applyText.Text = _store.Settings.RestoreMinimizedOnApply
            ? "Applying a layout also runs Show All for the included characters. Change it in "
            : "Applying a layout leaves hidden characters hidden. Change it in ";
    }

    /// <summary>A light box with an ⓘ, a bold title, and bullet points: help text, not status.</summary>
    private static Border InfoBox(string title, params Control[] bullets)
    {
        var icon = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(8),
            BorderBrush = Palette.Muted,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 9, 0),
            Child = new TextBlock
            {
                Text = "i",
                FontStyle = FontStyle.Italic,
                FontWeight = FontWeight.Bold,
                FontSize = Palette.FontSize - 2,
                Foreground = Palette.Muted,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var body = new StackPanel { Spacing = 2 };
        body.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold });
        foreach (var b in bullets) body.Children.Add(b);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        grid.Children.Add(icon);
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);
        return new Border
        {
            Background = Palette.Surface,
            BorderBrush = Palette.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7),
            Child = grid,
        };
    }

    private static Control Bullet(string text) => Bullet(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });

    /// <summary>One point: "•" and its content, which wraps under itself (never under the dot).</summary>
    private static Control Bullet(Control content)
    {
        if (content is TextBlock t) t.Foreground = Palette.Muted;
        var dot = new TextBlock { Text = "•", Foreground = Palette.Muted, Margin = new Thickness(4, 0, 8, 0) };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        grid.Children.Add(dot);
        Grid.SetColumn(content, 1);
        grid.Children.Add(content);
        return grid;
    }

    private static TextBlock Plain(string text) => new() { Text = text, Foreground = Palette.Muted };

    /// <summary>
    /// A sentence made of pieces (plain text and links) side by side. Used instead of a link inside a TextBlock,
    /// which sits off the text's baseline. If the window is too narrow, a whole piece moves to the next line.
    /// </summary>
    private static WrapPanel Pieces(params TextBlock[] pieces)
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var p in pieces)
        {
            if (p.Foreground != Palette.AccentText) p.Foreground = Palette.Muted;
            panel.Children.Add(p);
        }
        return panel;
    }

    /// <summary>Underlined accent text that runs an action when clicked (for links inside a sentence).</summary>
    private static TextBlock Link(string text, Action click, string? tip = null)
    {
        var link = new TextBlock
        {
            Text = text,
            Foreground = Palette.AccentText,
            TextDecorations = TextDecorations.Underline,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        if (tip != null) ToolTip.SetTip(link, tip);
        link.PointerPressed += (_, e) => { click(); e.Handled = true; };
        return link;
    }

    // ───────────────────────────── Settings page ─────────────────────────────

    private static readonly string[] SectionNames = { "General", "Layouts & Windows", "Characters", "Client Audio", "Combat Alerts", "About" };

    /// <summary>
    /// The Settings page, shown in place of the layout page by ⚙ Settings (and Settings… ⌘, on a Mac): the
    /// section list on its left, one section on its right, and the status line under it.
    /// </summary>
    private void BuildSettingsView()
    {
        _sections[0] = BuildGeneralSettings();
        _sections[1] = BuildLayoutSettings();
        _sections[CharactersSection] = BuildCharacterSettings();
        _sections[3] = BuildAudioSettings();
        _sections[4] = BuildCombatSettings();
        _sections[5] = BuildAbout();

        var heading = new TextBlock { Text = "Settings", Foreground = Palette.Muted, FontSize = Palette.FontSize - 1, Margin = new Thickness(12, 0, 0, 6) };
        _settingsNav.Children.Add(heading);
        for (int i = 0; i < SectionNames.Length; i++)
        {
            int index = i;
            var item = new Border
            {
                Height = 30,
                CornerRadius = new CornerRadius(Draw.ControlRadius),
                Padding = new Thickness(12, 0, 6, 0),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new TextBlock { Text = SectionNames[i], VerticalAlignment = VerticalAlignment.Center },
            };
            item.PointerEntered += (_, _) => { if (_section != index) item.Background = Palette.Surface; };
            item.PointerExited += (_, _) => UpdateSettingsNav();
            item.PointerPressed += (_, e) => { e.Handled = true; ShowSettings(index); };
            _settingsNav.Children.Add(item);
        }
        var nav = new Border
        {
            Background = Palette.CanvasBack,
            BorderBrush = Palette.Border,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = _settingsNav,
        };
        _settingsView.Children.Add(nav);

        _settingsTitle.FontSize = Palette.FontSize + 3;
        _settingsTitle.FontWeight = FontWeight.SemiBold;
        var content = new StackPanel { Margin = new Thickness(20, 14, 16, 16), Spacing = 12 };
        content.Children.Add(_settingsTitle);
        foreach (var section in _sections) content.Children.Add(section);
        StyleNote(_settingsNote);
        _settingsNote.Margin = new Thickness(0, 4, 0, 0);
        content.Children.Add(_settingsNote);
        // Text wraps to the visible width (beside a scrollbar that takes space, if one ever does), but never
        // narrower than the widest rows (a wide layout list leaves less room): below that the page scrolls
        // sideways instead of cutting them off. A narrower page only gets taller, so this settles in one pass.
        var scroll = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        _settingsScroll = scroll;
        _settingsContent = content;
        scroll.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.ViewportProperty) FitSettingsWidth();
        };
        Grid.SetColumn(scroll, 1);
        _settingsView.Children.Add(scroll);
        UpdateSettingsNav();
    }

    private void UpdateSettingsNav()
    {
        for (int i = 0; i < SectionNames.Length; i++)
        {
            var item = (Border)_settingsNav.Children[i + 1];
            bool on = i == _section;
            item.Background = on ? Palette.AccentFill : Brushes.Transparent;
            ((TextBlock)item.Child!).Foreground = on ? Palette.AccentText : Palette.Text;
            _sections[i].IsVisible = on;
        }
        _settingsTitle.Text = SectionNames[_section];
    }

    /// <summary>Shows the Settings page at a section (0 General, 1 Layouts &amp; windows, 2 Characters, 3 Client audio, 4 Combat alerts, 5 About).</summary>
    public void ShowSettings(int section = -1)
    {
        if (section >= 0) _section = Math.Clamp(section, 0, SectionNames.Length - 1);
        if (_section == CharactersSection) RefreshCharacterSettings(force: true);
        _settingsNote.Text = "";
        UpdateSettingsNav();
        _layoutList.SettingsOpen = true;
        _pageScroll.IsVisible = false;
        _settingsView.IsVisible = true;
    }

    /// <summary>Back to the layout page (any layout clicked in the list).</summary>
    private void ShowLayoutPage()
    {
        if (!_settingsView.IsVisible) return;
        _settingsView.IsVisible = false;
        _pageScroll.IsVisible = true;
        _layoutList.SettingsOpen = false;
    }

    private const double SettingLabelWidth = 200;

    /// <summary>A label (fixed width, so the controls line up) and its controls.</summary>
    private static StackPanel Cell(string label, params Control[] controls)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        p.Children.Add(new TextBlock { Text = label, Width = SettingLabelWidth, VerticalAlignment = VerticalAlignment.Center });
        foreach (var c in controls) { c.VerticalAlignment = VerticalAlignment.Center; p.Children.Add(c); }
        return p;
    }

    /// <summary>A muted line under a checkbox, lined up with its text. One sentence per line.</summary>
    private static TextBlock SubLine(string text) => new()
    {
        Text = text,
        Foreground = Palette.Muted,
        FontSize = Palette.FontSize - 1,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(28, 0, 0, 0),
    };

    private Control BuildGeneralSettings()
    {
        var s = _store.Settings;
        // Appearance: System, Light, or Dark. Applied when LandMark starts.
        _appearance.Items = new[] { "System", "Light", "Dark" };
        _appearance.SelectedIndex = (int)s.Appearance;
        _appearance.Width = 220;
        _appearance.Changed += i =>
        {
            _store.Settings.Appearance = (AppearanceMode)i;
            _store.Save();
            RefreshRestartNote();
        };

        _restartText.Foreground = Palette.AccentText;
        _restartText.TextWrapping = TextWrapping.Wrap;
        _restartText.VerticalAlignment = VerticalAlignment.Center;
        var restartGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        restartGrid.Children.Add(_restartText);
        var restart = MakeButton("Restart LandMark", () => _app.Restart());
        Grid.SetColumn(restart, 1);
        restartGrid.Children.Add(restart);
        _restartNote.Child = restartGrid;
        _restartNote.Background = Palette.AccentFill;
        _restartNote.Padding = new Thickness(8, 3, 4, 3);
        _restartNote.IsVisible = false;

        _stackNames.Items = new[] { "While Switching", "Always" };
        _stackNames.SelectedIndex = (int)s.StackNames;
        _stackNames.Width = 220;
        _stackNames.Changed += i =>
        {
            _store.Settings.StackNames = (StackNamesMode)i;
            _store.Save();
            _app.Overlays.Refresh();
        };
        Control UnderControls(Control notes) => new Border { Margin = new Thickness(SettingLabelWidth + 8, 0, 0, 0), Child = notes };

        // Hotkeys: Reapply layout and Cycle stacked clients, both off until set. Each sentence on its own line.
        var example = Mac ? "Control + Option + Shift + F12" : "Ctrl + Alt + Shift + F12";
        var hotkeys = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 6, 0, 0),
            Children =
            {
                new TextBlock { Text = "Hotkeys", FontWeight = FontWeight.SemiBold },
                HotkeyNote("Both are off until you set them.", 0),
                HotkeyNote($"A hotkey works everywhere, EVE included, so pick a combination you don't use in game, such as {example}.", 0),
                HotkeyNote("Each layout can have its own hotkey too. Set it at the top of the layout's page, or in its ⋮ menu.", 0),
                HotkeyRow(HotkeyId.Reapply, _hotkey),
                HotkeyNote("Moves every client back to its spot in the active layout."),
                HotkeyRow(HotkeyId.CycleStack, _cycleHotkey),
                UnderControls(Dots(
                    "Brings the next client in a stack to the front and gives it focus, in the stack's order.",
                    "It works on the stack of the client you are in, or the stack under the mouse pointer.",
                    "On a monitor set to Cycle together, all of its stacks change at once.")),
                Cell("Stack Names", _stackNames),
                UnderControls(Dots(
                    "While Switching: the names of the stack's clients show for a moment after each press.",
                    "Always: the names stay, unless another app covers the client.",
                    "A combat alert shows them either way.")),
            },
        };

        return new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Cell("Appearance", _appearance),
                _restartNote,
                Check(_app.Shell.StartAtLoginLabel, s.StartWithWindows, on =>
                {
                    _store.Settings.StartWithWindows = on;
                    _store.Save();
                    _app.Shell.SetStartAtLogin(on);
                }),
                Check("Notify when a new character is seen", s.NotifyNewCharacters, on =>
                {
                    _store.Settings.NotifyNewCharacters = on;
                    _store.Save();
                }),
                hotkeys,
            },
        };
    }

    /// <summary>A muted line in the Hotkeys group; by default lined up under the hotkey box.</summary>
    private static TextBlock HotkeyNote(string text, double indent = SettingLabelWidth + 8) => new()
    {
        Text = text,
        Foreground = Palette.Muted,
        FontSize = Palette.FontSize - 1,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(indent, 0, 0, 0),
    };

    /// <summary>One hotkey: its name, the box that shows (and records) it, Record and Clear.</summary>
    private Control HotkeyRow(HotkeyId id, HotkeyBox box)
    {
        WireHotkey(box, () => id);
        return Cell(_app.HotkeyBook.Name(id), box, box.ClearButton);
    }

    /// <summary>
    /// Connects a hotkey box to the hotkey it records. The layout's box follows the viewed layout, so which hotkey
    /// it is gets asked each time; viewing another layout ends a recording first (see RefreshLayouts).
    /// </summary>
    private void WireHotkey(HotkeyBox box, Func<HotkeyId> which)
    {
        string Shown() => _app.HotkeyBook.Saved(which())?.Display ?? "Not set";
        box.Text = Shown();
        box.Captured += (key, mods) => OnHotkeyCaptured(which(), box, key, mods);
        box.Cancelled += () =>
        {
            box.StopRecording(Shown());
            _app.RestoreHotkeys();
        };
        box.RecordRequested += () =>
        {
            _app.Shell.SuspendHotkeys();
            box.StartRecording();
        };
        box.ClearRequested += () =>
        {
            var id = which();
            if (_app.HotkeyBook.Saved(id) == null) return;
            _app.TrySetHotkey(id, null);
            box.StopRecording("Not set");
            SetNote($"{_app.HotkeyBook.Name(id)} hotkey cleared.");
            HotkeysChanged();
        };
    }

    private void HotkeysChanged()
    {
        RefreshStackInfo();
        RefreshLayouts();
    }

    /// <summary>Hotkey… in a layout's menu: its page (without applying it), recording in its hotkey box.</summary>
    private void RecordLayoutHotkey(Layout layout)
    {
        ShowLayoutPage();
        _engine.ViewLayout(layout);
        RefreshLayouts();
        // After the menu has closed and given focus back, or that would end the recording at once.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_engine.ViewedLayout != layout || _layoutHotkey.Recording) return;
            _app.Shell.SuspendHotkeys();
            _layoutHotkey.BringIntoView();
            _layoutHotkey.StartRecording();
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private Control BuildLayoutSettings()
    {
        var s = _store.Settings;
        // How "Save Client Positions" records each client
        var capture = new ComboBox { ItemsSource = new[] { "Nearest zone", "Exact position and size" }, SelectedIndex = (int)s.CaptureMode, Width = 210 };
        capture.SelectionChanged += (_, _) =>
        {
            if (capture.SelectedIndex < 0) return;
            _store.Settings.CaptureMode = (CaptureMode)capture.SelectedIndex;
            _store.Save();
        };
        // "Show All when applying a layout" (saved as RestoreMinimizedOnApply). Each sentence on its own line.
        var showAll = Check("Show All when applying a layout", s.RestoreMinimizedOnApply, on =>
        {
            _store.Settings.RestoreMinimizedOnApply = on;
            _store.Save();
            RefreshNotes();
        });
        return new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Cell("When Saving Client Positions", capture),
                Check("Put fixed window clients back if EVE moves them after a restore or a mode change", s.RestoreGuard, on =>
                {
                    _store.Settings.RestoreGuard = on;
                    _store.Save();
                }),
                new StackPanel
                {
                    Spacing = 1,
                    Children =
                    {
                        showAll,
                        SubLine($"Included characters are restored if minimized and brought to the front, the same as Show All in the {CharacterRow.MenuName}."),
                        SubLine("The included client on the primary display (top-left first) gets focus."),
                    },
                },
            },
        };
    }

    private Control BuildAbout()
    {
        // Version, release stage, tagline, and two helpers for reporting problems.
        var about = new WrapPanel { Orientation = Orientation.Horizontal };
        about.Children.Add(new TextBlock { Text = $"LandMark {AppInfo.DisplayVersion}", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        if (AppInfo.Stage is { } stage)
            about.Children.Add(new Border
            {
                Background = Palette.WarnFill,
                Padding = new Thickness(4, 1),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = stage, Foreground = Palette.WarnText },
            });
        about.Children.Add(Muted("· " + AppInfo.Tagline));
        // Credit line: the first part bold in the title's color, the rest muted like the tagline.
        var credit = Muted();
        credit.Inlines = new InlineCollection
        {
            new Run("Created by JaredC01") { FontWeight = FontWeight.SemiBold, Foreground = Palette.Text },
            new Run(" with tokens of help from Claude Code."),
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        buttons.Children.Add(MakeButton("Open Log Folder", () => _app.Shell.OpenFolder(SettingsStore.Folder)));
        buttons.Children.Add(MakeButton("Copy Version Info", () => _ = CopyVersionInfoAsync()));
        var lines = new StackPanel { Spacing = 4, Children = { about, credit } };
        return new StackPanel { Spacing = 10, Children = { lines, BuildUpdates(), new Border { Height = 2 }, buttons } };
    }

    private async Task OpenLinkAsync(string url)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher) await launcher.LaunchUriAsync(new Uri(url));
        }
        catch (Exception ex) { Log.Write(ex); }
    }

    private static CheckBox Check(string text, bool value, Action<bool> changed)
    {
        var c = new CheckBox { Content = text, IsChecked = value };
        c.IsCheckedChanged += (_, _) => changed(c.IsChecked == true);
        return c;
    }

    private async Task CopyVersionInfoAsync()
    {
        try
        {
            if (Clipboard is not { } clipboard) throw new InvalidOperationException("No clipboard");
            await clipboard.SetTextAsync(AppInfo.BuildReport(_engine, _store, Palette.IsDark));
            SetNote("Version info copied. Paste it into your report. Character names aren't included.");
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            SetNote("Couldn't copy to the clipboard. Try again in a moment.");
        }
    }

    // ───────────────────────────── Refresh ─────────────────────────────

    public void RequestRefresh()
    {
        if (_dragging)
        {
            _refreshPending = true;
            _canvas.InvalidateVisual();
            return;
        }
        RefreshAll();
    }

    public void RefreshAll()
    {
        RefreshPermission();
        RefreshLayouts();
        RefreshBanner();
        RefreshHint();
        RebuildRows();
        RefreshAudio();
        RefreshCombat();
        RefreshRestartNote();
        RefreshNotes();
        RefreshUpdates();
        if (_settingsView.IsVisible && _section == CharactersSection) RefreshCharacterSettings();
        UpdateSizing();
        _canvas.Highlight = _highlight;
        _canvas.InvalidateVisual();
    }

    public void RefreshPermission() => _permBanner.IsVisible = Mac && !_app.Shell.HasWindowAccess(prompt: false);

    private Layout? _hotkeyLayout;

    private void RefreshLayouts()
    {
        var viewed = _engine.ViewedLayout;
        bool isActive = viewed == _engine.ActiveLayout;
        _layoutList.SetLayouts(_engine.OrderedLayouts(), viewed, _engine.ActiveLayout, _store.Settings.LayoutSort);
        _viewName.Text = viewed.Name;
        // Another layout is on the page now: its hotkey, and no recording left over from the last one.
        if (_hotkeyLayout != viewed) _layoutHotkey.CancelRecording();
        _hotkeyLayout = viewed;
        _layoutHotkey.Text = viewed.Hotkey?.Display ?? "Not set";
        ToolTip.SetTip(_viewName, viewed.Name);
        _viewTagText.Text = isActive ? "Active" : "Not active";
        _viewTagText.Foreground = isActive ? Palette.ActiveText : Palette.Muted;
        _viewTag.Background = isActive ? Palette.ActiveFill : Palette.NeutralTag;
        _applyButton.Content = isActive ? "Reapply Layout" : "Apply Layout";
        ToolTip.SetTip(_applyButton, isActive
            ? "Moves every running client to its spot in this layout again."
            : "Makes this the active layout and moves every running client to its spot.");
        _viewNote.Text = (isActive
            ? "This is the active layout."
            : "You're viewing a layout that isn't active. Click Apply Layout to use it.")
            + " Changes save to this layout automatically.";
    }

    private void RefreshBanner()
    {
        var pending = _engine.PendingNewCharacters;
        _banner.IsVisible = pending.Count > 0;
        if (pending.Count == 1)
            _bannerText.Text = $"New character seen: {pending[0]}. Its window was left where it is.";
        else if (pending.Count > 1)
            _bannerText.Text = $"New characters seen: {string.Join(", ", pending)}. Their windows were left where they are.";
    }

    private void RefreshHint()
    {
        if (_canvas.ActualSizes)
        {
            _hint.Text = "Showing true scale. Dragging is paused until you turn Actual sizes off.";
            return;
        }
        bool anyFullOnly = _store.Settings.Characters.Any(_engine.AlwaysFull);
        bool anyStack = _engine.HasStacks(_engine.ViewedLayout);
        bool anyFullscreen = _engine.ViewedLayout.Spots.Keys.Any(_engine.IsFullscreenCharacter);
        _hint.Text = _engine.GetGhosts().Count > 0
            ? "A display is disconnected. Its clients wait on the primary display and return when it reconnects. Drag its characters elsewhere, or click Forget."
            : "Drag a character onto a monitor. Corners give quadrants, edges give halves, and the center gives full."
              + (anyFullOnly ? " Fixed window clients always fill the whole display." : "")
              + (anyFullscreen ? " Fullscreen clients stay on the display picked in EVE's settings." : "")
              + (anyStack ? " Drag a name up or down in a stack to change its order." : "");
    }

    private bool _keepRows;

    /// <summary>Runs a change made from a row's own control without rebuilding the character list.</summary>
    private void KeepRows(Action change)
    {
        _keepRows = true;
        try { change(); }
        finally { _keepRows = false; }
    }

    private void RebuildRows()
    {
        if (_keepRows) return;
        _list.Children.Clear();
        _rows.Clear();
        bool audio = _app.Audio.Running;
        bool side = audio && _store.Settings.BalanceMode == AudioMode.PerLayout;
        bool pitch = audio && _store.Settings.PitchMode == AudioMode.PerLayout;
        bool combat = _store.Settings.CombatAlerts.Enabled;
        _listMinWidth = CharacterRow.MinRowWidth(audio, side, pitch, combat) + 2;
        FitPageWidth();
        _combatInfo.IsVisible = combat;
        _stackInfo.IsVisible = _engine.HasStacks(_engine.ViewedLayout);
        RefreshStackInfo();
        (_charSort.Parent as Panel)?.Children.Remove(_charSort);

        var groups = OrderedCharacterGroups();
        StackPanel? box = null;
        void NewBox()
        {
            box = new StackPanel();
            _list.Children.Add(new Border
            {
                BorderBrush = Palette.ListFrame,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                ClipToBounds = true,
                Background = Palette.ListRow,
                Child = box,
            });
        }
        NewBox();
        var header = CharacterRow.Header(audio, side, pitch, combat, _charSort);
        header.CornerRadius = new CornerRadius(5, 5, 0, 0);
        box!.Children.Add(header);
        if (groups.Count == 0)
        {
            var empty = CharacterRow.Empty(audio, side, pitch, combat);
            empty.CornerRadius = new CornerRadius(0, 0, 5, 5);
            box.Children.Add(empty);
        }
        for (int g = 0; g < groups.Count; g++)
        {
            if (g > 0) NewBox();
            var (names, dull) = groups[g];
            for (int i = 0; i < names.Count; i++)
            {
                var name = names[i];
                var row = new CharacterRow(name, BuildInfo(name));
                // Every other client is striped, starting over in each box; not-running rows in Running are one flat, darker color.
                if (row.Background != Palette.AccentFill)
                    row.Background = dull ? Palette.ListDull : i % 2 == 1 ? Palette.ListStripe : Palette.ListRow;
                row.BorderBrush = Palette.ListLine;
                // Rows at a box's corners round with it, so their color doesn't cover the box's rounded edge.
                bool top = g > 0 && i == 0, bottom = i == names.Count - 1;
                row.CornerRadius = new CornerRadius(top ? 5 : 0, top ? 5 : 0, bottom ? 5 : 0, bottom ? 5 : 0);
                if (bottom) row.BorderThickness = new Thickness(0);
                AddRow(box!, row, name);
            }
        }
    }

    /// <summary>
    /// The character list in the chosen order, split into groups. A–Z: one group by name. By Monitor: monitor 1,
    /// then 2, and so on (a stack in its stack order, everyone else on that monitor by name), then unassigned.
    /// Running: running characters, then the rest (flagged dull), each by name. Uses the viewed layout.
    /// </summary>
    private List<(List<string> Names, bool Dull)> OrderedCharacterGroups()
    {
        var all = _store.Settings.Characters.OrderBy(n => n, NaturalNameComparer.Instance).ToList();
        if (all.Count == 0) return new();
        switch (_store.Settings.CharacterSort)
        {
            case CharacterSort.Running:
                var result = new List<(List<string>, bool)>();
                var running = all.Where(_engine.IsRunning).ToList();
                var stopped = all.Where(n => !_engine.IsRunning(n)).ToList();
                if (running.Count > 0) result.Add((running, false));
                if (stopped.Count > 0) result.Add((stopped, true));
                return result;
            case CharacterSort.ByMonitor:
                var layout = _engine.ViewedLayout;
                int MonitorKey(string n) =>
                    layout.Spots.TryGetValue(n, out var s) ? _engine.MonitorById(s.MonitorId)?.Number ?? 1000 : int.MaxValue;
                string MonitorGroup(string n) => layout.Spots.TryGetValue(n, out var s) ? s.MonitorId : "";
                // Within a monitor: by spot (Full, the halves, the quarters, then exact positions), a stack in its order.
                int PlaceKey(string n)
                {
                    if (!layout.Spots.TryGetValue(n, out var s)) return 10000;
                    int spotOrder = _engine.StackZone(n, s) is { } z ? (int)z : 99;
                    return spotOrder * 100 + Math.Max(0, _engine.StackIndex(layout, n));
                }
                return all.OrderBy(MonitorKey).ThenBy(PlaceKey).ThenBy(n => n, NaturalNameComparer.Instance)
                    .GroupBy(MonitorGroup).Select(g => (g.ToList(), false)).ToList();
            default:
                return new() { (all, false) };
        }
    }

    private void AddRow(StackPanel box, CharacterRow row, string name)
    {
        {
            row.ActionRequested += (n, a) => _ = OnRowActionAsync(n, a);
            row.TaskbarChanged += (n, pref) => _engine.SetTaskbarPref(n, pref);
            row.FollowChanged += (n, follows) =>
            {
                _engine.SetFollows(n, follows);
                SetNote($"In \"{_engine.ViewedLayout.Name}\", {n} is now {(follows ? "included in" : "skipped by")} Show All and Hide All.");
            };
            // Per Layout values belong to the viewed layout (heard once it's the active one).
            // The row already shows the new value, so these keep the list as it is (a rebuild would swap the
            // control out from under the pointer and lose a quick second click or scroll).
            row.SideChanged += (n, s) => KeepRows(() => _app.Audio.SetLayoutSide(_engine.ViewedLayout, n, s));
            row.PitchChanged += (n, p) => KeepRows(() => _app.Audio.SetLayoutPitch(_engine.ViewedLayout, n, p));
            row.MuteChanged += (n, m) => KeepRows(() => { _app.Audio.For(n).Mute = m; _app.Audio.Apply(); });
            row.CombatChanged += (n, e, on) =>
            {
                _engine.SetCombat(n, e, on);
                SetNote($"In \"{_engine.ViewedLayout.Name}\", {n} {(on ? "now gets" : "no longer gets")} {LandMark.Combat.CombatEffects.Name(e)} alerts.");
            };
            new DragTracker(row, _ => new[] { name }, this);
            box.Children.Add(row);
            _rows.Add(row);
        }
    }

    private RowInfo BuildInfo(string name)
    {
        var client = _engine.ClientFor(name);
        var spot = _engine.ViewedSpotFor(name);
        string spotText;
        bool warning = false, hasTaskbar = true;
        var mode = client == null ? ClientMode.Unknown : _engine.ResolveMode(client);
        bool fullOnly = _engine.AlwaysFull(name);
        if (spot == null)
        {
            spotText = "Unassigned";
        }
        else
        {
            var mon = _engine.MonitorById(spot.MonitorId);
            var zone = fullOnly ? Engine.ZoneName(Zone.Full) : spot.Exact != null ? "Exact position" : Engine.ZoneName(spot.Zone);
            if (mon == null)
            {
                warning = true;
                spotText = client?.DisplacedFrom == spot.MonitorId
                    ? $"Disconnected display · {zone} · on primary for now"
                    : $"Disconnected display · {zone}";
            }
            else
            {
                spotText = $"Monitor {mon.Number} · {zone}";
                hasTaskbar = mon.HasTaskbar;
            }
        }
        var stack = _engine.StackFor(_engine.ViewedLayout, name);
        int stackIndex = stack == null ? -1 : _engine.StackIndex(_engine.ViewedLayout, name);
        if (stackIndex >= 0) spotText += $" · Stack {stackIndex + 1}";
        if (spot != null && mode == ClientMode.Fullscreen) spotText += " · not moved";
        return new RowInfo(
            Running: client != null,
            Mode: mode,
            Minimized: client != null && client.Minimized,
            Follows: Engine.Follows(_engine.ViewedLayout, name),
            SpotText: spotText,
            SpotWarning: warning,
            Assigned: spot != null,
            Pref: spot?.Taskbar ?? TaskbarPref.Default,
            MonitorDefaultOn: spot != null && _engine.MonitorTaskbarDefault(spot.MonitorId),
            MonitorHasTaskbar: hasTaskbar,
            Highlight: string.Equals(_highlight, name, StringComparison.OrdinalIgnoreCase),
            ViewingActive: _engine.ViewedLayout == _engine.ActiveLayout,
            FillsDisplay: _app.Windows.FixedWindowFillsDisplay,
            FullOnly: fullOnly,
            Audio: BuildAudio(name),
            Combat: BuildCombat(name),
            StackIndex: stackIndex,
            StackCount: stack?.Count ?? 0,
            Nickname: _store.Settings.NicknameInUse(name));
    }

    private CombatRow? BuildCombat(string name)
    {
        var s = _store.Settings.CombatAlerts;
        if (!s.Enabled) return null;
        var layout = _engine.ViewedLayout;
        return new CombatRow(LandMark.Combat.CombatEffects.All
            .Select(e => (e, Color.Parse(s.ColorOf(e)), Engine.CombatOn(layout, name, e)))
            .ToList());
    }

    private AudioRow? BuildAudio(string name)
    {
        var audio = _app.Audio;
        if (!audio.Running) return null;
        var s = _store.Settings;
        var layout = _engine.ViewedLayout;
        return new AudioRow(
            Focused: audio.IsFocused(name),
            ShowSide: s.BalanceMode == AudioMode.PerLayout,
            Side: audio.LayoutSide(layout, name),
            ShowPitch: s.PitchMode == AudioMode.PerLayout,
            Pitch: audio.LayoutPitch(layout, name),
            Mute: audio.For(name).Mute);
    }

    /// <summary>Character rows the window opens tall enough to show without scrolling.</summary>
    private const int RowsShownAtOpen = 4;
    private const double RowHeight = 49; // 48 plus its divider line

    /// <summary>
    /// Sizes the window the first time it opens: wide enough for the monitor map, and tall enough for the
    /// whole page with up to four characters (or the screen's height, if that's less). The page scrolls beyond that.
    /// </summary>
    private void UpdateSizing()
    {
        var map = _canvas.PreferredMapSize();
        _canvas.Height = map.Height;
        _canvas.MinWidth = map.Width;
        FitPageWidth();
    }

    /// <summary>The character list's narrowest width: its columns plus the 1 px frame around each group.</summary>
    private double _listMinWidth = 916;
    private ScrollViewer? _settingsScroll;
    private StackPanel? _settingsContent;

    private void FitSettingsWidth()
    {
        if (_settingsScroll == null || _settingsContent == null || _settingsScroll.Viewport.Width <= 0) return;
        double width = FillWidth(_settingsScroll, _settingsContent.Margin, SettingsMinWidth);
        if (_settingsContent.Width != width) _settingsContent.Width = width; // exact: any overflow, however small, shows a scrollbar
    }

    /// <summary>The layout page's narrowest width without cutting anything off.</summary>
    private double LayoutPageMinWidth => Math.Max(_canvas.MinWidth, _listMinWidth);

    /// <summary>Sizes the layout page to the visible width, but not below <see cref="LayoutPageMinWidth"/>.</summary>
    private void FitPageWidth()
    {
        if (_pageScroll == null || _pageScroll.Viewport.Width <= 0) return;
        double width = FillWidth(_pageScroll, _page.Margin, LayoutPageMinWidth);
        if (_page.Width != width) _page.Width = width; // exact: any overflow, however small, shows a scrollbar
    }

    /// <summary>
    /// The width that fills a scroller's visible width without going past it. Layout rounding snaps sizes to whole
    /// device pixels, so a width that matches the visible width exactly can come out a fraction of a pixel wider
    /// (0.55 at 180 %), and even that shows a sideways scrollbar: this one is rounded down a device pixel instead.
    /// </summary>
    private double FillWidth(ScrollViewer scroll, Thickness margin, double min)
    {
        double scale = RenderScaling > 0 ? RenderScaling : 1;
        double fit = Math.Floor((scroll.Viewport.Width - margin.Left - margin.Right) * scale - 1) / scale;
        return Math.Max(min, fit);
    }

    /// <summary>
    /// Sizes the window before it's first shown: wide enough for the monitor map, and tall enough for the whole
    /// page with up to four characters (or the screen's height, if that's less). The page scrolls beyond that.
    /// Sizing before showing matters on macOS: resizing just after a window opens left its contents stretched.
    /// </summary>
    private void FitToPage()
    {
        UpdateSizing();
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen == null) return;
        double scale = screen.Scaling;
        double maxW = screen.WorkingArea.Width / scale * 0.95;
        double maxH = screen.WorkingArea.Height / scale * 0.95 - 32; // leave room for the title bar
        double listW = Math.Clamp(_store.Settings.LayoutListWidth, ListMinWidth, ListMaxWidth) + SplitterWidth;
        double contentW = listW + Math.Max(LayoutPageMinWidth, 916) + 24 + 16;
        Width = Math.Min(contentW, maxW);
        MinWidth = Width;
        // The page's width as it will be once shown (FitPageWidth keeps it there), so its notes wrap as they will.
        _page.Width = Math.Max(LayoutPageMinWidth, Width - listW - 24 - 16);

        // Lay the page out at this width with the app's styles applied, as it will be when shown.
        ApplyStyling();
        ApplyTemplate();
        Measure(new Size(Width, double.PositiveInfinity));
        int rows = _rows.Count;
        double missing = Math.Max(0, RowsShownAtOpen - Math.Max(1, rows)) * RowHeight;
        _predictedPage = _page.DesiredSize.Height;
        Height = Math.Min(_predictedPage + missing + 2, maxH);
    }

    private double _predictedPage;

    // ───────────────────────────── Drag and drop ─────────────────────────────

    public void DragBegin(IReadOnlyList<string> names)
    {
        _dragging = true;
        _dragNames = names;
        _ghost.Child = new TextBlock { Text = names.Count == 1 ? _store.Settings.DisplayName(names[0]) : $"{names.Count} characters", Foreground = Palette.AccentText };
        _ghost.IsVisible = true;
        _dragFullOnly = names.Count > 0 && names.All(_engine.AlwaysFull);
        _canvas.DragNames = names;
        _canvas.SetDragHover(true, null, _dragFullOnly);
    }

    private bool _dragFullOnly;

    public void DragMove(PointerEventArgs e)
    {
        var p = e.GetPosition(_overlay);
        Canvas.SetLeft(_ghost, p.X + 12);
        Canvas.SetTop(_ghost, p.Y + 8);
        _canvas.SetDragHover(true, Over(_canvas, e), _dragFullOnly);
        _pool.Background = Over(_pool, e) != null ? Palette.AccentFill : Palette.Surface;
    }

    public void DragEnd(PointerEventArgs e)
    {
        var names = _dragNames ?? Array.Empty<string>();
        var onCanvas = Over(_canvas, e);
        bool onPool = Over(_pool, e) != null;
        FinishDrag();
        if (names.Count == 0) return;
        if (onCanvas is { } p)
        {
            if (_canvas.Drop(names, p) is { } message)
            {
                ClearHighlightIfAssigned();
                SetNote(message);
            }
        }
        else if (onPool)
        {
            _engine.Unassign(names);
            SetNote(names.Count == 1 ? $"{names[0]} is now unassigned." : $"{names.Count} characters are now unassigned.");
        }
    }

    public void DragCancel() => FinishDrag();

    private void FinishDrag()
    {
        _dragging = false;
        _dragNames = null;
        _ghost.IsVisible = false;
        _pool.Background = Palette.Surface;
        _canvas.SetDragHover(false, null);
        _canvas.DragNames = null;
        if (_refreshPending)
        {
            _refreshPending = false;
            Dispatcher.UIThread.Post(RefreshAll);
        }
    }

    /// <summary>
    /// The pointer's position over a control, or null when it's outside it or over a part scrolled out of view
    /// (with the page scrolled sideways, part of the preview sits hidden under the layout list).
    /// </summary>
    private Point? Over(Control c, PointerEventArgs e)
    {
        var v = e.GetPosition(_pageScroll);
        if (v.X < 0 || v.Y < 0 || v.X >= _pageScroll.Viewport.Width || v.Y >= _pageScroll.Viewport.Height) return null;
        var p = e.GetPosition(c);
        return p.X >= 0 && p.Y >= 0 && p.X < c.Bounds.Width && p.Y < c.Bounds.Height ? p : null;
    }

    // ───────────────────────────── Actions ─────────────────────────────

    /// <summary>The status line, on the layout page and the Settings page.</summary>
    public void SetNote(string text) => _note.Text = _settingsNote.Text = text;

    /// <summary>
    /// Draws the window's contents to a PNG (for checking the layout without OS screen-capture permission).
    /// The title bar isn't included.
    /// </summary>
    public string SaveSnapshot(string path)
    {
        // Developer aid: the layout list (at its current size) beside the whole page (including what's scrolled
        // out of view), on the window's background.
        double scale = RenderScaling;
        double listW = _layoutList.Bounds.Width, listH = _layoutList.Bounds.Height;
        // The right side as shown: the layout page (all of it), or the Settings page (as it fits the window).
        bool settings = _settingsView.IsVisible;
        Control right = settings ? _settingsView : _page;
        double pageW = settings ? _settingsView.Bounds.Width : _page.Bounds.Width + _page.Margin.Left + _page.Margin.Right;
        double pageH = settings ? _settingsView.Bounds.Height : _page.Bounds.Height + _page.Margin.Top + _page.Margin.Bottom;
        double left = listW + SplitterWidth;
        double w = left + pageW, h = Math.Max(pageH, listH);
        var dpi = new Vector(96 * scale, 96 * scale);
        PixelSize Px(double width, double height) => new(Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
        using var list = new Avalonia.Media.Imaging.RenderTargetBitmap(Px(listW, listH), dpi);
        list.Render(_layoutList);
        using var page = new Avalonia.Media.Imaging.RenderTargetBitmap(Px(pageW, pageH), dpi);
        page.Render(right);
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(Px(w, h), dpi);
        using (var ctx = bitmap.CreateDrawingContext())
        {
            ctx.FillRectangle(Palette.WindowBack, new Rect(0, 0, w, h));
            ctx.DrawImage(list, new Rect(0, 0, listW, listH));
            ctx.FillRectangle(Palette.Border, new Rect(listW + SplitterWidth / 2 - 0.5, 0, 1, h));
            // A control is drawn without its margin, so the page is moved in by it.
            ctx.DrawImage(page, new Rect(left + (settings ? 0 : _page.Margin.Left), settings ? 0 : _page.Margin.Top, pageW, pageH));
        }
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path) ?? ".");
        bitmap.Save(path, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        return $"Saved a {w:0}×{h:0} snapshot of the window to {path}.";
    }

    public void HighlightCharacter(string name)
    {
        _highlight = name;
        RefreshAll();
        var row = _rows.FirstOrDefault(r => string.Equals(r.Character, name, StringComparison.OrdinalIgnoreCase));
        row?.BringIntoView();
        SetNote($"Drag {name} onto a monitor to give it a spot.");
    }

    private void ClearHighlightIfAssigned()
    {
        if (_highlight == null || _engine.ViewedSpotFor(_highlight) == null) return;
        _highlight = null;
        _canvas.Highlight = null;
    }

    private async Task OnRowActionAsync(string name, string action)
    {
        switch (action)
        {
            case "move":
                SetNote(_engine.MoveNow(name));
                break;
            case "reset":
                SetNote(_engine.ResetSize(name));
                break;
            case "unassign":
                _engine.Unassign(new[] { name });
                SetNote($"{name} is now unassigned.");
                break;
            case "stack-front":
            case "stack-up":
            case "stack-down":
                int at = _engine.StackIndex(_engine.ViewedLayout, name);
                if (at < 0) break;
                int to = action == "stack-front" ? 0 : action == "stack-up" ? at - 1 : at + 1;
                if (_engine.MoveInStack(name, to) is { } moved) SetNote(moved);
                break;
            case "nickname":
                ShowNickname(name);
                break;
            case "forget":
                if (await Dialogs.ConfirmAsync(this, $"Forget {name}? It's removed from the list and from every layout. It comes back if it logs in again."))
                {
                    _engine.ForgetCharacter(name);
                    SetNote($"{name} was forgotten.");
                }
                break;
        }
    }

    private async Task ForgetDisplayAsync(string id)
    {
        if (!await Dialogs.ConfirmAsync(this, "Forget this disconnected display? Characters assigned to it in every layout become unassigned.")) return;
        _engine.ForgetMonitor(id);
        SetNote("Display forgotten. Its characters are now unassigned.");
    }

    private async Task CloseAllClientsAsync()
    {
        var running = _engine.RunningClients();
        if (running.Count == 0)
        {
            SetNote("No EVE clients are running.");
            return;
        }
        var chosen = await Dialogs.CloseClientsAsync(this, running, _store.Settings.DisplayName);
        if (chosen is { Count: > 0 }) SetNote(_engine.CloseClients(chosen));
    }

    private bool NameTaken(string name, Layout? except) =>
        _store.Settings.Layouts.Any(l => l != except && string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));

    private async Task NewLayoutAsync()
    {
        var source = _engine.ViewedLayout;
        var suggested = "New layout";
        for (int i = 2; NameTaken(suggested, null); i++) suggested = $"New layout {i}";
        if (await Dialogs.NewLayoutAsync(this, source.Name, _store.Settings.Layouts.Select(l => l.Name), suggested) is not { } r) return;
        var layout = _engine.CreateLayout(r.Name, r.Start, out var full);
        SetNote(r.Start switch
        {
            Engine.LayoutStart.CurrentPositions => $"\"{layout.Name}\" created from your current EVE client positions. It isn't active until you apply it." + _engine.NotSavedNote(full),
            Engine.LayoutStart.Empty => $"\"{layout.Name}\" created empty. Drag characters onto monitors to give them spots.",
            _ => $"\"{layout.Name}\" created as a copy of \"{source.Name}\". It isn't active until you apply it.",
        });
    }

    private async Task RenameLayoutAsync(Layout layout)
    {
        var name = (await Dialogs.PromptAsync(this, "Rename Layout", "Layout name", layout.Name))?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name == layout.Name) return;
        if (NameTaken(name, layout))
        {
            SetNote($"A layout named \"{name}\" already exists.");
            return;
        }
        _engine.RenameLayout(layout, name);
        // KDE lists the hotkey under the layout's name.
        if (layout.Hotkey != null) _app.RestoreHotkeys();
        SetNote($"Layout renamed to \"{name}\".");
    }

    private async Task DeleteLayoutAsync(Layout layout)
    {
        if (_store.Settings.Layouts.Count <= 1)
        {
            SetNote("You need at least one layout, so this one can't be deleted.");
            return;
        }
        if (!await Dialogs.ConfirmAsync(this, $"Delete the layout \"{layout.Name}\"?")) return;
        bool wasActive = layout == _engine.ActiveLayout;
        _app.ReleaseHotkey(layout);
        _engine.DeleteLayout(layout);
        SetNote(wasActive
            ? $"\"{layout.Name}\" deleted. \"{_engine.ActiveLayout.Name}\" is now the active layout."
            : $"\"{layout.Name}\" deleted.");
    }

    private void OnHotkeyCaptured(HotkeyId id, HotkeyBox box, Key key, KeyModifiers mods)
    {
        var current = _app.HotkeyBook.Saved(id);
        var currentText = current?.Display ?? "Not set";
        void Back(string? note)
        {
            box.StopRecording(currentText);
            _app.RestoreHotkeys();
            if (note != null) SetNote(note);
        }
        switch (Hotkeys.TryCreate(key, mods, out var setting))
        {
            case Hotkeys.Outcome.Cancelled:
                Back(null);
                return;
            case Hotkeys.Outcome.NeedsModifier:
                Back(Mac
                    ? "Use at least one of Control, Option, Shift, or Command, so the hotkey doesn't block normal typing."
                    : "Use at least one of Ctrl, Alt, or Shift, so the hotkey doesn't block normal typing.");
                return;
            case Hotkeys.Outcome.Unsupported:
                Back("That key can't be used for the hotkey. Try a letter, number, or function key.");
                return;
        }
        // No two hotkeys can share a combination.
        if (_app.HotkeyBook.TakenBy(setting!, except: id) is { } other)
        {
            Back($"{setting!.Display} is already the {_app.HotkeyBook.Name(other)} hotkey. Try a different combination.");
            return;
        }
        if (_app.TrySetHotkey(id, setting))
        {
            box.StopRecording(setting!.Display);
            _app.RestoreHotkeys();
            SetNote($"{_app.HotkeyBook.Name(id)} hotkey set to {setting.Display}.");
            HotkeysChanged();
        }
        else
        {
            Back($"{setting!.Display} is already used by another program. Try a different combination.");
        }
    }

    // ───────────────────────────── Appearance ─────────────────────────────

    /// <summary>Shows the restart note when the chosen (or system) mode differs from the running mode.</summary>
    public void RefreshRestartNote()
    {
        var mode = _store.Settings.Appearance;
        bool wantDark = _app.ResolveDark(mode);
        if (wantDark == Palette.IsDark)
        {
            _restartNote.IsVisible = false;
            return;
        }
        var os = Mac ? "macOS" : PlatformFactory.IsLinux ? "Your desktop" : "Windows";
        _restartText.Text = mode == AppearanceMode.System && _app.SystemThemeChangedWhileRunning
            ? $"{os} switched to {(wantDark ? "dark" : "light")} mode. Restart LandMark to match. Your windows stay where they are."
            : "The new appearance applies after LandMark restarts. Your windows stay where they are.";
        _restartNote.IsVisible = true;
    }
}
