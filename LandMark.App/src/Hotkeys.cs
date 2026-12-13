using Avalonia.Input;

namespace LandMark;

/// <summary>
/// Turns a key combination pressed in the app into a <see cref="HotkeySetting"/> in the OS's own codes:
/// Win32 MOD_* flags and virtual-key codes on Windows (matching existing settings), Carbon modifier masks
/// and kVK codes on macOS.
/// </summary>
internal static class Hotkeys
{
    public enum Outcome { Ok, Cancelled, NeedsModifier, Unsupported }

    public static Outcome TryCreate(Key key, KeyModifiers mods, out HotkeySetting? setting)
    {
        setting = null;
        if (key == Key.Escape && mods == KeyModifiers.None) return Outcome.Cancelled;
        bool functionKey = key >= Key.F1 && key <= Key.F24;
        var usable = PlatformFactory.IsMac ? mods : mods & ~KeyModifiers.Meta;
        if (usable == KeyModifiers.None && !functionKey) return Outcome.NeedsModifier;

        uint? code = PlatformFactory.IsMac ? MacKey(key) : WindowsKey(key);
        if (code is not { } k) return Outcome.Unsupported;
        setting = new HotkeySetting
        {
            Modifiers = PlatformFactory.IsMac ? MacModifiers(usable) : WindowsModifiers(usable),
            Key = k,
            Display = Describe(key, usable),
        };
        return Outcome.Ok;
    }

    public static bool IsModifierKey(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;

    private static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num " + (key - Key.NumPad0),
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemMinus => "-",
        Key.OemPlus => "=",
        Key.Left => "Left Arrow",
        Key.Right => "Right Arrow",
        Key.Up => "Up Arrow",
        Key.Down => "Down Arrow",
        Key.PageDown => "Page Down",
        Key.PageUp => "Page Up",
        _ => key.ToString(),
    };

