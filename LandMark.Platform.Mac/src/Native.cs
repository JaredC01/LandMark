using System.Runtime.InteropServices;

namespace LandMark.Platform.Mac;

[StructLayout(LayoutKind.Sequential)]
internal struct CGPoint
{
    public double X, Y;
    public CGPoint(double x, double y) { X = x; Y = y; }
}

[StructLayout(LayoutKind.Sequential)]
internal struct CGSize
{
    public double W, H;
    public CGSize(double w, double h) { W = w; H = h; }
}

[StructLayout(LayoutKind.Sequential)]
internal struct CGRect
{
    public CGPoint O;
    public CGSize S;

    public readonly Rectangle ToRectangle() =>
        Rectangle.FromLTRB((int)Math.Round(O.X), (int)Math.Round(O.Y), (int)Math.Round(O.X + S.W), (int)Math.Round(O.Y + S.H));

    public override readonly string ToString() => $"x={O.X:0} y={O.Y:0} {S.W:0}x{S.H:0}";
}

[StructLayout(LayoutKind.Sequential)]
internal struct CFRange
{
    public nint Location, Length;
}

[StructLayout(LayoutKind.Sequential)]
internal struct EventHotKeyID
{
    public uint Signature, Id;
}

[StructLayout(LayoutKind.Sequential)]
internal struct EventTypeSpec
{
    public uint EventClass, EventKind;
}

/// <summary>
/// CoreFoundation, Accessibility (HIServices), CoreGraphics, Objective-C runtime, Carbon and libdispatch
/// interop. Patterns come from the LandMarkProbe tool that was run against real Mac EVE clients.
/// </summary>
internal static unsafe class Native
{
    private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string AS = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string CG = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";

    // ───────────────────────────── CoreFoundation ─────────────────────────────

    [DllImport(CF)] public static extern void CFRelease(nint p);
    [DllImport(CF)] public static extern nint CFRetain(nint p);
    [DllImport(CF)] public static extern byte CFEqual(nint a, nint b);
    [DllImport(CF)] public static extern nuint CFGetTypeID(nint p);
    [DllImport(CF)] public static extern nuint CFStringGetTypeID();
    [DllImport(CF)] public static extern nuint CFBooleanGetTypeID();
    [DllImport(CF)] public static extern nuint CFNumberGetTypeID();
    [DllImport(CF)] public static extern nuint CFArrayGetTypeID();
    [DllImport(CF)] public static extern nuint CFDictionaryGetTypeID();
    [DllImport(CF)] public static extern nint CFStringCreateWithCharacters(nint alloc, char* chars, nint len);
    [DllImport(CF)] public static extern nint CFStringGetLength(nint s);
    [DllImport(CF)] public static extern void CFStringGetCharacters(nint s, CFRange r, char* buf);
    [DllImport(CF)] public static extern byte CFBooleanGetValue(nint b);
    [DllImport(CF)] public static extern byte CFNumberGetValue(nint n, nint type, void* value);
    [DllImport(CF)] public static extern nint CFArrayGetCount(nint a);
    [DllImport(CF)] public static extern nint CFArrayGetValueAtIndex(nint a, nint i);
    [DllImport(CF)] public static extern nint CFDictionaryGetValue(nint d, nint key);
    [DllImport(CF)] public static extern nint CFDictionaryCreate(nint alloc, nint* keys, nint* values, nint count, nint keyCallbacks, nint valueCallbacks);
    [DllImport(CF)] public static extern nint CFRunLoopGetMain();
    [DllImport(CF)] public static extern void CFRunLoopAddSource(nint rl, nint src, nint mode);
    [DllImport(CF)] public static extern void CFRunLoopRemoveSource(nint rl, nint src, nint mode);
    [DllImport(CF)] public static extern nint CFUUIDCreateString(nint alloc, nint uuid);
    [DllImport(CF)] public static extern nint CFPreferencesCopyAppValue(nint key, nint appId);

    // ───────────────────────────── Accessibility ─────────────────────────────

