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
/// An alert that has ended is dropped, so it never comes back without a new log line.
/// <para>A line read late (a stalled read catching up) only lasts what's left of its time, and a line over 30 s late is
/// ignored. Lateness is measured against the quickest delivery seen in the last 5 minutes, never the computer's
/// clock alone: the log uses EVE's server time, and a PC clock that's off by a few seconds would make every line look
/// late (seen 2026-12-17 with a clock 16 s fast). Two seconds are allowed for the log's whole-second times.</para>
/// </summary>
public sealed class CombatTracker
{
    private readonly Dictionary<string, Dictionary<string, (CombatEffect Effect, DateTime SeenAt)>> _byCharacter =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan Allowance = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxLate = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OffsetLife = TimeSpan.FromMinutes(5);

    // The quickest delivery seen (read time minus log time). It holds the PC clock's offset from EVE's server time.
    private TimeSpan? _offset;
    private DateTime _offsetAt;

    public void Clear() => _byCharacter.Clear();

    /// <summary>
    /// Notes how quickly lines arrive. Pass every line read in one go before adding any of them, so a stalled read
    /// that catches up is measured against its newest line.
    /// </summary>
    public void Learn(IEnumerable<LogEvent> events, DateTime now)
    {
        foreach (var ev in events)
        {
            var delay = now - ev.LogTimeUtc;
            if (_offset is not { } offset || delay < offset || now - _offsetAt > OffsetLife)
                (_offset, _offsetAt) = (delay, now);
            else if (delay - offset <= Allowance)
                _offsetAt = now;
        }
    }

    /// <summary>
    /// When a line counts as seen: now if it arrived as quickly as lines usually do, earlier if it's late, null if
    /// it's too late to show.
    /// </summary>
    public DateTime? SeenAt(LogEvent ev, DateTime now)
    {
        Learn([ev], now);
        var late = now - ev.LogTimeUtc - _offset!.Value - Allowance;
        if (late <= TimeSpan.Zero) return now;
        return late > MaxLate ? null : now - late;
    }

    /// <summary>Adds a log line. Returns when it counts as seen, or null if it was too late and was ignored.</summary>
    public DateTime? Add(string character, LogEvent ev, DateTime now)
    {
        if (SeenAt(ev, now) is not { } seen) return null;
        if (!_byCharacter.TryGetValue(character, out var entries)) _byCharacter[character] = entries = new();
        if (ev.Kind == LogEventKind.Jump)
        {
            foreach (var key in entries.Where(kv => kv.Value.Effect is CombatEffect.Scram or CombatEffect.Disrupt).Select(kv => kv.Key).ToList())
                entries.Remove(key);
            return seen;
        }
        entries[ev.Key] = (ev.Effect, seen);
        return seen;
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
