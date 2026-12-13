using Tmds.DBus.Protocol;

namespace LandMark.Platform.Linux;

/// <summary>
/// The desktop's light / dark preference, read from the freedesktop settings portal (KDE's System
/// Settings › Colors & Themes sets it). Avalonia reads the same value, but only after startup, which is
/// too late: LandMark picks its colors once, as it starts.
/// </summary>
public static class DesktopAppearance
{
    /// <summary>True for dark, false for light or no preference, null when the portal didn't answer.</summary>
    public static bool? PrefersDark()
    {
        try
        {
            var task = Task.Run(ReadAsync);
            return task.Wait(TimeSpan.FromSeconds(1)) ? task.Result : null;
        }
        catch (Exception ex)
        {
            Log.Write("Couldn't read the desktop's color preference: " + ex.Message);
            return null;
        }
    }

    private static async Task<bool?> ReadAsync()
    {
        using var conn = new DBusConnection(DBusAddress.Session!);
        await conn.ConnectAsync().ConfigureAwait(false);
        MessageBuffer msg;
        using (var w = conn.GetMessageWriter())
        {
            w.WriteMethodCallHeader("org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop",
                "org.freedesktop.portal.Settings", "ReadOne", "ss", MessageFlags.None);
            w.WriteString("org.freedesktop.appearance");
            w.WriteString("color-scheme");
            msg = w.CreateMessage();
        }
        // color-scheme: 0 no preference, 1 prefer dark, 2 prefer light.
        uint scheme = await conn.CallMethodAsync(msg, (Message m, object? _) => m.GetBodyReader().ReadVariantValue().GetUInt32(), null)
            .ConfigureAwait(false);
        return scheme == 1;
    }
}