    [DllImport(AS)] public static extern byte AXIsProcessTrusted();
    [DllImport(AS)] public static extern byte AXIsProcessTrustedWithOptions(nint options);
    [DllImport(AS)] public static extern nint AXUIElementCreateApplication(int pid);
    [DllImport(AS)] public static extern int AXUIElementCopyAttributeValue(nint e, nint attr, out nint value);
    [DllImport(AS)] public static extern int AXUIElementSetAttributeValue(nint e, nint attr, nint value);
    [DllImport(AS)] public static extern int AXUIElementIsAttributeSettable(nint e, nint attr, out byte settable);
    [DllImport(AS)] public static extern int AXUIElementPerformAction(nint e, nint action);
    [DllImport(AS)] public static extern int AXUIElementGetPid(nint e, out int pid);
    [DllImport(AS)] private static extern int _AXUIElementGetWindow(nint e, out uint windowId); // private, but widely used
    [DllImport(AS)] public static extern nint AXValueCreate(int type, void* value);
    [DllImport(AS)] public static extern byte AXValueGetValue(nint v, int type, void* value);
    [DllImport(AS)] public static extern int AXObserverCreate(int pid, delegate* unmanaged<nint, nint, nint, nint, void> cb, out nint observer);
    [DllImport(AS)] public static extern int AXObserverAddNotification(nint obs, nint element, nint notification, nint refcon);
    [DllImport(AS)] public static extern int AXObserverRemoveNotification(nint obs, nint element, nint notification);
    [DllImport(AS)] public static extern nint AXObserverGetRunLoopSource(nint obs);
    // Lives in ColorSync, re-exported through the ApplicationServices umbrella (not CoreGraphics).
    [DllImport(AS)] public static extern nint CGDisplayCreateUUIDFromDisplayID(uint display);
    [DllImport(AS)] public static extern int AXUIElementSetMessagingTimeout(nint e, float seconds);
    [DllImport(AS)] public static extern int AXUIElementCopyMultipleAttributeValues(nint e, nint attributes, int options, out nint values);
    [DllImport(AS)] public static extern nuint AXValueGetTypeID();
    [DllImport(AS)] public static extern int AXValueGetType(nint v);
    [DllImport(CF)] public static extern nint CFArrayCreate(nint alloc, nint* values, nint count, nint callbacks);

    // AXError codes
    public const int AXSuccess = 0;
    public const int AXErrorInvalidUIElement = -25202;
    public const int AXErrorCannotComplete = -25204;
    public const int AXErrorNotificationAlreadyRegistered = -25209;
    public const int AXErrorAPIDisabled = -25211;

    // AXValueType
    private const int AXPointType = 1, AXSizeType = 2;

    // ───────────────────────────── CoreGraphics ─────────────────────────────

    [DllImport(CG)] public static extern int CGGetActiveDisplayList(uint max, uint* displays, out uint count);
    [DllImport(CG)] public static extern CGRect CGDisplayBounds(uint display);
    [DllImport(CG)] public static extern uint CGMainDisplayID();
    [DllImport(CG)] public static extern nint CGEventCreate(nint source);
    /// <summary>An event's location in global display coordinates (top-left origin), like the Accessibility API's.</summary>
    [DllImport(CG)] public static extern CGPoint CGEventGetLocation(nint evt);
    [DllImport(CG)] public static extern nint CGWindowListCopyWindowInfo(uint option, uint relativeToWindow);
    [DllImport(CG)] public static extern byte CGRectMakeWithDictionaryRepresentation(nint dict, out CGRect rect);
    [DllImport(CG)] public static extern int CGDisplayRegisterReconfigurationCallback(delegate* unmanaged<uint, uint, nint, void> cb, nint userInfo);
    [DllImport(CG)] public static extern int CGDisplayRemoveReconfigurationCallback(delegate* unmanaged<uint, uint, nint, void> cb, nint userInfo);

    public const uint kCGWindowListOptionOnScreenOnly = 1;
    public const uint kCGWindowListOptionIncludingWindow = 8;
    public const uint kCGWindowListExcludeDesktopElements = 16;
    public const uint kCGDisplayBeginConfigurationFlag = 1;

    // ───────────────────────────── Carbon (hotkey) ─────────────────────────────

