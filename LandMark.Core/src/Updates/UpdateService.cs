using System.Security.Cryptography;
using LandMark.Platform;

namespace LandMark.Updates;

public enum UpdateState
{
    /// <summary>Not checked since LandMark started.</summary>
    NotChecked,
    Checking,
    UpToDate,
    /// <summary>GitHub couldn't be reached.</summary>
    Unreachable,
    Available,
    Downloading,
    DownloadFailed,
    /// <summary>Downloaded and its signature checked.</summary>
    Ready,
    Installing,
    InstallFailed,
    /// <summary>The download wasn't signed with a trusted key, and was deleted.</summary>
    Unsigned,
}

/// <summary>
/// Looks for a newer LandMark when it starts and then once a day (Settings › About), and downloads and installs one only
/// when asked. It never shows anything by itself: the app adds a line to its menus while <see cref="Offered"/>.
/// Created, called and raising <see cref="Changed"/> on the UI thread.
/// </summary>
public sealed class UpdateService : IDisposable
{
    /// <summary>After LandMark starts, so the check never competes with placing clients.</summary>
    private const int FirstCheckMs = 5000;
    /// <summary>After an update: how long LandMark has to run before it counts as started.</summary>
    private const int StartedMs = 2000;
    private const int TickMs = 10 * 60 * 1000;
    private static readonly TimeSpan Every = TimeSpan.FromHours(24);
    /// <summary>A download with no data for this long has failed.</summary>
    private static readonly TimeSpan Stall = TimeSpan.FromSeconds(30);

    private readonly SettingsStore _store;
    private readonly IScheduler _scheduler;
    private readonly IUpdateSource _source;
    private readonly IUpdateInstaller _installer;
    private readonly IReadOnlyList<string> _keys;
    private readonly string _current;
    private readonly string _folder;
    private readonly Func<DateTime> _now;
    private readonly IUiTimer _timer;
    private readonly CancellationTokenSource _closing = new();
    private CancellationTokenSource? _download;
    private DateTime _nextCheck;

    public UpdateService(SettingsStore store, IScheduler scheduler, IUpdateSource source, IUpdateInstaller installer,
        string currentVersion, IReadOnlyList<string>? keys = null, Func<DateTime>? now = null)
    {
        (_store, _scheduler, _source, _installer) = (store, scheduler, source, installer);
        _current = currentVersion.Split('-')[0];
        _keys = keys ?? UpdateKeys.Trusted;
        _now = now ?? (() => DateTime.Now);
        _folder = Path.Combine(SettingsStore.Folder, "updates");
        _timer = scheduler.CreateTimer(TickMs, () => { if (Automatic && Due()) _ = CheckAsync(automatic: true); });
    }

    public event Action? Changed;
    /// <summary>Everything is ready to be replaced: LandMark should close now.</summary>
    public event Action? CloseRequested;

    public UpdateState State { get; private set; }
    /// <summary>The newer version, such as 0.8.0, or null when there's none.</summary>
    public string? Version { get; private set; }
    /// <summary>The download's size in bytes.</summary>
    public long Size { get; private set; }
    public long Downloaded { get; private set; }
    /// <summary>When GitHub last answered, in this run.</summary>
    public DateTime? LastChecked { get; private set; }
    /// <summary>This copy is updated by hand (see <see cref="IUpdateInstaller.CanInstall"/>).</summary>
    public bool ByHand => !_installer.CanInstall;
    /// <summary>A newer version is worth a line in the menus.</summary>
    public bool Offered => Version != null && State != UpdateState.Unsigned;

    public bool Automatic
    {
        get => _store.Settings.CheckForUpdates;
        set
        {
            if (_store.Settings.CheckForUpdates == value) return;
            _store.Settings.CheckForUpdates = value;
            _store.Save();
            if (value && Due()) _ = CheckAsync(automatic: true);
            Raise();
        }
    }

