using System.Runtime.InteropServices;
using static LandMark.Platform.Mac.Native;

namespace LandMark.Platform.Mac;

/// <summary>
/// Native macOS notifications (UNUserNotificationCenter): "New character seen" with Assign and Dismiss
/// buttons, and click-through back to LandMark, like the Windows toasts. Needs LandMark to run from its
/// .app bundle; <see cref="Available"/> is false otherwise (a dev run), and the shell falls back to osascript.
/// macOS asks once whether LandMark may send notifications.
/// </summary>
internal static unsafe class MacNotifier
{
    private const string Framework = "/System/Library/Frameworks/UserNotifications.framework/UserNotifications";
    private const string CategoryId = "landmark.newCharacter";
    private const string AssignAction = "assign";
    private const string DismissAction = "dismiss";
    private const string DefaultAction = "com.apple.UNNotificationDefaultActionIdentifier";

    // UNAuthorizationOptionAlert | Sound; UNNotificationPresentationOptionList | Banner; UNNotificationActionOptionForeground.
    private const nuint AuthOptions = (1 << 2) | (1 << 1);
    private const nuint PresentOptions = (1 << 3) | (1 << 4);
    private const nuint ForegroundAction = 1 << 2;

    private static nint _center;
    private static nint _delegate;
    private static nint _authBlock;
    private static Action<string?>? _activated;

    public static bool Available => _center != 0;

    /// <summary>Sets up the notification center, categories and delegate. Call on the main thread.</summary>
    public static void Start(Action<string?> activated)
    {
        if (_center != 0) return;
        _activated = activated;
        var pool = objc_autoreleasePoolPush();
        try
        {
            // UNUserNotificationCenter throws when the process isn't an app bundle (no bundle identifier).
            var bundle = Send(Class("NSBundle"), Sel("mainBundle"));
            if (bundle == 0 || Send(bundle, Sel("bundleIdentifier")) == 0)
            {
                Log.Write("Notifications: not running from LandMark.app, so osascript notifications are used.");
                return;
            }
            NativeLibrary.Load(Framework);
            var center = Send(Class("UNUserNotificationCenter"), Sel("currentNotificationCenter"));
            if (center == 0) return;

            // Assign / Dismiss buttons for "New character seen".
            var assign = SendObj3(Class("UNNotificationAction"), Sel("actionWithIdentifier:title:options:"), NsString(AssignAction), NsString("Assign"), (nint)ForegroundAction);
            var dismiss = SendObj3(Class("UNNotificationAction"), Sel("actionWithIdentifier:title:options:"), NsString(DismissAction), NsString("Dismiss"), 0);
            nint* actions = stackalloc nint[2] { assign, dismiss };
            var actionArray = SendArray(Class("NSArray"), Sel("arrayWithObjects:count:"), actions, 2);
            var empty = Send(Class("NSArray"), Sel("array"));
            var category = SendObj4(Class("UNNotificationCategory"), Sel("categoryWithIdentifier:actions:intentIdentifiers:options:"),
                NsString(CategoryId), actionArray, empty, 0);
            Send(center, Sel("setNotificationCategories:"), Send(Class("NSSet"), Sel("setWithObject:"), category));

            _delegate = CreateDelegate();
            if (_delegate != 0) Send(center, Sel("setDelegate:"), _delegate);

            _authBlock = MakeGlobalBlock((nint)(delegate* unmanaged<nint, byte, nint, void>)&OnAuthorized);
            SendOptionsBlock(center, Sel("requestAuthorizationWithOptions:completionHandler:"), AuthOptions, _authBlock);
            _center = Send(center, Sel("retain"));
        }
        catch (Exception ex)
        {
            Log.Write("Notifications couldn't be set up: " + ex.Message);
            _center = 0;
        }
        finally
        {
            objc_autoreleasePoolPop(pool);
        }
    }

    /// <summary>Posts a notification. With <paramref name="assignCharacter"/>, it gets Assign and Dismiss buttons.</summary>
    public static bool Post(string title, string body, string? assignCharacter)
    {
        if (_center == 0) return false;
        var pool = objc_autoreleasePoolPush();
        try
        {
            var content = Send(Send(Class("UNMutableNotificationContent"), Sel("alloc")), Sel("init"));
            Send(content, Sel("setTitle:"), NsString(title));
            Send(content, Sel("setBody:"), NsString(body));
            if (assignCharacter != null)
            {
                Send(content, Sel("setCategoryIdentifier:"), NsString(CategoryId));
                var info = SendObj2(Class("NSDictionary"), Sel("dictionaryWithObject:forKey:"), NsString(assignCharacter), NsString("char"));
                Send(content, Sel("setUserInfo:"), info);
            }
            var request = SendObj3(Class("UNNotificationRequest"), Sel("requestWithIdentifier:content:trigger:"),
                NsString(Guid.NewGuid().ToString()), content, 0);
            SendObj2(_center, Sel("addNotificationRequest:withCompletionHandler:"), request, 0);
            Send(content, Sel("release"));
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("Notification failed: " + ex.Message);
            return false;
        }
        finally
        {
            objc_autoreleasePoolPop(pool);
        }
    }

