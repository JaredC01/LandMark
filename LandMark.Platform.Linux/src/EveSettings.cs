using System.Text.RegularExpressions;

namespace LandMark.Platform.Linux;

/// <summary>
/// EVE's own Display Mode setting, read from its settings in the Proton prefix
/// (<c>…/compatdata/8500/pfx/drive_c/users/steamuser/AppData/Local/CCP/EVE/&lt;install&gt;/settings_&lt;profile&gt;/core_public__.yaml</c>).
///
/// Needed because a Fixed Window client that exactly covers a display looks like a Fullscreen one from outside:
/// Wine marks any borderless window that covers a display as full screen (and keeps doing so). Windows tells them
/// apart by exclusive full screen, which doesn't exist here. The newest settings file wins when there are several.
/// </summary>
internal static partial class EveSettings
{
    internal const string EveAppId = "8500";

    /// <summary>Steam's own folder (its default library).</summary>
    internal static string SteamHome =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "Steam");

    /// <summary>EVE's WindowMode value for Fixed Window (seen 2026-12-11 with clients set to Fixed Window).</summary>
    private const int FixedWindowMode = 2;

    private static readonly object Lock = new();
    private static string? _file;
    private static DateTime _fileTime;
    private static int? _mode;
    private static DateTime _nextLook;

    [GeneratedRegex(@"^\s*WindowMode:\s*\[\s*\d+\s*,\s*(\d+)\s*\]", RegexOptions.Multiline)]
    private static partial Regex WindowModeLine();

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"")]
    private static partial Regex LibraryPath();

    /// <summary>True when EVE is set to Fixed Window, false for another mode, null when its settings can't be found.</summary>
    public static bool? IsFixedWindow()
    {
        lock (Lock)
        {
            try
            {
                var now = DateTime.UtcNow;
                if (now >= _nextLook)
                {
                    // Look for the newest settings file now and then; read it again whenever it changes.
                    _nextLook = now.AddSeconds(30);
                    _file = FindNewest();
                }
                if (_file == null) return null;
                var time = File.GetLastWriteTimeUtc(_file);
                if (time != _fileTime)
                {
                    _fileTime = time;
                    var m = WindowModeLine().Match(File.ReadAllText(_file));
                    _mode = m.Success ? int.Parse(m.Groups[1].Value) : null;
                }
                return _mode is { } mode ? mode == FixedWindowMode : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private static string? FindNewest() =>
        Prefixes()
            .Select(p => Path.Combine(p, "drive_c", "users", "steamuser", "AppData", "Local", "CCP", "EVE"))
            .Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "core_public__.yaml", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2 }))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();

    /// <summary>EVE's Proton prefix in each Steam library (Steam's own folder, plus any listed in libraryfolders.vdf).</summary>
    internal static IEnumerable<string> Prefixes()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var steamRoots = new[]
        {
            SteamHome,
            Path.Combine(home, ".steam", "steam"),
        };
        var libraries = new HashSet<string>();
        foreach (var root in steamRoots)
        {
            if (!Directory.Exists(root)) continue;
            libraries.Add(Path.GetFullPath(root));
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            foreach (Match m in LibraryPath().Matches(File.ReadAllText(vdf)))
                libraries.Add(Path.GetFullPath(m.Groups[1].Value.Replace(@"\\", @"\")));
        }
        return libraries
            .Select(l => Path.Combine(l, "steamapps", "compatdata", EveAppId, "pfx"))
            .Where(Directory.Exists);
    }
}
