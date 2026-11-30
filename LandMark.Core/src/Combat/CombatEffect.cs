namespace LandMark.Combat;

/// <summary>The five parts of the border an effect can show on.</summary>
public enum BorderSpot { Corners, Top, Bottom, Left, Right }

/// <summary>Things EVE's game log says are being done to a character, each shown on its own part of the border.</summary>
public enum CombatEffect { Damage, Scram, Disrupt, Jam, Neut }

public static class CombatEffects
{
    /// <summary>Label order along the top of the border: Damage, Scram, Disruption, Jam, Neut / Nos.</summary>
    public static readonly CombatEffect[] All = { CombatEffect.Damage, CombatEffect.Scram, CombatEffect.Disrupt, CombatEffect.Jam, CombatEffect.Neut };

    public static string Name(CombatEffect e) => e switch
    {
        CombatEffect.Damage => "Incoming Damage",
        CombatEffect.Scram => "Warp Scramble",
        CombatEffect.Disrupt => "Warp Disruption",
        CombatEffect.Jam => "ECM Jam",
        _ => "Neut / Nos",
    };

    /// <summary>The short name shown along the top of the border.</summary>
    public static string Tag(CombatEffect e) => e switch
    {
        CombatEffect.Damage => "DAMAGE",
        CombatEffect.Scram => "SCRAM",
        CombatEffect.Disrupt => "DISRUPT",
        CombatEffect.Jam => "JAM",
        _ => "NEUT / NOS",
    };

    /// <summary>Where the effect shows on the border unless the user moves it.</summary>
    public static BorderSpot DefaultSpot(CombatEffect e) => e switch
    {
        CombatEffect.Damage => BorderSpot.Corners,
        CombatEffect.Scram => BorderSpot.Top,
        CombatEffect.Disrupt => BorderSpot.Bottom,
        CombatEffect.Jam => BorderSpot.Right,
        _ => BorderSpot.Left,
    };

    /// <summary>The name of a part of the border, as shown in Settings.</summary>
    public static string SpotName(BorderSpot s) => s switch
    {
        BorderSpot.Corners => "Corners",
        BorderSpot.Top => "Top edge",
        BorderSpot.Bottom => "Bottom edge",
        BorderSpot.Left => "Left edge",
        _ => "Right edge",
    };

    /// <summary>The short name drawn inside the map in Settings.</summary>
    public static string MapName(CombatEffect e) => e switch
    {
        CombatEffect.Damage => "Damage",
        CombatEffect.Scram => "Scram",
        CombatEffect.Disrupt => "Disruption",
        CombatEffect.Jam => "Jam",
        _ => "Neut/Nos",
    };

    /// <summary>
    /// Default colors (#RRGGBB). Chosen to stay apart for normal vision and the three common types of color
    /// blindness: Damage darker than Neut/Nos, Jam darker than Disruption.
    /// </summary>
    public static string DefaultColor(CombatEffect e) => e switch
    {
        CombatEffect.Damage => "#CC0033",
        CombatEffect.Scram => "#0A6CFF",
        CombatEffect.Disrupt => "#A8D8FF",
        CombatEffect.Jam => "#13AE8A",
        _ => "#FFA31A",
    };
}

/// <summary>Which effect shows on each part of the border: always all five effects, each on its own part.</summary>
public sealed class CombatLayout
{
    private readonly Dictionary<CombatEffect, BorderSpot> _spots;

    public static CombatLayout Default { get; } = new(CombatEffects.All.ToDictionary(e => e, CombatEffects.DefaultSpot));

    private CombatLayout(Dictionary<CombatEffect, BorderSpot> spots) => _spots = spots;

    /// <summary>The layout from settings: the defaults with the user's moves applied, or the defaults if they don't add up.</summary>
    public static CombatLayout From(IReadOnlyDictionary<CombatEffect, BorderSpot>? moved)
    {
        var spots = CombatEffects.All.ToDictionary(e => e, e => moved != null && moved.TryGetValue(e, out var s) ? s : CombatEffects.DefaultSpot(e));
        return IsValid(spots) ? new(spots) : Default;
    }

    /// <summary>Each effect on a different part, using all five.</summary>
    public static bool IsValid(IReadOnlyDictionary<CombatEffect, BorderSpot> spots) =>
        CombatEffects.All.All(spots.ContainsKey) && spots.Values.Distinct().Count() == CombatEffects.All.Length
        && spots.Values.All(Enum.IsDefined);

    public BorderSpot SpotOf(CombatEffect e) => _spots[e];
    public CombatEffect At(BorderSpot s) => _spots.First(kv => kv.Value == s).Key;
    public bool IsDefault => CombatEffects.All.All(e => _spots[e] == CombatEffects.DefaultSpot(e));

    /// <summary>Puts <paramref name="e"/> on <paramref name="spot"/>; the effect that was there takes e's old part.</summary>
    public CombatLayout Move(CombatEffect e, BorderSpot spot, out CombatEffect swapped)
    {
        swapped = At(spot);
        var spots = new Dictionary<CombatEffect, BorderSpot>(_spots) { [swapped] = _spots[e] };
        spots[e] = spot;
        return new(spots);
    }

    /// <summary>The parts that differ from the default, for saving.</summary>
    public Dictionary<CombatEffect, BorderSpot> Moves() =>
        _spots.Where(kv => kv.Value != CombatEffects.DefaultSpot(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
}

/// <summary>Which effect each part of the border shows; null parts stay dark.</summary>
public readonly record struct BorderZones(CombatEffect? Top, CombatEffect? Bottom, CombatEffect? Left, CombatEffect? Right, CombatEffect? Corners)
{
    public bool IsEmpty => Top == null && Bottom == null && Left == null && Right == null && Corners == null;

    /// <summary>
    /// Each active effect on its part of <paramref name="layout"/>. With <paramref name="spareEdges"/>, opposite
    /// edges share: one of top/bottom (or left/right) alone takes both, a pair with nothing active lends its edges
    /// to the other pair, and the corner effect alone lights the whole border.
    /// </summary>
    public static BorderZones For(IReadOnlySet<CombatEffect> on, bool spareEdges, CombatLayout layout)
    {
        CombatEffect? At(BorderSpot s) => layout.At(s) is var e && on.Contains(e) ? e : null;
        CombatEffect? top = At(BorderSpot.Top), bottom = At(BorderSpot.Bottom), left = At(BorderSpot.Left), right = At(BorderSpot.Right), corners = At(BorderSpot.Corners);
        if (!spareEdges) return new(top, bottom, left, right, corners);

        var tb = Pair(top, bottom);
        var lr = Pair(left, right);
        tb ??= lr;
        lr ??= tb;
        if (tb == null && corners != null) tb = lr = (corners.Value, corners.Value);
        if (tb == null || lr == null) return default;
        return new(tb.Value.A, tb.Value.B, lr.Value.A, lr.Value.B, corners);
    }

    /// <summary>Every effect on its part, as in the map in Settings.</summary>
    public static BorderZones All(CombatLayout layout) =>
        For(new HashSet<CombatEffect>(CombatEffects.All), spareEdges: false, layout);

    private static (CombatEffect A, CombatEffect B)? Pair(CombatEffect? a, CombatEffect? b) =>
        a != null || b != null ? ((a ?? b)!.Value, (b ?? a)!.Value) : null;
}
