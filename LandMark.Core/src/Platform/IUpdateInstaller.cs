namespace LandMark.Platform;

/// <summary>
/// A download whose signature was just checked. <see cref="Open"/> reads the very bytes that were checked. Something
/// that has to start the file itself uses <see cref="Path"/>: on Windows nobody can change or replace it while this is
/// open (other systems have no such lock).
/// </summary>
public sealed class CheckedPackage(FileStream file, byte[] content) : IDisposable
{
    public string Path => file.Name;
    public Stream Open() => new MemoryStream(content, writable: false);
    public void Dispose() => file.Dispose();
}

/// <summary>Installs a downloaded LandMark the way this system does it.</summary>
public interface IUpdateInstaller
{
    /// <summary>The file, in the folder above an installer's work folder, that's there until the updated LandMark has started.</summary>
    const string MarkerName = "installing";

    /// <summary>This system's download in a release, such as LandMark-0.8.0-setup.exe.</summary>
    string PackageName(string version);

    /// <summary>
    /// False for a copy that wasn't installed the usual way (the portable zip, a disk image): it's updated by hand.
    /// </summary>
    bool CanInstall { get; }

    /// <summary>
    /// Starts installing the package. True: everything is ready and LandMark should close now; it's opened again
    /// afterwards. An installer that closes LandMark by itself doesn't return unless it failed. Throws when it can't.
    /// </summary>
    /// <param name="package">The checked download. What's installed has to be what was checked, whatever happened to the file since.</param>
    /// <param name="workFolder">A folder for temporary files, cleared at the next start.</param>
    /// <param name="startAtLogin">Whether LandMark starts at login now, which stays as it is.</param>
    Task<bool> InstallAsync(CheckedPackage package, string workFolder, bool startAtLogin);
}
