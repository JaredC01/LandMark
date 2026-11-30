using static LandMark.Platform.Mac.Native;

namespace LandMark.Platform.Mac;

/// <summary>
/// Displays from CoreGraphics (global top-left coordinates, points) with the usable area and name from
/// AppKit's NSScreen (bottom-left coordinates, converted here).
/// </summary>
internal static unsafe class MacMonitors
{
    private sealed record ScreenInfo(CGRect Frame, CGRect VisibleFrame, double Scale, string? Name);

    public static List<MonitorInfo> Enumerate()
    {
        var list = new List<MonitorInfo>();
        uint* ids = stackalloc uint[32];
        if (CGGetActiveDisplayList(32, ids, out uint count) != 0) return list;

        uint main = CGMainDisplayID();
        // Cocoa's global origin is the bottom-left of the main display (the one with the menu bar).
        double primaryHeight = CGDisplayBounds(main).S.H;
        var screens = Screens(out bool separateSpaces);

        // The main display's menu-bar thickness (0 when the menu bar hides itself).
        double menuBar = 0;
        if (screens.TryGetValue(main, out var mainScreen))
            menuBar = Math.Max(0, (mainScreen.Frame.O.Y + mainScreen.Frame.S.H) - (mainScreen.VisibleFrame.O.Y + mainScreen.VisibleFrame.S.H));

        for (int i = 0; i < count; i++)
        {
            uint id = ids[i];
            var bounds = CGDisplayBounds(id).ToRectangle();
            var work = bounds;
            int scale = 100;
            string? name = null;
            if (screens.TryGetValue(id, out var s))
            {
                var f = s.VisibleFrame;
                // With "Displays have separate Spaces" every display has a menu bar, and windowed clients
                // can't go above it (measured: 30 px on display 3). Outside a running NSApplication (and
                // possibly inside one), visibleFrame only leaves it out on the main display, so take the
                // main display's menu-bar thickness off the top of others whose visible area reaches the top.
                if (separateSpaces && id != main && menuBar > 0
                    && Math.Abs((f.O.Y + f.S.H) - (s.Frame.O.Y + s.Frame.S.H)) < 0.5 && f.S.H > menuBar)
                    f.S.H -= menuBar;
                var top = new CGRect { O = new CGPoint(f.O.X, primaryHeight - (f.O.Y + f.S.H)), S = f.S };
                var converted = top.ToRectangle();
                // Guard against an NSScreen list that lags behind a reconfiguration.
                if (converted.Width > 0 && converted.Height > 0 && bounds.Contains(converted)) work = converted;
                if (s.Scale > 0) scale = (int)Math.Round(s.Scale * 100);
                name = s.Name;
            }

            list.Add(new MonitorInfo
            {
                Id = DisplayUuid(id) ?? $"display-{id}",
                DeviceName = id.ToString(),
                Model = string.IsNullOrWhiteSpace(name) ? $"Display {id}" : name,
                Bounds = bounds,
                WorkArea = work,
                Primary = id == main,
                ScalePercent = scale,
            });
        }
        return list;
    }

    /// <summary>NSScreen details keyed by CGDirectDisplayID (deviceDescription["NSScreenNumber"]).</summary>
    private static Dictionary<uint, ScreenInfo> Screens(out bool separateSpaces)
    {
        var result = new Dictionary<uint, ScreenInfo>();
        separateSpaces = false;
        EnsureAppKit();
        var pool = objc_autoreleasePoolPush();
        try
        {
            var cls = Class("NSScreen");
            if (cls == 0) return result;
            var screens = Send(cls, Sel("screens"));
            if (screens == 0) return result;
            separateSpaces = SendBool(cls, Sel("screensHaveSeparateSpaces")) != 0 || DisplaysHaveSeparateSpaces();
            nint n = Send(screens, Sel("count"));
            bool hasName = SendBool(cls, Sel("instancesRespondToSelector:"), Sel("localizedName")) != 0;
            for (nint i = 0; i < n; i++)
            {
                var screen = Send(screens, Sel("objectAtIndex:"), i);
                if (screen == 0) continue;
                var desc = Send(screen, Sel("deviceDescription"));
                var number = desc == 0 ? 0 : Send(desc, Sel("objectForKey:"), S("NSScreenNumber"));
                if (number == 0) continue;
                uint displayId = SendUInt(number, Sel("unsignedIntValue"));
                var frame = SendRect(screen, Sel("frame"));
                var visible = SendRect(screen, Sel("visibleFrame"));
                double scale = SendDouble(screen, Sel("backingScaleFactor"));
                string? name = hasName ? Str(Send(screen, Sel("localizedName"))) : null;
                result[displayId] = new ScreenInfo(frame, visible, scale, name);
            }
        }
        catch (Exception ex)
        {
            Log.Write("Reading NSScreen failed: " + ex.Message);
        }
        finally
        {
            objc_autoreleasePoolPop(pool);
        }
        return result;
    }
}
