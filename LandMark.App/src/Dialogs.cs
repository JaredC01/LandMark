using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace LandMark;

/// <summary>LandMark's small windows: confirmations, Rename, New layout, and Close all clients.</summary>
internal static class Dialogs
{
    private static Window MakeWindow(string title) => new()
    {
        Title = title,
        SizeToContent = SizeToContent.WidthAndHeight,
        CanResize = false,
        ShowInTaskbar = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Background = Palette.WindowBack,
        FontSize = Palette.FontSize,
    };

    /// <summary>Shows a dialog over <paramref name="owner"/>, or on its own (centered, on top) when there's no window open.</summary>
    private static async Task ShowAsync(Window dialog, Window? owner)
    {
        if (owner is { IsVisible: true })
        {
            await dialog.ShowDialog(owner);
            return;
        }
        var done = new TaskCompletionSource();
        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.Topmost = true;
        dialog.ShowInTaskbar = true;
        dialog.Closed += (_, _) => done.TrySetResult();
        dialog.Show();
        dialog.Activate();
        await done.Task;
    }

    private static Button MakeButton(string text, bool isDefault = false, bool isCancel = false) => new()
    {
        Content = text,
        IsDefault = isDefault,
        IsCancel = isCancel,
        MinWidth = 80,
        HorizontalContentAlignment = HorizontalAlignment.Center,
        Padding = new Thickness(12, 4),
    };

