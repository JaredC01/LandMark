using System.Text.Json.Nodes;

namespace LandMark.Platform.Linux;

/// <summary>Focus commands that KWin hasn't fetched yet.</summary>
internal static class FocusCommands
{
    /// <summary>
    /// Whether a newer focus command makes an unsent one unnecessary: it also says how each overlay of that one should
    /// be. One for another monitor doesn't, and dropping it would leave that monitor's names and covers half changed.
    /// Both then run, in order.
    /// </summary>
    public static bool Replaces(JsonObject newer, JsonObject older) => Overlays(older).All(Overlays(newer).ToHashSet().Contains);

    private static IEnumerable<string> Overlays(JsonObject command) =>
        new[] { "show", "hide", "covers" }.SelectMany(list => command[list] as JsonArray ?? []).Select(title => (string)title!);
}