    [DllImport(Carbon)] public static extern nint GetApplicationEventTarget();
    [DllImport(Carbon)] public static extern int RegisterEventHotKey(uint keyCode, uint modifiers, EventHotKeyID id, nint target, uint options, out nint hotKeyRef);
    [DllImport(Carbon)] public static extern int UnregisterEventHotKey(nint hotKeyRef);
    [DllImport(Carbon)] public static extern int InstallEventHandler(nint target, delegate* unmanaged<nint, nint, nint, int> handler, nuint numTypes, EventTypeSpec* list, nint userData, out nint handlerRef);
    [DllImport(Carbon)] public static extern int RemoveEventHandler(nint handlerRef);
    [DllImport(Carbon)] public static extern int GetEventParameter(nint evt, uint name, uint desiredType, out uint actualType, nuint bufferSize, out nuint actualSize, void* data);

    public const uint kEventParamDirectObject = 0x2D2D2D2D; // '----'
    public const uint typeEventHotKeyID = 0x686B6964;       // 'hkid'

    public const uint kEventClassKeyboard = 0x6B657962; // 'keyb'
    public const uint kEventHotKeyPressed = 5;
    public const int eventNotHandledErr = -9874;

    // ───────────────────────────── Objective-C runtime ─────────────────────────────
    // Typed views of objc_msgSend. This library targets arm64 (Apple silicon), where struct returns
    // such as NSRect come back in registers through plain objc_msgSend. On x64, NSRect (32 bytes) is
    // returned in memory and would need objc_msgSend_stret instead.