    /// <summary>Buttons in the platform's order: Windows puts the main button first, macOS puts it last.</summary>
    private static StackPanel ButtonRow(Button main, Button cancel)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        if (PlatformFactory.IsMac) { row.Children.Add(cancel); row.Children.Add(main); }
        else { row.Children.Add(main); row.Children.Add(cancel); }
        return row;
    }

    private static TextBlock Text(string text, IBrush? brush = null, double maxWidth = 400) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        MaxWidth = maxWidth,
        Foreground = brush ?? Palette.Text,
    };

    // ───────────────────────────── Confirm ─────────────────────────────

    public static async Task<bool> ConfirmAsync(Window? owner, string message, string yes = "Yes", string no = "No")
    {
        bool result = false;
        var w = MakeWindow("LandMark");
        var ok = MakeButton(yes, isDefault: true);
        var cancel = MakeButton(no, isCancel: true);
        ok.Click += (_, _) => { result = true; w.Close(); };
        cancel.Click += (_, _) => w.Close();
        w.Content = new StackPanel { Margin = new Thickness(16), Children = { Text(message), ButtonRow(ok, cancel) } };
        await ShowAsync(w, owner);
        return result;
    }

    // ───────────────────────────── Rename ─────────────────────────────

    public static async Task<string?> PromptAsync(Window? owner, string title, string label, string initial)
    {
        string? result = null;
        var w = MakeWindow(title);
        var box = new TextBox { Text = initial, Width = 300, Margin = new Thickness(0, 4, 0, 0) };
        var ok = MakeButton("OK", isDefault: true);
        var cancel = MakeButton("Cancel", isCancel: true);
        ok.Click += (_, _) => { result = box.Text?.Trim(); w.Close(); };
        cancel.Click += (_, _) => w.Close();
        w.Content = new StackPanel { Margin = new Thickness(14), Children = { Text(label), box, ButtonRow(ok, cancel) } };
        w.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        await ShowAsync(w, owner);
        return result;
    }

    // ───────────────────────────── New layout ─────────────────────────────

    public static async Task<(string Name, Engine.LayoutStart Start)?> NewLayoutAsync(Window? owner, string sourceName, IEnumerable<string> existingNames, string suggestedName)
    {
        var existing = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);
        (string, Engine.LayoutStart)? result = null;
        var w = MakeWindow("New layout");

        var name = new TextBox { Text = suggestedName, Width = 380, Margin = new Thickness(0, 4, 0, 2) };
        var error = new TextBlock { Foreground = Palette.ErrorText, Margin = new Thickness(0, 0, 0, 8) };
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(Text("Name"));
        panel.Children.Add(name);
        panel.Children.Add(error);
        panel.Children.Add(Text("Start from"));

        RadioButton Choice(string text, string detail, bool isChecked)
        {
            var radio = new RadioButton { Content = text, GroupName = "start", IsChecked = isChecked, Margin = new Thickness(0, 6, 0, 0) };
            panel.Children.Add(radio);
            panel.Children.Add(new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, MaxWidth = 380, Foreground = Palette.Muted, Margin = new Thickness(26, 0, 0, 0) });
            return radio;
        }

        var copy = Choice($"Copy of \"{sourceName}\"", $"Uses the spots saved in \"{sourceName}\".", true);
        var current = Choice("Current EVE client positions",
            $"Saves where each running EVE client is on screen right now, not the spots saved in \"{sourceName}\". " +
            $"Characters that aren't running keep their spots from \"{sourceName}\".", false);
        var empty = Choice("Empty", "No spots yet. You drag characters onto monitors yourself.", false);

        var create = MakeButton("Create", isDefault: true);
        var cancel = MakeButton("Cancel", isCancel: true);
        panel.Children.Add(ButtonRow(create, cancel));
        w.Content = panel;

        name.TextChanged += (_, _) => error.Text = "";
        create.Click += (_, _) =>
        {
            var n = name.Text?.Trim() ?? "";
            if (n.Length == 0) { error.Text = "Enter a name."; return; }
            if (existing.Contains(n)) { error.Text = "A layout with that name already exists."; return; }
            var start = current.IsChecked == true ? Engine.LayoutStart.CurrentPositions
                : empty.IsChecked == true ? Engine.LayoutStart.Empty : Engine.LayoutStart.Copy;
            result = (n, start);
            w.Close();
        };
        cancel.Click += (_, _) => w.Close();
        w.Opened += (_, _) => { name.Focus(); name.SelectAll(); };
        await ShowAsync(w, owner);
        return result;
    }

    // ───────────────────────────── Close all clients ─────────────────────────────

    /// <summary>The "Close EVE clients?" confirmation: a checkbox per running client. Cancel is the default.</summary>
    public static async Task<IReadOnlyList<(nint Handle, string Name)>?> CloseClientsAsync(Window? owner, IReadOnlyList<(nint Handle, string Name)> clients, Func<string, string>? display = null)
    {
        IReadOnlyList<(nint, string)>? result = null;
        var w = MakeWindow("Close EVE clients?");
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock
        {
            Text = "Each checked client is asked to close, the same as clicking its window's close button. Characters in space or in a fleet may be affected.",
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 400,
            Foreground = Palette.Muted,
            Margin = new Thickness(0, 0, 0, 8),
        });

        var boxes = new List<(CheckBox Box, (nint Handle, string Name) Client)>();
        foreach (var client in clients)
        {
            var box = new CheckBox { Content = display?.Invoke(client.Name) ?? client.Name, IsChecked = true, Margin = new Thickness(0, 2) };
            panel.Children.Add(box);
            boxes.Add((box, client));
        }

        // Cancel is the default: Enter or Esc closes nothing.
        var close = MakeButton("Close clients");
        var cancel = MakeButton("Cancel", isDefault: true, isCancel: true);
        panel.Children.Add(ButtonRow(close, cancel));
        w.Content = panel;

        void Update()
        {
            int n = boxes.Count(b => b.Box.IsChecked == true);
            close.Content = n == 0 ? "Close clients" : $"Close {n} client{(n == 1 ? "" : "s")}";
            close.IsEnabled = n > 0;
        }
        foreach (var (box, _) in boxes) box.IsCheckedChanged += (_, _) => Update();
        Update();
        close.Click += (_, _) =>
        {
            result = boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Client).ToList();
            w.Close();
        };
        cancel.Click += (_, _) => w.Close();
        w.Opened += (_, _) => cancel.Focus();
        await ShowAsync(w, owner);
        return result;
    }
}
