using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace LandMark;

/// <summary>Version details, read from the app's (entry assembly's) version settings.</summary>
public static class AppInfo
{
    public const string Tagline = "Bookmark your clients. Land at zero every launch.";

    /// <summary>The full version, such as 0.0.1-alpha.</summary>
    public static string FullVersion { get; } =
        ((Assembly.GetEntryAssembly() ?? typeof(AppInfo).Assembly).GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
         ?? "0.0.0").Split('+')[0];

    /// <summary>The version number shown in the app, such as v0.0.1.</summary>
    public static string DisplayVersion => "v" + FullVersion.Split('-')[0];

    /// <summary>The release stage, such as Alpha, or null for a full release.</summary>
    public static string? Stage
    {
        get
        {
            int dash = FullVersion.IndexOf('-');
            if (dash < 0 || dash == FullVersion.Length - 1) return null;
            var stage = FullVersion[(dash + 1)..];
            return char.ToUpperInvariant(stage[0]) + stage[1..];
        }
    }

    /// <summary>Details to paste into a bug report. Character names are left out.</summary>
    public static string BuildReport(Engine engine, SettingsStore store, bool runningDark)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"LandMark {FullVersion}");
        sb.AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($".NET: {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"Appearance: {store.Settings.Appearance} (running {(runningDark ? "dark" : "light")})");
        sb.AppendLine("Displays:");
        foreach (var m in engine.Monitors)
        {
            var taskbar = !m.HasTaskbar ? "no taskbar" : engine.MonitorTaskbarDefault(m.Id) ? "show taskbar" : "hide taskbar";
            sb.AppendLine($"  {m.Number}{(m.Primary ? " (primary)" : "")}: {m.Bounds.Width}×{m.Bounds.Height} at {m.Bounds.X},{m.Bounds.Y}, " +
                          $"{m.ScalePercent}%, {taskbar}, {m.Model}");
        }
        var ghosts = engine.GetGhosts();
        if (ghosts.Count > 0) sb.AppendLine($"  Disconnected displays in this layout: {ghosts.Count}");

        var clients = engine.Clients.ToList();
        var modes = clients
            .GroupBy(c => Engine.ModeName(engine.ResolveMode(c)))
            .Select(g => $"{g.Key} ×{g.Count()}");
        sb.AppendLine($"Clients running: {clients.Count}{(clients.Count > 0 ? " (" + string.Join(", ", modes) + ")" : "")}");
        sb.AppendLine($"Layouts: {store.Settings.Layouts.Count}; current has {store.Active.Spots.Count} assigned character(s)");
        sb.AppendLine($"Settings: capture {store.Settings.CaptureMode}, restore guard {(store.Settings.RestoreGuard ? "on" : "off")}, bring followed to front {(store.Settings.RestoreMinimizedOnApply ? "on" : "off")}, " +
                      $"paused {(store.Settings.Paused ? "yes" : "no")}, hotkey {(store.Settings.ReapplyHotkey == null ? "not set" : "set")}");
        sb.AppendLine($"Settings folder: {SettingsStore.Folder}");
        return sb.ToString();
    }
}
