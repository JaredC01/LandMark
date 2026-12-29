namespace LandMark;

/// <summary>
/// One global hotkey: Reapply Layout, Cycle Stacked Clients, or a layout's own. The number is also the ID it's
/// registered with (Windows and macOS). A layout's number only lasts while LandMark runs; its hotkey is saved
/// in the layout itself.
/// </summary>
public readonly record struct HotkeyId(int Value)
{
    private const int FirstLayout = 100;

    public static readonly HotkeyId Reapply = new(1);
    public static readonly HotkeyId CycleStack = new(2);

    internal static HotkeyId ForLayout(int number) => new(FirstLayout + number);

    public bool IsLayout => Value >= FirstLayout;
}

/// <summary>Every hotkey the user has saved, whichever setting or layout holds it.</summary>
public sealed class HotkeyBook(SettingsStore store)
{
    // By reference, so renaming a layout keeps its number and two layouts are never mixed up.
    private readonly Dictionary<Layout, int> _numbers = new(ReferenceEqualityComparer.Instance);

    public HotkeyId IdOf(Layout layout)
    {
        if (!_numbers.TryGetValue(layout, out int n)) _numbers[layout] = n = _numbers.Count + 1;
        return HotkeyId.ForLayout(n);
    }

    /// <summary>The layout a hotkey belongs to; null for the others, and for a layout that's been deleted.</summary>
    public Layout? LayoutOf(HotkeyId id) => id.IsLayout ? store.Settings.Layouts.FirstOrDefault(l => IdOf(l) == id) : null;

    /// <summary>The saved hotkey, or null when it isn't set.</summary>
    public HotkeySetting? Saved(HotkeyId id) =>
        id == HotkeyId.Reapply ? store.Settings.ReapplyHotkey
        : id == HotkeyId.CycleStack ? store.Settings.CycleHotkey
        : LayoutOf(id)?.Hotkey;

    /// <summary>Saves a hotkey, or clears it with null.</summary>
    public void Save(HotkeyId id, HotkeySetting? hotkey)
    {
        if (id == HotkeyId.Reapply) store.Settings.ReapplyHotkey = hotkey;
        else if (id == HotkeyId.CycleStack) store.Settings.CycleHotkey = hotkey;
        else if (LayoutOf(id) is { } layout) layout.Hotkey = hotkey;
        else return;
        store.Save();
    }

    /// <summary>What a hotkey does, as shown to the user.</summary>
    public string Name(HotkeyId id) =>
        id == HotkeyId.Reapply ? "Reapply Layout"
        : id == HotkeyId.CycleStack ? "Cycle Stacked Clients"
        : LayoutOf(id) is { } layout ? $"\"{layout.Name}\"" : "Layout";

    /// <summary>Every hotkey that's set: the two in Settings first, then the layouts' in list order.</summary>
    public IReadOnlyList<(HotkeyId Id, HotkeySetting Hotkey)> All()
    {
        var ids = new List<HotkeyId> { HotkeyId.Reapply, HotkeyId.CycleStack };
        ids.AddRange(store.Settings.Layouts.Select(IdOf));
        return ids.Where(id => Saved(id) != null).Select(id => (id, Saved(id)!)).ToList();
    }

    /// <summary>Another hotkey that already uses this combination, or null.</summary>
    public HotkeyId? TakenBy(HotkeySetting hotkey, HotkeyId except)
    {
        foreach (var (id, used) in All())
            if (id != except && used.Key == hotkey.Key && used.Modifiers == hotkey.Modifiers) return id;
        return null;
    }
}
