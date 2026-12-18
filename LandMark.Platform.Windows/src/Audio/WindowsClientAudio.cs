using System.Diagnostics;
using LandMark.Audio;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LandMark.Platform.Windows.Audio;

/// <summary>
/// Client audio on Windows. EVE clients are sent to VB-Cable through Windows' per-app output setting (the
/// undocumented AudioPolicyConfig API, as EarTrumpet uses), captured per process (process loopback, which
/// captures a client wherever it plays), and LandMark's mix is played with WASAPI. A hidden guard process
/// (LandMark started with --audio-guard) puts EVE back on Default if LandMark ends unexpectedly.
/// </summary>
public sealed class WindowsClientAudio : IClientAudioPlatform
{
    private Process? _guard;
    private MMDeviceEnumerator? _watcher;
    private DeviceWatcher? _watcherClient;
    private Action? _outputsChanged;

    /// <summary>Default output changed, or a playback device was added, removed, enabled or disabled.</summary>
    public event Action? OutputsChanged
    {
        add
        {
            _outputsChanged += value;
            if (_watcher != null) return;
            try
            {
                _watcher = new MMDeviceEnumerator();
                _watcherClient = new DeviceWatcher(() => _outputsChanged?.Invoke());
                _watcher.RegisterEndpointNotificationCallback(_watcherClient);
            }
            catch (Exception ex) { Log.Write($"Can't watch for audio device changes: {ex.Message}"); }
        }
        remove => _outputsChanged -= value;
    }

