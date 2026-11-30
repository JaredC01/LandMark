using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LandMark.Controls;

namespace LandMark;

/// <summary>
/// Settings › Characters: every character LandMark has seen, each with a nickname and a Use nickname checkbox.
/// While a nickname is in use it replaces the character's name everywhere LandMark shows it outside the character
/// list (the list shows both). One nickname per character, the same in every layout.
/// </summary>
internal sealed partial class MainWindow
{
    private const int CharactersSection = 2;
    private readonly StackPanel _characterRows = new();
    private readonly Dictionary<string, TextBox> _nickBoxes = new(StringComparer.OrdinalIgnoreCase);

    private Control BuildCharacterSettings()
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Muted("Every character LandMark has seen. While Use nickname is ticked, the nickname replaces the character's name everywhere LandMark shows it, for example while recording."));
        panel.Children.Add(Muted("EVE's own window titles still show the character's name; LandMark can't change those."));
        panel.Children.Add(_characterRows);
        return panel;
    }

    /// <summary>Opens Settings › Characters with one character's nickname field selected (right-click › Nickname…).</summary>
    public void ShowNickname(string character)
    {
        ShowSettings(CharactersSection);
        if (!_nickBoxes.TryGetValue(character, out var box)) return;
        Dispatcher.UIThread.Post(() =>
        {
            box.Focus();
            box.SelectAll();
            box.BringIntoView();
        }, DispatcherPriority.Background);
    }

    /// <summary>Rebuilds the list (when the section is shown, and when characters come or go while it isn't being edited).</summary>
    private void RefreshCharacterSettings()
    {
        if (_nickBoxes.Values.Any(b => b.IsFocused)) return;
        _characterRows.Children.Clear();
        _nickBoxes.Clear();
        var s = _store.Settings;

        Grid Row()
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("230,210,Auto"), MinHeight = 32 };
            return g;
        }
        void Put(Grid g, Control c, int col)
        {
            c.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(c, col);
            g.Children.Add(c);
        }

        var header = Row();
        header.MinHeight = 24;
        Put(header, Muted("Character"), 0);
        Put(header, Muted("Nickname"), 1);
        Put(header, Muted("Use nickname"), 2);
        _characterRows.Children.Add(new Border { BorderBrush = Palette.Border, BorderThickness = new Thickness(0, 0, 0, 1), Child = header });

        var names = s.Characters.OrderBy(n => n, NaturalNameComparer.Instance).ToList();
        if (names.Count == 0)
        {
            _characterRows.Children.Add(Muted("Characters appear here after they log in."));
            return;
        }
        foreach (var name in names)
        {
            var row = Row();
            bool running = _engine.ClientFor(name) != null;
            var who = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            who.Children.Add(new Avalonia.Controls.Shapes.Ellipse
            {
                Width = 7, Height = 7,
                Fill = running ? Palette.SuccessDot : Palette.Muted,
                VerticalAlignment = VerticalAlignment.Center,
            });
            who.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 210 });
            Put(row, who, 0);

            s.Nicknames.TryGetValue(name, out var nick);
            var box = new TextBox { Text = nick?.Name ?? "", PlaceholderText = "No nickname", Width = 190, MaxLength = 32, HorizontalAlignment = HorizontalAlignment.Left };
            string character = name;
            box.TextChanged += (_, _) => SetNickname(character, box.Text, null);
            Put(row, box, 1);
            _nickBoxes[name] = box;

            var use = new CheckBox { IsChecked = nick?.Use == true };
            ToolTip.SetTip(use, "Show the nickname instead of the character's name.");
            use.IsCheckedChanged += (_, _) => SetNickname(character, null, use.IsChecked == true);
            Put(row, use, 2);

            _characterRows.Children.Add(new Border { BorderBrush = Palette.Border, BorderThickness = new Thickness(0, 0, 0, 1), Child = row });
        }
    }

    /// <summary>Saves a nickname change (text, Use, or both) and updates every place that shows names.</summary>
    private void SetNickname(string character, string? text, bool? use)
    {
        var s = _store.Settings;
        if (!s.Nicknames.TryGetValue(character, out var nick))
        {
            nick = new CharacterNickname();
            s.Nicknames[character] = nick;
        }
        string before = s.DisplayName(character);
        if (text != null) nick.Name = text.Trim();
        if (use != null) nick.Use = use.Value;
        if (nick.Name.Length == 0 && !nick.Use) s.Nicknames.Remove(character);
        _store.Save();
        if (s.DisplayName(character) != before) _app.DisplayNamesChanged();
    }
}
