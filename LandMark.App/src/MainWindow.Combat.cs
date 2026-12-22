using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using LandMark.Combat;
using LandMark.Controls;

namespace LandMark;

/// <summary>Settings › Combat Alerts.</summary>
internal sealed partial class MainWindow
{
    /// <summary>This page's label column is narrower than the other pages' so the color rows and their times fit.</summary>
    private const double CombatLabelWidth = 130;
    // Color row columns: picker, name, location, then the three "Clear the Alert After" columns.
    private const double PickerW = 56, NameW = 110, SpotW = 118, TimeW = 58, UntilW = 46;
    private static readonly string RowColumns = $"{PickerW},10,{NameW},10,{SpotW},16,{TimeW},8,{TimeW},8,{UntilW}";

    private readonly CheckBox _combatOn = new() { Content = "Flash a client's border when the game log shows it under attack" };
    private readonly TextBlock _combatStatus = new();
    private readonly StackPanel _combatColorRows = new() { Spacing = 4 };
    private readonly Dictionary<CombatEffect, ColorPicker> _combatPickers = new();
    private readonly Dictionary<CombatEffect, TextBlock> _combatHex = new();
    private readonly Dictionary<CombatEffect, CheckBox> _combatWatch = new();
    private readonly Dictionary<CombatEffect, Border> _combatSwatches = new();
    private readonly Dictionary<CombatEffect, ComboBox> _combatSpots = new();
    private readonly Dictionary<CombatEffect, Border> _combatRows = new();
    private readonly Dictionary<CombatEffect, (TextBox Focused, TextBox Background, CheckBox Until)> _combatTimes = new();
    private readonly CombatBorder _combatMap = new()
    {
        Width = 300, Height = 180, MapLabels = true, MapLabelSize = Palette.FontSize - 1, BorderPx = 10, CornerPx = 55,
    };
    private readonly StackPanel _combatCheck = new() { Spacing = 2 };
    private readonly ComboBox _combatFlash = new() { ItemsSource = new[] { "Off (steady)", "Slow", "Normal", "Fast" }, Width = 140 };
    private readonly Slider _combatWidth = new() { Minimum = 4, Maximum = 14, Width = 180, TickFrequency = 1, IsSnapToTickEnabled = true };
    private readonly TextBlock _combatWidthText = new() { Width = 48 };
    private readonly CheckBox _combatJumps = new() { Content = "Show when a stacked character changes systems" };
    private readonly CheckBox _combatJumpFrom = new() { Content = "Also show the system it jumped from" };
    private TextBox _combatJumpSeconds = null!;
    private readonly StackPanel _combatJumpOptions = new() { Spacing = 1, Margin = new Thickness(28, 10, 0, 0) };
    private bool _combatUpdating;

    private CombatAlertSettings CombatSettings => _store.Settings.CombatAlerts;

    private void SaveCombat()
    {
        _store.Save();
        _app.Overlays.Refresh();
        RefreshCombat();
        RebuildRows();
    }

    private Control BuildCombatSettings()
    {
        var s = CombatSettings;

        _combatOn.IsCheckedChanged += (_, _) =>
        {
            if (_combatUpdating) return;
            bool on = _combatOn.IsChecked == true;
            _app.Combat.SetEnabled(on);
            RebuildRows();
            SetNote(on ? "Combat alerts are on. Clients flash while the game log shows them under attack."
                       : "Combat alerts are off.");
            RefreshCombat();
        };
        ToolTip.SetTip(_combatOn, string.Join("\n", Words.AlertsOnTop.Select(l => "• " + l)));
        _combatStatus.Foreground = Palette.Muted;
        _combatStatus.FontSize = Palette.FontSize - 1;
        _combatStatus.TextWrapping = TextWrapping.Wrap;
        _combatStatus.Margin = new Thickness(28, 0, 0, 0);
        var test = MakeButton("Test on My Clients", () =>
        {
            _app.Combat.StartTest();
            SetNote("Testing: each effect shows on every open client for two seconds, then all of them together.");
        });
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        top.Children.Add(_combatOn);
        test.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(test, 1);
        top.Children.Add(test);

        // Watch For
        var watch = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var e in CombatEffects.All)
        {
            var effect = e;
            var cb = new CheckBox { IsChecked = s.Watches(e), Margin = new Thickness(0, 0, 14, 0), Content = Swatched(e, CombatEffects.Name(e)) };
            cb.IsCheckedChanged += (_, _) =>
            {
                if (_combatUpdating) return;
                CombatSettings.Watch[effect] = cb.IsChecked == true;
                SaveCombat();
            };
            _combatWatch[e] = cb;
            watch.Children.Add(cb);
        }