    public void Start()
    {
        try { FinishLastInstall(); }
        catch (Exception ex) { Log.Write("Updates: " + ex.Message); }
        _timer.Start();
        if (Automatic) _scheduler.Delay(FirstCheckMs, () => { if (Automatic) _ = CheckAsync(automatic: true); });
    }

    // ───────────────────────────── Checking ─────────────────────────────

    /// <summary>A day has passed. A clock that was set back doesn't stretch the wait past a day.</summary>
    private bool Due()
    {
        var now = _now();
        if (_nextCheck - now > Every) _nextCheck = now + Every;
        return now >= _nextCheck;
    }

    public async Task CheckAsync(bool automatic = false)
    {
        if (_closing.IsCancellationRequested || State is UpdateState.Checking or UpdateState.Downloading or UpdateState.Installing) return;
        var (before, had) = (State, Version);
        // The daily check doesn't touch an offer that's already on screen while it looks.
        if (!Offered) Set(UpdateState.Checking);
        var looking = State;
        _nextCheck = _now() + Every;
        ReleaseInfo latest;
        try
        {
            latest = await _source.LatestAsync(_closing.Token);
        }
        catch (Exception ex)
        {
            if (_closing.IsCancellationRequested) return;
            Log.Write($"Couldn't check for updates: {ex.Message}");
            if (State == UpdateState.Checking) { Version = null; Set(UpdateState.Unreachable); }
            return;
        }
        LastChecked = _now();
        // Something else began meanwhile (Download Update was pressed): it goes first.
        if (State is UpdateState.Downloading or UpdateState.Installing) return;
        if (!IsNewer(latest.Version, _current) || !latest.Files.TryGetValue(_installer.PackageName(latest.Version), out long size))
        {
            Version = null;
            Set(UpdateState.UpToDate);
            return;
        }
        // The same version again: keep a finished download, what went wrong with an install, and whatever came of a
        // download or an install that ran while this was looking.
        if (latest.Version == Version && State != looking
            || latest.Version == had && (before == UpdateState.Ready || (automatic && before == UpdateState.InstallFailed)))
        {
            Size = size;
            Raise();
            return;
        }
        if (latest.Version != had) Log.Write($"Update available: LandMark {latest.Version}.");
        (Version, Size) = (latest.Version, size);
        Set(UpdateState.Available);
    }

    /// <summary>Whether a version (such as 0.8.0) is newer than another. False for anything that isn't a version.</summary>
    public static bool IsNewer(string version, string than) =>
        System.Version.TryParse(version, out var a) && System.Version.TryParse(than, out var b) && a > b;

    // ───────────────────────────── Downloading ─────────────────────────────

    public async Task DownloadAsync()
    {
        if (Version is not { } version || ByHand) return;
        if (State is not (UpdateState.Available or UpdateState.DownloadFailed or UpdateState.InstallFailed)) return;
        Downloaded = 0;
        Set(UpdateState.Downloading);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        _download = cancel;
        try
        {
            var progress = new Progress<(long Done, long Size)>(p =>
            {
                if (State != UpdateState.Downloading || cancel != _download || p.Done < Downloaded) return;
                (Downloaded, Size) = p;
                Raise();
            });
            bool signed = await Task.Run(() => FetchAsync(version, progress, cancel.Token), cancel.Token);
            if (_closing.IsCancellationRequested) return;
            if (cancel.IsCancellationRequested)
            {
                // Cancel was pressed as the last of it arrived.
                await Task.Run(TryClear);
                Set(UpdateState.Available);
                return;
            }
            Log.Write(signed ? $"LandMark {version} downloaded; its signature is good." : $"LandMark {version}'s download isn't signed with a trusted key. Deleted.");
            Set(signed ? UpdateState.Ready : UpdateState.Unsigned);
        }
        catch (Exception ex)
        {
            if (_closing.IsCancellationRequested) return;
            if (cancel.IsCancellationRequested) { Set(UpdateState.Available); return; }
            Log.Write($"The update didn't download: {ex.Message}");
            Set(UpdateState.DownloadFailed);
        }
        finally { _download = null; }
    }