    public static void Clear()
    {
        if (_center == 0) return;
        try { Send(_center, Sel("removeAllDeliveredNotifications")); } catch { }
    }

    // ───────────────────────────── Delegate ─────────────────────────────

    /// <summary>An NSObject subclass that answers UNUserNotificationCenterDelegate.</summary>
    private static nint CreateDelegate()
    {
        const string name = "LandMarkNotificationDelegate";
        var cls = objc_getClass(name);
        if (cls == 0)
        {
            cls = objc_allocateClassPair(Class("NSObject"), name, 0);
            if (cls == 0) return 0;
            class_addMethod(cls, Sel("userNotificationCenter:willPresentNotification:withCompletionHandler:"),
                (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&WillPresent, "v@:@@@?");
            class_addMethod(cls, Sel("userNotificationCenter:didReceiveNotificationResponse:withCompletionHandler:"),
                (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&DidReceive, "v@:@@@?");
            var protocol = objc_getProtocol("UNUserNotificationCenterDelegate");
            if (protocol != 0) class_addProtocol(cls, protocol);
            objc_registerClassPair(cls);
        }
        return Send(Send(cls, Sel("alloc")), Sel("init"));
    }

    /// <summary>Shows notifications even while LandMark is the active app.</summary>
    [UnmanagedCallersOnly]
    private static void WillPresent(nint self, nint cmd, nint center, nint notification, nint completion)
    {
        try
        {
            if (completion == 0) return;
            var invoke = (delegate* unmanaged<nint, nuint, void>)Marshal.ReadIntPtr(completion, 16);
            invoke(completion, PresentOptions);
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }

    /// <summary>A notification or one of its buttons was clicked.</summary>
    [UnmanagedCallersOnly]
    private static void DidReceive(nint self, nint cmd, nint center, nint response, nint completion)
    {
        try
        {
            var action = Str(Send(response, Sel("actionIdentifier")));
            var content = Send(Send(Send(response, Sel("notification")), Sel("request")), Sel("content"));
            var info = Send(content, Sel("userInfo"));
            string? name = info == 0 ? null : Str(Send(info, Sel("objectForKey:"), NsString("char")));
            if (action is AssignAction or DefaultAction)
            {
                // Assign (or a click on a "New character seen" notification) opens LandMark on that character;
                // a click on any other notification just opens the window.
                var target = name;
                OnMain(() => _activated?.Invoke(target));
            }
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
        finally
        {
            try
            {
                if (completion != 0) ((delegate* unmanaged<nint, void>)Marshal.ReadIntPtr(completion, 16))(completion);
            }
            catch { }
        }
    }

    [UnmanagedCallersOnly]
    private static void OnAuthorized(nint block, byte granted, nint error)
    {
        try
        {
            if (granted == 0) Log.Write("Notifications: macOS says LandMark isn't allowed to send notifications (System Settings > Notifications > LandMark).");
        }
        catch { }
    }

    // ───────────────────────────── Interop ─────────────────────────────

    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    [DllImport(ObjC)] private static extern nint objc_allocateClassPair(nint superclass, string name, nuint extraBytes);
    [DllImport(ObjC)] private static extern void objc_registerClassPair(nint cls);
    [DllImport(ObjC)] private static extern byte class_addMethod(nint cls, nint sel, nint imp, string types);
    [DllImport(ObjC)] private static extern nint objc_getProtocol(string name);
    [DllImport(ObjC)] private static extern byte class_addProtocol(nint cls, nint protocol);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint SendObj2(nint receiver, nint sel, nint a, nint b);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint SendObj3(nint receiver, nint sel, nint a, nint b, nint c);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint SendObj4(nint receiver, nint sel, nint a, nint b, nint c, nint d);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint SendArray(nint receiver, nint sel, nint* objects, nuint count);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SendOptionsBlock(nint receiver, nint sel, nuint options, nint block);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint SendUtf8(nint receiver, nint sel, [MarshalAs(UnmanagedType.LPUTF8Str)] string s);

    /// <summary>An autoreleased NSString (call inside an autorelease pool).</summary>
    private static nint NsString(string s) => SendUtf8(Class("NSString"), Sel("stringWithUTF8String:"), s);

    /// <summary>
    /// A global Objective-C block (no captured variables) whose body is <paramref name="invoke"/>. Layout:
    /// isa, flags, reserved, invoke, descriptor{reserved, size}. Kept for the life of the process.
    /// </summary>
    private static nint MakeGlobalBlock(nint invoke)
    {
        var lib = NativeLibrary.Load("/usr/lib/libSystem.B.dylib");
        var isa = NativeLibrary.GetExport(lib, "_NSConcreteGlobalBlock");
        var descriptor = Marshal.AllocHGlobal(16);
        Marshal.WriteInt64(descriptor, 0, 0);
        Marshal.WriteInt64(descriptor, 8, 32);
        var block = Marshal.AllocHGlobal(32);
        Marshal.WriteIntPtr(block, 0, isa);
        Marshal.WriteInt32(block, 8, 1 << 28); // BLOCK_IS_GLOBAL
        Marshal.WriteInt32(block, 12, 0);
        Marshal.WriteIntPtr(block, 16, invoke);
        Marshal.WriteIntPtr(block, 24, descriptor);
        return block;
    }
}