    /// <summary>Windows' device notifications (called on a system thread): only playback-device changes count.</summary>
    private sealed class DeviceWatcher(Action changed) : NAudio.CoreAudioApi.Interfaces.IMMNotificationClient
    {
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Render && role == Role.Multimedia) changed();
        }
        public void OnDeviceAdded(string pwstrDeviceId) => changed();
        public void OnDeviceRemoved(string deviceId) => changed();
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => changed();
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }
    /// <summary>WASAPI playback buffer. Measured end-to-end delay: 30 ms → about 91 ms total.</summary>
    private const int PlaybackLatencyMs = 15;

    /// <summary>VB-Cable's playback device (the "CABLE Input" side), or null if it isn't installed.</summary>
    private static MMDevice? FindCable()
    {
        using var en = new MMDeviceEnumerator();
        return en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
            .FirstOrDefault(d => d.FriendlyName.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase)
                                 && d.FriendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsCable(MMDevice d) => d.FriendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);

    public AudioSetup CheckSetup()
    {
        try { return FindCable() != null ? AudioSetup.Ready : AudioSetup.NeedsCable; }
        catch (Exception ex) { Log.Write(ex); return AudioSetup.NeedsCable; }
    }

    public string SetupNote => CheckSetup() == AudioSetup.Ready ? "VB-Cable found." : "";

    public IReadOnlyList<AudioDevice> OutputDevices()
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            return en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                .Where(d => !IsCable(d))
                .Select(d => new AudioDevice(d.ID, d.FriendlyName))
                .ToList();
        }
        catch (Exception ex) { Log.Write(ex); return Array.Empty<AudioDevice>(); }
    }

    public string DefaultOutputName()
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            return en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).FriendlyName;
        }
        catch { return "the default output"; }
    }

    public string? DefaultOutputId()
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            return en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID;
        }
        catch { return null; }
    }

    public bool Route(uint pid)
    {
        try
        {
            var cable = FindCable();
            if (cable == null) return false;
            AudioPolicy.Set((int)pid, cable.ID);
            return true;
        }
        catch (Exception ex) { Log.Write($"Routing pid {pid} to VB-Cable failed: {ex.Message}"); return false; }
    }

    public void Unroute(uint pid)
    {
        try { AudioPolicy.Set((int)pid, null); }
        catch (Exception ex) { Log.Write($"Putting pid {pid} back on Default failed: {ex.Message}"); }
    }

    public bool IsRouted(uint pid)
    {
        try
        {
            var cable = FindCable();
            return cable != null && AudioPolicy.Get((int)pid).Contains(cable.ID, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public string? RoutedElsewhere(uint pid)
    {
        try
        {
            if (IsRouted(pid)) return null;
            var id = AudioPolicy.Get((int)pid);
            if (id == "(Default)") return "your default output";
            using var en = new MMDeviceEnumerator();
            var dev = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                .FirstOrDefault(d => id.Contains(d.ID, StringComparison.OrdinalIgnoreCase));
            return dev?.FriendlyName ?? "another device";
        }
        catch { return null; }
    }

    public IDisposable Capture(uint pid, Action<float[], int> samples) => new CaptureHandle((int)pid, samples);

    private sealed class CaptureHandle : IDisposable, ICaptureStatus
    {
        private volatile bool _failed;
        public bool Failed => _failed;
        private ProcessCapture? _capture;
        private bool _disposed;
        private readonly object _gate = new();

        public CaptureHandle(int pid, Action<float[], int> samples)
        {
            // Started on a thread-pool (MTA) thread, never the UI thread.
            _ = Task.Run(() => StartAsync(pid, samples));
        }

        private async Task StartAsync(int pid, Action<float[], int> samples)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    await OpenAsync(pid, samples).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex)
                {
                    Log.Write($"Couldn't capture client pid {pid}: {ex.Message}");
                    if (attempt == 2) { _failed = true; return; }
                    await Task.Delay(250 * (attempt + 1)).ConfigureAwait(false);
                    lock (_gate) if (_disposed) return;
                }
            }
        }

        private async Task OpenAsync(int pid, Action<float[], int> samples)
        {
            var cap = await ProcessCapture.StartAsync(pid).ConfigureAwait(false);
            cap.Samples += (buf, n, _) => samples(buf, n);
            lock (_gate)
            {
                if (_disposed) { cap.Dispose(); return; }
                _capture = cap;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                _capture?.Dispose();
                _capture = null;
            }
        }
    }

    public IDisposable Play(string? deviceId, Action<float[], int> fill)
    {
        using var en = new MMDeviceEnumerator();
        MMDevice? device = null;
        if (!string.IsNullOrEmpty(deviceId))
        {
            try { device = en.GetDevice(deviceId); } catch { device = null; }
        }
        device ??= en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        if (IsCable(device))
            throw new AudioSetupException(string.IsNullOrEmpty(deviceId)
                ? "Windows' default output is VB-Cable. Set your speakers or headset as the default in Windows, or choose them under Play on."
                : "The output can't be VB-Cable itself.");
        var player = new WasapiOut(device, AudioClientShareMode.Shared, true, PlaybackLatencyMs);
        try
        {
            player.Init(new FillProvider(fill));
            player.Play();
        }
        catch
        {
            player.Dispose();
            throw;
        }
        var output = new Output(player, device.ID);
        // Playback that dies on its own (device invalidated, taken by another app) counts as an output change,
        // so LandMark reopens it. A normal Dispose stops it with no exception.
        player.PlaybackStopped += (_, e) =>
        {
            if (e.Exception == null) return;
            output.Alive = false;
            Log.Write($"Client audio playback stopped: {e.Exception.Message}");
            _outputsChanged?.Invoke();
        };
        Log.Write($"Client audio plays on {device.FriendlyName}.");
        return output;
    }

    /// <summary>A WASAPI player on one device (it never follows the default by itself).</summary>
    private sealed class Output(WasapiOut player, string deviceId) : IAudioOutput
    {
        public string? DeviceId => deviceId;
        public bool Alive { get; set; } = true;
        public void Dispose() => player.Dispose();
    }

    private sealed class FillProvider(Action<float[], int> fill) : ISampleProvider
    {
        private float[] _buf = new float[4096];
        public WaveFormat WaveFormat => AudioMixer.Format;
        public int Read(float[] buffer, int offset, int count)
        {
            // NAudio passes its byte buffer viewed as float[] (WaveBuffer). Array.Clear / Array.Copy act on the
            // real type and only touch a quarter of it, which left stale samples that built up into loud noise.
            // So mix into our own array and copy value by value.
            if (_buf.Length < count) _buf = new float[count];
            fill(_buf, count);
            for (int i = 0; i < count; i++) buffer[offset + i] = _buf[i];
            return count;
        }
    }

    public void StartGuard()
    {
        if (_guard is { HasExited: false }) return;
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null) return;
            _guard = Process.Start(new ProcessStartInfo(exe, $"--audio-guard {Environment.ProcessId}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception ex) { Log.Write($"Couldn't start the audio guard: {ex.Message}"); }
    }

    public void StopGuard()
    {
        try { if (_guard is { HasExited: false }) _guard.Kill(); } catch { }
        _guard?.Dispose();
        _guard = null;
    }

    /// <summary>
    /// The guard process: waits for LandMark (parentPid) to end for any reason, then puts every EVE client still
    /// on VB-Cable back on Default. LandMark stops the guard itself when audio is turned off or it quits normally.
    /// </summary>
    public static int RunGuard(int parentPid)
    {
        try
        {
            using (var parent = Process.GetProcessById(parentPid)) parent.WaitForExit();
        }
        catch (ArgumentException) { /* already gone */ }
        catch (Exception ex) { Log.Write(ex); }
        var audio = new WindowsClientAudio();
        int fixedCount = 0;
        foreach (var p in Process.GetProcessesByName("exefile"))
        {
            try
            {
                if (audio.IsRouted((uint)p.Id)) { audio.Unroute((uint)p.Id); fixedCount++; }
            }
            finally { p.Dispose(); }
        }
        Log.Write($"Audio guard: LandMark ended; put {fixedCount} client(s) back on the default output.");
        return 0;
    }

    public void Dispose()
    {
        StopGuard();
        try { if (_watcher != null && _watcherClient != null) _watcher.UnregisterEndpointNotificationCallback(_watcherClient); } catch { }
        _watcher?.Dispose();
        _watcher = null;
    }
}
