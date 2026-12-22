using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using LandMark.Controls;
using LandMark.Platform;

namespace LandMark;

/// <summary>
/// Settings › Client Audio, and the Client Audio box under the character list. Background Clients (Standard ·
/// Quieter · Muted), then Balance and Pitch, each Off · By Monitor · Per Character · Per Layout with a note for the
/// one picked, then the monitor preview while either is on By Monitor.
/// </summary>
internal sealed partial class MainWindow
{
    private const int AudioSection = 3;

    private static readonly string[] AudioModeNames = { "Off", "By Monitor", "Per Character", "Per Layout" };
    private static readonly string[] AudioModeTips =
    {
        "Not used. Saved values are kept for when you switch back.",
        "Follows the monitor each client is on. Moving a window changes it.",
        "One value per character, the same in every layout. Set in Settings › Characters.",
        "One value per character in each layout. Set in the character list.",
    };

    private readonly CheckBox _audioOn = new() { Content = "Route EVE client audio through LandMark" };
    private readonly TextBlock _audioNote = new();
    private readonly StackPanel _audioSetup = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly StackPanel _audioOptions = new() { Spacing = 7 };
    private readonly TextBlock _audioStatus = new();
    private readonly ComboBox _audioOutput = new() { MinWidth = 260 };
    private readonly Segmented _audioBackground = new()
    {
        Items = new[] { "Standard", "Quieter", "Muted" },
        Weights = new double[] { 1, 1, 1.2 },
        Width = 270,
        MutedIndex = 2,
        Tips = new[]
        {
            "Background clients play at the same volume as the focused client.",
            "Background clients play quieter by the amount on the slider.",
            "Background clients are silent. Only the focused client plays.",
        },
    };
    private readonly Slider _audioDb = new() { Minimum = -30, Maximum = -1, Width = 140, TickFrequency = 1, IsSnapToTickEnabled = true };
    private readonly TextBlock _audioDbText = new() { Width = 48 };
    private readonly StackPanel _audioBackgroundNote = new() { Spacing = 3 };
    private readonly Segmented _audioBalance = new() { Items = AudioModeNames, Tips = AudioModeTips, Width = 400 };
    private readonly StackPanel _audioBalanceNote = new() { Spacing = 3 };
    private readonly Segmented _audioPitch = new() { Items = AudioModeNames, Tips = AudioModeTips, Width = 400 };
    private readonly StackPanel _audioPitchNote = new() { Spacing = 3 };
    private readonly AudioMonitorMap _audioMap = new();
    private readonly Border _audioWarning = new();
    private readonly TextBlock _audioWarningText = new();
    private readonly TextBlock _audioOutputNote = new();
    private List<AudioDevice> _audioDevices = new();
    private bool _audioUpdating;
    private string _audioNotesKey = "";

    /// <summary>Width of the labels (Background Clients, Balance, Pitch); narrower than other pages so every row fits the smallest window.</summary>
    private const double AudioLabelWidth = 160;

    /// <summary>Left edge of the notes and the monitor preview: under the controls, past the labels.</summary>
    private const double AudioNoteIndent = 28 + AudioLabelWidth + 10;

