using System.Text.Json;

namespace LandMark.Combat;

/// <summary>
/// Module cycle times from EVE's ESI (Resources/cycle-times.json, built by tools/make-cycle-times.ps1), used
/// to tell when a neut, nos or jam has stopped: its cycle passed without the log showing it again.
/// </summary>
public static class CycleTimes
{
    private static readonly Lazy<Dictionary<string, int>> Table = new(Load);

    /// <summary>Used when the module isn't in the table: the longest normal ship cycle of its kind.</summary>
    public static TimeSpan Default(CombatEffect e) => e == CombatEffect.Jam ? TimeSpan.FromSeconds(20) : TimeSpan.FromSeconds(24);

    public static int Count => Table.Value.Count;

    public static TimeSpan For(CombatEffect effect, string? module) =>
        module != null && Table.Value.TryGetValue(module, out var ms) ? TimeSpan.FromMilliseconds(ms) : Default(effect);

    private static Dictionary<string, int> Load()
    {
        var table = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var s = typeof(CycleTimes).Assembly.GetManifestResourceStream("cycle-times.json");
            if (s == null) { Log.Write("Combat alerts: cycle-times.json is missing; using default cycle times."); return table; }
            using var doc = JsonDocument.Parse(s);
            foreach (var p in doc.RootElement.GetProperty("modules").EnumerateObject())
                if (p.Value.TryGetInt32(out var ms) && ms > 0) table[p.Name] = ms;
        }
        catch (Exception ex) { Log.Write(ex); }
        return table;
    }
}
