namespace LandMark.Combat;

/// <summary>
/// Which effects are active on each character, and when they end. Every effect has a timer
/// (<see cref="CombatTimer"/>) counted from its latest log line; a new line starts it again, so a module that cycles
/// slower than the timer flashes once per cycle instead of staying lit between cycles.
/// <list type="bullet">
/// <item>The client you're in (focused): the alert lasts <see cref="CombatTimer.Focused"/> seconds. Clicking into a
/// client therefore clears an alert that's older than that.</item>
/// <item>Every other client (background): <see cref="CombatTimer.Background"/> seconds, or until you click into it
/// when <see cref="CombatTimer.UntilFocused"/> is on.</item>
/// <item>A gate jump clears Scram and Disruption.</item>
/// </list>
/// An alert that has ended is dropped, so it never comes back without a new log line. Times are when LandMark read the
/// line, not the log's own time.
/// </summary>
public sealed class CombatTracker
{
    private readonly Dictionary<string, Dictionary<string, (CombatEffect Effect, DateTime SeenAt)>> _byCharacter =
        new(StringComparer.OrdinalIgnoreCase);

    public void Clear() => _byCharacter.Clear();

    public void Add(string character, LogEvent ev, DateTime now)
    {
        if (!_byCharacter.TryGetValue(character, out var entries)) _byCharacter[character] = entries = new();
        if (ev.Kind == LogEventKind.Jump)
        {
            foreach (var key in entries.Where(kv => kv.Value.Effect is CombatEffect.Scram or CombatEffect.Disrupt).Select(kv => kv.Key).ToList())
                entries.Remove(key);
            return;
        }
        entries[ev.Key] = (ev.Effect, now);
    }

    /// <summary>
    /// Active effects for a character now, dropping the ones that have ended. <paramref name="focused"/>: the
    /// character's client is the one you're in.
    /// </summary>
    public HashSet<CombatEffect> Active(string character, bool focused, Func<CombatEffect, CombatTimer> timerOf, DateTime now)
    {
        var set = new HashSet<CombatEffect>();
        if (!_byCharacter.TryGetValue(character, out var entries)) return set;
        foreach (var (key, (effect, seenAt)) in entries.ToList())
        {
            var timer = timerOf(effect);
            var age = now - seenAt;
            bool alive = focused ? age <= TimeSpan.FromSeconds(timer.Focused)
                : timer.UntilFocused || age <= TimeSpan.FromSeconds(timer.Background);
            if (alive) set.Add(effect);
            else entries.Remove(key);
        }
        return set;
    }
}