    public void CancelDownload() => _download?.Cancel();

    /// <summary>
    /// Fetches the signed list first, then the package it describes. False (and nothing kept) unless the package is
    /// exactly the one that was signed.
    /// </summary>
    private async Task<bool> FetchAsync(string version, IProgress<(long Done, long Size)> progress, CancellationToken ct)
    {
        Clear();
        string name = _installer.PackageName(version), package = Path.Combine(_folder, name), partial = package + ".partial";
        if (await _source.ManifestAsync(version, ct).ConfigureAwait(false) is not { } manifest) return false;
        if (UpdateManifest.Verify(manifest, _keys, version, name) is not { } file) return false;
        progress.Report((0, file.Size));
        Directory.CreateDirectory(_folder);
        string list = Path.Combine(_folder, UpdateManifest.FileName(version));
        bool kept = false;
        try
        {
            // First, so whatever a crash leaves here can be told apart from someone else's files (see Clear).
            await File.WriteAllBytesAsync(list, manifest, ct).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0, shown = 0;
            await using (var from = await _source.OpenAsync(version, name, ct).ConfigureAwait(false))
            await using (var to = File.Create(partial))
            {
                var buffer = new byte[128 * 1024];
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (true)
                {
                    stall.CancelAfter(Stall);
                    int n = await from.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    total += n;
                    if (total > file.Size) return false;
                    hash.AppendData(buffer, 0, n);
                    await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    if (total - shown >= file.Size / 100) progress.Report((shown = total, file.Size));
                }
            }
            if (total < file.Size) throw new EndOfStreamException("The connection closed early.");
            if (!Matches(hash.GetHashAndReset(), file)) return false;
            ct.ThrowIfCancellationRequested();
            File.Move(partial, package, true);
            return kept = true;
        }
        finally
        {
            foreach (var path in kept ? [partial] : new[] { partial, package, list })
                try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool Matches(byte[] hash, UpdateFile file) => Convert.ToHexString(hash).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the download on disk is still the signed one.</summary>
    private bool IsGood(string version)
    {
        using var package = OpenGood(version);
        return package != null;
    }

    /// <summary>
    /// The download on disk, checked against its signed list, or null if it isn't the signed one.
    /// </summary>
    private CheckedPackage? OpenGood(string version)
    {
        FileStream? package = null;
        try
        {
            string name = _installer.PackageName(version);
            var manifest = File.ReadAllBytes(Path.Combine(_folder, UpdateManifest.FileName(version)));
            if (UpdateManifest.Verify(manifest, _keys, version, name) is not { } file) return null;
            package = new FileStream(Path.Combine(_folder, name), FileMode.Open, FileAccess.Read, FileShare.Read);
            if (package.Length == file.Size)
            {
                var content = new byte[file.Size];
                package.ReadExactly(content);
                if (Matches(SHA256.HashData(content), file)) return new CheckedPackage(package, content);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        package?.Dispose();
        return null;
    }

    // ───────────────────────────── Installing ─────────────────────────────

    /// <summary>The version being installed. Judged at the next start, and gone once LandMark has started again.</summary>
    private string Marker => Path.Combine(_folder, IUpdateInstaller.MarkerName);
    /// <summary>The installers' temporary files.</summary>
    private string Work => Path.Combine(_folder, "work");

    public async Task InstallAsync()
    {
        if (State != UpdateState.Ready || Version is not { } version) return;
        Set(UpdateState.Installing);
        try
        {
            // Checked again: the file may have been on disk for days.
            using var package = await Task.Run(() => OpenGood(version));
            if (package == null)
            {
                Log.Write($"LandMark {version}'s download changed on disk. Deleted.");
                await Task.Run(Clear);
                Set(UpdateState.Unsigned);
                return;
            }
            // LandMark was quit meanwhile: the download waits for the next start.
            if (_closing.IsCancellationRequested) return;
            Log.Write($"Installing LandMark {version}.");
            Directory.CreateDirectory(Work);
            File.WriteAllText(Marker, version);
            if (await _installer.InstallAsync(package, Work, _store.Settings.StartWithWindows))
            {
                CloseRequested?.Invoke();
                return;
            }
            throw new InvalidOperationException("The installer ended without replacing LandMark.");
        }
        catch (Exception ex)
        {
            if (_closing.IsCancellationRequested) return;
            Log.Write($"The update wasn't installed: {ex.Message}");
            try { File.Delete(Marker); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Set(UpdateState.InstallFailed);
        }
    }

    /// <summary>At startup: notes how an install went, keeps a finished download for a newer version, and tidies up.</summary>
    private void FinishLastInstall()
    {
        if (!Directory.Exists(_folder)) return;
        string? target = File.Exists(Marker) ? File.ReadAllText(Marker).Trim() : null;
        if (target != null && IsNewer(target, _current))
        {
            Log.Write($"The update to LandMark {target} wasn't installed; this is still {_current}.");
            (Version, State) = (target, UpdateState.InstallFailed);
            File.Delete(Marker);
            ClearSoon();
            return;
        }
        if (target != null)
        {
            Log.Write($"Updated to LandMark {_current}.");
            // Only once LandMark is up: this runs from the UI's loop, after everything is made. Until the file is gone,
            // the Mac's installer goes back to the old version if this one ends.
            _scheduler.Delay(StartedMs, () =>
            {
                try { File.Delete(Marker); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Write("Updates: " + ex.Message); }
            });
            ClearSoon();
            return;
        }
        var kept = Directory.GetFiles(_folder, "LandMark-*-update.json").Select(f => Path.GetFileName(f)[9..^12])
            .FirstOrDefault(v => IsNewer(v, _current));
        if (kept != null && !ByHand && IsGood(kept))
        {
            (Version, State) = (kept, UpdateState.Ready);
            Size = new FileInfo(Path.Combine(_folder, _installer.PackageName(kept))).Length;
        }
        else TryClear();
    }

    /// <summary>The installer may still be closing, with its own file and log in the folder.</summary>
    private void ClearSoon() =>
        _scheduler.Delay(60_000, () => { if (State is not (UpdateState.Downloading or UpdateState.Ready or UpdateState.Installing)) TryClear(); });

    private void TryClear()
    {
        try { Clear(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Write("Couldn't clear old update files: " + ex.Message); }
    }

    /// <summary>Deletes what LandMark put in the folder, and the folder if that leaves it empty. Anything else in it stays.</summary>
    private void Clear()
    {
        if (!Directory.Exists(_folder)) return;
        foreach (var list in Directory.GetFiles(_folder, UpdateManifest.FileName("*")))
        {
            string package = Path.Combine(_folder, _installer.PackageName(Path.GetFileName(list)[9..^12]));
            File.Delete(package + ".partial");
            File.Delete(package);
            File.Delete(list);
        }
        File.Delete(Marker);
        if (Directory.Exists(Work)) Directory.Delete(Work, true);
        if (!Directory.EnumerateFileSystemEntries(_folder).Any()) Directory.Delete(_folder);
    }

    // ───────────────────────────── State ─────────────────────────────

    private void Set(UpdateState state)
    {
        State = state;
        Raise();
    }

    private void Raise() => Changed?.Invoke();

    /// <summary>Demo mode's pictures of each state.</summary>
    internal void ShowForDemo(UpdateState state, string version, long size, long downloaded)
    {
        (Version, Size, Downloaded, LastChecked) = (state is UpdateState.UpToDate or UpdateState.Unreachable or UpdateState.NotChecked ? null : version, size, downloaded, _now());
        Set(state);
    }

    public void Dispose()
    {
        _closing.Cancel();
        _timer.Dispose();
    }
}
