#if UPDATE_REHEARSAL
using LandMark.Updates;

namespace LandMark;

/// <summary>
/// Release rehearsal only (built with -p:UpdateRehearsal=true, never shipped): updates come from the
/// update-rehearsal folder beside the settings instead of GitHub, trusted by the public key in its key.txt. Everything
/// after the download is the real thing.
/// </summary>
internal sealed class RehearsalReleases : IUpdateSource
{
    private static readonly string Folder = Path.Combine(SettingsStore.Folder, "update-rehearsal");

    public static string[] Keys => [File.ReadAllText(Path.Combine(Folder, "key.txt")).Trim()];

    public Task<ReleaseInfo> LatestAsync(CancellationToken ct) => Task.FromResult(new ReleaseInfo(
        File.ReadAllText(Path.Combine(Folder, "version.txt")).Trim(),
        new DirectoryInfo(Folder).GetFiles().ToDictionary(f => f.Name, f => f.Length)));

    public async Task<byte[]?> ManifestAsync(string version, CancellationToken ct) =>
        await File.ReadAllBytesAsync(Path.Combine(Folder, UpdateManifest.FileName(version)), ct);

    public Task<Stream> OpenAsync(string version, string file, CancellationToken ct) => Task.FromResult<Stream>(File.OpenRead(Path.Combine(Folder, file)));
}
#endif
