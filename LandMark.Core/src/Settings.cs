using System.Text.Json;
using System.Text.Json.Serialization;

namespace LandMark;

public enum Zone { Full, LeftHalf, RightHalf, TopHalf, BottomHalf, TopLeft, TopRight, BottomLeft, BottomRight }
public enum TaskbarPref { Default, Show, Hide }
public enum CaptureMode { NearestZone, ExactPosition }
public enum ClientMode { Unknown, Windowed, FixedWindow, Fullscreen }
public enum AppearanceMode { System, Light, Dark }
/// <summary>How the layout list (and everything that lists layouts) is ordered.</summary>
public enum LayoutSort { Alphabetical, Custom }
/// <summary>How the character list is ordered: by name, grouped by monitor (stacks in stack order), or running first.</summary>
public enum CharacterSort { Alphabetical, ByMonitor, Running }
/// <summary>Which ear a client is heard in when client audio is on. Left and Right are fully one-ear.</summary>
public enum AudioSide { Left, Center, Right }
/// <summary>Where each client's side came from before 0.6.0 (read from older settings files only).</summary>
public enum AudioSideMode { ByMonitor, Manual, Off }
/// <summary>
/// Where a client's Balance or Pitch comes from (Settings › Client Audio): nothing (Off), the monitor its window
/// is on, the character (the same in every layout), or the character in the active layout.
/// </summary>
public enum AudioMode { Off, ByMonitor, PerCharacter, PerLayout }
/// <summary>How background clients (every EVE client but the focused one) play.</summary>
public enum BackgroundAudio { Standard, Quieter, Muted }

/// <summary>
/// A character's client audio settings for every layout: its Per Character balance (<see cref="Side"/>) and pitch,
/// and Mute (always per character).
/// </summary>
public sealed class CharacterAudio
{
    public AudioSide Side { get; set; } = AudioSide.Center;
    /// <summary>Semitones, −12 to +12.</summary>
    public int Pitch { get; set; }
    public bool Mute { get; set; }
}

/// <summary>
/// A character's nickname (all layouts). While <see cref="Use"/> is on, LandMark shows <see cref="Name"/> instead of the
/// character's name on the map, stack tags, alert bubbles, the tray and Close All Clients (the character list shows
/// both). Saved and logged under the real name; the pipe to Macro Deck keeps real names so its buttons stay matched.
/// </summary>
public sealed class CharacterNickname
{
    public string Name { get; set; } = "";
    public bool Use { get; set; }
}

/// <summary>Exact window position saved by "Capture current windows", as an offset from the monitor's top-left, in real pixels.</summary>
public sealed record ExactRect(int X, int Y, int Width, int Height);

/// <summary>Where a character's window belongs.</summary>
public sealed class Spot
{
    public string MonitorId { get; set; } = "";
    public Zone Zone { get; set; } = Zone.Full;
    public TaskbarPref Taskbar { get; set; } = TaskbarPref.Default;
    public ExactRect? Exact { get; set; }

    public Spot Clone() => new() { MonitorId = MonitorId, Zone = Zone, Taskbar = Taskbar, Exact = Exact };
}

