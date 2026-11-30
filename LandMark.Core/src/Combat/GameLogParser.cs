using System.Globalization;
using System.Text.RegularExpressions;

namespace LandMark.Combat;

public enum LogEventKind { Effect, Jump }

/// <summary>
/// One thing a game log line says happened to the log's character. <see cref="Key"/> identifies the source
/// (who and which module), so repeats of the same module can be timed; <see cref="Module"/> is the module
/// name where the line gives one (neut, nos, jam). For a jump, <see cref="From"/> and <see cref="To"/> are the systems.
/// </summary>
public sealed record LogEvent(LogEventKind Kind, DateTime LogTimeUtc, CombatEffect Effect, string Key, string? Module,
    string? From = null, string? To = null);

/// <summary>
/// Reads lines from EVE's game logs (Documents/EVE/logs/Gamelogs). Only lines about the log's own character
/// count: incoming damage, warp scramble / disruption attempts "to you", "You're jammed by", incoming neut and
/// nos (the line's first color is EVE's incoming red), and jumps. Webs, painters and damps aren't logged.
/// </summary>
public static partial class GameLogParser
{
    private const string Incoming = "<color=0xffe57f7f>";
    private const string IncomingDamage = "<color=0xffcc0000>";

    [GeneratedRegex(@"^\[ (\d{4}\.\d\d\.\d\d \d\d:\d\d:\d\d) \] \((\w+)\) (.*)$")]
    private static partial Regex LineRx();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex TagRx();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRx();

    [GeneratedRegex(@"^Jumping from (.+?) to (.+)$")]
    private static partial Regex JumpRx();

    [GeneratedRegex(@"^Warp (scramble|disruption) attempt from (.+?) to you\b")]
    private static partial Regex TackleRx();

    /// <summary>The character a log belongs to, from its header line "Listener: Name".</summary>
    public static string? Listener(string headerLine)
    {
        var t = headerLine.Trim();
        return t.StartsWith("Listener:", StringComparison.Ordinal) ? t["Listener:".Length..].Trim() : null;
    }

    public static string Plain(string raw) => SpaceRx().Replace(TagRx().Replace(raw, " "), " ").Trim();

    public static LogEvent? Parse(string line)
    {
        var m = LineRx().Match(line);
        if (!m.Success) return null;
        if (!DateTime.TryParseExact(m.Groups[1].Value, "yyyy.MM.dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
            return null;
        string kind = m.Groups[2].Value, raw = m.Groups[3].Value;
        var plain = Plain(raw);

        if (kind == "None")
            return JumpRx().Match(plain) is { Success: true } j
                ? new LogEvent(LogEventKind.Jump, at, CombatEffect.Scram, "jump", null, j.Groups[1].Value.Trim(), j.Groups[2].Value.Trim())
                : null;
        if (kind != "combat") return null;

        if (raw.StartsWith(IncomingDamage, StringComparison.Ordinal) && plain.Contains(" from ", StringComparison.Ordinal))
            return new LogEvent(LogEventKind.Effect, at, CombatEffect.Damage, "damage", null);

        var t = TackleRx().Match(plain);
        if (t.Success)
        {
            var effect = t.Groups[1].Value == "scramble" ? CombatEffect.Scram : CombatEffect.Disrupt;
            return new LogEvent(LogEventKind.Effect, at, effect, $"{effect}|{t.Groups[2].Value}", null);
        }

        if (plain.StartsWith("You're jammed by ", StringComparison.Ordinal))
            return new LogEvent(LogEventKind.Effect, at, CombatEffect.Jam, "jam|" + plain["You're jammed by ".Length..], Module(plain));

        if (raw.StartsWith(Incoming, StringComparison.Ordinal)
            && (plain.Contains("energy neutralized", StringComparison.Ordinal) || plain.Contains("energy drained", StringComparison.Ordinal)))
        {
            // "2613 GJ energy neutralized <source> - <module>" / "-10 GJ energy drained to <source> - <module>": drop the amount.
            int gj = plain.IndexOf(" GJ ", StringComparison.Ordinal);
            var rest = gj >= 0 ? plain[(gj + 4)..] : plain;
            return new LogEvent(LogEventKind.Effect, at, CombatEffect.Neut, "neut|" + rest, Module(plain));
        }
        return null;
    }

    /// <summary>The module name: the text after the last " - ".</summary>
    private static string? Module(string plain)
    {
        int i = plain.LastIndexOf(" - ", StringComparison.Ordinal);
        return i >= 0 ? plain[(i + 3)..].Trim() : null;
    }
}
