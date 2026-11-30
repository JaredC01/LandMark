namespace LandMark.Combat;

/// <summary>
/// Which effects are active on each character, and when they end:
/// <list type="bullet">
/// <item>Neut/Nos and Jam: when the module's cycle (from <see cref="CycleTimes"/>, or the gap seen between its
/// lines if that's longer) plus 2 s passes without the log showing it again. Log times are whole seconds.</item>
/// <item>Scram and Disruption: EVE logs them once when applied, not every cycle, so they stay until the
/// character jumps or the user brings that client to the front.</item>
/// <item>Damage: a set time after the last hit.</item>
/// </list>
/// Times are when LandMark read the line (log times are only used to measure gaps between repeats).
/// </summary>
public sealed class CombatTracker
{
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(2);

    private sealed class Entry
    {
        public required CombatEffect Effect;
        public required DateTime SeenAt;      // when LandMark read the latest line
        public required DateTime LogTime;     // that line's own time
        public TimeSpan Cycle;
        public TimeSpan Gap;
    }

    private readonly Dictionary<string, Dictionary<string, Entry>> _byCharacter = new(StringComparer.OrdinalIgnoreCase);

    public TimeSpan DamageTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public void Clear() => _byCharacter.Clear();

    public void Add(string character, LogEvent ev, DateTime now)
    {
        if (!_byCharacter.TryGetValue(character, out var entries)) _byCharacter[character] = entries = new();
        if (ev.Kind == LogEventKind.Jump)
        {
            ClearTackle(entries);
            return;
        }
        if (entries.TryGetValue(ev.Key, out var e))
        {
            var gap = ev.LogTimeUtc - e.LogTime;
            if (gap >= TimeSpan.FromSeconds(1) && gap <= TimeSpan.FromSeconds(90)) e.Gap = gap;
            e.SeenAt = now;
            e.LogTime = ev.LogTimeUtc;
            return;
        }
        entries[ev.Key] = new Entry { Effect = ev.Effect, SeenAt = now, LogTime = ev.LogTimeUtc, Cycle = CycleTimes.For(ev.Effect, ev.Module) };
    }

    /// <summary>The user brought this character's client to the front: Scram and Disruption count as seen.</summary>
    public void Focused(string character)
    {
        if (_byCharacter.TryGetValue(character, out var entries)) ClearTackle(entries);
    }

    private static void ClearTackle(Dictionary<string, Entry> entries)
    {
        foreach (var key in entries.Where(kv => kv.Value.Effect is CombatEffect.Scram or CombatEffect.Disrupt).Select(kv => kv.Key).ToList())
            entries.Remove(key);
    }

    /// <summary>Active effects for a character now, dropping the ones that have ended.</summary>
    public HashSet<CombatEffect> Active(string character, DateTime now)
    {
        var set = new HashSet<CombatEffect>();
        if (!_byCharacter.TryGetValue(character, out var entries)) return set;
        foreach (var (key, e) in entries.ToList())
        {
            bool alive = e.Effect switch
            {
                CombatEffect.Scram or CombatEffect.Disrupt => true,
                CombatEffect.Damage => now - e.SeenAt <= DamageTimeout,
                _ => now - e.SeenAt <= (e.Gap > e.Cycle ? e.Gap : e.Cycle) + Slack,
            };
            if (alive) set.Add(e.Effect);
            else entries.Remove(key);
        }
        return set;
    }
}