public sealed class Layout
{
    public string Name { get; set; } = "";
    public Dictionary<string, Spot> Spots { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Characters this layout skips in Show All and Hide All (the row switch: Skipped).</summary>
    public List<string> IgnoreShowAll { get; set; } = new();
    /// <summary>Combat alerts this layout turns off, by character (the row's Combat squares). Missing means all on.</summary>
    public Dictionary<string, List<LandMark.Combat.CombatEffect>> CombatOff { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// Stack order per monitor ID: characters set to Full on the same monitor, front (1) first. Only an
    /// ordering hint: who is in a stack comes from <see cref="Spots"/>; anyone missing here goes after, by name.
    /// </summary>
    public Dictionary<string, List<string>> StackOrder { get; set; } = new();
    /// <summary>
    /// Monitors (by ID) whose side-by-side stacks Cycle Stacked Clients moves on together, so clients with the same
    /// number are in front at the same time. The others cycle each stack on its own.
    /// </summary>
    public List<string> CycleTogether { get; set; } = new();
    /// <summary>Per Layout balance by character. Missing means the character's Per Character balance.</summary>
    public Dictionary<string, AudioSide> Balance { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Per Layout pitch by character, in semitones. Missing means the character's Per Character pitch.</summary>
    public Dictionary<string, int> Pitch { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Applies this layout from anywhere. Off until set; a copy of the layout starts without one.</summary>
    public HotkeySetting? Hotkey { get; set; }
}

/// <summary>A monitor LandMark has seen, remembered so a disconnected one can still be shown.</summary>
public sealed class KnownMonitor
{
    public string Id { get; set; } = "";
    public string Model { get; set; } = "";
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool TaskbarDefault { get; set; } = true;
    /// <summary>Pitch for clients on this monitor while Pitch is By Monitor, in semitones (the same in every layout).</summary>
    public int Pitch { get; set; }

    [JsonIgnore]
    public Rectangle Bounds => new(X, Y, Width, Height);
}

public sealed class HotkeySetting
{
    public uint Modifiers { get; set; }
    public uint Key { get; set; }
    public string Display { get; set; } = "";
}

public sealed class AppSettings
{
    public List<Layout> Layouts { get; set; } = new();
    public string ActiveLayout { get; set; } = "";
    public List<KnownMonitor> Monitors { get; set; } = new();
    public List<string> Characters { get; set; } = new();
    public CaptureMode CaptureMode { get; set; } = CaptureMode.NearestZone;
    public HotkeySetting? ReapplyHotkey { get; set; }
    /// <summary>Cycle stacked clients: brings the next client in a stack to the front. Off until set.</summary>
    public HotkeySetting? CycleHotkey { get; set; }
    /// <summary>When the names of a stack's clients show over it.</summary>
    public StackNamesMode StackNames { get; set; } = StackNamesMode.WhileSwitching;
    /// <summary>Order of the character list.</summary>
    public CharacterSort CharacterSort { get; set; } = CharacterSort.Alphabetical;
    public bool StartWithWindows { get; set; } = true;
    public bool NotifyNewCharacters { get; set; } = true;
    /// <summary>Look for a newer LandMark at start and once a day. Nothing is downloaded until asked for.</summary>
    public bool CheckForUpdates { get; set; } = true;
    /// <summary>Put clients back if EVE moves them after a restore or a Windowed / Fixed Window mode change.</summary>
    public bool RestoreGuard { get; set; } = true;
    public bool RestoreMinimizedOnApply { get; set; } = true;
    public bool Paused { get; set; }
    public AppearanceMode Appearance { get; set; } = AppearanceMode.System;
    /// <summary>
    /// Order of the layout list, the tray / menu bar Load layout menu, and the Macro Deck plugin. Custom uses
    /// the order of <see cref="Layouts"/>, which the user arranges by dragging.
    /// </summary>
    public LayoutSort LayoutSort { get; set; } = LayoutSort.Alphabetical;
    /// <summary>Width of the layout list in the window, in device-independent pixels.</summary>
    public double LayoutListWidth { get; set; } = 232;
    /// <summary>Each character's last seen window mode, so a minimized client's mode is known after a restart.</summary>
    public Dictionary<string, ClientMode> LastModes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Client audio (off by default).
    /// <summary>Route EVE client audio through LandMark.</summary>
    public bool AudioEnabled { get; set; }
    /// <summary>How background (not focused) clients play.</summary>
    public BackgroundAudio BackgroundAudio { get; set; } = BackgroundAudio.Standard;
    /// <summary>How much quieter background clients play with <see cref="BackgroundAudio.Quieter"/>, in dB (−1 to −30).
    /// Kept while another choice is picked.</summary>
    public double AudioQuieterDb { get; set; } = -12;
    /// <summary>Where each client's balance (left, both or right ear) comes from.</summary>
    public AudioMode BalanceMode { get; set; } = AudioMode.Off;
    /// <summary>Where each client's pitch comes from.</summary>
    public AudioMode PitchMode { get; set; } = AudioMode.Off;
    // Before 0.6.0: read from older settings files, turned into the settings above, then no longer written.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? AudioQuieter { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? AudioMuteBackground { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AudioSideMode? AudioSideMode { get; set; }
    /// <summary>Output device ID, or null for the system default.</summary>
    public string? AudioOutputDevice { get; set; }
    /// <summary>The chosen output's name, so Settings can name it while it isn't connected.</summary>
    public string? AudioOutputDeviceName { get; set; }
    public Dictionary<string, CharacterAudio> CharacterAudio { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Nicknames by character name (Settings › Characters).</summary>
    public Dictionary<string, CharacterNickname> Nicknames { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The character's nickname while it's in use, otherwise null.</summary>
    public string? NicknameInUse(string character) =>
        Nicknames.TryGetValue(character, out var n) && n.Use && !string.IsNullOrWhiteSpace(n.Name) ? n.Name.Trim() : null;

    /// <summary>What LandMark shows for a character outside the character list: its nickname while in use, else its name.</summary>
    public string DisplayName(string character) => NicknameInUse(character) ?? character;

    /// <summary>Combat alerts: a border around a client while the game log shows it under attack (off by default).</summary>
    public CombatAlertSettings CombatAlerts { get; set; } = new();
}

/// <summary>Settings › General › Hotkeys › Stack Names. A combat alert shows them either way.</summary>
public enum StackNamesMode
{
    /// <summary>For a moment after each Cycle Stacked Clients press (not over Windowed clients: their title bar has the name).</summary>
    WhileSwitching,
    /// <summary>All the time, unless another app covers them.</summary>
    Always,
}

public enum CombatFlash { Off, Slow, Normal, Fast }

/// <summary>Settings › Combat Alerts.</summary>
public sealed class CombatAlertSettings
{
    public bool Enabled { get; set; }
    /// <summary>Effects to show; a missing entry means shown.</summary>
    public Dictionary<LandMark.Combat.CombatEffect, bool> Watch { get; set; } = new();
    /// <summary>Custom colors (#RRGGBB); a missing entry means the default.</summary>
    public Dictionary<LandMark.Combat.CombatEffect, string> Colors { get; set; } = new();
    /// <summary>Effects moved off their default part of the border; a missing entry means the default.</summary>
    public Dictionary<LandMark.Combat.CombatEffect, LandMark.Combat.BorderSpot> Layout { get; set; } = new();
    /// <summary>Let an effect fill edges nothing else is using.</summary>
    public bool SpareEdges { get; set; } = true;
    /// <summary>Show the names of active effects along the top of the border. On by default: every option starts on
    /// (only the main switch starts off), so it's easier to turn off what you don't want than to discover it.</summary>
    public bool ShowNames { get; set; } = true;
    public CombatFlash Flash { get; set; } = CombatFlash.Normal;
    public bool Glow { get; set; } = true;
    /// <summary>Border width in pixels (4–14).</summary>
    public int BorderWidth { get; set; } = 8;
    /// <summary>How long each effect's alert lasts; a missing entry means the defaults (<see cref="CombatTimer.Default"/>).
    /// Replaces the old DamageSeconds and module cycle times (settings.json files that still have DamageSeconds
    /// just ignore it).</summary>
    public Dictionary<LandMark.Combat.CombatEffect, CombatTimer> Timers { get; set; } = new();
    /// <summary>Show a bubble when a character behind others in its stack jumps to another system.</summary>
    public bool StackJumps { get; set; } = true;
    /// <summary>Include the system it jumped from in that bubble ("Jita → Perimeter").</summary>
    public bool StackJumpFrom { get; set; } = true;
    /// <summary>How long that bubble stays, in seconds (3–30), unless the client is brought forward first.</summary>
    public int StackJumpSeconds { get; set; } = 8;

    public bool Watches(LandMark.Combat.CombatEffect e) => !Watch.TryGetValue(e, out var on) || on;

    public CombatTimer TimerOf(LandMark.Combat.CombatEffect e) => Timers.TryGetValue(e, out var t) ? t : CombatTimer.Default(e);

    /// <summary>Saves an effect's timer, dropping the entry when it matches the default.</summary>
    public void SetTimer(LandMark.Combat.CombatEffect e, CombatTimer t)
    {
        t = t.Clamped();
        if (t == CombatTimer.Default(e)) Timers.Remove(e);
        else Timers[e] = t;
    }

    public string ColorOf(LandMark.Combat.CombatEffect e) =>
        Colors.TryGetValue(e, out var c) && IsColor(c) ? c : LandMark.Combat.CombatEffects.DefaultColor(e);

    /// <summary>Where each effect shows (always a full, valid layout).</summary>
    public LandMark.Combat.CombatLayout Spots => LandMark.Combat.CombatLayout.From(Layout);

    public static bool IsColor(string? s) =>
        s is { Length: 7 } && s[0] == '#' && s.Skip(1).All(Uri.IsHexDigit);

    /// <summary>Flash period in ms, or 0 for a steady border.</summary>
    public int FlashMs => Flash switch { CombatFlash.Slow => 1400, CombatFlash.Normal => 900, CombatFlash.Fast => 500, _ => 0 };

    internal void Normalize()
    {
        Watch ??= new();
        Colors = (Colors ?? new()).Where(kv => IsColor(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value.ToUpperInvariant());
        Layout = LandMark.Combat.CombatLayout.From(Layout).Moves();
        BorderWidth = Math.Clamp(BorderWidth, 4, 14);
        Timers = (Timers ?? new()).Where(kv => Enum.IsDefined(kv.Key) && kv.Value != null)
            .Select(kv => (kv.Key, Value: kv.Value.Clamped()))
            .Where(kv => kv.Value != CombatTimer.Default(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        StackJumpSeconds = Math.Clamp(StackJumpSeconds, 3, 30);
    }
}

/// <summary>
/// How long one effect's combat alert lasts, counted from its latest game log line (a new line starts it again).
/// <see cref="Focused"/> applies to the client you're in, <see cref="Background"/> to every other client; with
/// <see cref="UntilFocused"/> a background alert stays until you click into that client instead.
/// </summary>
public sealed record CombatTimer
{
    public const int FocusedMin = 1, FocusedMax = 30, BackgroundMin = 1, BackgroundMax = 300;

    public int Focused { get; init; } = 3;
    public int Background { get; init; } = 8;
    public bool UntilFocused { get; init; }

    /// <summary>3 s focused, 8 s background; Scram and Disruption (logged once, not every cycle) until focused.</summary>
    public static CombatTimer Default(LandMark.Combat.CombatEffect e) =>
        new() { UntilFocused = e is LandMark.Combat.CombatEffect.Scram or LandMark.Combat.CombatEffect.Disrupt };

    public CombatTimer Clamped() => this with
    {
        Focused = Math.Clamp(Focused, FocusedMin, FocusedMax),
        Background = Math.Clamp(Background, BackgroundMin, BackgroundMax),
    };
}

/// <summary>
/// Loads and saves settings.json. Windows: %APPDATA%\LandMark. macOS: ~/Library/Application Support/LandMark.
/// </summary>
public sealed class SettingsStore
{
    /// <summary>Uses another settings folder (the developer demo mode keeps its own, apart from the real settings).</summary>
    public static void UseFolder(string folder) => Folder = folder;

    public static string Folder { get; private set; } = OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "LandMark")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LandMark");

    private static string FilePath => Path.Combine(Folder, "settings.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public AppSettings Settings { get; private set; } = new();
    public bool IsFirstRun { get; private set; }

    public void Load()
    {
        try
        {
            string? text = File.Exists(FilePath) ? File.ReadAllText(FilePath) : null;
            if (text != null)
                Settings = JsonSerializer.Deserialize<AppSettings>(text, Options) ?? new AppSettings();
            else
                IsFirstRun = true;
            Normalize();
            KeepPreUpgradeCopy(text);
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            try { File.Copy(FilePath, FilePath + ".unreadable", true); } catch { }
            Settings = new AppSettings();
            try
            {
                string? text = File.Exists(FilePath + ".bak") ? File.ReadAllText(FilePath + ".bak") : null;
                if (text != null)
                    Settings = JsonSerializer.Deserialize<AppSettings>(text, Options) ?? new();
                Normalize();
                KeepPreUpgradeCopy(text);
            }
            catch (Exception recovery)
            {
                Log.Write(recovery);
                Settings = new();
                Normalize();
            }
            _recovered = true;
        }
    }

    /// <summary>The settings file kept as it was before 0.6.0 changed its client audio settings.</summary>
    public string PreAudioUpgradePath => FilePath + ".pre-0.6.0";

    private bool _upgradedAudio;

    /// <summary>The settings text from before the conversion, until it's been written to <see cref="PreAudioUpgradePath"/>.</summary>
    private string? _preUpgradeText;

    /// <summary>
    /// Settings from before 0.6.0 were just converted (Audio Side and quieter background clients to Balance,
    /// Pitch and Background Clients). An older LandMark can't read the new audio settings and would save over
    /// them, so the file as it was is kept once, before anything is saved: to go back to 0.5.x, put that copy
    /// back as settings.json. An existing copy is never replaced. The text is held in memory until the copy
    /// is written, and settings.json isn't replaced until then (see <see cref="Save"/>).
    /// </summary>
    private void KeepPreUpgradeCopy(string? text)
    {
        if (!_upgradedAudio) return;
        _upgradedAudio = false;
        if (text == null || File.Exists(PreAudioUpgradePath)) return;
        _preUpgradeText = text;
        TryWritePreUpgradeCopy();
    }

    /// <summary>Writes the pending pre-0.6.0 copy. False if it's still pending (the write failed).</summary>
    private bool TryWritePreUpgradeCopy()
    {
        if (_preUpgradeText == null) return true;
        try
        {
            if (!File.Exists(PreAudioUpgradePath))
            {
                var tmp = PreAudioUpgradePath + ".tmp";
                File.WriteAllText(tmp, _preUpgradeText);
                File.Move(tmp, PreAudioUpgradePath);
                Log.Write($"Client audio settings were converted for 0.6.0. The earlier settings are kept as {Path.GetFileName(PreAudioUpgradePath)}.");
            }
            _preUpgradeText = null;
            return true;
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            return false;
        }
    }

    /// <summary>A hotkey from the file: none without a combination, and never without a text to show.</summary>
    private static HotkeySetting? Usable(HotkeySetting? h)
    {
        if (h == null || (h.Key == 0 && h.Modifiers == 0)) return null;
        if (string.IsNullOrWhiteSpace(h.Display)) h.Display = "Saved hotkey";
        return h;
    }

    private void Normalize()
    {
        var s = Settings;
        s.Layouts = (s.Layouts ?? []).Where(l => l != null && !string.IsNullOrWhiteSpace(l.Name)).ToList();
        s.Characters ??= [];
        s.Monitors = (s.Monitors ?? []).Where(m => m != null).ToList();
        foreach (var layout in s.Layouts)
        {
            var spots = new Dictionary<string, Spot>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in layout.Spots ?? new Dictionary<string, Spot>())
                if (kv.Value != null) spots[kv.Key] = kv.Value;
            layout.Spots = spots;
            layout.StackOrder = (layout.StackOrder ?? new())
                .Where(pair => pair.Value != null)
                .ToDictionary(pair => pair.Key, pair => pair.Value.Where(n => !string.IsNullOrWhiteSpace(n)).ToList());
            layout.Hotkey = Usable(layout.Hotkey);
            layout.CycleTogether = (layout.CycleTogether ?? []).Where(id => !string.IsNullOrEmpty(id)).Distinct().ToList();
            layout.IgnoreShowAll = (layout.IgnoreShowAll ?? new List<string>())
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var off = new Dictionary<string, List<LandMark.Combat.CombatEffect>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in layout.CombatOff ?? new())
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is { Count: > 0 } list)
                    off[kv.Key] = list.Where(Enum.IsDefined).Distinct().ToList();
            layout.CombatOff = off;
            // Assigned one by one, like the dictionaries above: keys differing only in case keep the last one
            // instead of throwing.
            var balance = new Dictionary<string, AudioSide>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in layout.Balance ?? new())
                if (!string.IsNullOrWhiteSpace(kv.Key) && Enum.IsDefined(kv.Value)) balance[kv.Key] = kv.Value;
            layout.Balance = balance;
            var pitch = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in layout.Pitch ?? new())
                if (!string.IsNullOrWhiteSpace(kv.Key)) pitch[kv.Key] = Math.Clamp(kv.Value, -12, 12);
            layout.Pitch = pitch;
        }
        s.ReapplyHotkey = Usable(s.ReapplyHotkey);
        s.CycleHotkey = Usable(s.CycleHotkey);
        foreach (var m in s.Monitors) m.Pitch = Math.Clamp(m.Pitch, -12, 12);
        var modes = new Dictionary<string, ClientMode>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in s.LastModes ?? new Dictionary<string, ClientMode>())
            if (kv.Value != ClientMode.Unknown) modes[kv.Key] = kv.Value;
        s.LastModes = modes;
        var audio = new Dictionary<string, CharacterAudio>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in s.CharacterAudio ?? new Dictionary<string, CharacterAudio>())
            if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
            {
                kv.Value.Pitch = Math.Clamp(kv.Value.Pitch, -12, 12);
                if (!Enum.IsDefined(kv.Value.Side)) kv.Value.Side = AudioSide.Center;
                audio[kv.Key] = kv.Value;
            }
        s.CharacterAudio = audio;
        _upgradedAudio |= UpgradeAudio(s);
        var nicks = new Dictionary<string, CharacterNickname>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in s.Nicknames ?? new Dictionary<string, CharacterNickname>())
            if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
            {
                kv.Value.Name = (kv.Value.Name ?? "").Trim();
                if (kv.Value.Name.Length > 0 || kv.Value.Use) nicks[kv.Key] = kv.Value;
            }
        s.Nicknames = nicks;
        s.AudioQuieterDb = double.IsFinite(s.AudioQuieterDb) && s.AudioQuieterDb <= -1 ? Math.Max(s.AudioQuieterDb, -30) : -12;
        if (!Enum.IsDefined(s.StackNames)) s.StackNames = StackNamesMode.WhileSwitching;
        if (!Enum.IsDefined(s.BackgroundAudio)) s.BackgroundAudio = BackgroundAudio.Standard;
        if (!Enum.IsDefined(s.BalanceMode)) s.BalanceMode = AudioMode.Off;
        if (!Enum.IsDefined(s.PitchMode)) s.PitchMode = AudioMode.Off;
        s.CombatAlerts ??= new CombatAlertSettings();
        s.CombatAlerts.Normalize();
        if (s.Layouts.Count == 0)
            s.Layouts.Add(new Layout { Name = "Main layout" });
        if (s.Layouts.All(l => l.Name != s.ActiveLayout))
            s.ActiveLayout = s.Layouts[0].Name;
        s.Characters = s.Characters
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Settings from before 0.6.0: Audio Side Manual becomes Balance Per Character, and By monitor or Off becomes
    /// Off. By monitor was 0.5.x's default and was always saved, so a choice can't be told from the default:
    /// everyone starts from Off, and By Monitor after 0.6.0 is a real choice (owner, 2026-12-21). Pitch becomes Per Character if any character has a pitch, else Off; and
    /// "Make background clients quieter" (with "Mute them") becomes Standard, Quieter or Muted. New settings
    /// files start with all three on Off / Standard.
    /// </summary>
    private static bool UpgradeAudio(AppSettings s)
    {
        bool legacy = s.AudioSideMode != null || s.AudioQuieter != null || s.AudioMuteBackground != null;
        if (s.AudioSideMode is { } side)
        {
            s.BalanceMode = side switch
            {
                LandMark.AudioSideMode.Manual => AudioMode.PerCharacter,
                _ => AudioMode.Off, // By monitor (0.5.x's default) and Off
            };
            s.PitchMode = s.CharacterAudio.Values.Any(a => a.Pitch != 0) ? AudioMode.PerCharacter : AudioMode.Off;
        }
        if (s.AudioQuieter is { } quieter)
            s.BackgroundAudio = !quieter ? BackgroundAudio.Standard
                : s.AudioMuteBackground == true ? BackgroundAudio.Muted
                : s.AudioQuieterDb > -1 ? BackgroundAudio.Standard // "quieter" by 0 dB played at full volume
                : BackgroundAudio.Quieter;
        s.AudioSideMode = null;
        s.AudioQuieter = null;
        s.AudioMuteBackground = null;
        return legacy;
    }

    public Layout Active
    {
        get
        {
            var layout = Settings.Layouts.FirstOrDefault(l => l.Name == Settings.ActiveLayout);
            if (layout == null)
            {
                layout = Settings.Layouts[0];
                Settings.ActiveLayout = layout.Name;
            }
            return layout;
        }
    }

    private bool _recovered, _saveFailed;
    public event Action? SaveFailed;

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            // Never replace the old settings before the copy for going back to 0.5.x exists (a failed write is
            // reported like any failed save, and both are tried again on the next save).
            if (!TryWritePreUpgradeCopy())
                throw new IOException($"Couldn't keep the earlier settings as {Path.GetFileName(PreAudioUpgradePath)}.");
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Settings, Options));
            if (!_recovered && File.Exists(FilePath))
                File.Replace(tmp, FilePath, FilePath + ".bak");
            else
                File.Move(tmp, FilePath, true);
            _recovered = _saveFailed = false;
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            if (!_saveFailed)
            {
                _saveFailed = true;
                SaveFailed?.Invoke();
            }
        }
    }
}

public static class Log
{
    private static readonly object Gate = new();

    public static void Write(Exception ex) => Write(ex.ToString());

    public static void Write(string text)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(SettingsStore.Folder);
                File.AppendAllText(Path.Combine(SettingsStore.Folder, "landmark.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
