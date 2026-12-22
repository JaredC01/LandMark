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
/// list (the list shows both). One nickname per character, the same in every layout. While client audio is on and
/// Balance or Pitch is on Per Character, that setting gets a column here too (the same value in every layout).
/// </summary>
internal sealed partial class MainWindow
{
    private const int CharactersSection = 2;
    private readonly StackPanel _characterRows = new();
    private readonly Dictionary<string, TextBox> _nickBoxes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ContentControl _characterAudioLine = new();
    private string _characterRowsKey = "";

    private Control BuildCharacterSettings()
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Muted("Every character LandMark has seen. While Use Nickname is ticked, the nickname replaces the character's name everywhere LandMark shows it, for example while recording."));
        panel.Children.Add(Muted("EVE's own window titles still show the character's name; LandMark can't change those."));
        panel.Children.Add(_characterAudioLine);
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

    /// <summary>
    /// Rebuilds the list when the section is shown, and when characters, who's running or the audio columns change
    /// while it isn't being edited (never just because a value changed, so a control isn't swapped out under the pointer).
    /// </summary>
    private void RefreshCharacterSettings(bool force = false)
    {
        if (_nickBoxes.Values.Any(b => b.IsFocused)) return;
        var s = _store.Settings;
        bool audio = _app.Audio.Running;
        bool showBal = audio && s.BalanceMode == AudioMode.PerCharacter, showPitch = audio && s.PitchMode == AudioMode.PerCharacter;
        var names = s.Characters.OrderBy(n => n, NaturalNameComparer.Instance).ToList();
        string key = $"{showBal}|{showPitch}|" + string.Join(";", names.Select(n => $"{n}:{_engine.ClientFor(n) != null}"));
        if (!force && key == _characterRowsKey) return;
        _characterRowsKey = key;
        _characterRows.Children.Clear();
        _nickBoxes.Clear();

        _characterAudioLine.IsVisible = showBal || showPitch;
        _characterAudioLine.Content = !(showBal || showPitch) ? null : Pieces(
            Plain(showBal && showPitch ? "Balance and Pitch are set here because they're on Per Character in "
                : $"{(showBal ? "Balance" : "Pitch")} is set here because it's on Per Character in "),
            Link("Settings › Client Audio", () => ShowSettings(AudioSection), "Opens Settings › Client Audio."),
            Plain(". The same value applies in every layout."));

        // Character · Nickname · Use Nickname · [Balance] · [Pitch]; every heading but Character centered over its column.
        // All five take 700 px (SettingsMinWidth); a narrower Settings page scrolls sideways.
        string cols = "200,200,100" + (showBal ? ",100" : "") + (showPitch ? ",100" : "");
        Grid Row() => new() { ColumnDefinitions = new ColumnDefinitions(cols), MinHeight = 32 };
        void Put(Grid g, Control c, int col)
        {
            c.VerticalAlignment = VerticalAlignment.Center;
            if (col > 0) c.HorizontalAlignment = HorizontalAlignment.Center;
            Grid.SetColumn(c, col);
            g.Children.Add(c);
        }

        var header = Row();
        header.MinHeight = 24;
        Put(header, Muted("Character"), 0);
        Put(header, Muted("Nickname"), 1);
        Put(header, Muted("Use Nickname"), 2);
        if (showBal)
        {
            var b = Muted("Balance");
            ToolTip.SetTip(b, "Which ear: L (Left Ear), C (Both Ears) or R (Right Ear). The same in every layout.");
            Put(header, b, 3);
        }
        if (showPitch)
        {
            var p = Muted("Pitch");
            ToolTip.SetTip(p, "Pitch, in semitones (−12 to +12). The same in every layout.");
            Put(header, p, showBal ? 4 : 3);
        }
        _characterRows.Children.Add(new Border { BorderBrush = Palette.Border, BorderThickness = new Thickness(0, 0, 0, 1), Child = header });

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
            who.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 185 });
            Put(row, who, 0);

            s.Nicknames.TryGetValue(name, out var nick);
            var box = new TextBox { Text = nick?.Name ?? "", PlaceholderText = "No nickname", Width = 180, MaxLength = 32 };
            string character = name;
            box.TextChanged += (_, _) => SetNickname(character, box.Text, null);
            Put(row, box, 1);
            _nickBoxes[name] = box;

            var use = new CheckBox { IsChecked = nick?.Use == true };
            ToolTip.SetTip(use, "Show the nickname instead of the character's name.");
            use.IsCheckedChanged += (_, _) => SetNickname(character, null, use.IsChecked == true);
            Put(row, use, 2);

            if (showBal)
            {
                var side = new SideSwitch { Side = _app.Audio.For(name).Side };
                ToolTip.SetTip(side, "Which ear this character is heard in, in every layout.");
                side.Changed += v => { _app.Audio.For(character).Side = v; _app.Audio.Apply(); };
                Put(row, side, 3);
            }
            if (showPitch)
            {
                var stepper = new PitchStepper(_app.Audio.For(name).Pitch, "Pitch in every layout, in semitones (−12 to +12). Click ‹ / › or scroll.");
                stepper.Changed += p => { _app.Audio.For(character).Pitch = p; _app.Audio.Apply(); };
                Put(row, stepper, showBal ? 4 : 3);
            }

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
