using Avalonia;
using Avalonia.Controls;

namespace LandMark;

internal static class Program
{
    /// <summary>What this copy was started to do, read by <see cref="App"/>.</summary>
    public static (SettingsStore Store, bool TrayOnly, CommandRequest? Command) Launch { get; private set; }

    [STAThread]
    private static int Main(string[] args)
    {
#if DEBUG
        // Debug sessions always use simulated clients, audio, shell and settings.
        args = ["--demo", .. args];
#else
        // The hidden audio guard: no window, no single-instance check. It waits for LandMark to end, then puts
        // EVE clients back on the default output (Windows).
        if (args.Length == 2 && args[0] == "--audio-guard" && int.TryParse(args[1], out int parentPid))
            return PlatformFactory.RunAudioGuard(parentPid);

#endif
        bool restarting = args.Any(a => a.Equals("--restart", StringComparison.OrdinalIgnoreCase));
#if DEBUG
        // Developer demo mode (README screenshots): its own settings, lock and pipe, beside a real LandMark.
        bool demo = LandMark.Demo.DemoMode.Start(args);
#else
        const bool demo = false;
#endif
        var command = CommandChannel.Parse(args);
        // macOS and Linux: .NET's Local\ names only reach one login session (a terminal, an SSH login and the
        // desktop are separate sessions), so use a per-user Global\ name there to find the running copy from
        // anywhere. Windows keeps Local\ (its sessions are per user already, and Setup checks that name).
        string scope = OperatingSystem.IsWindows() ? @"Local\" : @"Global\";
        string suffix = OperatingSystem.IsWindows() ? "" : "." + Environment.UserName;
        using var mutex = new Mutex(true, scope + (demo ? "LandMark.Debug.Demo" : "LandMark.SingleInstance") + suffix, out bool firstInstance);
        if (!firstInstance && restarting)
        {
            // A restart: wait for the previous copy to finish closing.
            try { firstInstance = mutex.WaitOne(TimeSpan.FromSeconds(15)); }
            catch (AbandonedMutexException) { firstInstance = true; }
        }
        // "--exit" with nothing running: there's nothing to close.
        if (firstInstance && command?.Command == "exit") return 0;

        if (!firstInstance)
        {
            // Already running: hand the command (or a request to show the window) to the running copy.
            var request = command ?? new CommandRequest { Command = "show" };
            request.Notify = request.Command is not ("exit" or "show");
            var response = CommandChannel.Send(request);
            if (response == null)
            {
                Thread.Sleep(1500);
                response = CommandChannel.Send(request);
            }
            if (response == null) Log.Write($"Couldn't reach the running LandMark to send '{request.Command}'.");
            return response?.Ok == true ? 0 : 1;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Write((e.IsTerminating ? "LandMark stopped because of an unexpected error: " : "Unexpected error: ") + (e.ExceptionObject?.ToString() ?? "unknown"));
        TaskScheduler.UnobservedTaskException += (_, e) => Log.Write(e.Exception);

#if DEBUG
        // Only the primary instance initializes the simulated profile.
        LandMark.Demo.DemoData.Write(Path.Combine(SettingsStore.Folder, "settings.json"));
#endif
        var store = new SettingsStore();
        store.Load();

        // Started with a command: run in the tray / menu bar, then carry the command out.
        bool trayOnly = command != null || args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        Launch = (store, trayOnly, command);
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            return 1;
        }
        GC.KeepAlive(mutex);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        // Avalonia's own warnings and errors go to landmark.log, so platform problems (tray icon, windows) show up there.
        System.Diagnostics.Trace.Listeners.Add(new LogTraceListener());
        return AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace(Avalonia.Logging.LogEventLevel.Warning);
    }

    private sealed class LogTraceListener : System.Diagnostics.TraceListener
    {
        public override void Write(string? message) { }
        public override void WriteLine(string? message)
        {
            if (!string.IsNullOrWhiteSpace(message)) Log.Write("Avalonia: " + message);
        }
    }
}
