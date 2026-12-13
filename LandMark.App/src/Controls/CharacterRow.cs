using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace LandMark.Controls;

internal sealed record RowInfo(
    bool Running,
    ClientMode Mode,
    bool Minimized,
    bool Follows,
    string SpotText,
    bool SpotWarning,
    bool Assigned,
    TaskbarPref Pref,
    bool MonitorDefaultOn,
    bool MonitorHasTaskbar,
    bool Highlight,
    bool ViewingActive,
    bool FillsDisplay,
    bool FullOnly,
    AudioRow? Audio,
    CombatRow? Combat,
    int StackIndex = -1,
    int StackCount = 0,
    string? Nickname = null);

/// <summary>A character's combat alert squares in the viewed layout (only while combat alerts are on): each effect, its color, and whether it's on.</summary>
internal sealed record CombatRow(IReadOnlyList<(LandMark.Combat.CombatEffect Effect, Color Color, bool On)> Effects);

/// <summary>A character's client audio controls (only while client audio is on).</summary>
internal sealed record AudioRow(bool Focused, bool ShowSide, AudioSide Side, bool SideFromMonitor, int Pitch, bool Mute);

/// <summary>
/// One row in the character list (or the header row). Columns, in this order on both systems: Character (takes
/// the rest of the width) · Show / Hide Client · [Audio Side · Pitch · Mute, while client audio is on] · [Combat, while
/// combat alerts are on] · Taskbar (Windows) · Move now · Reset size; all but Character are fixed widths, and
/// everything but Character is centered in its column. Each button has its own column, so Move now stays put
/// whether or not Reset size is shown. The spot is on the name cell's second line. The focused client (audio on) has a green bar on the
/// left and a Focused tag after its name.
/// </summary>
internal sealed class CharacterRow : Border
{
    public string Character { get; }

    /// <summary>(character, action) where action is move, reset, unassign, or forget.</summary>
    public event Action<string, string>? ActionRequested;
    public event Action<string, TaskbarPref>? TaskbarChanged;
    public event Action<string, bool>? FollowChanged;
    public event Action<string, AudioSide>? SideChanged;
    /// <summary>(character, new pitch in semitones).</summary>
    public event Action<string, int>? PitchChanged;
    public event Action<string, bool>? MuteChanged;
    /// <summary>(character, effect, on) from the Combat squares.</summary>
    public event Action<string, LandMark.Combat.CombatEffect, bool>? CombatChanged;

    private readonly Grid _grid;
    private readonly Border _bar;
    private int _col;
    private static bool Mac => PlatformFactory.IsMac;

    public const double NameWidth = 270, CombatWidth = 110, FollowWidth = 112, SideWidth = 80, PitchWidth = 72, MuteWidth = 40, TaskbarWidth = 80, MoveWidth = 84, ResetWidth = 84;
    /// <summary>The switch's tooltip. "tray menu" on Windows, "menu bar menu" on a Mac.</summary>
    public static string FollowTip =>
        $"Show / Hide Client (this layout)\nIncluded: Show All and Hide All in the {MenuName} (and on Macro Deck) show and hide this character.\nSkipped: they leave it as it is. Window placement isn't affected.";

    /// <summary>What the tray / menu bar menu is called on this system.</summary>
    public static string MenuName => Mac ? "menu bar menu" : "tray menu";

    public const string AudioTip = "Client audio settings belong to the character and apply in every layout.";

    /// <summary>The columns for the current options: Character fills the row (at least NameWidth), the rest are fixed.</summary>
    public const string CombatTip = "Combat alerts for this character in this layout. Click a square to turn that alert on or off.";

    private static ColumnDefinitions Columns(bool audio, bool side, bool combat)
    {
        var w = new List<double> { FollowWidth };
        if (audio)
        {
            if (side) w.Add(SideWidth);
            w.Add(PitchWidth);
            w.Add(MuteWidth);
        }
        if (combat) w.Add(CombatWidth);
        if (!Mac) w.Add(TaskbarWidth);
        w.Add(MoveWidth);
        w.Add(ResetWidth);
        var cols = new ColumnDefinitions { new ColumnDefinition(1, GridUnitType.Star) { MinWidth = NameWidth } };
        foreach (var x in w) cols.Add(new ColumnDefinition(x, GridUnitType.Pixel));
        return cols;
    }