    [DllImport(ObjC)] public static extern nint objc_getClass(string name);
    [DllImport(ObjC)] public static extern nint sel_registerName(string name);
    [DllImport(ObjC)] public static extern nint objc_autoreleasePoolPush();
    [DllImport(ObjC)] public static extern void objc_autoreleasePoolPop(nint pool);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern nint Send(nint receiver, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern nint Send(nint receiver, nint sel, nint arg);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern nint SendPid(nint receiver, nint sel, int pid);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern int SendInt(nint receiver, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern uint SendUInt(nint receiver, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern byte SendBool(nint receiver, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern byte SendBool(nint receiver, nint sel, nint arg);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern double SendDouble(nint receiver, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern CGRect SendRect(nint receiver, nint sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern void SendSetFrame(nint receiver, nint sel, CGRect frame, byte display);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern nint SendInitWindow(nint receiver, nint sel, CGRect frame, nuint style, nuint backing, byte defer);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern void SendOrder(nint receiver, nint sel, nint place, nint relativeTo);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern void SendUIntArg(nint receiver, nint sel, nuint arg);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern void SendByteArg(nint receiver, nint sel, byte arg);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern void SendDoubleArg(nint receiver, nint sel, double arg);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern nint SendNint(nint receiver, nint sel);

    private static readonly Dictionary<string, nint> Selectors = new();
    private static readonly Dictionary<string, nint> Classes = new();

    public static nint Sel(string name)
    {
        lock (Selectors)
        {
            if (!Selectors.TryGetValue(name, out var s)) Selectors[name] = s = sel_registerName(name);
            return s;
        }
    }

    public static nint Class(string name)
    {
        lock (Classes)
        {
            if (!Classes.TryGetValue(name, out var c)) Classes[name] = c = objc_getClass(name);
            return c;
        }
    }

    // ───────────────────────────── libdispatch ─────────────────────────────

    [DllImport(LibSystem)] private static extern void dispatch_async_f(nint queue, nint context, delegate* unmanaged<nint, void> work);
    [DllImport(LibSystem)] private static extern int pthread_main_np();
    [DllImport(LibSystem, SetLastError = true)] private static extern int kill(int pid, int sig);

    /// <summary>Whether a process is still running (signal 0 only checks; EPERM still means it exists).</summary>
    public static bool ProcessAlive(int pid) => pid > 0 && (kill(pid, 0) == 0 || Marshal.GetLastPInvokeError() == 1 /* EPERM */);

    public static bool IsMainThread => pthread_main_np() != 0;

    // ───────────────────────────── Exported globals ─────────────────────────────

    private static readonly nint CFLib = NativeLibrary.Load(CF);
    private static readonly nint ASLib = NativeLibrary.Load(AS);
    private static readonly nint SystemLib = NativeLibrary.Load(LibSystem);
    private static nint Global(nint lib, string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(lib, name));

    public static readonly nint kCFBooleanTrue = Global(CFLib, "kCFBooleanTrue");
    public static readonly nint kCFBooleanFalse = Global(CFLib, "kCFBooleanFalse");
    public static readonly nint kCFRunLoopCommonModes = Global(CFLib, "kCFRunLoopCommonModes");
    private static readonly nint KeyCallbacks = NativeLibrary.GetExport(CFLib, "kCFTypeDictionaryKeyCallBacks");
    private static readonly nint ValueCallbacks = NativeLibrary.GetExport(CFLib, "kCFTypeDictionaryValueCallBacks");
    private static readonly nint kAXTrustedCheckOptionPrompt = Global(ASLib, "kAXTrustedCheckOptionPrompt");
    // dispatch_get_main_queue() is a macro for &_dispatch_main_q.
    private static readonly nint MainQueue = NativeLibrary.GetExport(SystemLib, "_dispatch_main_q");

    /// <summary>Loads AppKit (already loaded in the app; needed for NSScreen/NSWorkspace in a bare process).</summary>
    public static void EnsureAppKit()
    {
        try { NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit"); }
        catch (Exception ex) { Log.Write("Couldn't load AppKit: " + ex.Message); }
    }

    // ───────────────────────────── Main thread ─────────────────────────────

    /// <summary>Runs an action on the main thread: now if already there, otherwise queued. Exceptions are logged.</summary>
    public static void OnMain(Action action)
    {
        if (IsMainThread)
        {
            try { action(); } catch (Exception ex) { Log.Write(ex); }
            return;
        }
        Post(action);
    }

    /// <summary>Queues an action on the main thread's dispatch queue, even when called from the main thread.</summary>
    public static void Post(Action action)
    {
        var handle = GCHandle.Alloc(action);
        dispatch_async_f(MainQueue, GCHandle.ToIntPtr(handle), &RunQueued);
    }

    [UnmanagedCallersOnly]
    private static void RunQueued(nint context)
    {
        try
        {
            var handle = GCHandle.FromIntPtr(context);
            var action = (Action?)handle.Target;
            handle.Free();
            action?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }

    // ───────────────────────────── CF helpers ─────────────────────────────

    private static readonly Dictionary<string, nint> Strings = new();

    /// <summary>A cached CFString, kept for the life of the process.</summary>
    public static nint S(string s)
    {
        lock (Strings)
        {
            if (Strings.TryGetValue(s, out var p)) return p;
            fixed (char* c = s) p = CFStringCreateWithCharacters(0, c, s.Length);
            Strings[s] = p;
            return p;
        }
    }

    /// <summary>A CFString (or toll-free bridged NSString) as a .NET string.</summary>
    public static string? Str(nint cf)
    {
        if (cf == 0 || CFGetTypeID(cf) != CFStringGetTypeID()) return null;
        var n = CFStringGetLength(cf);
        if (n == 0) return "";
        var buf = new char[n];
        fixed (char* b = buf) CFStringGetCharacters(cf, new CFRange { Location = 0, Length = n }, b);
        return new string(buf);
    }

    public static long? Long(nint n)
    {
        if (n == 0 || CFGetTypeID(n) != CFNumberGetTypeID()) return null;
        long v;
        return CFNumberGetValue(n, 4 /* kCFNumberSInt64Type */, &v) != 0 ? v : null;
    }

    public static double? Double(nint n)
    {
        if (n == 0 || CFGetTypeID(n) != CFNumberGetTypeID()) return null;
        double v;
        return CFNumberGetValue(n, 13 /* kCFNumberDoubleType */, &v) != 0 ? v : null;
    }

    public static bool? Bool(nint b) =>
        b == 0 || CFGetTypeID(b) != CFBooleanGetTypeID() ? null : CFBooleanGetValue(b) != 0;

    public static bool IsTrusted(bool prompt)
    {
        if (!prompt) return AXIsProcessTrusted() != 0;
        nint key = kAXTrustedCheckOptionPrompt, value = kCFBooleanTrue;
        var dict = CFDictionaryCreate(0, &key, &value, 1, KeyCallbacks, ValueCallbacks);
        try { return AXIsProcessTrustedWithOptions(dict) != 0; }
        finally { CFRelease(dict); }
    }

    public static string? DisplayUuid(uint display)
    {
        try
        {
            var u = CGDisplayCreateUUIDFromDisplayID(display);
            if (u == 0) return null;
            try
            {
                var s = CFUUIDCreateString(0, u);
                if (s == 0) return null;
                try { return Str(s); } finally { CFRelease(s); }
            }
            finally { CFRelease(u); }
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// "Displays have separate Spaces" (on by default). Read from the preference itself, because
    /// NSScreen.screensHaveSeparateSpaces reports false in a process without a running NSApplication.
    /// </summary>
    public static bool DisplaysHaveSeparateSpaces()
    {
        var v = CFPreferencesCopyAppValue(S("spans-displays"), S("com.apple.spaces"));
        if (v == 0) return true;
        try { return Bool(v) is not true && Long(v) is not 1; }
        finally { CFRelease(v); }
    }

    // ───────────────────────────── AX helpers ─────────────────────────────

    public static int Get(nint el, string attr, out nint value)
    {
        value = 0;
        return el == 0 ? AXErrorInvalidUIElement : AXUIElementCopyAttributeValue(el, S(attr), out value);
    }

    public static string? GetString(nint el, string attr)
    {
        if (Get(el, attr, out var v) != AXSuccess || v == 0) return null;
        try { return Str(v); } finally { CFRelease(v); }
    }

    public static bool? GetBool(nint el, string attr)
    {
        if (Get(el, attr, out var v) != AXSuccess || v == 0) return null;
        try { return Bool(v); } finally { CFRelease(v); }
    }

    public static CGPoint? GetPoint(nint el)
    {
        if (Get(el, "AXPosition", out var v) != AXSuccess || v == 0) return null;
        try { CGPoint p; return AXValueGetValue(v, AXPointType, &p) != 0 ? p : null; } finally { CFRelease(v); }
    }

    public static CGSize? GetSize(nint el)
    {
        if (Get(el, "AXSize", out var v) != AXSuccess || v == 0) return null;
        try { CGSize s; return AXValueGetValue(v, AXSizeType, &s) != 0 ? s : null; } finally { CFRelease(v); }
    }

    public static int SetPoint(nint el, CGPoint p)
    {
        var v = AXValueCreate(AXPointType, &p);
        if (v == 0) return -25200;
        try { return AXUIElementSetAttributeValue(el, S("AXPosition"), v); } finally { CFRelease(v); }
    }

    public static int SetSize(nint el, CGSize s)
    {
        var v = AXValueCreate(AXSizeType, &s);
        if (v == 0) return -25200;
        try { return AXUIElementSetAttributeValue(el, S("AXSize"), v); } finally { CFRelease(v); }
    }

    public static int SetBool(nint el, string attr, bool b) =>
        AXUIElementSetAttributeValue(el, S(attr), b ? kCFBooleanTrue : kCFBooleanFalse);

    public static bool IsSettable(nint el, string attr) =>
        AXUIElementIsAttributeSettable(el, S(attr), out var s) == AXSuccess && s != 0;

    /// <summary>Copies an array attribute. Each returned element is retained: the caller releases it.</summary>
    public static List<nint> GetArray(nint el, string attr, out int error)
    {
        var list = new List<nint>();
        error = Get(el, attr, out var arr);
        if (error != AXSuccess || arr == 0) return list;
        try
        {
            if (CFGetTypeID(arr) != CFArrayGetTypeID()) return list;
            var n = CFArrayGetCount(arr);
            for (nint i = 0; i < n; i++) list.Add(CFRetain(CFArrayGetValueAtIndex(arr, i)));
        }
        finally { CFRelease(arr); }
        return list;
    }

    /// <summary>What LandMark needs to know about a client window, read in one round trip.</summary>
    public sealed record WindowState(string? Title, Rectangle? Rect, bool? Minimized, bool? FullScreen, string? Subrole, bool Dead);

    private static readonly string[] StateAttributes = { "AXTitle", "AXPosition", "AXSize", "AXMinimized", "AXFullScreen", "AXSubrole", "AXRole" };
    private static nint _stateAttributeArray;

    /// <summary>
    /// Reads a window's title, frame, minimized, full screen and subrole with one AX message. EVE answers AX
    /// about once per frame (~17 ms), so one batched read instead of one per attribute matters. Null if
    /// the read failed outright (for example, a busy client timed out).
    /// </summary>
    public static WindowState? ReadWindowState(nint el)
    {
        if (el == 0) return null;
        var attrs = _stateAttributeArray;
        if (attrs == 0)
        {
            var items = stackalloc nint[StateAttributes.Length];
            for (int i = 0; i < StateAttributes.Length; i++) items[i] = S(StateAttributes[i]);
            attrs = CFArrayCreate(0, items, StateAttributes.Length, NativeLibrary.GetExport(CFLib, "kCFTypeArrayCallBacks"));
            _stateAttributeArray = attrs; // kept for the life of the process
        }
        int e = AXUIElementCopyMultipleAttributeValues(el, attrs, 0, out var values);
        if (e == AXErrorInvalidUIElement) return new WindowState(null, null, null, null, null, Dead: true);
        if (e != AXSuccess || values == 0) return null;
        try
        {
            if (CFArrayGetCount(values) < StateAttributes.Length) return null;
            nint V(int i)
            {
                var v = CFArrayGetValueAtIndex(values, i);
                // A failed attribute comes back as an AXValue of type AXError.
                return v != 0 && CFGetTypeID(v) == AXValueGetTypeID() && AXValueGetType(v) == AXValueErrorType ? 0 : v;
            }
            bool dead = V(6) == 0 && CFArrayGetValueAtIndex(values, 6) is var roleErr && roleErr != 0 && ErrorOf(roleErr) == AXErrorInvalidUIElement;
            Rectangle? rect = null;
            CGPoint p; CGSize s;
            if (V(1) is var pv && pv != 0 && AXValueGetValue(pv, AXPointType, &p) != 0 &&
                V(2) is var sv && sv != 0 && AXValueGetValue(sv, AXSizeType, &s) != 0)
                rect = new CGRect { O = p, S = s }.ToRectangle();
            return new WindowState(Str(V(0)), rect, Bool(V(3)), Bool(V(4)), Str(V(5)), dead);
        }
        finally { CFRelease(values); }
    }

    /// <summary>
    /// A titled window's title bar height: the close button sits centered in it, so twice the distance from the
    /// window's top to the button's middle. Points, like the frame. Null if EVE didn't answer.
    /// </summary>
    public static int? MeasureTitleBar(nint win, int frameTop)
    {
        if (Get(win, "AXCloseButton", out var button) != AXSuccess || button == 0) return null;
        try
        {
            if (GetPoint(button) is not { } p || GetSize(button) is not { } s) return null;
            return Math.Max(0, (int)Math.Round(2 * (p.Y + s.H / 2 - frameTop)));
        }
        finally { CFRelease(button); }
    }

    private const int AXValueErrorType = 5; // kAXValueTypeAXError

    private static int ErrorOf(nint axErrorValue)
    {
        int code = 0;
        return AXValueGetValue(axErrorValue, AXValueErrorType, &code) != 0 ? code : 0;
    }

    public static uint? WindowId(nint el)
    {
        try { return _AXUIElementGetWindow(el, out var id) == AXSuccess && id != 0 ? id : null; }
        catch (EntryPointNotFoundException) { return null; }
    }

    public static string Err(int e) => e switch
    {
        0 => "ok",
        -25200 => "Failure",
        -25201 => "IllegalArgument",
        -25202 => "InvalidUIElement",
        -25203 => "InvalidUIElementObserver",
        -25204 => "CannotComplete",
        -25205 => "AttributeUnsupported",
        -25206 => "ActionUnsupported",
        -25207 => "NotificationUnsupported",
        -25208 => "NotImplemented",
        -25209 => "NotificationAlreadyRegistered",
        -25210 => "NotificationNotRegistered",
        -25211 => "APIDisabled (no Accessibility permission)",
        -25212 => "NoValue",
        _ => $"AXError {e}",
    };

    // ───────────────────────────── AppKit helpers ─────────────────────────────

    /// <summary>The frontmost app's pid from NSWorkspace (AXFocusedApplication is unreliable), or null.</summary>
    public static int? FrontmostPid()
    {
        var pool = objc_autoreleasePoolPush();
        try
        {
            var ws = Send(Class("NSWorkspace"), Sel("sharedWorkspace"));
            if (ws == 0) return null;
            var app = Send(ws, Sel("frontmostApplication"));
            return app == 0 ? null : SendInt(app, Sel("processIdentifier"));
        }
        finally { objc_autoreleasePoolPop(pool); }
    }
}
