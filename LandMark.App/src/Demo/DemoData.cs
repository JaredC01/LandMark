#if DEBUG
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LandMark.Demo;

/// <summary>
/// The demo's generic characters, monitors and layouts (no real player's data, by rule). Written fresh to the demo
/// settings folder each time demo mode starts.
/// </summary>
internal static class DemoData
{
    public const string Left = "DEMO-LEFT", Middle = "DEMO-MIDDLE", Right = "DEMO-RIGHT";

    /// <summary>The client with keyboard focus (gets the Focused tag and full volume).</summary>
    public const string Focused = "PvP Main";

    /// <summary>Running pretend clients: name, window mode, minimized, and where the window is now.</summary>
    public static readonly (string Name, ClientMode Mode, bool Minimized, string Monitor, Zone Zone)[] Running =
    [
        ("PvP Main", ClientMode.FixedWindow, false, Middle, Zone.Full),
        ("Logi Alt", ClientMode.FixedWindow, false, Left, Zone.Full),
        ("Scout", ClientMode.FixedWindow, false, Left, Zone.Full),
        ("Hauler", ClientMode.Windowed, false, Right, Zone.BottomHalf),
        ("Mining Alt", ClientMode.FixedWindow, true, Right, Zone.TopLeft),
        ("Orca Booster", ClientMode.FixedWindow, true, Right, Zone.TopRight),
    ];

    /// <summary>Characters LandMark has seen; Cyno Alt and Market Alt aren't running.</summary>
    private static readonly string[] Characters =
        ["PvP Main", "Logi Alt", "Scout", "Cyno Alt", "Mining Alt", "Orca Booster", "Hauler", "Market Alt"];

    public static void Write(string path)
    {
        var s = new AppSettings
        {
            ActiveLayout = "PvP Layout",
            // Test scripts pick light or dark (--demo-appearance=Light); otherwise the system's choice.
            Appearance = DemoMode.Appearance,
            Characters = Characters.ToList(),
            StartWithWindows = false,
            NotifyNewCharacters = false,
            CharacterSort = CharacterSort.ByMonitor,
            CycleHotkey = new HotkeySetting { Display = PlatformFactory.IsMac ? "Control + Shift + F11" : "Ctrl + Shift + F11", Key = 0x7A, Modifiers = 6 },
            ReapplyHotkey = new HotkeySetting { Display = PlatformFactory.IsMac ? "Control + Option + Shift + F12" : "Ctrl + Alt + Shift + F12", Key = 0x7B, Modifiers = 7 },
            Monitors =
            [
                new KnownMonitor { Id = Left, Model = "Monitor", X = -2560, Y = 0, Width = 2560, Height = 1440 },
                new KnownMonitor { Id = Middle, Model = "Monitor", X = 0, Y = 0, Width = 2560, Height = 1440 },
                new KnownMonitor { Id = Right, Model = "Monitor", X = 2560, Y = 0, Width = 2560, Height = 1440 },
            ],
            AudioEnabled = true,
            BackgroundAudio = BackgroundAudio.Quieter,
            AudioQuieterDb = -12,
            BalanceMode = AudioMode.ByMonitor,
            PitchMode = AudioMode.PerCharacter,
            CharacterAudio = new(StringComparer.OrdinalIgnoreCase)
            {
                ["Logi Alt"] = new() { Pitch = 2 },
                ["Scout"] = new() { Pitch = -3 },
                ["Hauler"] = new() { Mute = true },
            },
            CombatAlerts = new CombatAlertSettings { Enabled = true, ShowNames = true },
            Nicknames = new(StringComparer.OrdinalIgnoreCase)
            {
                ["Scout"] = new() { Name = "Eyes", Use = true },
                ["Logi Alt"] = new() { Name = "Logi", Use = true },
                ["Cyno Alt"] = new() { Name = "Bridge", Use = false },
            },
            LastModes = new(StringComparer.OrdinalIgnoreCase)
            {
                ["Cyno Alt"] = ClientMode.FixedWindow,
                ["Market Alt"] = ClientMode.FixedWindow,
            },
        };
        foreach (var (name, mode, _, _, _) in Running) s.LastModes[name] = mode;

        static Spot At(string monitor, Zone zone) => new() { MonitorId = monitor, Zone = zone };
        var pvp = new Layout { Name = "PvP Layout" };
        pvp.Spots["PvP Main"] = At(Middle, Zone.Full);
        pvp.Spots["Logi Alt"] = At(Left, Zone.Full);
        pvp.Spots["Scout"] = At(Left, Zone.Full);
        pvp.Spots["Cyno Alt"] = At(Right, Zone.TopHalf);
        pvp.Spots["Hauler"] = At(Right, Zone.BottomHalf);
        pvp.StackOrder[$"{Left}|{Zone.Full}"] = ["Logi Alt", "Scout"];
        pvp.IgnoreShowAll.Add("Cyno Alt");
        pvp.CombatOff["Hauler"] = [LandMark.Combat.CombatEffect.Damage];

        var mining = new Layout { Name = "Mining Layout" };
        mining.Spots["Mining Alt"] = At(Middle, Zone.LeftHalf);
        mining.Spots["Orca Booster"] = At(Middle, Zone.RightHalf);
        mining.Spots["Hauler"] = At(Right, Zone.Full);
        mining.Spots["Scout"] = At(Left, Zone.TopLeft);
        mining.CombatOff["Mining Alt"] = [LandMark.Combat.CombatEffect.Damage];
        mining.CombatOff["Orca Booster"] = [LandMark.Combat.CombatEffect.Damage];

        var trade = new Layout { Name = "Trade Hub Layout" };
        trade.Spots["Market Alt"] = At(Middle, Zone.Full);
        trade.Spots["Hauler"] = At(Right, Zone.LeftHalf);
        trade.Spots["PvP Main"] = At(Left, Zone.Full);

        s.Layouts = [pvp, mining, trade];
        var options = new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
        File.WriteAllText(path, JsonSerializer.Serialize(s, options));
    }
}
#endif