    private CharacterRow(string character, double height, IBrush background, bool audio, bool side, bool combat)
    {
        Character = character;
        MinHeight = height;
        Background = background;
        BorderBrush = Palette.Border;
        BorderThickness = new Thickness(0, 0, 0, 1);
        Padding = new Thickness(10, 0, 6, 0);
        _grid = new Grid { ColumnDefinitions = Columns(audio, side, combat) };
        // The focused client's green bar, along the row's left edge (like the active layout's).
        _bar = new Border
        {
            Width = 3,
            CornerRadius = new CornerRadius(2),
            Background = Palette.SuccessDot,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(-8, 6, 0, 6),
            IsVisible = false,
        };
        Child = new Panel { Children = { _bar, _grid } };
    }

    /// <summary>Adds a control in the next column. Controls keep their own width (they don't stretch).</summary>
    private void Next(Control c, int span = 1)
    {
        Grid.SetColumn(c, _col);
        Grid.SetColumnSpan(c, span);
        if (c is not NameCell && _col > 0) c.HorizontalAlignment = HorizontalAlignment.Center;
        c.VerticalAlignment = VerticalAlignment.Center;
        _grid.Children.Add(c);
        _col += span;
    }

    private static TextBlock Label(string text, IBrush brush) => new()
    {
        Text = text,
        Foreground = brush,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        FontSize = Palette.FontSize,
    };

