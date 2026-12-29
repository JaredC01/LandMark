#if DEBUG
using LandMark.Platform;
using LandMark.Updates;

namespace LandMark.Demo;

/// <summary>Demo mode's updates: never on the network. "demo-update" shows any state of Settings › About's box.</summary>
internal sealed class DemoReleases : IUpdateSource
{
    public Task<ReleaseInfo> LatestAsync(CancellationToken ct) => Task.FromResult(new ReleaseInfo("0.0.1", new Dictionary<string, long>()));
    public Task<byte[]?> ManifestAsync(string version, CancellationToken ct) => Task.FromResult<byte[]?>(null);
    public Task<Stream> OpenAsync(string version, string file, CancellationToken ct) => throw new NotSupportedException();

    public static string Show(UpdateService updates, string what)
    {
        var parts = what.Split('|');
        if (!Enum.TryParse(parts[0], true, out UpdateState state)) return $"No update state \"{parts[0]}\".";
        DemoInstaller.ByHand = parts.Length > 1 && parts[1] == "hand";
        updates.ShowForDemo(state, "0.8.0", 51_200_000, 31_700_000);
        return $"Showing {state}.";
    }
}

internal sealed class DemoInstaller : IUpdateInstaller
{
    public static bool ByHand;
    public string PackageName(string version) => $"LandMark-{version}-demo";
    public bool CanInstall => !ByHand;
    public Task<bool> InstallAsync(CheckedPackage package, string workFolder, bool startAtLogin) => throw new NotSupportedException();
}
#endif
