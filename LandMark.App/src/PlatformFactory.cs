using System.Runtime.Versioning;
using LandMark.Platform;

namespace LandMark;

/// <summary>The one place that picks the Windows layer (by build target) or the macOS or Linux layer (at run time).</summary>
internal static class PlatformFactory
{
#if WINDOWS
    public static IWindowPlatform CreateWindows() => new LandMark.Platform.Windows.WindowsPlatform();
    public static IAppShell CreateShell() => new LandMark.Platform.Windows.WindowsShell();
    public static IClientAudioPlatform CreateAudio() => new LandMark.Platform.Windows.Audio.WindowsClientAudio();
    public static IUpdateInstaller CreateUpdateInstaller() => new LandMark.Platform.Windows.WindowsUpdateInstaller();
    /// <summary>The hidden audio guard (LandMark.exe --audio-guard &lt;pid&gt;).</summary>
    public static int RunAudioGuard(int parentPid) => LandMark.Platform.Windows.Audio.WindowsClientAudio.RunGuard(parentPid);
#else
    public static IWindowPlatform CreateWindows() => IsLinux
        ? new LandMark.Platform.Linux.LinuxPlatform(a => Avalonia.Threading.Dispatcher.UIThread.Post(a))
        : new LandMark.Platform.Mac.MacPlatform();
    public static IAppShell CreateShell() => IsLinux ? new LandMark.Platform.Linux.LinuxShell(a => Avalonia.Threading.Dispatcher.UIThread.Post(a)) : new LandMark.Platform.Mac.MacShell();
    public static IClientAudioPlatform CreateAudio() => IsLinux ? new LandMark.Platform.Linux.LinuxClientAudio() : new LandMark.Platform.Mac.MacClientAudio();
    public static IUpdateInstaller CreateUpdateInstaller() => IsLinux ? new LandMark.Platform.Linux.LinuxUpdateInstaller() : new LandMark.Platform.Mac.MacUpdateInstaller();
    public static int RunAudioGuard(int parentPid) => 0;
#endif

    public static bool IsMac => OperatingSystem.IsMacOS();
    [SupportedOSPlatformGuard("linux")]
    public static bool IsLinux => OperatingSystem.IsLinux();
}
