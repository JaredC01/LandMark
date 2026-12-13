using Tmds.DBus.Protocol;

namespace LandMark.Platform.Linux;

/// <summary>
/// Global hotkeys through KDE's KGlobalAccel service (org.kde.kglobalaccel). LandMark registers as its own
/// component, so its shortcuts also show in System Settings › Keyboard › Shortcuts. KWin catches them on
/// Wayland and X11 alike, whichever window has focus.
///
/// Settings keep hotkeys in Windows codes (MOD_* flags and virtual-key codes, as the recorder makes them
/// on Linux too), so they read the same on every platform; they're turned into Qt key codes here.
/// </summary>
internal sealed class GlobalHotkeys : IDisposable
{
    private const string Service = "org.kde.kglobalaccel";
    private const string Path = "/kglobalaccel";
    private const string Iface = "org.kde.KGlobalAccel";
    private const string Component = "landmark";
    private const string ComponentName = "LandMark";

    // KGlobalAccel's setShortcut flags.
    private const uint SetPresent = 2, NoAutoloading = 4;

    private readonly SessionBus _bus;
    private readonly Action<HotkeyAction> _pressed;
    private readonly Dictionary<HotkeyAction, int[]> _active = new();
    private readonly object _lock = new();
    private bool _listening;
    /// <summary>The signal subscription; kept so it lives as long as LandMark.</summary>
    private IDisposable? _observer;

    public GlobalHotkeys(SessionBus bus, Action<HotkeyAction> pressed)
    {
        _bus = bus;
        _pressed = pressed;
    }

    private static string ActionId(HotkeyAction a) => a switch
    {
        HotkeyAction.Reapply => "reapply-layout",
        HotkeyAction.CycleStack => "cycle-stacked-clients",
        _ => a.ToString(),
    };

    private static string ActionName(HotkeyAction a) => a switch
    {
        HotkeyAction.Reapply => "Reapply layout",
        HotkeyAction.CycleStack => "Cycle stacked clients",
        _ => a.ToString(),
    };

    private static string[] Id(HotkeyAction a) => [Component, ActionId(a), ComponentName, ActionName(a)];

    public bool Set(HotkeyAction action, HotkeySetting? hotkey)
    {
        lock (_lock)
        {
            if (hotkey == null)
            {
                if (_active.Remove(action)) Assign(action, []);
                return true;
            }
            if (QtKeys(hotkey) is not { Length: > 0 } keys)
            {
                Log.Write($"Hotkey {hotkey.Display} has no KDE equivalent.");
                return false;
            }
            if (!Listen()) return false;
            int[]? kept = Assign(action, keys);
            if (kept != null && kept.Contains(keys[0]))
            {
                _active[action] = kept;
                return true;
            }
            _active.Remove(action);
            if (kept is null) return false; // the bus call failed; already logged
            if (kept.Length > 0) Assign(action, []);
            Log.Write($"Couldn't register the hotkey {hotkey.Display} (KDE kept {(kept.Length == 0 ? "nothing" : string.Join(", ", kept.Select(k => $"0x{k:x}")))}; another app may own it).");
            return false;
        }
    }

    public void SuspendAll()
    {
        lock (_lock)
        {
            foreach (var a in _active.Keys.ToList()) Assign(a, []);
            _active.Clear();
        }
    }

    /// <summary>Registers the action and sets its keys (none to clear). Returns the keys KDE kept, null on error.</summary>
    private int[]? Assign(HotkeyAction action, int[] keys) =>
        _bus.Run(async conn =>
        {
            var id = Id(action);
            var msg = Call(conn, (ref MessageWriter w) =>
            {
                w.WriteMethodCallHeader(Service, Path, Iface, "doRegister", "as", MessageFlags.None);
                w.WriteArray(id);
            });
            await conn.CallMethodAsync(msg).ConfigureAwait(false);
            return await conn.CallMethodAsync(Call(conn, (ref MessageWriter w) =>
            {
                w.WriteMethodCallHeader(Service, Path, Iface, "setShortcut", "asaiu", MessageFlags.None);
                w.WriteArray(id);
                w.WriteArray(keys);
                w.WriteUInt32(SetPresent | NoAutoloading);
            }), (Message m, object? _) => m.GetBodyReader().ReadArrayOfInt32(), null).ConfigureAwait(false);
        }, "Hotkey");

    /// <summary>Subscribes to KDE's "shortcut pressed" signal for LandMark's component (once).</summary>
    private bool Listen()
    {
        if (_listening) return true;
        // The component's object exists once an action is registered, so register before asking for it.
        Assign(HotkeyAction.Reapply, _active.GetValueOrDefault(HotkeyAction.Reapply) ?? []);
        _listening = _bus.Run<bool>(async conn =>
        {
            string componentPath = await conn.CallMethodAsync(Call(conn, (ref MessageWriter w) =>
            {
                w.WriteMethodCallHeader(Service, Path, Iface, "getComponent", "s", MessageFlags.None);
                w.WriteString(Component);
            }), (Message m, object? _) => m.GetBodyReader().ReadObjectPath().ToString(), null).ConfigureAwait(false);
            var rule = new MatchRule
            {
                Type = MessageType.Signal,
                Interface = "org.kde.kglobalaccel.Component",
                Member = "globalShortcutPressed",
                Path = componentPath,
            };
            _observer = await conn.AddMatchAsync(rule,
                (Message m, object? _) =>
                {
                    var r = m.GetBodyReader();
                    string component = r.ReadString();
                    return component == Component ? r.ReadString() : "";
                },
                n =>
                {
                    if (!n.HasValue)
                    {
                        if (n.Exception != null) Log.Write("Hotkey listener stopped: " + n.Exception.Message);
                        return;
                    }
                    string actionId = n.Value;
                    foreach (var a in Enum.GetValues<HotkeyAction>())
                        if (ActionId(a) == actionId)
                        {
                            Log.Write("Hotkey pressed: " + ActionName(a) + ".");
                            _pressed(a);
                        }
                },
                false, ObserverFlags.None).ConfigureAwait(false);
            return true;
        }, "Hotkey listener");
        return _listening;
    }

