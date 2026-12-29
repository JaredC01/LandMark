using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.Versioning;

namespace LandMark.Platform.Linux;

/// <summary>
/// Updates a copy installed by install.sh: unpacks the new release and runs its own install.sh, which closes LandMark,
/// replaces it and starts it again.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxUpdateInstaller : IUpdateInstaller
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string Data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } d ? d : Path.Combine(Home, ".local", "share");

    public string PackageName(string version) => $"LandMark-{version}-linux-x64.tar.gz";

    public bool CanInstall { get; } = Environment.ProcessPath == Path.Combine(Data, "LandMark", "LandMark");

    public async Task<bool> InstallAsync(CheckedPackage package, string workFolder, bool startAtLogin)
    {
        string unpacked = Path.Combine(workFolder, "unpacked");
        if (Directory.Exists(unpacked)) Directory.Delete(unpacked, true);
        Directory.CreateDirectory(unpacked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using (var gzip = new GZipStream(package.Open(), CompressionMode.Decompress))
            await TarFile.ExtractToDirectoryAsync(gzip, unpacked, overwriteFiles: false);
        string script = Path.Combine(Directory.GetDirectories(unpacked).Single(), "install.sh");

        // Outside LandMark's own systemd unit: when that ends, everything still in it can be stopped with it.
        bool systemd = File.Exists("/usr/bin/systemd-run");
        var start = new ProcessStartInfo(systemd ? "/usr/bin/systemd-run" : "/usr/bin/setsid") { UseShellExecute = false };
        if (systemd)
            foreach (var arg in new[] { "--user", "--scope", "--collect", "--quiet", "--" }) start.ArgumentList.Add(arg);
        // Its output goes to a file: a pipe to LandMark would break when LandMark closes.
        foreach (var arg in new[]
        {
            "/bin/bash", "-c", "exec /bin/bash \"$0\" \"${@:2}\" >\"$1\" 2>&1 </dev/null", script, Path.Combine(workFolder, "install.log"),
            "--yes", "--start", startAtLogin ? "--login" : "--no-login",
        }) start.ArgumentList.Add(arg);
        using var install = Process.Start(start) ?? throw new InvalidOperationException("The install script didn't start.");
        // The script closes this copy on the way, so getting past this line means it stopped before that.
        await install.WaitForExitAsync();
        throw new InvalidOperationException($"The install script ended with code {install.ExitCode}.");
    }
}
