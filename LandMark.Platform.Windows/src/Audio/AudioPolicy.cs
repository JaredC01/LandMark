namespace LandMark.Platform.Windows.Audio;

// Per-app output device (the Settings > Volume mixer choice), through Windows' undocumented
// Windows.Media.Internal.AudioPolicyConfig factory, the same way EarTrumpet does it.
using System.Runtime.InteropServices;

internal static class AudioPolicy
{
    [ComImport, Guid("ab3d4648-e242-459f-b02f-541c70306324"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioPolicyConfigFactory
    {
        // IInspectable
        void GetIids(); void GetRuntimeClassName(); void GetTrustLevel();
        // unused slots
        void m01(); void m02(); void m03(); void m04(); void m05(); void m06(); void m07(); void m08(); void m09(); void m10();
        void m11(); void m12(); void m13(); void m14(); void m15(); void m16(); void m17(); void m18(); void m19();
        [PreserveSig] int SetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, IntPtr deviceId);
        [PreserveSig] int GetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, out IntPtr deviceId);
        [PreserveSig] int ClearAllPersistedApplicationDefaultEndpoints();
    }

    [DllImport("combase.dll", PreserveSig = false)] static extern void RoGetActivationFactory(IntPtr classId, [In] ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object factory);
    [DllImport("combase.dll", PreserveSig = false)] static extern void WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string s, int len, out IntPtr h);
    [DllImport("combase.dll")] static extern int WindowsDeleteString(IntPtr h);
    [DllImport("combase.dll")] static extern IntPtr WindowsGetStringRawBuffer(IntPtr h, out uint len);

    const string RenderSuffix = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
    const string Prefix = @"\\?\SWD#MMDEVAPI#";

    static IAudioPolicyConfigFactory Factory()
    {
        WindowsCreateString("Windows.Media.Internal.AudioPolicyConfig", "Windows.Media.Internal.AudioPolicyConfig".Length, out var cls);
        try
        {
            var iid = typeof(IAudioPolicyConfigFactory).GUID;
            RoGetActivationFactory(cls, ref iid, out object f);
            return (IAudioPolicyConfigFactory)f;
        }
        finally { WindowsDeleteString(cls); }
    }

    /// <summary>mmDeviceId like {0.0.0.00000000}.{guid}, or null/"" for Default.</summary>
    public static void Set(int pid, string? mmDeviceId)
    {
        var f = Factory();
        IntPtr h = IntPtr.Zero;
        if (!string.IsNullOrEmpty(mmDeviceId)) { var full = Prefix + mmDeviceId + RenderSuffix; WindowsCreateString(full, full.Length, out h); }
        try
        {
            foreach (int role in new[] { 0, 1 }) // eConsole, eMultimedia
                Marshal.ThrowExceptionForHR(f.SetPersistedDefaultAudioEndpoint((uint)pid, 0 /* eRender */, role, h));
        }
        finally { if (h != IntPtr.Zero) WindowsDeleteString(h); }
    }

    public static string Get(int pid)
    {
        var f = Factory();
        Marshal.ThrowExceptionForHR(f.GetPersistedDefaultAudioEndpoint((uint)pid, 0, 1, out var h));
        if (h == IntPtr.Zero) return "(Default)";
        var p = WindowsGetStringRawBuffer(h, out uint len);
        var s = Marshal.PtrToStringUni(p, (int)len);
        WindowsDeleteString(h);
        return string.IsNullOrEmpty(s) ? "(Default)" : s;
    }
}