    /// <summary>MessageWriter is a struct, so it's passed by reference: a copy would write into nothing.</summary>
    internal delegate void Writer(ref MessageWriter w);

    internal static MessageBuffer Call(DBusConnection conn, Writer write)
    {
        var w = conn.GetMessageWriter();
        try
        {
            write(ref w);
            return w.CreateMessage();
        }
        finally
        {
            w.Dispose();
        }
    }

    // ───────────────────────────── Windows codes → Qt ─────────────────────────────

    private const int QtShift = 0x02000000, QtControl = 0x04000000, QtAlt = 0x08000000, QtKeypad = 0x20000000;

    /// <summary>
    /// The Qt key codes to register: the combination itself, plus, when Shift is held with a digit or symbol
    /// key, the forms KDE may see instead: on a US layout Ctrl+Shift+0 types ")", so KWin can report it as
    /// Ctrl+Shift+) or Ctrl+). Null when the key has no Qt equivalent.
    /// </summary>
    internal static int[]? QtKeys(HotkeySetting h)
    {
        if (QtKey(h) is not { } main) return null;
        var keys = new List<int> { main };
        if ((h.Modifiers & 0x4) != 0 && ShiftedSymbol(h.Key) is { } symbol)
        {
            int mods = main & unchecked((int)0xFE000000);
            keys.Add(mods | symbol);
            keys.Add((mods & ~QtShift) | symbol);
        }
        return keys.ToArray();
    }

    /// <summary>The character Shift gives on a US layout for a digit or symbol key (Windows code), as a Qt key.</summary>
    private static int? ShiftedSymbol(uint vk) => vk switch
    {
        0x30 => ')', 0x31 => '!', 0x32 => '@', 0x33 => '#', 0x34 => '$',
        0x35 => '%', 0x36 => '^', 0x37 => '&', 0x38 => '*', 0x39 => '(',
        0xBB => '+', 0xBC => '<', 0xBD => '_', 0xBE => '>',
        _ => null,
    };

    internal static int? QtKey(HotkeySetting h)
    {
        int? key = h.Key switch
        {
            >= 0x41 and <= 0x5A => (int)h.Key,                         // A–Z
            >= 0x30 and <= 0x39 => (int)h.Key,                         // 0–9
            >= 0x60 and <= 0x69 => (int)(0x30 + h.Key - 0x60) | QtKeypad, // numpad 0–9
            >= 0x70 and <= 0x87 => (int)(0x01000030 + h.Key - 0x70),   // F1–F24
            0x20 => 0x20,         // Space
            0x21 => 0x01000016,   // Page Up
            0x22 => 0x01000017,   // Page Down
            0x23 => 0x01000011,   // End
            0x24 => 0x01000010,   // Home
            0x25 => 0x01000012,   // Left
            0x26 => 0x01000013,   // Up
            0x27 => 0x01000014,   // Right
            0x28 => 0x01000015,   // Down
            0x2D => 0x01000006,   // Insert
            0x2E => 0x01000007,   // Delete
            0xBB => 0x3D,         // =
            0xBC => 0x2C,         // ,
            0xBD => 0x2D,         // -
            0xBE => 0x2E,         // .
            _ => null,
        };
        if (key is not { } k) return null;
        if ((h.Modifiers & 0x1) != 0) k |= QtAlt;     // MOD_ALT
        if ((h.Modifiers & 0x2) != 0) k |= QtControl; // MOD_CONTROL
        if ((h.Modifiers & 0x4) != 0) k |= QtShift;   // MOD_SHIFT
        return k;
    }

    /// <summary>
    /// Removes LandMark's shortcuts from KDE. Done at start (before the saved hotkeys are set, so a hotkey
    /// cleared while LandMark wasn't running doesn't stay bound) and at exit: like on Windows, LandMark
    /// holds its keys only while it runs.
    /// </summary>
    public void ReleaseAll()
    {
        lock (_lock)
        {
            _active.Clear();
            foreach (var a in Enum.GetValues<HotkeyAction>())
                _bus.Run<bool>(async conn => await conn.CallMethodAsync(Call(conn, (ref MessageWriter w) =>
                {
                    w.WriteMethodCallHeader(Service, Path, Iface, "unregister", "ss", MessageFlags.None);
                    w.WriteString(Component);
                    w.WriteString(ActionId(a));
                }), (Message m, object? _) => m.GetBodyReader().ReadBool(), null).ConfigureAwait(false), "Hotkey", 1000);
        }
    }

    public void Dispose() => ReleaseAll();
}