        // Colors: the layout preview centered on top, the notes and the "Clear the Alert After" heading, then one row
        // per effect, the reset buttons and the color check.
        _combatMap.ColorOf = e => Color.Parse(CombatSettings.ColorOf(e));
        _combatMap.RestOpacity = 1;
        _combatMap.CornerRadius = 6; // the colored edges follow the box's rounded corners
        _combatMap.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
        _combatMap.PointerPressed += (_, args) => ShowSpotMenu(_combatMap.SpotAt(args.GetPosition(_combatMap)));
        var mapBox = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#10131A")),
            CornerRadius = new CornerRadius(6),
            Child = _combatMap,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var mapNote = Muted("Point at a color to see where it shows. Click the preview to change what goes where.");
        mapNote.FontSize = Palette.FontSize - 1;
        mapNote.TextAlignment = TextAlignment.Center;
        mapNote.HorizontalAlignment = HorizontalAlignment.Center;
        var preview = new StackPanel { Spacing = 5, Margin = new Thickness(0, 0, 0, 12), Children = { mapBox, mapNote } };

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions(RowColumns), Margin = new Thickness(8, 0, 8, 6) };
        var notes = Dots(
            "Times count from the latest log line; a new line restarts it.",
            "Focused Client: the one you're in. Background Clients: all others.",
            "Until Focused: stays until you click into that client.",
            "A gate jump clears Warp Scramble and Warp Disruption.");
        notes.Margin = new Thickness(0, 0, 10, 0);
        notes.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumnSpan(notes, 6);
        head.Children.Add(notes);
        var heading = ClearAfterHeading();
        Grid.SetColumn(heading, 6);
        Grid.SetColumnSpan(heading, 5);
        head.Children.Add(heading);

        foreach (var e in CombatEffects.All) _combatColorRows.Children.Add(ColorRow(e));

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(MakeButton("Reset Colors", () =>
        {
            CombatSettings.Colors.Clear();
            SaveCombat();
            SetNote("Combat alert colors are back to their defaults.");
        }));
        buttons.Children.Add(MakeButton("Reset Locations", () =>
        {
            CombatSettings.Layout.Clear();
            SaveCombat();
            SetNote("Combat alert locations are back to their defaults.");
        }));
        buttons.Children.Add(MakeButton("Reset Times", () =>
        {
            CombatSettings.Timers.Clear();
            SaveCombat();
            SetNote("Combat alert times are back to their defaults.");
        }));
        _combatCheck.Margin = new Thickness(0, 8, 0, 0);

        var colors = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Children = { preview, head, _combatColorRows, buttons, _combatCheck },
        };

        var spare = Check("Let an effect fill edges nothing else is using", s.SpareEdges, on =>
        {
            if (_combatUpdating) return;
            CombatSettings.SpareEdges = on;
            SaveCombat();
        });
        var names = Check("Show the names of active effects along the top", s.ShowNames, on =>
        {
            if (_combatUpdating) return;
            CombatSettings.ShowNames = on;
            SaveCombat();
        });
        var glow = Check("Glow when it flashes", s.Glow, on =>
        {
            if (_combatUpdating) return;
            CombatSettings.Glow = on;
            SaveCombat();
        });

        _combatFlash.SelectedIndex = (int)s.Flash;
        _combatFlash.SelectionChanged += (_, _) =>
        {
            if (_combatUpdating || _combatFlash.SelectedIndex < 0) return;
            CombatSettings.Flash = (CombatFlash)_combatFlash.SelectedIndex;
            SaveCombat();
        };
        _combatWidth.Value = s.BorderWidth;
        _combatWidth.ValueChanged += (_, _) =>
        {
            if (_combatUpdating) return;
            CombatSettings.BorderWidth = (int)Math.Round(_combatWidth.Value);
            SaveCombat();
        };
        _combatWidthText.Foreground = Palette.AccentText;

        // Stacked Clients: a bubble when a character behind others in its stack changes systems.
        _combatJumps.IsChecked = s.StackJumps;
        _combatJumps.IsCheckedChanged += (_, _) =>
        {
            if (_combatUpdating) return;
            CombatSettings.StackJumps = _combatJumps.IsChecked == true;
            SaveCombat();
        };
        _combatJumpFrom.IsChecked = s.StackJumpFrom;
        _combatJumpFrom.IsCheckedChanged += (_, _) =>
        {
            if (_combatUpdating) return;
            CombatSettings.StackJumpFrom = _combatJumpFrom.IsChecked == true;
            SaveCombat();
        };
        _combatJumpSeconds = SecondsBox(3, 30, () => CombatSettings.StackJumpSeconds, v => CombatSettings.StackJumpSeconds = v);
        _combatJumpOptions.Children.Add(_combatJumpFrom);
        _combatJumpOptions.Children.Add(SubLine("“Jita → Perimeter” instead of “→ Perimeter”."));
        _combatJumpOptions.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
            Children =
            {
                new TextBlock { Text = "Show it for", VerticalAlignment = VerticalAlignment.Center },
                _combatJumpSeconds,
                new TextBlock { Text = "or until you bring that client forward", VerticalAlignment = VerticalAlignment.Center },
            },
        });

        RefreshCombat();
        return new StackPanel
        {
            Spacing = 14,
            Children =
            {
                new StackPanel { Spacing = 1, Children = { top, _combatStatus, OnTopNotes() } },
                TopCell("Watch For", watch),
                TopCell("Colors", colors),
                TopCell("Spare Edges", new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        spare,
                        Indented(Dots(
                            "On: a single effect lights the whole border, so it's easy to spot.",
                            "Off: each effect only uses its own edges, as shown in the layout preview.",
                            "Opposite edges share with each other: top with bottom, left with right.")),
                    },
                }),
                TopCell("Effect Names", new StackPanel { Spacing = 1, Children = { names, SubLine("Damage, Scram, Disruption, Jam, Neut/Nos, in that order.") } }),
                CombatCell("Flash", _combatFlash, glow),
                CombatCell("Border Width", _combatWidth, _combatWidthText),
                TopCell("Stacked Clients", new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        _combatJumps,
                        Indented(Dots(
                            "A white bubble on the stack names the character and its new system.",
                            "EVE's game log records gate jumps only, not warps, docking or undocking.")),
                        _combatJumpOptions,
                    },
                }),
            },
        };
    }

    /// <summary>A label at the top of a taller block, in this page's label column.</summary>
    private static Grid TopCell(string label, Control content)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions($"{CombatLabelWidth},*"), ColumnSpacing = 8 };
        g.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 0, 0) });
        Grid.SetColumn(content, 1);
        g.Children.Add(content);
        return g;
    }

    /// <summary>Like <see cref="Cell"/>, in this page's label column.</summary>
    private static StackPanel CombatCell(string label, params Control[] controls)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        p.Children.Add(new TextBlock { Text = label, Width = CombatLabelWidth, VerticalAlignment = VerticalAlignment.Center });
        foreach (var c in controls) { c.VerticalAlignment = VerticalAlignment.Center; p.Children.Add(c); }
        return p;
    }

    /// <summary>
    /// The points under the status line ("Reading the game logs of …"), after a small gap, lined up with it: what
    /// the logs don't show, then the always-on-top points for this system.
    /// </summary>
    private static Control OnTopNotes()
    {
        var dots = Dots(["Reads EVE's game logs. Webs, painters, damps and structures' warp scramblers aren't logged.", .. Words.AlertsOnTop]);
        dots.Margin = new Thickness(28, 6, 0, 0);
        return dots;
    }

    /// <summary>Muted lines, each after a dot, wrapping under its own text.</summary>
    private static StackPanel Dots(params string[] lines)
    {
        var p = new StackPanel { Spacing = 3 };
        foreach (var line in lines)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("11,*") };
            g.Children.Add(new TextBlock { Text = "•", Foreground = Palette.Muted, FontSize = Palette.FontSize - 1 });
            var text = new TextBlock { Text = line, Foreground = Palette.Muted, FontSize = Palette.FontSize - 1, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(text, 1);
            g.Children.Add(text);
            p.Children.Add(g);
        }
        return p;
    }

    /// <summary>Lines a block up with a checkbox's text.</summary>
    private static Control Indented(Control c)
    {
        c.Margin = new Thickness(28, 0, 0, 0);
        return c;
    }

    /// <summary>"Clear the Alert After" over the Focused Client / Background Clients / Until Focused columns.</summary>
    private static Control ClearAfterHeading()
    {
        TextBlock Th(string text) => new()
        {
            Text = text,
            Foreground = Palette.Muted,
            FontSize = Palette.FontSize - 1.5,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            LineHeight = (Palette.FontSize - 1.5) * 1.2,
        };
        var title = new Border
        {
            BorderBrush = Palette.Border,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 0, 0, 2),
            Margin = new Thickness(0, 0, 0, 3),
            Child = Th("Clear the Alert After"),
        };
        var cols = new Grid { ColumnDefinitions = new ColumnDefinitions($"{TimeW},8,{TimeW},8,{UntilW}") };
        var (f, b, u) = (Th("Focused\nClient"), Th("Background\nClients"), Th("Until\nFocused"));
        cols.Children.Add(f);
        // "Background" is wider than its box at the Mac's 13 pt font: let it use the gaps on both sides (still centered).
        Grid.SetColumn(b, 1);
        Grid.SetColumnSpan(b, 3);
        cols.Children.Add(b);
        Grid.SetColumn(u, 4);
        cols.Children.Add(u);
        return new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Children = { title, cols } };
    }

    /// <summary>
    /// A number box with "s" inside it, for whole seconds from <paramref name="min"/> to <paramref name="max"/>. Each
    /// valid number is saved as it's typed; leaving the box puts back the saved value if what's there isn't valid.
    /// </summary>
    private TextBox SecondsBox(int min, int max, Func<int> get, Action<int> set)
    {
        var box = new TextBox
        {
            Width = TimeW,
            MinWidth = 0,
            Padding = new Thickness(4, 5, 3, 5),
            Text = get().ToString(),
            HorizontalContentAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            InnerRightContent = new TextBlock { Text = "s", Foreground = Palette.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) },
        };
        ToolTip.SetTip(box, $"{min}–{max} seconds");
        box.TextChanged += (_, _) =>
        {
            if (_combatUpdating || !int.TryParse(box.Text, out var v) || v < min || v > max || v == get()) return;
            set(v);
            SaveCombat();
        };
        box.LostFocus += (_, _) => box.Text = get().ToString();
        return box;
    }

    private Control Swatched(CombatEffect e, string text)
    {
        var sw = new Border
        {
            Width = 11, Height = 11, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.Parse(CombatSettings.ColorOf(e))),
        };
        _combatSwatches[e] = sw;
        return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { sw, new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center } } };
    }

    private Control ColorRow(CombatEffect e)
    {
        var picker = new ColorPicker
        {
            Color = Color.Parse(CombatSettings.ColorOf(e)),
            IsAlphaVisible = false,
            IsAlphaEnabled = false,
            Width = PickerW,
            VerticalAlignment = VerticalAlignment.Center,
        };
        picker.ColorChanged += (_, args) =>
        {
            if (_combatUpdating) return;
            var c = args.NewColor;
            var hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            if (hex == CombatEffects.DefaultColor(e)) CombatSettings.Colors.Remove(e);
            else CombatSettings.Colors[e] = hex;
            SaveCombat();
        };
        _combatPickers[e] = picker;

        var hexText = new TextBlock { Foreground = Palette.Muted, FontFamily = new FontFamily("Consolas, Menlo, monospace"), FontSize = Palette.FontSize - 2 };
        _combatHex[e] = hexText;
        var label = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = CombatEffects.Name(e), TextTrimming = TextTrimming.CharacterEllipsis },
                hexText,
            },
        };
        var spot = new ComboBox
        {
            ItemsSource = Enum.GetValues<BorderSpot>().Select(CombatEffects.SpotName).ToList(),
            Width = SpotW,
            VerticalAlignment = VerticalAlignment.Center,
            SelectedIndex = (int)CombatSettings.Spots.SpotOf(e),
        };
        spot.SelectionChanged += (_, _) =>
        {
            if (_combatUpdating || spot.SelectedIndex < 0) return;
            MoveEffect(e, (BorderSpot)spot.SelectedIndex);
        };
        _combatSpots[e] = spot;

        var focused = SecondsBox(CombatTimer.FocusedMin, CombatTimer.FocusedMax,
            () => CombatSettings.TimerOf(e).Focused, v => CombatSettings.SetTimer(e, CombatSettings.TimerOf(e) with { Focused = v }));
        var background = SecondsBox(CombatTimer.BackgroundMin, CombatTimer.BackgroundMax,
            () => CombatSettings.TimerOf(e).Background, v => CombatSettings.SetTimer(e, CombatSettings.TimerOf(e) with { Background = v }));
        var until = new CheckBox { IsChecked = CombatSettings.TimerOf(e).UntilFocused, HorizontalAlignment = HorizontalAlignment.Center, MinWidth = 0, Padding = new Thickness(0) };
        ToolTip.SetTip(until, "Stays on background clients until you click into that client.");
        until.IsCheckedChanged += (_, _) =>
        {
            if (_combatUpdating) return;
            CombatSettings.SetTimer(e, CombatSettings.TimerOf(e) with { UntilFocused = until.IsChecked == true });
            SaveCombat();
        };
        _combatTimes[e] = (focused, background, until);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(RowColumns) };
        void Put(Control c, int col) { Grid.SetColumn(c, col); grid.Children.Add(c); }
        Put(picker, 0);
        Put(label, 2);
        Put(spot, 4);
        Put(focused, 6);
        Put(background, 8);
        Put(until, 10);
        var row = new Border
        {
            BorderBrush = Palette.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 4),
            Child = grid,
        };
        _combatRows[e] = row;
        row.PointerEntered += (_, _) => { row.BorderBrush = Palette.AccentBorder; _combatMap.Highlight = e; _combatMap.InvalidateVisual(); };
        row.PointerExited += (_, _) => { row.BorderBrush = Palette.Border; _combatMap.Highlight = null; _combatMap.InvalidateVisual(); };
        return row;
    }

    /// <summary>Puts an effect on a part of the border; the effect that was there swaps to the old part.</summary>
    private void MoveEffect(CombatEffect e, BorderSpot spot)
    {
        var layout = CombatSettings.Spots;
        var from = layout.SpotOf(e);
        if (from == spot) return;
        CombatSettings.Layout = layout.Move(e, spot, out var swapped).Moves();
        SaveCombat();
        SetNote($"{CombatEffects.Name(e)} now shows on the {CombatEffects.SpotName(spot).ToLowerInvariant()}. "
              + $"{CombatEffects.Name(swapped)} moved to the {CombatEffects.SpotName(from).ToLowerInvariant()}.");
        // Point out the other row that changed.
        if (_combatRows.TryGetValue(swapped, out var row))
        {
            row.BorderBrush = Palette.AccentBorder;
            Avalonia.Threading.DispatcherTimer.RunOnce(() => row.BorderBrush = Palette.Border, TimeSpan.FromMilliseconds(900));
        }
    }

    /// <summary>The menu shown when a part of the layout preview is clicked: which effect goes there.</summary>
    private void ShowSpotMenu(BorderSpot spot)
    {
        var layout = CombatSettings.Spots;
        var menu = new MenuFlyout { Placement = PlacementMode.Pointer };
        menu.Items.Add(new MenuItem { Header = $"{CombatEffects.SpotName(spot)} shows", IsEnabled = false });
        foreach (var e in CombatEffects.All)
        {
            var effect = e;
            var swatch = new Border
            {
                Width = 11, Height = 11, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Color.Parse(CombatSettings.ColorOf(e))),
            };
            var item = new MenuItem
            {
                Header = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 6,
                    Children = { swatch, new TextBlock { Text = CombatEffects.Name(e) + (layout.At(spot) == e ? "  ✓" : ""), VerticalAlignment = VerticalAlignment.Center } },
                },
            };
            item.Click += (_, _) => MoveEffect(effect, spot);
            menu.Items.Add(item);
        }
        menu.ShowAt(_combatMap, showAtPointer: true);
    }

    /// <summary>Brings Settings › Combat Alerts up to date (state, colors, times, check, status).</summary>
    private void RefreshCombat()
    {
        if (_app.Combat == null) return;
        var s = CombatSettings;
        _combatUpdating = true;
        try
        {
            // A box being typed in keeps what's typed (it may be on its way to a valid number).
            static void SetBox(TextBox box, int value) { if (!box.IsFocused) box.Text = value.ToString(); }

            _combatOn.IsChecked = s.Enabled;
            _combatStatus.Text = _app.Combat.Status;
            _combatStatus.IsVisible = _combatStatus.Text.Length > 0;
            foreach (var e in CombatEffects.All)
            {
                var hex = s.ColorOf(e);
                if (_combatPickers.TryGetValue(e, out var p) && p.Color != Color.Parse(hex)) p.Color = Color.Parse(hex);
                if (_combatHex.TryGetValue(e, out var t)) t.Text = hex;
                if (_combatWatch.TryGetValue(e, out var cb)) cb.IsChecked = s.Watches(e);
                if (_combatTimes.TryGetValue(e, out var times))
                {
                    var timer = s.TimerOf(e);
                    SetBox(times.Focused, timer.Focused);
                    SetBox(times.Background, timer.Background);
                    times.Until.IsChecked = timer.UntilFocused;
                    // Until focused grays out the Background time (kept for when it's turned off again).
                    times.Background.IsEnabled = !timer.UntilFocused;
                }
            }
            var layout = s.Spots;
            foreach (var (e, combo) in _combatSpots) combo.SelectedIndex = (int)layout.SpotOf(e);
            _combatMap.Layout = layout;
            _combatMap.Zones = BorderZones.All(layout);
            foreach (var (e, sw) in _combatSwatches)
                sw.Background = new SolidColorBrush(Color.Parse(s.ColorOf(e)));
            _combatFlash.SelectedIndex = (int)s.Flash;
            _combatWidth.Value = s.BorderWidth;
            _combatWidthText.Text = $"{s.BorderWidth} px";
            _combatJumps.IsChecked = s.StackJumps;
            _combatJumpFrom.IsChecked = s.StackJumpFrom;
            SetBox(_combatJumpSeconds, s.StackJumpSeconds);
            // The sub-options keep their own values while the main option is off, grayed out.
            _combatJumpOptions.IsEnabled = s.StackJumps;
            _combatJumpOptions.Opacity = s.StackJumps ? 1 : 0.45;
            _combatMap.InvalidateVisual();

            _combatCheck.Children.Clear();
            var problems = ColorCheck.Problems(CombatEffects.All.Select(e => (CombatEffects.Name(e), s.ColorOf(e))).ToList());
            if (problems.Count == 0)
                _combatCheck.Children.Add(new TextBlock { Text = "✓ All five are easy to tell apart, including for the common types of color blindness.", Foreground = Palette.ActiveText, FontSize = Palette.FontSize - 1, TextWrapping = TextWrapping.Wrap });
            foreach (var p in problems)
                _combatCheck.Children.Add(new TextBlock { Text = "⚠ " + p, Foreground = Palette.WarnText, FontSize = Palette.FontSize - 1, TextWrapping = TextWrapping.Wrap });
        }
        finally { _combatUpdating = false; }
    }
}
