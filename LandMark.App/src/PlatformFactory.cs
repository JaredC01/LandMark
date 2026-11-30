using LandMark.Platform;

namespace LandMark;

/// <summary>The one place that picks the Windows or macOS layer (by build target).</summary>
internal static class PlatformFactory
{
#if WINDOWS
    public static IWindowPlatform CreateWindows() => new LandMark.Platform.Windows.WindowsPlatform();
    public static IAppShell CreateShell() => new LandMark.Platform.Windows.WindowsShell();
    public static IClientAudioPlatform CreateAudio() => new LandMark.Platform.Windows.Audio.WindowsClientAudio();
    /// <summary>The hidden audio guard (LandMark.exe --audio-guard &lt;pid&gt;).</summary>
    public static int RunAudioGuard(int parentPid) => LandMark.Platform.Windows.Audio.WindowsClientAudio.RunGuard(parentPid);
#else
    public static IWindowPlatform CreateWindows() => new LandMark.Platform.Mac.MacPlatform();
    public static IAppShell CreateShell() => new LandMark.Platform.Mac.MacShell();
    public static IClientAudioPlatform CreateAudio() => new LandMark.Platform.Mac.MacClientAudio();
    public static int RunAudioGuard(int parentPid) => 0;
#endif

    public static bool IsMac => OperatingSystem.IsMacOS();
}
