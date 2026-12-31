using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using LandMark.Platform;
using LandMark.Updates;

namespace LandMark;

/// <summary>
/// The running LandMark: engine, tray / menu bar icon, command channel, and the main window.
/// (The WinForms app's TrayApp, on Avalonia.)
/// </summary>
internal sealed class App : Application
{
    private SettingsStore _store = null!;
    private Engine _engine = null!;
    private IClassicDesktopStyleApplicationLifetime _desktop = null!;
    private System.Runtime.InteropServices.PosixSignalRegistration? _sigterm;
    private TrayIcon? _tray;
    private WindowIcon? _trayIcon, _pausedIcon;
    private MainWindow? _window;
    private string _menuSignature = "";
    private bool _closedHintShown;
    private bool _exiting;
    /// <summary>Why LandMark is closing, for the one log line written when it does.</summary>
    private string? _exitReason;
    private readonly CancellationTokenSource _channelCts = new();

    public IWindowPlatform Windows { get; private set; } = null!;
    public IAppShell Shell { get; private set; } = null!;
    public LandMark.Audio.AudioService Audio { get; private set; } = null!;
    public LandMark.Combat.CombatService Combat { get; private set; } = null!;
    public CombatOverlays Overlays { get; private set; } = null!;
    public UpdateService Updates { get; private set; } = null!;
    public WindowIcon? WindowIcon { get; private set; }

    /// <summary>True once the system has switched between light and dark since LandMark started.</summary>
    public bool SystemThemeChangedWhileRunning { get; private set; }

    private static bool Mac => PlatformFactory.IsMac;

    // ───────────────────────────── Startup ─────────────────────────────

    public override void Initialize()
    {
        Name = "LandMark";
        _store = Program.Launch.Store;
        // The color mode is decided once per start, like the WinForms app.
        Palette.Init(ResolveDark(_store.Settings.Appearance));
        RequestedThemeVariant = Palette.IsDark ? ThemeVariant.Dark : ThemeVariant.Light;
        // Built-in controls (checkboxes, focus lines, dropdown highlights) use LandMark's blue,
        // not the OS accent, so they match everything LandMark draws itself.
        var fluent = new Avalonia.Themes.Fluent.FluentTheme();
        fluent.Palettes[ThemeVariant.Light] = new Avalonia.Themes.Fluent.ColorPaletteResources { Accent = Palette.AccentBorderColor };
        fluent.Palettes[ThemeVariant.Dark] = new Avalonia.Themes.Fluent.ColorPaletteResources { Accent = Palette.AccentBorderColor };
        Styles.Add(fluent);
        // The color pickers in Settings › Combat Alerts.
        Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://LandMark/"))
        {
            Source = new Uri("avares://Avalonia.Controls.ColorPicker/Themes/Fluent/Fluent.xaml"),
        });

        // One corner radius for Fluent's own controls (buttons, text boxes, dropdowns, checkboxes and the color
        // picker's swatch, which all use ControlCornerRadius): 5, like LandMark's own controls and tags. Fluent's
        // 3 draws as a 1–2 px nick at 100% scaling, so its controls looked square on Windows and the Mac.
        Resources["ControlCornerRadius"] = new CornerRadius(5);

        // Menus LandMark draws (Windows tray menu, layout list ⋮, character right-click) at the systems' standard
        // menu size: 22 px rows in the UI font (9 pt on Windows, 13 pt on a Mac), like the WinForms app
        // and native macOS menus. Fluent's default is 30 px rows in 14 px. The Mac menu bar menu is
        // native and isn't affected.
        Styles.Add(new Style(x => x.OfType<MenuItem>())
        {
            Setters =
            {
                new Setter(TemplatedControl.FontSizeProperty, Palette.FontSize),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(10, 0)),
                new Setter(Layoutable.MinHeightProperty, 22.0),
                new Setter(Layoutable.HeightProperty, 22.0),
            },
        });
        // Fluent draws the check mark / radio dot at a fixed 16 px, too big for 22 px rows. Keep this an
        // immutable TransformOperations: a shared ScaleTransform instance made the check mark disappear.
        Styles.Add(new Style(x => x.OfType<MenuItem>().Template().OfType<ContentControl>().Name("PART_ToggleIconPresenter"))
        {
            Setters = { new Setter(Visual.RenderTransformProperty, Avalonia.Media.Transformation.TransformOperations.Parse("scale(0.7)")) },
        });
    }

    public bool SystemPrefersDark =>
