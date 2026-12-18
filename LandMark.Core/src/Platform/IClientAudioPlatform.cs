namespace LandMark.Platform;

/// <summary>Whether client audio can be turned on.</summary>
/// Reports failures that happen after Capture returns.
public interface ICaptureStatus
{
    bool Failed { get; }
}

public enum AudioSetup
{
    Ready,
    /// <summary>Windows: VB-Cable isn't installed.</summary>
    NeedsCable,
    /// <summary>macOS: System Audio Recording permission is needed (asked when turning on).</summary>
    NeedsPermission,
    /// <summary>Not available in this build.</summary>
    NotSupported,
}

public sealed record AudioDevice(string Id, string Name);

/// <summary>
/// What <see cref="IClientAudioPlatform.Play"/> returns when the platform can say where it plays and whether it
/// still works. After an output change LandMark keeps an output that is alive and already on the right device,
/// instead of closing and reopening it (which gave a short dropout on every change, even when nothing moved).
/// </summary>
public interface IAudioOutput : IDisposable
{
    /// <summary>The device it plays on now (an ID as in <see cref="IClientAudioPlatform.OutputDevices"/>), or null if unknown.</summary>
    string? DeviceId { get; }
    /// <summary>False once playback has died (device removed or invalidated, stream error).</summary>
    bool Alive { get; }
}

/// <summary>
/// Playback can't open because of how the system is set up (Windows' default output is VB-Cable itself), not
/// because a device is busy or still connecting. Turning client audio on reports it instead of waiting.
/// </summary>
public sealed class AudioSetupException(string message) : InvalidOperationException(message);

/// <summary>
/// Client audio through LandMark: capture each EVE client's sound separately, silence the original, and play
/// LandMark's mix. Windows: per-process loopback capture, with EVE (exefile.exe) sent to VB-Cable through the
/// per-app output setting. macOS: Core Audio process taps, which silence the original themselves.
/// All audio is 48 kHz stereo float. Callbacks run on audio threads.
/// </summary>
public interface IClientAudioPlatform : IDisposable
{
    AudioSetup CheckSetup();

    /// <summary>Short status for Settings, e.g. "VB-Cable found". Empty when there's nothing to say.</summary>
    string SetupNote { get; }

    IReadOnlyList<AudioDevice> OutputDevices();
    string DefaultOutputName();
    /// <summary>The system default output's ID (as in <see cref="OutputDevices"/>), or null if there is none.</summary>
    string? DefaultOutputId();

    /// <summary>Sends a client's original sound away from the speakers (Windows: to VB-Cable). False if refused.</summary>
    bool Route(uint pid);

    /// <summary>Puts a client's sound back on the system default (Windows). Safe to call for any client.</summary>
    void Unroute(uint pid);

    /// <summary>True if the client's sound currently goes where <see cref="Route"/> sends it (Windows: VB-Cable). Always true on macOS.</summary>
    bool IsRouted(uint pid);

    /// <summary>
    /// Null if the client is still routed as LandMark set it; otherwise the name of the device someone
    /// changed it to (Windows Volume mixer). Always null on macOS.
    /// </summary>
    string? RoutedElsewhere(uint pid);

    /// <summary>Where someone would have changed EVE's output, for the warning: "Windows settings" / "your sound settings".</summary>
    string SoundSettingsName => "Windows settings";

    /// <summary>Starts capturing one client. <paramref name="samples"/> gets interleaved stereo floats and their count.</summary>
    IDisposable Capture(uint pid, Action<float[], int> samples);

    /// <summary>
    /// The system's default output changed, or an output device was added or removed. Raised on any thread;
    /// LandMark then moves playback to the new default (when "Default output" is chosen) or back to the chosen device.
    /// </summary>
    event Action? OutputsChanged;

    /// <summary>Starts playing LandMark's mix. <paramref name="fill"/> writes count floats (interleaved stereo) into the buffer.</summary>
    IDisposable Play(string? deviceId, Action<float[], int> fill);

    /// <summary>Windows: start the helper that puts EVE back on Default if LandMark ends unexpectedly. No-op on macOS.</summary>
    void StartGuard();
    void StopGuard();
}
