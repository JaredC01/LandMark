using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using LandMark.Combat;
using LandMark.Controls;

namespace LandMark;

/// <summary>Settings › Combat alerts.</summary>
internal sealed partial class MainWindow
{
    private readonly CheckBox _combatOn = new() { Content = "Flash a client's border when the game log shows it under attack" };
    private readonly TextBlock _combatStatus = new();
    private readonly StackPanel _combatColorRows = new() { Spacing = 4 };
    private readonly Dictionary<CombatEffect, ColorPicker> _combatPickers = new();
    private readonly Dictionary<CombatEffect, TextBlock> _combatHex = new();
    private readonly Dictionary<CombatEffect, CheckBox> _combatWatch = new();
    private readonly Dictionary<CombatEffect, Border> _combatSwatches = new();
    private readonly Dictionary<CombatEffect, ComboBox> _combatSpots = new();
    private readonly Dictionary<CombatEffect, Border> _combatRows = new();
    private readonly CombatBorder _combatMap = new() { Width = 220, Height = 132, MapLabels = true, BorderPx = 7, CornerPx = 40 };
    private readonly StackPanel _combatCheck = new() { Spacing = 2 };
    private readonly ComboBox _combatFlash = new() { ItemsSource = new[] { "Off (steady)", "Slow", "Normal", "Fast" }, Width = 140 };
    private readonly Slider _combatWidth = new() { Minimum = 4, Maximum = 14, Width = 180, TickFrequency = 1, IsSnapToTickEnabled = true };
    private readonly TextBlock _combatWidthText = new() { Width = 48 };
    private readonly NumericUpDown _combatDamage = new() { Minimum = 5, Maximum = 30, Increment = 1, Width = 120, FormatString = "0" };
    private readonly CheckBox _combatJumps = new() { Content = "Show when a stacked character changes systems" };
    private readonly CheckBox _combatJumpFrom = new() { Content = "Also show the system it jumped from" };
    private readonly NumericUpDown _combatJumpSeconds = new() { Minimum = 3, Maximum = 30, Increment = 1, Width = 120, FormatString = "0" };
    private readonly StackPanel _combatJumpOptions = new() { Spacing = 4, Margin = new Thickness(28, 6, 0, 0) };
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
        _combatStatus.Foreground = Palette.Muted;
        _combatStatus.FontSize = Palette.FontSize - 1;
        _combatStatus.TextWrapping = TextWrapping.Wrap;
        _combatStatus.Margin = new Thickness(28, 0, 0, 0);

        // Watch for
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

