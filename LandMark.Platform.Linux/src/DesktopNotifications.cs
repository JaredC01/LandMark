using Tmds.DBus.Protocol;

namespace LandMark.Platform.Linux;

/// <summary>
/// Notifications through the freedesktop service (org.freedesktop.Notifications; Plasma shows them).
/// Clicking one opens LandMark ("default" action); a new-character notification also gets Assign and Dismiss
/// buttons, as on Windows and macOS, and is sent as critical, so KDE's automatic Do Not Disturb doesn't hold it back.
/// </summary>
internal sealed class DesktopNotifications
{
    private const string Service = "org.freedesktop.Notifications";
    private const string Path = "/org/freedesktop/Notifications";
    private const string Iface = "org.freedesktop.Notifications";

    private readonly SessionBus _bus;
    private readonly Action<string?> _activated;
    /// <summary>LandMark's open notifications: id → the character its Assign button is for (null for none).</summary>
    private readonly Dictionary<uint, string?> _shown = new();
    private readonly object _lock = new();
    private bool _listening;
    /// <summary>The signal subscriptions; kept so they live as long as LandMark.</summary>
    private readonly List<IDisposable> _observers = new();

    public DesktopNotifications(SessionBus bus, Action<string?> activated)
    {
        _bus = bus;
        _activated = activated;
    }

    public void Start()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var conn = await _bus.GetAsync().ConfigureAwait(false);
                _observers.Add(await conn.AddMatchAsync(new MatchRule { Type = MessageType.Signal, Interface = Iface, Member = "ActionInvoked", Path = Path },
                    (Message m, object? _) =>
                    {
                        var r = m.GetBodyReader();
                        return (Id: r.ReadUInt32(), Key: r.ReadString());
                    },
                    n =>
                    {
                        if (!n.HasValue) return;
                        var a = n.Value;
                        string? character;
                        lock (_lock)
                        {
                            if (!_shown.Remove(a.Id, out character)) return;
                        }
                        // Dismiss only closes it (KDE does that after any button).
                        if (a.Key != "dismiss") _activated(a.Key == "assign" ? character : null);
                    },
                    false, ObserverFlags.None).ConfigureAwait(false));
                _observers.Add(await conn.AddMatchAsync(new MatchRule { Type = MessageType.Signal, Interface = Iface, Member = "NotificationClosed", Path = Path },
                    (Message m, object? _) => m.GetBodyReader().ReadUInt32(),
                    n =>
                    {
                        if (!n.HasValue) return;
                        lock (_lock) _shown.Remove(n.Value);
                    },
                    false, ObserverFlags.None).ConfigureAwait(false));
                _listening = true;
            }
            catch (Exception ex)
            {
                Log.Write("Notifications: couldn't listen for clicks: " + ex.Message);
            }
        });
    }

    /// <summary>The menu entry and icon name install.sh installs (io.github.jaredc01.landmark.desktop / .png).</summary>
    private const string AppId = "io.github.jaredc01.landmark";

    public bool Show(string title, string text, string? assignCharacter)
    {
        var actions = new List<string> { "default", "Open LandMark" };
        if (assignCharacter != null && _listening) actions.AddRange(["assign", "Assign", "dismiss", "Dismiss"]);
        uint? id = _bus.Run<uint?>(async conn => await conn.CallMethodAsync(GlobalHotkeys.Call(conn, (ref MessageWriter w) =>
        {
            w.WriteMethodCallHeader(Service, Path, Iface, "Notify", "susssasa{sv}i", MessageFlags.None);
            w.WriteString("LandMark");   // app name
            w.WriteUInt32(0);            // replaces no earlier notification
            w.WriteString(AppId);        // icon (installed by install.sh; KDE falls back to its own if missing)
            w.WriteString(title);
            w.WriteString(text);
            w.WriteArray(actions);
            var hints = new Dictionary<string, VariantValue> { ["x-kde-display-appname"] = "LandMark", ["desktop-entry"] = AppId };
            // "New character seen" is critical: KDE turns on Do Not Disturb while a full-screen app has focus, and
            // an EVE client that fills its display counts as one, so a normal notification would only reach
            // the history. A critical one shows anyway (and stays until it's dismissed or answered). These come
            // when a character is first seen, before it has a spot, so they don't recur in day-to-day play.
            if (assignCharacter != null) hints["urgency"] = (byte)2;
            w.WriteDictionary(hints);
            w.WriteInt32(-1);            // the server's default timeout
        }), (Message m, object? _) => (uint?)m.GetBodyReader().ReadUInt32(), null).ConfigureAwait(false), "Notification");
        if (id is not { } n) return false;
        lock (_lock) _shown[n] = assignCharacter;
        return true;
    }

    public void CloseAll()
    {
        List<uint> ids;
        lock (_lock)
        {
            ids = _shown.Keys.ToList();
            _shown.Clear();
        }
        foreach (var id in ids)
            _bus.Run<bool>(async conn =>
            {
                await conn.CallMethodAsync(GlobalHotkeys.Call(conn, (ref MessageWriter w) =>
                {
                    w.WriteMethodCallHeader(Service, Path, Iface, "CloseNotification", "u", MessageFlags.None);
                    w.WriteUInt32(id);
                })).ConfigureAwait(false);
                return true;
            }, "Notification", 500);
    }
}