    /// <summary>
    /// Words joined by " + " on every system (user, 2026-12-12: the Mac's ⌃⇧ symbols looked odd beside a key
    /// name), with each system's own modifier names: "Control + Option + Shift + F12" on a Mac (macOS order:
    /// Control, Option, Shift, Command), "Ctrl + Alt + Shift + F12" on Windows and Linux.
    /// </summary>
    private static string Describe(Key key, KeyModifiers mods)
    {
        bool mac = PlatformFactory.IsMac;
        var parts = new List<string>();
        if (mods.HasFlag(KeyModifiers.Control)) parts.Add(mac ? "Control" : "Ctrl");
        if (mods.HasFlag(KeyModifiers.Alt)) parts.Add(mac ? "Option" : "Alt");
        if (mods.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (mac && mods.HasFlag(KeyModifiers.Meta)) parts.Add("Command");
        parts.Add(KeyName(key));
        return string.Join(" + ", parts);
    }

    /// <summary>
    /// Rewrites a hotkey's text saved by an older version in today's style: the Mac's symbols (⌃⌥⇧⌘ glued to
    /// the key) become words, and a bare arrow name gets "Arrow". Returns the same text if nothing changed.
    /// </summary>
    public static string Modernize(string display)
    {
        var parts = new List<string>();
        int i = 0;
        for (; i < display.Length; i++)
        {
            var word = display[i] switch { '⌃' => "Control", '⌥' => "Option", '⇧' => "Shift", '⌘' => "Command", _ => null };
            if (word == null) break;
            parts.Add(word);
        }
        if (i > 0) parts.Add(display[i..]);
        else parts.AddRange(display.Split(" + "));
        var last = parts[^1];
        if (last is "Left" or "Right" or "Up" or "Down") parts[^1] = last + " Arrow";
        return string.Join(" + ", parts);
    }

    // ───────────────────────────── Windows ─────────────────────────────

    private static uint WindowsModifiers(KeyModifiers m)
    {
        uint r = 0;
        if (m.HasFlag(KeyModifiers.Alt)) r |= 0x0001;     // MOD_ALT
        if (m.HasFlag(KeyModifiers.Control)) r |= 0x0002; // MOD_CONTROL
        if (m.HasFlag(KeyModifiers.Shift)) r |= 0x0004;   // MOD_SHIFT
        return r;
    }

    private static uint? WindowsKey(Key key) => key switch
    {
        >= Key.A and <= Key.Z => (uint)(0x41 + (key - Key.A)),
        >= Key.D0 and <= Key.D9 => (uint)(0x30 + (key - Key.D0)),
        >= Key.NumPad0 and <= Key.NumPad9 => (uint)(0x60 + (key - Key.NumPad0)),
        >= Key.F1 and <= Key.F24 => (uint)(0x70 + (key - Key.F1)),
        Key.Space => 0x20,
        Key.PageUp => 0x21,
        Key.PageDown => 0x22,
        Key.End => 0x23,
        Key.Home => 0x24,
        Key.Left => 0x25,
        Key.Up => 0x26,
        Key.Right => 0x27,
        Key.Down => 0x28,
        Key.Insert => 0x2D,
        Key.Delete => 0x2E,
        Key.OemPlus => 0xBB,
        Key.OemComma => 0xBC,
        Key.OemMinus => 0xBD,
        Key.OemPeriod => 0xBE,
        _ => null,
    };

    // ───────────────────────────── macOS ─────────────────────────────

    private static uint MacModifiers(KeyModifiers m)
    {
        uint r = 0;
        if (m.HasFlag(KeyModifiers.Meta)) r |= 0x0100;    // cmdKey
        if (m.HasFlag(KeyModifiers.Shift)) r |= 0x0200;   // shiftKey
        if (m.HasFlag(KeyModifiers.Alt)) r |= 0x0800;     // optionKey
        if (m.HasFlag(KeyModifiers.Control)) r |= 0x1000; // controlKey
        return r;
    }

    private static readonly Dictionary<Key, uint> MacKeys = new()
    {
        [Key.A] = 0x00, [Key.S] = 0x01, [Key.D] = 0x02, [Key.F] = 0x03, [Key.H] = 0x04, [Key.G] = 0x05,
        [Key.Z] = 0x06, [Key.X] = 0x07, [Key.C] = 0x08, [Key.V] = 0x09, [Key.B] = 0x0B, [Key.Q] = 0x0C,
        [Key.W] = 0x0D, [Key.E] = 0x0E, [Key.R] = 0x0F, [Key.Y] = 0x10, [Key.T] = 0x11, [Key.O] = 0x1F,
        [Key.U] = 0x20, [Key.I] = 0x22, [Key.P] = 0x23, [Key.L] = 0x25, [Key.J] = 0x26, [Key.K] = 0x28,
        [Key.N] = 0x2D, [Key.M] = 0x2E,
        [Key.D1] = 0x12, [Key.D2] = 0x13, [Key.D3] = 0x14, [Key.D4] = 0x15, [Key.D5] = 0x17,
        [Key.D6] = 0x16, [Key.D7] = 0x1A, [Key.D8] = 0x1C, [Key.D9] = 0x19, [Key.D0] = 0x1D,
        [Key.OemPlus] = 0x18, [Key.OemMinus] = 0x1B, [Key.OemComma] = 0x2B, [Key.OemPeriod] = 0x2F,
        [Key.NumPad0] = 0x52, [Key.NumPad1] = 0x53, [Key.NumPad2] = 0x54, [Key.NumPad3] = 0x55, [Key.NumPad4] = 0x56,
        [Key.NumPad5] = 0x57, [Key.NumPad6] = 0x58, [Key.NumPad7] = 0x59, [Key.NumPad8] = 0x5B, [Key.NumPad9] = 0x5C,
        [Key.F1] = 0x7A, [Key.F2] = 0x78, [Key.F3] = 0x63, [Key.F4] = 0x76, [Key.F5] = 0x60, [Key.F6] = 0x61,
        [Key.F7] = 0x62, [Key.F8] = 0x64, [Key.F9] = 0x65, [Key.F10] = 0x6D, [Key.F11] = 0x67, [Key.F12] = 0x6F,
        [Key.F13] = 0x69, [Key.F14] = 0x6B, [Key.F15] = 0x71, [Key.F16] = 0x6A, [Key.F17] = 0x40, [Key.F18] = 0x4F,
        [Key.F19] = 0x50, [Key.F20] = 0x5A,
        [Key.Space] = 0x31, [Key.Home] = 0x73, [Key.End] = 0x77, [Key.PageUp] = 0x74, [Key.PageDown] = 0x79,
        [Key.Left] = 0x7B, [Key.Right] = 0x7C, [Key.Down] = 0x7D, [Key.Up] = 0x7E, [Key.Delete] = 0x75,
    };

    private static uint? MacKey(Key key) => MacKeys.TryGetValue(key, out var k) ? k : null;
}