        // Colors: one bordered row per effect, with the map of where each one shows beside them.
        foreach (var e in CombatEffects.All) _combatColorRows.Children.Add(ColorRow(e));
        _combatMap.ColorOf = e => Color.Parse(CombatSettings.ColorOf(e));
        _combatMap.RestOpacity = 1;
        _combatMap.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
        _combatMap.PointerPressed += (_, args) => ShowSpotMenu(_combatMap.SpotAt(args.GetPosition(_combatMap)));
        var mapBox = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#10131A")),
            CornerRadius = new CornerRadius(3),
            Child = _combatMap,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var mapNote = Muted("Point at a color to see where it shows.\nClick the map to change what goes where.");
        mapNote.FontSize = Palette.FontSize - 2;
        var map = new StackPanel { Spacing = 4, Children = { mapBox, mapNote } };
        var colorGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 14 };
        colorGrid.Children.Add(_combatColorRows);
        Grid.SetColumn(map, 1);
        colorGrid.Children.Add(map);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        buttons.Children.Add(MakeButton("Reset to defaults", () =>
        {
            CombatSettings.Colors.Clear();
            CombatSettings.Layout.Clear();
            SaveCombat();
            SetNote("Combat alert colors and layout are back to their defaults.");
        }));
        buttons.Children.Add(MakeButton("Reset layout only", () =>
        {
            CombatSettings.Layout.Clear();
            SaveCombat();
            SetNote("The combat alert layout is back to its default. Colors are unchanged.");
        }));
        buttons.Children.Add(MakeButton("Test on my clients", () =>
        {
            _app.Combat.StartTest();
            SetNote("Testing: each effect shows on every open client for two seconds, then all of them together.");
        }));

        var colors = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                colorGrid,
                buttons,
                SmallNote("Reset to defaults puts back both the colors and the layout."),
                SmallNote("Test runs each effect on every open client for two seconds, then all of them together, with names shown."),
                _combatCheck,
            },
        };

        var spare = Check("Let an effect fill edges nothing else is using", s.SpareEdges, on =>
        {
            if (_combatUpdating) return;
            CombatSettings.SpareEdges = on;
            SaveCombat();
        });
        var names = Check("Show the names of active effects", s.ShowNames, on =>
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
        _combatDamage.Value = s.DamageSeconds;
        _combatDamage.ValueChanged += (_, _) =>
        {
            if (_combatUpdating || _combatDamage.Value is not { } v) return;
            CombatSettings.DamageSeconds = (int)Math.Clamp(Math.Round(v), 5, 30);
            SaveCombat();
        };

        // Stacked clients: a bubble when a character behind others in its stack changes systems.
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
        _combatJumpSeconds.Value = s.StackJumpSeconds;
        _combatJumpSeconds.ValueChanged += (_, _) =>
        {
            if (_combatUpdating || _combatJumpSeconds.Value is not { } v) return;
            CombatSettings.StackJumpSeconds = (int)Math.Clamp(Math.Round(v), 3, 30);
            SaveCombat();
        };
        _combatJumpOptions.Children.Add(_combatJumpFrom);
        _combatJumpOptions.Children.Add(SubLine("“Jita → Perimeter” instead of “→ Perimeter”."));
        _combatJumpOptions.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
            Children =
            {
                new TextBlock { Text = "Show it for", VerticalAlignment = VerticalAlignment.Center },
                _combatJumpSeconds,
                new TextBlock { Text = "seconds, or until you bring that client forward", VerticalAlignment = VerticalAlignment.Center },
            },
        });

        RefreshCombat();
        return new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new StackPanel { Spacing = 1, Children = { _combatOn, SubLine("Reads EVE's game logs. Webs, painters, damps and structures' warp scramblers aren't logged."), _combatStatus } },
                TopCell("Watch for", watch),
                TopCell("Colors", colors),
                TopCell("Spare edges", new StackPanel
                {
                    Spacing = 1,
                    Children =
                    {
                        spare,
                        SubLine("On: a single effect lights the whole border, so it's easy to spot."),
                        SubLine("Off: each effect only uses its own edges, as shown in the map."),
                        SubLine("Opposite edges share with each other: top with bottom, left with right."),
                    },
                }),
                TopCell("Names along the top", new StackPanel { Spacing = 1, Children = { names, SubLine("Damage, Scram, Disruption, Jam, Neut/Nos, in that order.") } }),
                Cell("Flash", _combatFlash, glow),
                Cell("Border width", _combatWidth, _combatWidthText),
                TopCell("Damage clears after", new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _combatDamage, new TextBlock { Text = "seconds without a hit", VerticalAlignment = VerticalAlignment.Center } } },
                        SmallNote("Scram and Disruption clear when the character jumps or you click into that client."),
                        SmallNote("Neut, Nos and Jam clear when the module's cycle ends without being reapplied."),
                    },
                }),
                TopCell("Stacked clients", new StackPanel
                {
                    Spacing = 1,
                    Children =
                    {
                        _combatJumps,
                        SubLine("A white bubble on the stack names the character and its new system."),
                        SubLine("EVE's game log records gate jumps only, not warps, docking or undocking."),
                        _combatJumpOptions,
                    },
                }),
            },
        };
    }

    /// <summary>Like <see cref="Cell"/>, but the label sits at the top of a taller block.</summary>
    private static Grid TopCell(string label, Control content)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions($"{SettingLabelWidth},*"), ColumnSpacing = 8 };
        g.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 0, 0) });
        Grid.SetColumn(content, 1);
        g.Children.Add(content);
        return g;
    }

    private static TextBlock SmallNote(string text) => new()
    {
        Text = text,
        Foreground = Palette.Muted,
        FontSize = Palette.FontSize - 1,
        TextWrapping = TextWrapping.Wrap,
    };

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
            Width = 56,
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
                new TextBlock { Text = CombatEffects.Name(e) },
                hexText,
            },
        };
        var spot = new ComboBox
        {
            ItemsSource = Enum.GetValues<BorderSpot>().Select(CombatEffects.SpotName).ToList(),
            Width = 118,
            VerticalAlignment = VerticalAlignment.Center,
            SelectedIndex = (int)CombatSettings.Spots.SpotOf(e),
        };
        spot.SelectionChanged += (_, _) =>
        {
            if (_combatUpdating || spot.SelectedIndex < 0) return;
            MoveEffect(e, (BorderSpot)spot.SelectedIndex);
        };
        _combatSpots[e] = spot;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
        grid.Children.Add(picker);
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        Grid.SetColumn(spot, 2);
        grid.Children.Add(spot);
        var row = new Border
        {
            BorderBrush = Palette.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 4, 10, 4),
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

    /// <summary>The menu shown when a part of the map is clicked: which effect goes there.</summary>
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

    /// <summary>Brings Settings › Combat alerts up to date (state, colors, check, status).</summary>
    private void RefreshCombat()
    {
        if (_app.Combat == null) return;
        var s = CombatSettings;
        _combatUpdating = true;
        try
        {
            _combatOn.IsChecked = s.Enabled;
            _combatStatus.Text = _app.Combat.Status;
            _combatStatus.IsVisible = _combatStatus.Text.Length > 0;
            foreach (var e in CombatEffects.All)
            {
                var hex = s.ColorOf(e);
                if (_combatPickers.TryGetValue(e, out var p) && p.Color != Color.Parse(hex)) p.Color = Color.Parse(hex);
                if (_combatHex.TryGetValue(e, out var t)) t.Text = hex;
                if (_combatWatch.TryGetValue(e, out var cb)) cb.IsChecked = s.Watches(e);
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
            _combatDamage.Value = s.DamageSeconds;
            _combatJumps.IsChecked = s.StackJumps;
            _combatJumpFrom.IsChecked = s.StackJumpFrom;
            _combatJumpSeconds.Value = s.StackJumpSeconds;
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