    private Control BuildAudioSettings()
    {
        Control Indented(params Control[] items)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(28, 0, 0, 0) };
            foreach (var c in items) { c.VerticalAlignment = VerticalAlignment.Center; p.Children.Add(c); }
            return p;
        }
        TextBlock Lbl(string text) => new() { Text = text, Width = AudioLabelWidth, VerticalAlignment = VerticalAlignment.Center };

        _audioOn.IsCheckedChanged += (_, _) =>
        {
            if (_audioUpdating) return;
            var why = _app.Audio.SetEnabled(_audioOn.IsChecked == true);
            if (why != null) SetNote($"Client audio couldn't start: {why}");
            else SetNote(_audioOn.IsChecked == true
                ? "Client audio is on. EVE clients now play through LandMark."
                : "Client audio is off. EVE clients play on your default output again.");
            RefreshAll();
        };
        _audioNote.Foreground = Palette.Muted;
        _audioNote.FontSize = Palette.FontSize - 1;
        _audioNote.TextWrapping = TextWrapping.Wrap;
        _audioNote.Margin = new Thickness(28, 0, 0, 0);

        _audioSetup.Margin = new Thickness(28, 2, 0, 0);
        _audioSetup.Children.Add(MakeButton("Get VB-Cable…", () => _ = OpenLinkAsync("https://vb-audio.com/Cable/")));
        _audioSetup.Children.Add(MakeButton("Check Again", RefreshAll));

        _audioStatus.VerticalAlignment = VerticalAlignment.Center;
        _audioOutput.SelectionChanged += (_, _) =>
        {
            if (_audioUpdating || _audioOutput.SelectedIndex < 0 || _audioOutput.SelectedIndex > _audioDevices.Count) return;
            string? id = _audioOutput.SelectedIndex == 0 ? null : _audioDevices[_audioOutput.SelectedIndex - 1].Id;
            _app.Audio.SetOutput(id);
        };

        _audioBackground.Changed += i =>
        {
            _store.Settings.BackgroundAudio = (BackgroundAudio)i;
            _app.Audio.Apply(); // raises Changed, which refreshes the window
        };
        _audioDb.ValueChanged += (_, _) =>
        {
            if (_audioUpdating) return;
            _store.Settings.AudioQuieterDb = Math.Round(_audioDb.Value);
            _app.Audio.Apply();
        };
        _audioDbText.Foreground = Palette.AccentText;
        _audioBalance.Changed += i =>
        {
            _store.Settings.BalanceMode = (AudioMode)i;
            _app.Audio.Apply();
        };
        _audioPitch.Changed += i =>
        {
            _store.Settings.PitchMode = (AudioMode)i;
            _app.Audio.Apply();
        };
        _audioMap.PitchChanged += (id, p) => _app.Audio.SetMonitorPitch(id, p);
        _audioMap.Margin = new Thickness(AudioNoteIndent, 0, 0, 4);
        foreach (var note in new[] { _audioBackgroundNote, _audioBalanceNote, _audioPitchNote })
        {
            note.Margin = new Thickness(AudioNoteIndent, 0, 0, 6);
            note.MaxWidth = AudioNoteIndent + 640;
        }

        _audioWarningText.Foreground = Palette.WarnText;
        _audioWarningText.TextWrapping = TextWrapping.Wrap;
        _audioWarningText.VerticalAlignment = VerticalAlignment.Center;
        var warnGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        warnGrid.Children.Add(_audioWarningText);
        var reroute = MakeButton(OperatingSystem.IsWindows() ? "Send EVE to VB-Cable Again" : "Send EVE Through LandMark Again", () => { _app.Audio.Reroute(); RefreshAll(); });
        Grid.SetColumn(reroute, 1);
        warnGrid.Children.Add(reroute);
        _audioWarning.Child = warnGrid;
        _audioWarning.Background = Palette.WarnFill;
        _audioWarning.BorderBrush = Palette.WarnBorder;
        _audioWarning.BorderThickness = new Thickness(1);
        _audioWarning.CornerRadius = new CornerRadius(6);
        _audioWarning.Padding = new Thickness(8, 4, 4, 4);
        _audioWarning.Margin = new Thickness(28, 0, 0, 0);

        // The dropdown gets what's left of the row, so a long device name is trimmed with "…" and never
        // pushes the arrow past the page's edge.
        var outputRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10, Margin = new Thickness(28, 0, 0, 0) };
        _audioStatus.VerticalAlignment = VerticalAlignment.Center;
        _audioOutput.VerticalAlignment = VerticalAlignment.Center;
        _audioOutput.HorizontalAlignment = HorizontalAlignment.Left;
        _audioOutput.ItemTemplate = new FuncDataTemplate<string>((name, _) =>
        {
            var text = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(text, name);
            return text;
        });
        Grid.SetColumn(_audioOutput, 1);
        outputRow.Children.Add(_audioStatus);
        outputRow.Children.Add(_audioOutput);
        _audioOptions.Children.Add(outputRow);
        _audioOutputNote.FontSize = Palette.FontSize - 1;
        _audioOutputNote.TextWrapping = TextWrapping.Wrap;
        _audioOutputNote.Margin = new Thickness(28, 0, 0, 0);
        _audioOptions.Children.Add(_audioOutputNote);
        _audioOptions.Children.Add(Indented(Lbl("Background Clients"), _audioBackground, _audioDb, _audioDbText));
        _audioOptions.Children.Add(_audioBackgroundNote);
        _audioOptions.Children.Add(Indented(Lbl("Balance"), _audioBalance));
        _audioOptions.Children.Add(_audioBalanceNote);
        _audioOptions.Children.Add(Indented(Lbl("Pitch"), _audioPitch));
        _audioOptions.Children.Add(_audioPitchNote);
        _audioOptions.Children.Add(_audioMap);
        _audioOptions.Children.Add(_audioWarning);

        RefreshAudio();
        return new StackPanel
        {
            Spacing = 4,
            Children = { _audioOn, _audioNote, _audioSetup, _audioOptions },
        };
    }

    /// <summary>Brings the client audio rows in Settings up to date (status, setup, modes, notes, monitors, warnings).</summary>
    private void RefreshAudio()
    {
        var audio = _app.Audio;
        var s = _store.Settings;
        _audioUpdating = true;
        try
        {
            var setup = audio.Setup;
            bool running = audio.Running;
            _audioOn.IsChecked = running;
            _audioOn.IsEnabled = running || setup is AudioSetup.Ready or AudioSetup.NeedsPermission;
            _audioNote.Text = setup switch
            {
                AudioSetup.NeedsCable => "Needs VB-Cable, a free virtual audio cable that only EVE will use. Install it (restart Windows if asked), then click Check again.",
                AudioSetup.NeedsPermission => "Turning this on asks for System Audio Recording permission. No extra software is needed.",
                AudioSetup.NotSupported => "Client audio isn't available in this build yet.",
                _ => running ? "" : audio.StartError is { } err
                    ? $"Client audio is on but couldn't start: {err}"
                    : $"Per-client balance and pitch, and quieter or muted background clients. {audio.SetupNote}".TrimEnd(),
            };
            _audioNote.IsVisible = _audioNote.Text.Length > 0;
            _audioSetup.IsVisible = setup == AudioSetup.NeedsCable && !running;
            _audioOptions.IsVisible = running;
            RefreshAudioInfo();
            if (!running) return;

            int n = audio.ClientCount;
            _audioStatus.Text = $"● {n} client{(n == 1 ? "" : "s")} through {(OperatingSystem.IsWindows() ? "VB-Cable" : "LandMark")} · play on";
            _audioStatus.Foreground = audio.Playing ? Palette.SuccessDot : Palette.WarnText;
            _audioDevices = audio.OutputDevices().ToList();
            var items = new List<string> { $"Default output ({audio.DefaultOutputName()})" };
            items.AddRange(_audioDevices.Select(d => d.Name));
            // A chosen device that isn't connected stays selected, shown as such (selecting it again changes nothing).
            bool missing = s.AudioOutputDevice != null && _audioDevices.All(d => d.Id != s.AudioOutputDevice);
            if (missing) items.Add($"{audio.ChosenOutputName} (not connected)");
            _audioOutput.ItemsSource = items;
            int sel = s.AudioOutputDevice == null ? 0 : missing ? items.Count - 1 : _audioDevices.FindIndex(d => d.Id == s.AudioOutputDevice) + 1;
            _audioOutput.SelectedIndex = Math.Max(0, sel);
            _audioOutputNote.Text = audio.OutputNote ?? "";
            _audioOutputNote.Foreground = audio.Playing ? Palette.Muted : Palette.WarnText;
            _audioOutputNote.IsVisible = audio.OutputNote != null;

            _audioBackground.SelectedIndex = (int)s.BackgroundAudio;
            bool quieter = s.BackgroundAudio == BackgroundAudio.Quieter;
            _audioDb.IsVisible = _audioDbText.IsVisible = quieter;
            _audioDb.Value = s.AudioQuieterDb;
            _audioDbText.Text = DbText(s.AudioQuieterDb);
            _audioBalance.SelectedIndex = (int)s.BalanceMode;
            _audioPitch.SelectedIndex = (int)s.PitchMode;
            RefreshAudioNotes();

            bool earMap = s.BalanceMode == AudioMode.ByMonitor, pitchMap = s.PitchMode == AudioMode.ByMonitor;
            _audioMap.IsVisible = earMap || pitchMap;
            if (_audioMap.IsVisible)
                _audioMap.Update(_engine.Monitors, earMap, pitchMap, audio.SideOf, audio.MonitorPitch);

            _audioWarning.IsVisible = audio.Warning != null;
            _audioWarningText.Text = audio.Warning ?? "";
        }
        finally { _audioUpdating = false; }
    }

    private static string DbText(double db) => $"{db:0} dB".Replace("-", "−");

    /// <summary>The notes under Background Clients, Balance and Pitch, rebuilt only when what they say changes.</summary>
    private void RefreshAudioNotes()
    {
        var s = _store.Settings;
        string key = $"{s.BackgroundAudio}|{s.AudioQuieterDb}|{s.BalanceMode}|{s.PitchMode}";
        if (key == _audioNotesKey) return;
        _audioNotesKey = key;

        string db = DbText(s.AudioQuieterDb).Replace("−", "");
        FillNote(_audioBackgroundNote,
            Small(s.BackgroundAudio switch
            {
                BackgroundAudio.Quieter => $"Every client but the focused one plays {db} quieter.",
                BackgroundAudio.Muted => "Every client but the focused one is silent.",
                _ => "Every client plays at the same volume.",
            }),
            Small("The focused client is the EVE client you were in last, and always plays at full volume."));

        Control CharactersLink(string what) => SmallPieces(Small($"Each character has one {what} for every layout. Set it in "),
            SmallLink("Settings › Characters", () => ShowSettings(CharactersSection), "Opens Settings › Characters."), Small("."));
        FillNote(_audioBalanceNote, s.BalanceMode switch
        {
            AudioMode.ByMonitor => [
                Small("Each client is heard on its monitor's side: the leftmost monitors in the left ear, the rightmost in the right, any between in both."),
                Small("Moving a window moves its sound. The monitors below show each one's ear.")],
            AudioMode.PerCharacter => [CharactersLink("balance")],
            AudioMode.PerLayout => [Small("Each layout has its own balance for each character. Set it in the character list on the layout page.")],
            _ => [Small("Every client plays in both ears.")],
        });
        FillNote(_audioPitchNote, s.PitchMode switch
        {
            AudioMode.ByMonitor => [
                Small("Each client takes the pitch of the monitor it's on. Set each monitor's pitch below; it's the same in every layout."),
                Small("Moving a window changes its pitch. Clients stacked on one monitor share it.")],
            AudioMode.PerCharacter => [CharactersLink("pitch")],
            AudioMode.PerLayout => [Small("Each layout has its own pitch for each character. Set it in the character list on the layout page.")],
            _ => [Small("Every client plays at its normal pitch.")],
        });
    }

    /// <summary>Fills a note with dot points (smaller muted text, each wrapping under itself).</summary>
    private static void FillNote(StackPanel note, params Control[] lines)
    {
        note.Children.Clear();
        foreach (var line in lines)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("11,*") };
            g.Children.Add(new TextBlock { Text = "•", Foreground = Palette.Muted, FontSize = Palette.FontSize - 1 });
            Grid.SetColumn(line, 1);
            g.Children.Add(line);
            note.Children.Add(g);
        }
    }

    private static TextBlock Small(string text) => new()
    {
        Text = text,
        Foreground = Palette.Muted,
        FontSize = Palette.FontSize - 1,
        TextWrapping = TextWrapping.Wrap,
    };

    private static TextBlock SmallLink(string text, Action click, string tip)
    {
        var link = Link(text, click, tip);
        link.FontSize = Palette.FontSize - 1;
        return link;
    }

    /// <summary>Plain text and links side by side, in the notes' smaller size.</summary>
    private static WrapPanel SmallPieces(params TextBlock[] pieces)
    {
        foreach (var p in pieces) p.TextWrapping = TextWrapping.NoWrap;
        return Pieces(pieces);
    }

    // ───────────────────────────── Client Audio box (layout page) ─────────────────────────────

    private Border _audioInfo = new();
    private readonly ContentControl _audioInfoBalance = new(), _audioInfoPitch = new();
    private string _audioInfoKey = "";

    /// <summary>The Client Audio box under the character list: where Balance and Pitch are set now, and what the speakers do.</summary>
    private Border BuildAudioInfo() => _audioInfo = InfoBox("Client Audio",
        Bullet(_audioInfoBalance),
        Bullet(_audioInfoPitch),
        Bullet("Audio: click a speaker to mute or unmute that character's client. Muting applies in every layout."));

    private void RefreshAudioInfo()
    {
        var s = _store.Settings;
        _audioInfo.IsVisible = _app.Audio.Running;
        string key = $"{s.BalanceMode}|{s.PitchMode}";
        if (key == _audioInfoKey) return;
        _audioInfoKey = key;
        Control Line(string label, AudioMode mode)
        {
            TextBlock AudioLink(string text = "Client Audio settings") =>
                Link(text, () => ShowSettings(AudioSection), "Opens Settings › Client Audio.");
            return mode switch
            {
                AudioMode.ByMonitor => Pieces(Plain(label == "Pitch"
                        ? $"{label}: By Monitor. Each client takes its monitor's pitch; see "
                        : $"{label}: By Monitor. Each client is heard on its monitor's side; see "), AudioLink(), Plain(".")),
                AudioMode.PerCharacter => Pieces(Plain($"{label}: Per Character. Set it in "),
                    Link("Settings › Characters", () => ShowSettings(CharactersSection), "Opens Settings › Characters."),
                    Plain("; it's the same in every layout.")),
                AudioMode.PerLayout => Pieces(Plain($"{label}: Per Layout. Set it in the list above; each layout keeps its own.")),
                _ => Pieces(Plain($"{label}: Off. Change it in "), AudioLink(), Plain(".")),
            };
        }
        _audioInfoBalance.Content = Line("Balance", s.BalanceMode);
        _audioInfoPitch.Content = Line("Pitch", s.PitchMode);
    }
}