#if !WINDOWS
        // Linux: Avalonia doesn't reliably know the desktop's preference (light at startup, and still light later
        // with KDE set to dark), so ask the desktop directly.
        PlatformFactory.IsLinux && LandMark.Platform.Linux.DesktopAppearance.PrefersDark() is { } dark ? dark :
#endif
        PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark;



    /// <summary>Whether the given appearance setting results in dark mode right now.</summary>
    public bool ResolveDark(AppearanceMode mode) =>
        mode == AppearanceMode.Dark || (mode == AppearanceMode.System && SystemPrefersDark);

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        _desktop = desktop;
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        desktop.Exit += (_, _) => Cleanup();
        // Shutdown or sign-out asks the app to close (Windows' end-session message); any other close sets its reason first.
        desktop.ShutdownRequested += (_, _) => _exitReason ??= "the system is shutting down or signing out";
        // macOS and Linux: logging out, systemd / launchd or `kill` sends SIGTERM. Exit the normal way (hotkeys
        // released, notifications cleared, audio routing undone, Linux's KWin script unloaded), instead of the
        // runtime ending the process mid-run. Windows has no SIGTERM; it closes LandMark through its own messages.
        if (!OperatingSystem.IsWindows())
            _sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, ctx =>
            {
                ctx.Cancel = true;
                Avalonia.Threading.Dispatcher.UIThread.Post(() => ExitApp("asked to stop (SIGTERM: logout, shutdown or kill)"));
            });

        Log.Write($"LandMark {AppInfo.FullVersion} started on {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
        LoadIcons();

#if DEBUG
        if (LandMark.Demo.DemoMode.Active)
        {
            Windows = new LandMark.Demo.DemoPlatform();
            Shell = new LandMark.Demo.DemoShell();
        }
        else
#endif
        {
            Windows = PlatformFactory.CreateWindows();
            Shell = PlatformFactory.CreateShell();
        }
        _engine = new Engine(_store, Windows, new AvaloniaScheduler())
        {
            OwnWindowShowing = () => _window is { IsVisible: true } w && w.WindowState != WindowState.Minimized,
        };
        _engine.Changed += () =>
        {
            _window?.RequestRefresh();
            UpdateTray();
        };
        // With every switch in a stack: the window catches up once that's over, so a refresh never holds up a press.
        var shown = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        shown.Tick += (_, _) => { shown.Stop(); _window?.RequestRefresh(); };
        _engine.ShownChanged += () => { shown.Stop(); shown.Start(); };
        _engine.NewCharacter += OnNewCharacter;
        _engine.Status += OnStatus;

        Shell.DisplaysChanged += _engine.OnDisplayChanged;
        Shell.WorkAreaChanged += _engine.OnWorkAreaChanged;
        _hotkeys = new HotkeyBook(_store);
        Shell.HotkeyPressed += id =>
        {
            if (id == HotkeyId.CycleStack) _engine.CycleStack();
            else if (id == HotkeyId.Reapply) _engine.ApplyLayout();
            else if (_hotkeys.LayoutOf(id) is { } layout) _engine.LoadLayout(layout.Name);
        };
        Shell.NotificationActivated += name =>
        {
            if (name == null) ShowMainWindow();
            else AssignFromNotification(name);
        };
        if (PlatformSettings != null) PlatformSettings.ColorValuesChanged += (_, _) => OnSystemThemeChanged();
        Shell.Start();
        _store.SaveFailed += () => OnStatus("Your settings couldn't be saved. Recent changes may be lost when LandMark closes. Check that the drive has free space and the settings folder isn't read-only.", true);

        // macOS has no installer to ask about opening at login, so it starts off there.
        if (Mac && _store.IsFirstRun)
        {
            _store.Settings.StartWithWindows = false;
            _store.Save();
        }
        if (Shell.TakeInstallerStartChoice() is { } choice)
        {
            _store.Settings.StartWithWindows = choice;
            _store.Save();
        }
        Shell.SetStartAtLogin(_store.Settings.StartWithWindows);
        // Hotkey text saved by an older version (the Mac's ⌃⇧ symbols, "Right" without "Arrow"): today's words.
        bool hotkeysRenamed = false;
        foreach (var (_, h) in _hotkeys.All())
            if (Hotkeys.Modernize(h.Display) is var text && text != h.Display) { h.Display = text; hotkeysRenamed = true; }
        if (hotkeysRenamed) _store.Save();
        foreach (var (id, hk) in _hotkeys.All())
            if (!Shell.SetHotkey(id, hk, _hotkeys.Name(id)))
                OnStatus($"Your {_hotkeys.Name(id)} hotkey ({hk.Display}) couldn't be registered because another app is using it.", true);

        // macOS asks once for Accessibility permission; the window shows a reminder until it's granted.
        Shell.HasWindowAccess(prompt: true);

        _engine.Start();
        // Client audio (off by default). Also puts back any client left on VB-Cable by a crash.
#if DEBUG
        LandMark.Platform.IClientAudioPlatform audioPlatform = LandMark.Demo.DemoMode.Active ? new LandMark.Demo.DemoAudio() : PlatformFactory.CreateAudio();
#else
        var audioPlatform = PlatformFactory.CreateAudio();
#endif
        Audio = new LandMark.Audio.AudioService(_store, _engine, Windows, audioPlatform, new AvaloniaScheduler());
        Audio.Changed += () => _window?.RequestRefresh();
        Audio.OutputLost += message => Shell.Notify("Cannot output client audio", message);
        Audio.Start();
        // Combat alerts (off by default): borders around clients the game logs show under attack.
        Combat = new LandMark.Combat.CombatService(_store, _engine, Windows, new AvaloniaScheduler());
        Overlays = new CombatOverlays(Combat, Windows, _store, _engine);
        Combat.Start();
        // Updates: looks for a newer LandMark at start and once a day; only ever a line in the menus.
#if DEBUG
        IUpdateSource releases = new LandMark.Demo.DemoReleases();
        IUpdateInstaller installer = new LandMark.Demo.DemoInstaller();
        string[]? keys = null;
#elif UPDATE_REHEARSAL
        IUpdateSource releases = new RehearsalReleases();
        var installer = PlatformFactory.CreateUpdateInstaller();
        var keys = RehearsalReleases.Keys;
#else
        string[]? keys = null;
        IUpdateSource releases = new GitHubReleases();
        var installer = PlatformFactory.CreateUpdateInstaller();
#endif
        Updates = new UpdateService(_store, new AvaloniaScheduler(), releases, installer, AppInfo.FullVersion, keys);
        Updates.Changed += () =>
        {
            UpdateTray();
            _window?.RefreshUpdates();
        };
        Updates.CloseRequested += () => ExitApp("installing an update");
        Updates.Start();
        CreateTray();
        if (Mac) CreateAppMenu();

        // Local command channel for command-line copies and the Macro Deck plugin.
        CommandChannel.StartServer(HandleChannelRequest, _channelCts.Token);
        if (Program.Launch.Command is { } startup)
        {
            startup.Notify = true;
            _engine.Delay(1500, () => { _ = Task.Run(() => HandleChannelRequest(startup)); });
        }

        if (!Program.Launch.TrayOnly || _store.IsFirstRun) ShowMainWindow();
        else Shell.SetShownInDock(false);
    }

    // ───────────────────────────── Icons and tray ─────────────────────────────

    private static Stream Resource(string name) =>
        typeof(App).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"Missing resource {name}");

    private void LoadIcons()
    {
        // Windows: the .ico, so the title bar and taskbar get the sizes drawn for them (16, 20, 24, 32…). From the
        // 256 px PNG, Windows shrinks it itself and the small sizes turn to mush (found 2026-11-25 with the new icon).
        if (Mac) { using (var png = Resource("LandMark.png")) WindowIcon = new WindowIcon(new Bitmap(png)); }
        else { using (var ico = Resource("LandMark.ico")) WindowIcon = new WindowIcon(ico); }
        if (Mac)
        {
            // One-color menu bar icons (macOS tints them to match the menu bar).
            _trayIcon = MenuBarIcons.Running();
            _pausedIcon = MenuBarIcons.Paused();
        }
        else
        {
            using (var ico = Resource("LandMark.ico")) _trayIcon = new WindowIcon(ico);
            using (var ico = Resource("LandMarkPaused.ico")) _pausedIcon = new WindowIcon(ico);
        }
    }

    private void CreateTray()
    {
        // Icon, tooltip and menu must be set before the icon is attached: Avalonia's macOS tray code
        // can't take a missing tooltip.
        _tray = new TrayIcon { IsVisible = true, ToolTipText = "LandMark" };
        if (Mac) MacOSProperties.SetIsTemplateIcon(_tray, true);
        _tray.Clicked += (_, _) => { if (!Mac) ShowMainWindow(); };
        UpdateTray();
        TrayIcon.SetIcons(this, new TrayIcons { _tray });
        Log.Write($"Tray icon attached (icon {(_tray.Icon == null ? "missing" : "set")}, visible {_tray.IsVisible}).");
    }

    /// <summary>
    /// macOS: Settings… (⌘,) in the LandMark app menu, the standard place for it. The app menu shows while
    /// LandMark's window is open (LandMark has a Dock icon then).
    /// </summary>
    private void CreateAppMenu()
    {
        // Avalonia sets up its default app menu (just "About Avalonia") before LandMark starts, and keeps showing
        // that menu object: replacing it with SetMenu didn't take (seen on the Mac, 2026-11-09). So change its
        // items instead. macOS adds Services, Hide, Hide Others, Show All and Quit itself.
        var menu = NativeMenu.GetMenu(this);
        if (menu == null) NativeMenu.SetMenu(this, menu = new NativeMenu());
        var about = new NativeMenuItem("About LandMark");
        about.Click += (_, _) => ShowSettings(AboutSection);
        var settings = new NativeMenuItem("Settings…") { Gesture = new Avalonia.Input.KeyGesture(Avalonia.Input.Key.OemComma, Avalonia.Input.KeyModifiers.Meta) };
        settings.Click += (_, _) => ShowSettings();
        menu.Items.Clear();
        menu.Items.Add(about);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(settings);
        // Quit LandMark ⌘Q, as in every Mac app's own menu (the menu bar icon's menu says just "Quit", as on Windows and Linux).
        var quit = new NativeMenuItem("Quit LandMark") { Gesture = new Avalonia.Input.KeyGesture(Avalonia.Input.Key.Q, Avalonia.Input.KeyModifiers.Meta) };
        quit.Click += (_, _) => ExitApp("Quit LandMark in the app menu");
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(quit);
    }

    /// <summary>Settings › About, where updates are.</summary>
    public const int AboutSection = 5;

    private Bitmap? _updateDot;

    /// <summary>The blue dot beside Update Available.</summary>
    private static Bitmap BlueDot()
    {
        var dot = new Avalonia.Controls.Shapes.Ellipse { Width = 16, Height = 16, Fill = Palette.AccentBorder };
        var area = new Border { Width = 32, Height = 32, Child = dot };
        area.Measure(new Size(32, 32));
        area.Arrange(new Rect(0, 0, 32, 32));
        var bitmap = new RenderTargetBitmap(new PixelSize(32, 32));
        bitmap.Render(area);
        return bitmap;
    }

    /// <summary>Opens LandMark's window on its Settings page.</summary>
    public void ShowSettings(int section = -1)
    {
        ShowMainWindow();
        _window?.ShowSettings(section);
    }

    /// <summary>Who Show All / Hide All skip in the active layout, as shown (nicknames where in use).</summary>
    private List<string> SkippedNames() => _engine.SkippedInActiveLayout().Select(_store.Settings.DisplayName).ToList();

    /// <summary>A nickname was turned on, off or changed: refresh everything that shows names.</summary>
    public void DisplayNamesChanged()
    {
        UpdateTray();
        _window?.RefreshAll();
    }

    /// <summary>Updates the icon, tooltip and menu (the menu is rebuilt only when what it shows changed).</summary>
    private void UpdateTray()
    {
        if (_tray == null) return;
        bool paused = _store.Settings.Paused;
        _tray.Icon = paused ? _pausedIcon : _trayIcon;
        _tray.ToolTipText = paused ? "LandMark (paused)" : $"LandMark: {AppInfo.Tagline}";

        var signature = $"{_store.Settings.ActiveLayout}|{paused}|{string.Join("|", _engine.OrderedLayouts().Select(l => l.Name))}"
                        + $"|{string.Join("|", SkippedNames())}|{(Updates.Offered ? Updates.Version : "")}";
        if (signature == _menuSignature) return;
        _menuSignature = signature;
        // Fill the same menu instead of assigning a new one: on macOS, Avalonia throws "The menu being
        // updated does not match" when a tray icon's menu is replaced after it's attached.
        if (_tray.Menu is not { } menu) _tray.Menu = menu = new NativeMenu();
        FillMenu(menu);
    }

    private void FillMenu(NativeMenu menu)
    {
        static NativeMenuItem Item(string header, Action click)
        {
            var item = new NativeMenuItem(header);
            item.Click += (_, _) => click();
            return item;
        }

        // Sections, with lines between them (same on Windows and macOS):
        // Open · Reapply · Show All / Hide All (+ who's skipped) · Close All Clients… · Load layout / Pause · Quit
        menu.Items.Clear();
        menu.Items.Add(Item("Open LandMark", ShowMainWindow));
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(Item($"Reapply \"{_store.Active.Name}\"", () => _engine.ApplyLayout()));
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(Item("Show All", () => _engine.RestoreAll()));
        menu.Items.Add(Item("Hide All", () => _engine.MinimizeAll()));
        if (SkippedLine(SkippedNames()) is { } skipped)
            menu.Items.Add(new NativeMenuItem(skipped) { IsEnabled = false });
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(Item("Close All Clients…", () => _ = CloseAllFromMenuAsync()));
        menu.Items.Add(new NativeMenuItemSeparator());

        var load = new NativeMenu();
        foreach (var layout in _engine.OrderedLayouts())
        {
            var name = layout.Name;
            // Loading from the menu switches to the layout and applies it right away.
            var item = Item(name, () => _engine.LoadLayout(name));
            item.ToggleType = MenuItemToggleType.Radio;
            item.IsChecked = name == _store.Settings.ActiveLayout;
            load.Items.Add(item);
        }
        menu.Items.Add(new NativeMenuItem("Load Layout") { Menu = load });

        var pause = Item("Pause Auto-Placement", () => SetPaused(!_store.Settings.Paused));
        pause.ToggleType = MenuItemToggleType.CheckBox;
        pause.IsChecked = _store.Settings.Paused;
        menu.Items.Add(pause);
        menu.Items.Add(new NativeMenuItemSeparator());
        if (Updates.Offered)
        {
            var update = Item($"Update Available: v{Updates.Version}…", () => ShowSettings(AboutSection));
            update.Icon = _updateDot ??= BlueDot();
            menu.Items.Add(update);
            menu.Items.Add(new NativeMenuItemSeparator());
        }
        menu.Items.Add(Item("Quit", () => ExitApp($"Quit in the {(Mac ? "menu bar" : "tray")} menu")));
    }

    /// <summary>
    /// The grey line under Show All / Hide All: who the active layout skips, kept to one short line
    /// (the first name, then "+ n more"). Null when nobody is skipped.
    /// </summary>
    internal static string? SkippedLine(IReadOnlyList<string> skipped) => skipped.Count switch
    {
        0 => null,
        1 => $"Skipped in this layout: {skipped[0]}",
        _ => $"Skipped in this layout: {skipped[0]} + {skipped.Count - 1} more",
    };

    private async Task CloseAllFromMenuAsync()
    {
        var running = _engine.RunningClients();
        if (running.Count == 0) return;
        var chosen = await Dialogs.CloseClientsAsync(_window is { IsVisible: true } w ? w : null, running, _store.Settings.DisplayName);
        if (chosen is { Count: > 0 }) _engine.CloseClients(chosen);
    }

