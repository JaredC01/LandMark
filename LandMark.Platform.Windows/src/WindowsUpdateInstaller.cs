using System.Diagnostics;
using Microsoft.Win32;

namespace LandMark.Platform.Windows;

/// <summary>
/// Updates an installed copy by running the new version's Setup without its pages. Setup asks LandMark to close,
/// replaces it, and starts it again (its /RELAUNCH option), or starts the old one again if something went wrong.
/// </summary>
public sealed class WindowsUpdateInstaller : IUpdateInstaller
{
    /// <summary>Setup's record of the installed copy (installer\landmark.iss's AppId).</summary>
    private const string InstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{F809CEEC-9401-4A33-AF9E-B5D24192A35D}_is1";

    public string PackageName(string version) => $"LandMark-{version}-setup.exe";

    /// <summary>Only the copy Setup installed: the portable copy would be left as it is beside a new installed one.</summary>
    public bool CanInstall { get; } = IsInstalledCopy();

    private static bool IsInstalledCopy()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InstallKey);
            return key?.GetValue("InstallLocation") is string { Length: > 0 } folder && Environment.ProcessPath is { } exe
                && string.Equals(Path.GetFullPath(exe), Path.GetFullPath(Path.Combine(folder, "LandMark.exe")), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Log.Write("Couldn't tell how LandMark was installed: " + ex.Message);
            return false;
        }
    }

    public async Task<bool> InstallAsync(CheckedPackage package, string workFolder, bool startAtLogin)
    {
        // Setup remembers its last checkboxes; what the user has changed since then counts, not those.
        bool shortcut = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "LandMark.lnk"));
        // The open package can't be replaced or changed on the way from its check to here.
        var start = new ProcessStartInfo(package.Path) { UseShellExecute = false };
        foreach (var arg in new[]
        {
            "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/RELAUNCH=1",
            $"/MERGETASKS={(startAtLogin ? "" : "!")}startup,{(shortcut ? "" : "!")}desktopicon",
            $"/LOG={Path.Combine(workFolder, "setup.log")}",
        }) start.ArgumentList.Add(arg);
        using var setup = Process.Start(start) ?? throw new InvalidOperationException("Setup didn't start.");
        // Setup closes this copy on the way, so getting past this line means it stopped before that.
        await setup.WaitForExitAsync();
        throw new InvalidOperationException($"Setup ended with code {setup.ExitCode}.");
    }
}