    public static CharacterRow Header(bool audio, bool side, bool combat, Control? sort = null)
    {
        var row = new CharacterRow("", 26, Palette.ListHeader, audio, side, combat);
        row.BorderBrush = Palette.ListLine;
        if (sort == null) row.Next(Label("Character", Palette.Muted));
        else
        {
            sort.VerticalAlignment = VerticalAlignment.Center;
            row.Next(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { Label("Character", Palette.Muted), sort } });
        }
        var follow = Label("Show / Hide Client", Palette.Muted);
        ToolTip.SetTip(follow, FollowTip);
        row.Next(follow);
        if (audio)
        {
            if (side)
            {
                var s = Label("Audio Side", Palette.Muted);
                ToolTip.SetTip(s, "Which ear: Left, Center or Right. " + AudioTip);
                row.Next(s);
            }
            var p = Label("Pitch", Palette.Muted);
            ToolTip.SetTip(p, "Pitch, in semitones (−12 to +12). " + AudioTip);
            row.Next(p);
            var m = Label("Mute", Palette.Muted);
            ToolTip.SetTip(m, "Silence this character's client, focused or not. " + AudioTip);
            row.Next(m);
        }
        if (combat)
        {
            var c = Label("Combat", Palette.Muted);
            ToolTip.SetTip(c, CombatTip);
            row.Next(c);
        }
        if (!Mac) row.Next(Label(Words.TaskbarTitle, Palette.Muted));
        row.Next(Label("", Palette.Muted));
        row.Next(Label("", Palette.Muted));
        return row;
    }

    public static CharacterRow Empty(bool audio, bool side, bool combat)
    {
        var row = new CharacterRow("", 44, Palette.Surface, audio, side, combat);
        row.Next(Label("Characters appear here after they log in.", Palette.Muted), row._grid.ColumnDefinitions.Count);
        return row;
    }

    public CharacterRow(string name, RowInfo info)
        : this(name, 48, info.Highlight ? Palette.AccentFill : Palette.Surface, info.Audio != null, info.Audio?.ShowSide == true, info.Combat != null)
    {
        // Name, window status and spot (fixed window clients on a Mac are always Full; the tooltip says why)
        string tag;
        if (!info.Running) tag = "Not running";
        else if (!info.Minimized) tag = Engine.ModeName(info.Mode);
        else if (info.Mode == ClientMode.Unknown) tag = "Minimized";
        // macOS hides Fixed Window clients instead of minimizing them.
        else tag = $"{Engine.ModeName(info.Mode)} · {(Mac && info.Mode == ClientMode.FixedWindow ? "hidden" : "minimized")}";
        bool focused = info.Audio?.Focused == true;
        var nameCell = new NameCell
        {
            // With a nickname in use: the nickname, then the real name in an outlined box.
            CharName = info.Nickname ?? name,
            RealName = info.Nickname != null ? name : null,
            TagText = tag,
            DotColor = info.Running ? Palette.SuccessDot : Palette.Muted,
            TagBack = info.Running ? Palette.AccentFill : Palette.NeutralTag,
            TagFore = info.Running ? Palette.AccentText : Palette.Muted,
            SpotText = info.SpotText,
            SpotWarning = info.SpotWarning,
            Focused = focused,
            Height = 46,
            Margin = new Thickness(0, 0, 8, 0),
        };
        ToolTip.SetTip(nameCell, info.Mode == ClientMode.Fullscreen && info.Assigned ? $"{name}\n{MonitorCanvas.FullscreenTip}"
            : info.FullOnly && info.Assigned ? $"{name}\n{MonitorCanvas.FullOnlyTip}" : name);
        ToolTip.SetShowDelay(nameCell, 600);
        Next(nameCell);
        _bar.IsVisible = focused;

        // Included in / skipped by Show All and Hide All (in the viewed layout)
        var follow = new LmSwitch
        {
            IsOn = info.Follows,
            Label = info.Follows ? "Included" : "Skipped",
            // As wide as "Included", so the switches line up in the centered column either way.
            Width = Draw.Measure("Included", Palette.FontSize).Width + 44,
        };
        follow.Toggled += on =>
        {
            follow.Label = on ? "Included" : "Skipped";
            FollowChanged?.Invoke(Character, on);
        };
        ToolTip.SetTip(follow, FollowTip);
        Next(follow);

        if (info.Audio is { } audio) AddAudio(audio);
        if (info.Combat is { } combat) AddCombat(combat);

        // Taskbar setting (Windows only, for Fixed Window clients). macOS caps window height above the Dock,
        // so there's no Dock setting there. A dropdown: it's set once, so it gets little room.
        if (!Mac)
        {
            string? note = null;
            if (!info.Assigned) note = "Set after assigning";
            else if (!info.MonitorHasTaskbar) note = $"No {Words.Taskbar} on this display";
            else if (info.Running && info.Mode == ClientMode.Windowed) note = "Always shown";
            else if (info.Running && info.Mode == ClientMode.Fullscreen) note = "Not used in Fullscreen";

            if (note != null)
            {
                // The column is narrow (80 px): only "Always shown" fits; the other notes show a dash, with the note in the tooltip.
                var l = Label(note.Length <= 12 ? note : "—", Palette.Muted);
                l.FontSize = Palette.FontSize - 1;
                l.MaxWidth = TaskbarWidth - 6;
                l.TextAlignment = TextAlignment.Center;
                ToolTip.SetTip(l, note);
                Next(l);
            }
            else
            {
                // Narrow column (Windows only): "Default" alone, in a compact dropdown; what it means right now is in the tooltip.
                var combo = new CompactDropdown(new[] { "Default", "Show", "Hide" }, (int)info.Pref) { Width = TaskbarWidth - 10 };
                combo.Changed += i => TaskbarChanged?.Invoke(Character, (TaskbarPref)i);
                ToolTip.SetTip(combo, $"Fixed window clients: show or cover the {Words.Taskbar} on this monitor.\nDefault follows the monitor's setting in the layout (now: {(info.MonitorDefaultOn ? "Show" : "Hide")} {Words.Taskbar}).");
                Next(combo);
            }
        }

        // Actions. Move now uses the active layout, so it's only offered while viewing it. Reset size is
        // for Fixed Window clients where the OS lets LandMark resize them (not macOS).
        bool canMove = info.Running && info.Assigned && info.ViewingActive;
        bool canReset = info.Running && !info.Minimized && info.Mode == ClientMode.FixedWindow && !info.FillsDisplay;
        if (canMove && info.Mode == ClientMode.Fullscreen)
        {
            var b = MakeButton("Move Now", "move");
            b.IsEnabled = false;
            // A disabled button shows no tooltip, so the tip sits on a holder around it.
            var holder = new Border { Background = Brushes.Transparent, Child = b, HorizontalAlignment = HorizontalAlignment.Center };
            ToolTip.SetTip(holder, MonitorCanvas.FullscreenTip);
            ToolTip.SetShowOnDisabled(b, true);
            Next(holder);
            canMove = false;   // no Move Now in the right-click menu either
        }
        else Next(canMove ? MakeButton("Move Now", "move") : new Panel());
        Next(canReset ? MakeButton("Reset Size", "reset") : new Panel());

        // Right-click menu
        var items = new List<Control>();
        if (canMove) items.Add(MenuItem("Move Now", () => ActionRequested?.Invoke(Character, "move")));
        if (canReset) items.Add(MenuItem("Reset Size", () => ActionRequested?.Invoke(Character, "reset")));
        if (info.Assigned) items.Add(MenuItem("Unassign", () => ActionRequested?.Invoke(Character, "unassign")));
        if (info.StackIndex >= 0)
        {
            items.Add(new Separator());
            items.Add(MenuItem("Move to Front of Stack (1)", () => ActionRequested?.Invoke(Character, "stack-front"), info.StackIndex > 0));
            items.Add(MenuItem("Move Up in Stack", () => ActionRequested?.Invoke(Character, "stack-up"), info.StackIndex > 0));
            items.Add(MenuItem("Move Down in Stack", () => ActionRequested?.Invoke(Character, "stack-down"), info.StackIndex < info.StackCount - 1));
            items.Add(new Separator());
        }
        var followItem = MenuItem("Include in Show All / Hide All (This Layout)", () => FollowChanged?.Invoke(Character, !info.Follows));
        followItem.ToggleType = MenuItemToggleType.CheckBox;
        followItem.IsChecked = info.Follows;
        items.Add(followItem);
        items.Add(new Separator());
        items.Add(MenuItem("Nickname…", () => ActionRequested?.Invoke(Character, "nickname")));
        items.Add(MenuItem("Forget Character", () => ActionRequested?.Invoke(Character, "forget")));
        ContextMenu = new ContextMenu { ItemsSource = items };
    }

    private void AddAudio(AudioRow audio)
    {
        if (audio.ShowSide)
        {
            var side = new SideSwitch { Side = audio.Side, ReadOnly = audio.SideFromMonitor };
            side.Changed += s => SideChanged?.Invoke(Character, s);
            ToolTip.SetTip(side, audio.SideFromMonitor
                ? "Set by this client's monitor (Settings › Audio Side: By monitor)."
                : "Which ear this character is heard in.");
            Next(side);
        }

        // Pitch: ‹ value ›, one semitone per click (or mouse wheel step), −12 to +12. No typing.
        int pitch = audio.Pitch;
        var value = new TextBlock
        {
            Text = pitch == 0 ? "0" : pitch.ToString("+0;−0"),
            Width = 26,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = Palette.FontSize - 0.5,
        };
        Button Arrow(string glyph, int delta) => MakeArrow(glyph, () => Step(delta));
        void Step(int delta)
        {
            int p = Math.Clamp(pitch + delta, -12, 12);
            if (p == pitch) return;
            pitch = p;
            value.Text = p == 0 ? "0" : p.ToString("+0;−0");
            PitchChanged?.Invoke(Character, p);
        }
        var stepper = new Border
        {
            BorderBrush = Palette.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(Draw.ControlRadius),
            ClipToBounds = true,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    Arrow("‹", -1),
                    new Border { BorderBrush = Palette.Border, BorderThickness = new Thickness(1, 0), Background = Palette.CanvasBack, Child = value },
                    Arrow("›", +1),
                },
            },
        };
        stepper.PointerWheelChanged += (_, e) =>
        {
            Step(e.Delta.Y > 0 ? 1 : -1);
            e.Handled = true;
        };
        ToolTip.SetTip(stepper, "Pitch, in semitones (−12 to +12). Click ‹ / › or scroll.");
        Next(stepper);

        var mute = new CheckBox { IsChecked = audio.Mute, MinHeight = 20, MinWidth = 0, Padding = new Thickness(0) };
        mute.IsCheckedChanged += (_, _) => MuteChanged?.Invoke(Character, mute.IsChecked == true);
        ToolTip.SetTip(mute, "Mute: silence this character's client, focused or not.");
        Next(mute);
    }

    /// <summary>One small square per effect: filled in its color when on, an outline when off. Click to switch.</summary>
    private void AddCombat(CombatRow combat)
    {
        var squares = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        foreach (var (effect, color, startOn) in combat.Effects)
        {
            bool on = startOn;
            var sq = new Border
            {
                Width = 14,
                Height = 14,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1.5),
                BorderBrush = new SolidColorBrush(color),
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            void Draw()
            {
                sq.Background = on ? new SolidColorBrush(color) : Brushes.Transparent;
                var name = LandMark.Combat.CombatEffects.Name(effect);
                ToolTip.SetTip(sq, $"{name}: {(on ? "on" : "off")} (click to turn {(on ? "off" : "on")})");
            }
            Draw();
            sq.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(sq).Properties.IsLeftButtonPressed) return;
                e.Handled = true;
                on = !on;
                Draw();
                CombatChanged?.Invoke(Character, effect, on);
            };
            squares.Children.Add(sq);
        }
        Next(squares);
    }

    private static Button MakeArrow(string glyph, Action click)
    {
        var b = new Button
        {
            Content = glyph,
            Width = 18,
            MinWidth = 0,
            Height = 20,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            BorderThickness = new Thickness(0),
            FontSize = Palette.FontSize,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        b.Click += (_, _) => click();
        return b;
    }

    private static MenuItem MenuItem(string header, Action click, bool enabled = true)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        item.Click += (_, _) => click();
        return item;
    }

    private Button MakeButton(string text, string action)
    {
        var b = new Button { Content = text, Padding = new Thickness(10, 3), FontSize = Palette.FontSize };
        b.Click += (_, _) => ActionRequested?.Invoke(Character, action);
        return b;
    }
}