#if UPDATE_REHEARSAL
    /// <summary>What pressing Check for Updates, Download Update and Install and Restart does.</summary>
    private async Task RehearseUpdateAsync()
    {
        await Updates.CheckAsync();
        Log.Write($"Rehearsal: {Updates.State}, {Updates.Version}.");
        await Updates.DownloadAsync();
        Log.Write($"Rehearsal: {Updates.State}.");
        await Updates.InstallAsync();
        Log.Write($"Rehearsal: {Updates.State}.");
    }
#endif

    private string SetPaused(bool paused)
    {
        _store.Settings.Paused = paused;
        _store.Save();
        UpdateTray();
        var message = paused
            ? "Auto-placement paused. New logins won't be moved until you resume."
            : "Auto-placement resumed.";
        OnStatus(message, false);
        _engine.NotifyChanged();
        return message;
    }

    // ───────────────────────────── Commands ─────────────────────────────

    /// <summary>Called on the channel's background thread; runs the command on the UI thread.</summary>
    private CommandResponse HandleChannelRequest(CommandRequest request)
    {
        if (_exiting) return new CommandResponse { Ok = false, Message = "LandMark is closing." };
        try
        {
            var visibility = Windows.CaptureVisibility();
            return Dispatcher.UIThread.Invoke(() => _exiting
                ? new CommandResponse { Ok = false, Message = "LandMark is closing." }
                : Execute(request, visibility));
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            return new CommandResponse { Ok = false, Message = "LandMark couldn't run that command." };
        }
    }

    /// <summary>Runs a command from the command line or the Macro Deck plugin.</summary>
    private CommandResponse Execute(CommandRequest request, Func<nint, IReadOnlyList<LandMark.Platform.CoveringWindow>?> visibility)
    {
        bool ok = true;
        string message;
        var names = _engine.OrderedLayouts().Select(l => l.Name).ToList();

        switch ((request.Command ?? "").Trim().ToLowerInvariant())
        {
            case "apply-layout":
                var wanted = request.Layout?.Trim();
                var layout = _store.Settings.Layouts.FirstOrDefault(l => string.Equals(l.Name, wanted, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrEmpty(wanted))
                {
                    ok = false;
                    message = "No layout name was given.";
                }
                else if (layout == null)
                {
                    ok = false;
                    message = $"There's no layout named \"{wanted}\". Your layouts: {string.Join(", ", names)}.";
                }
                else
                {
                    int moved = _engine.LoadLayout(layout.Name);
                    message = $"\"{layout.Name}\" applied. {moved} client{(moved == 1 ? "" : "s")} moved.";
                }
                break;
            case "reapply":
                int count = _engine.ApplyLayout();
                message = $"\"{_store.Active.Name}\" reapplied. {count} client{(count == 1 ? "" : "s")} moved.";
                break;
            case "pause":
                message = SetPaused(true);
                break;
            case "resume":
                message = SetPaused(false);
                break;
            case "toggle-pause":
                message = SetPaused(!_store.Settings.Paused);
                break;
            case "status":
                message = "LandMark is running.";
                break;
            case "snapshot":
                // Developer aid: the window drawn to a PNG (path in "layout"), no OS permission needed.
                ShowMainWindow();
                var path = string.IsNullOrWhiteSpace(request.Layout) ? System.IO.Path.Combine(SettingsStore.Folder, "snapshot.png") : request.Layout!;
                message = _window?.SaveSnapshot(path) ?? "The window isn't open.";
                break;
            case "settings":
                // Opens the window on its Settings page (section number in "layout": 0 General … 3 About).
                ShowSettings();
                if (int.TryParse(request.Layout, out var section)) _window?.ShowSettings(section);
                message = "Settings are open.";
                break;
            case "test-notification":
                // Developer aid: a sample "New character seen" notification (name in "layout").
                var who = string.IsNullOrWhiteSpace(request.Layout) ? "Test Character" : request.Layout!;
                ok = Shell.Notify($"New character seen: {who}", "Its window was left where it is. Give it a spot to place it next time.", who);
                message = ok ? "Notification sent." : "The notification couldn't be shown.";
                break;
#if DEBUG
            case "demo-log" when LandMark.Demo.DemoMode.Active:
                // "Character|log line", e.g. "Scout|(None) Jumping from Jita to Perimeter".
                var parts = (request.Layout ?? "").Split('|', 2);
                message = parts.Length == 2 ? LandMark.Demo.DemoCombat.WriteLogLine(parts[0], parts[1]) : "Use \"Character|line\".";
                break;
            case "demo-update" when LandMark.Demo.DemoMode.Active:
                // A state's name, e.g. "Ready" or "Available|hand" (a copy that's updated by hand).
                message = LandMark.Demo.DemoReleases.Show(Updates, request.Layout ?? "");
                break;
            case "demo-focus" when LandMark.Demo.DemoMode.Active:
                message = Windows is LandMark.Demo.DemoPlatform dp && dp.FocusCharacter(request.Layout ?? "") ? $"Focused {request.Layout}." : "No such demo character.";
                break;
            case "demo-pointer" when LandMark.Demo.DemoMode.Active:
                message = Windows is LandMark.Demo.DemoPlatform dpp ? dpp.SetPointer(request.Layout ?? "none") : "Not in demo mode.";
                break;
            case "demo-overlay" when LandMark.Demo.DemoMode.Active:
                message = LandMark.Demo.DemoCombat.Overlay(request.Layout ?? System.IO.Path.Combine(SettingsStore.Folder, "overlay.png"), _store.Settings.CombatAlerts, Overlays.LastPlans);
                break;
            case "demo-audio" when LandMark.Demo.DemoMode.Active:
                // "Balance|Pitch|Background", any part empty to keep it, e.g. "PerLayout|PerLayout|Muted" (test scripts).
                var modes = (request.Layout ?? "").Split('|');
                string Part(int i) => i < modes.Length ? modes[i].Trim() : "";
                static bool Parse<T>(string text, out T value) where T : struct, Enum =>
                    Enum.TryParse(text, true, out value) && Enum.IsDefined(value) && !int.TryParse(text, out _);
                AudioMode bal = default, pit = default;
                BackgroundAudio bg = default;
                if ((Part(0) != "" && !Parse(Part(0), out bal)) || (Part(1) != "" && !Parse(Part(1), out pit))
                    || (Part(2) != "" && !Parse(Part(2), out bg)))
                {
                    ok = false;
                    message = $"Expected Balance|Pitch|Background, e.g. PerLayout|ByMonitor|Quieter; got \"{request.Layout}\".";
                    break;
                }
                var audio = _store.Settings;
                if (Part(0) != "") audio.BalanceMode = bal;
                if (Part(1) != "") audio.PitchMode = pit;
                if (Part(2) != "") audio.BackgroundAudio = bg;
                Audio.Apply();
                message = $"Balance {audio.BalanceMode}, Pitch {audio.PitchMode}, Background {audio.BackgroundAudio}.";
                break;
            case "demo-combat" when LandMark.Demo.DemoMode.Active:
                message = LandMark.Demo.DemoCombat.Snapshot(request.Layout ?? System.IO.Path.Combine(SettingsStore.Folder, "combat.png"), _store.Settings.CombatAlerts);
                break;
#endif
#if UPDATE_REHEARSAL
            case "rehearse-update":
                _ = RehearseUpdateAsync();
                message = "Rehearsing an update.";
                break;
#endif
            case "combat-test":
                // Same as Settings › Combat Alerts › Test on My Clients.
                Combat.StartTest();
                message = "Combat alert test started.";
                break;
            case "show":
                ShowMainWindow();
                message = "LandMark's window is open.";
                break;
            case "minimize-all":
                message = _engine.MinimizeAll();
                break;
            case "restore-all":
                message = _engine.RestoreAll();
                break;
            case "toggle-clients":
                message = _engine.ToggleClients(visibility);
                break;
            case "cycle-stack":
                message = _engine.CycleStack();
                break;
            case "hide-stack":
                message = _engine.HideStack();
                break;
            case "close-clients":
                // Macro Deck only (the plugin asks for a second press first); not on the command line.
                // Closes just the named characters' clients, the same way as Close all clients…
                var wantedChars = (request.Characters ?? new List<string>())
                    .Select(c => c?.Trim() ?? "").Where(c => c.Length > 0).ToList();
                if (wantedChars.Count == 0)
                {
                    ok = false;
                    message = "No characters were chosen to close.";
                    break;
                }
                var toClose = _engine.RunningClients()
                    .Where(c => wantedChars.Contains(c.Name, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                message = toClose.Count == 0
                    ? $"{string.Join(", ", wantedChars)} {(wantedChars.Count == 1 ? "isn't" : "aren't")} running."
                    : _engine.CloseClients(toClose);
                break;
            case "exit":
                // Answer first, then close, so the caller (Setup) gets its reply.
                message = "LandMark is closing.";
                _engine.Delay(300, () => ExitApp("--exit command (Setup, the install script or the command line)"));
                break;
            default:
                ok = false;
                message = $"LandMark doesn't know the command \"{request.Command}\".";
                break;
        }

        if (!ok)
        {
            Log.Write($"Command failed: {message}");
            if (request.Notify) OnStatus(message, true);
        }

        var summary = _engine.SummarizeClients(visibility);
        return new CommandResponse
        {
            ClientState = summary.State,
            ClientsInFront = summary.InFront,
            ClientsBehind = summary.Behind,
            ClientsMinimized = summary.Minimized,
            Ok = ok,
            Message = message,
            Version = AppInfo.FullVersion,
            ActiveLayout = _store.Active.Name,
            Paused = _store.Settings.Paused,
            // In the shared list order: the plugin's lists and Cycle / Next / Previous follow it.
            Layouts = names,
            RunningClients = _engine.Clients.Count(c => c.Character != null),
            Characters = _store.Settings.Characters.ToList(),
            RunningCharacters = _engine.Clients.Where(c => c.Character != null).Select(c => c.Character!)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            StackTarget = _engine.HideStackTarget(),
        };
    }

    // ───────────────────────────── Notifications and status ─────────────────────────────

    private void OnNewCharacter(string name)
    {
        _window?.RequestRefresh();
        if (!_store.Settings.NotifyNewCharacters) return;
        Shell.Notify($"New character seen: {name}", "Its window was left where it is. Give it a spot to place it next time.", name);
    }

    private void OnStatus(string message, bool notify)
    {
        _window?.SetNote(message);
        if (notify) Shell.Notify("LandMark", message);
    }

    private void OnSystemThemeChanged()
    {
        if (_store.Settings.Appearance != AppearanceMode.System) return;
        if (SystemPrefersDark == Palette.IsDark) return;
        SystemThemeChangedWhileRunning = true;
        _window?.RefreshRestartNote();
    }

    private void AssignFromNotification(string name)
    {
        ShowMainWindow();
        _window?.HighlightCharacter(name);
    }

    // ───────────────────────────── Window ─────────────────────────────

    public void ShowMainWindow()
    {
        if (_exiting) return;
        Shell.SetShownInDock(true);
        if (_window == null)
        {
            _window = new MainWindow(_store, _engine, this);
            _window.Closing += (_, e) => Log.Write($"Window closing ({e.CloseReason}, {(e.IsProgrammatic ? "by LandMark" : "by the user or the OS")}).");
            _window.Closed += (_, _) =>
            {
                _window = null;
                if (_exiting) return;
                Shell.SetShownInDock(false);
                if (_closedHintShown) return;
                _closedHintShown = true;
                Shell.Notify("LandMark is still running",
                    Mac ? "It keeps placing your clients from the menu bar." : "It keeps placing your clients from the system tray.");
            };
            _window.Show();
        }
        else
        {
            if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
            _window.Show();
        }
        _window.Activate();
    }

    // ───────────────────────────── Hotkey ─────────────────────────────

    private HotkeyBook _hotkeys = null!;

    /// <summary>The saved hotkeys: Reapply Layout, Cycle Stacked Clients and each layout's own.</summary>
    public HotkeyBook HotkeyBook => _hotkeys;

    /// <summary>Sets (or clears, with null) a hotkey and saves it. Returns false if another app owns it.</summary>
    public bool TrySetHotkey(HotkeyId id, HotkeySetting? hk)
    {
        if (!Shell.SetHotkey(id, hk, _hotkeys.Name(id))) return false;
        _hotkeys.Save(id, hk);
        return true;
    }

    /// <summary>Lets go of a layout's hotkey before the layout is deleted.</summary>
    public void ReleaseHotkey(Layout layout) => Shell.SetHotkey(_hotkeys.IdOf(layout), null, layout.Name);

    /// <summary>Registers every saved hotkey again (after recording, which releases them all).</summary>
    public void RestoreHotkeys()
    {
        foreach (var (id, hk) in _hotkeys.All()) Shell.SetHotkey(id, hk, _hotkeys.Name(id));
    }

    // ───────────────────────────── Restart and exit ─────────────────────────────

    /// <summary>Starts a fresh copy of LandMark and closes this one. EVE windows aren't touched.</summary>
    public void Restart()
    {
        try
        {
            if (Environment.ProcessPath is not { } path) return;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path, "--restart") { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            _window?.SetNote(Mac
                ? "LandMark couldn't restart itself. Quit it from the menu bar and open it again."
                : "LandMark couldn't restart itself. Quit it from the tray and start it again.");
            return;
        }
        ExitApp("restarting");
    }

    private void ExitApp(string reason)
    {
        if (_exiting) return;
        _exitReason ??= reason;
        _desktop.Shutdown();
    }

    private void Cleanup()
    {
        if (_exiting) return;
        _exiting = true;
        Log.Write($"LandMark closing: {_exitReason ?? "reason unknown"}.");
        try
        {
            _channelCts.Cancel();
            _window?.Close();
            Updates?.Dispose();
            // Puts every client back on the default output before anything else closes.
            Audio?.Dispose();
            Overlays?.Dispose();
            Combat?.Dispose();
            _engine.Dispose();
            Windows.Dispose();
            Shell.ClearNotifications();
            Shell.Dispose();
            if (_tray != null) _tray.IsVisible = false;
            _tray?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }
}
