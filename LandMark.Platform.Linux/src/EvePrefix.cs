using System.Text.RegularExpressions;

namespace LandMark.Platform.Linux;

/// <summary>Where Steam keeps EVE's Proton prefix, for finding the game logs. Reads Steam's library list, nothing of EVE's.</summary>
internal static partial class EvePrefix
{
    internal const string EveAppId = "8500";

    /// <summary>Steam's own folder (its default library).</summary>
    internal static string SteamHome =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "Steam");

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"")]
    private static partial Regex LibraryPath();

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
