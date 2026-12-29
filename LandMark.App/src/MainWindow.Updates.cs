using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using LandMark.Updates;

namespace LandMark;

/// <summary>Settings › About: the update box and the checkbox under it. The only place an update says anything.</summary>
internal sealed partial class MainWindow
{
    private readonly Border _updateBox = new() { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 10) };
    /// <summary>The download's bar and its "12 of 51 MB", while they're on screen.</summary>
    private ProgressBar? _updateProgress;
    private Run? _updateDone;
    private (UpdateState, string?, bool, string)? _updateShown;

    private Control BuildUpdates()
    {
        var auto = Check("Check for updates automatically", _store.Settings.CheckForUpdates, on => _app.Updates.Automatic = on);
        return new StackPanel
        {
            Spacing = 10,
            Children =
            {
                _updateBox,
                new StackPanel
                {
                    Spacing = 1,
                    Children = { auto, SubLine("When LandMark starts, then once a day. Nothing is downloaded until you ask for it.") },
                },
            },
        };
    }

    public void RefreshUpdates()
    {
        var u = _app.Updates;
        _layoutList.Update = u.Offered ? u.Version : null;
        if (u.State == UpdateState.Downloading && _updateShown?.Item1 == UpdateState.Downloading) ShowProgress(u);
        // Rebuilt only when it says something else, so a button never changes under the pointer.
        var shows = (u.State, u.Version, u.Automatic, LastChecked(u));
        if (_updateShown == shows) return;
        _updateShown = shows;
        bool offer = u.State is UpdateState.Available or UpdateState.Downloading or UpdateState.Ready or UpdateState.Installing;
        _updateBox.Background = Palette.Surface;
        _updateBox.BorderBrush = offer ? Palette.AccentBorder : Palette.Border;
        var body = new StackPanel { Spacing = 5 };
        body.Children.AddRange(UpdateParts(u));
        _updateBox.Child = body;
    }

    private Control[] UpdateParts(UpdateService u)
    {
        string name = $"LandMark v{u.Version}";
        Control page = UpdateButton("Open Download Page", () => _ = OpenLinkAsync(GitHubReleases.PageOf(u.Version!)), main: u.State == UpdateState.Available);
        Control check = UpdateButton("Check for Updates", () => _ = u.CheckAsync());
        Control news = Link("See what's new", () => _ = OpenLinkAsync(GitHubReleases.PageOf(u.Version!)), "Opens this version's page on GitHub.");
        news.HorizontalAlignment = HorizontalAlignment.Left;
        switch (u.State)
        {
            case UpdateState.Checking:
                return [UpdateHead("Checking for updates…")];
            case UpdateState.UpToDate:
                return [UpdateHead("LandMark is up to date."), Muted(LastChecked(u)), UpdateButtons(check)];
            case UpdateState.Unreachable:
                return u.Automatic
                    ? [UpdateHead("Couldn't reach GitHub to check for updates."), Muted("LandMark will try again tomorrow."), UpdateButtons(check)]
                    : [UpdateHead("Couldn't reach GitHub to check for updates."), UpdateButtons(check)];
            case UpdateState.Available when u.ByHand:
                return [UpdateHead($"{name} is available", "portable copy"), news,
                    Muted(Mac ? "Download it, then drag LandMark to Applications." : "Download it, then replace this folder's files with the new ones."), UpdateButtons(page)];
            case UpdateState.Available:
                return [UpdateHead($"{name} is available", $"{Megabytes(u.Size)} MB"), news,
                    UpdateButtons(UpdateButton("Download Update", () => _ = u.DownloadAsync(), main: true))];
            case UpdateState.Downloading:
                // A new bar each time: a control can only be in one place, and the last one is still in the old contents.
                var head = UpdateHead($"Downloading {name}…", "");
                _updateProgress = new ProgressBar { Height = 4, MinHeight = 4, Margin = new Thickness(0, 4, 0, 0) };
                ShowProgress(u);
                return [head, _updateProgress, UpdateButtons(UpdateButton("Cancel", u.CancelDownload))];
            case UpdateState.DownloadFailed:
                return [UpdateHead("The download didn't finish."), UpdateButtons(UpdateButton("Try Again", () => _ = u.DownloadAsync()), page)];
            case UpdateState.Ready:
                var notes = new List<string> { "LandMark closes for a few seconds, then reopens.", "Your EVE clients, layouts and settings aren't touched." };
                if (Mac) notes.Add("macOS may ask you to allow Accessibility for LandMark again.");
                return [UpdateHead($"{name} is ready to install"), Dots(notes.ToArray()),
                    UpdateButtons(UpdateButton("Install and Restart", () => _ = u.InstallAsync(), main: true), UpdateButton("Later", ShowLayoutPage))];
            case UpdateState.Installing:
                return [UpdateHead($"Installing {name}…"), Muted("LandMark closes for a few seconds, then reopens.")];
            case UpdateState.InstallFailed:
                return [UpdateHead($"{name} couldn't be installed. You're still on {AppInfo.DisplayVersion}."),
                    UpdateButtons(u.ByHand ? [page] : [UpdateButton("Try Again", () => _ = u.DownloadAsync()), page])];
            case UpdateState.Unsigned:
                return [UpdateHead("The download isn't signed by LandMark's developer, so it was deleted."), UpdateButtons(page)];
            default:
                return [UpdateHead("LandMark hasn't checked for updates since it started."), UpdateButtons(check)];
        }
    }

    private void ShowProgress(UpdateService u)
    {
        // The size isn't known yet in the first moment of a download tried again after a restart.
        if (u.Size <= 0) return;
        if (_updateProgress != null) _updateProgress.Value = 100.0 * u.Downloaded / u.Size;
        if (_updateDone != null) _updateDone.Text = $" · {Megabytes(u.Downloaded)} of {Megabytes(u.Size)} MB";
    }

    private TextBlock UpdateHead(string text, string? more = null)
    {
        var head = new TextBlock { TextWrapping = TextWrapping.Wrap };
        head.Inlines = new InlineCollection { new Run(text) { FontWeight = FontWeight.SemiBold } };
        _updateDone = more == null ? null : new Run(more.Length == 0 ? "" : " · " + more) { Foreground = Palette.Muted };
        if (_updateDone != null) head.Inlines.Add(_updateDone);
        return head;
    }

    private static Button UpdateButton(string text, Action click, bool main = false)
    {
        var b = MakeButton(text, click);
        if (!main) return b;
        b.Background = Palette.AccentFill;
        b.Foreground = Palette.AccentText;
        b.BorderBrush = Palette.AccentBorder;
        b.BorderThickness = new Thickness(1);
        return b;
    }

    private static StackPanel UpdateButtons(params Control[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
        row.Children.AddRange(buttons);
        return row;
    }

    private static long Megabytes(long bytes) => (bytes + 500_000) / 1_000_000;

    private static string LastChecked(UpdateService u) => u.LastChecked is not { } at ? "" : (DateTime.Today - at.Date).Days switch
    {
        0 => $"Last checked today at {at:t}.",
        1 => $"Last checked yesterday at {at:t}.",
        _ => $"Last checked {at:d}.",
    };
}
