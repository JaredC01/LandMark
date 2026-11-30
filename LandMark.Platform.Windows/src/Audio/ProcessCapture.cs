// Per-process loopback capture (Windows 10 2004+), after Microsoft's ApplicationLoopback sample.
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace LandMark.Platform.Windows.Audio;

internal sealed class ProcessCapture : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct ActivationParams { public int ActivationType; public uint TargetProcessId; public int LoopbackMode; }

    [StructLayout(LayoutKind.Sequential)]
    struct PropVariantBlob { public ushort vt; public ushort r1, r2, r3; public uint cbSize; public IntPtr pBlobData; }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult(out int hr, [MarshalAs(UnmanagedType.IUnknown)] out object activated);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op);
    }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAgileObject { }

    [ComVisible(true)]
    sealed class Handler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly TaskCompletionSource<object> Done = new();
        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op)
        {
            op.GetActivateResult(out int hr, out object o);
            if (hr < 0) Done.SetException(Marshal.GetExceptionForHR(hr)!); else Done.SetResult(o);
        }
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    static extern void ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string path, [In] ref Guid riid,
        [In] ref PropVariantBlob activationParams, IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation op);

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out int frames, out AudioClientBufferFlags flags, out long devicePosition, out long qpcPosition);
        [PreserveSig] int ReleaseBuffer(int frames);
        [PreserveSig] int GetNextPacketSize(out int frames);
    }

    readonly IAudioClient _client;
    readonly IAudioCaptureClient _capture;
    readonly CancellationTokenSource _stop = new();
    readonly Thread _thread;
    public WaveFormat Format { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    public event Action<float[], int, long>? Samples;
    public bool DeviceTimestamps { get; private set; } = true;

    ProcessCapture(IAudioClient client)
    {
        _client = client;
        var fmt = Format;
        // 20 ms buffer, loopback, convert to our float format.
        const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000, AUTOCONVERTPCM = unchecked((int)0x80000000), SRC_DEFAULT_QUALITY = 0x08000000;
        Marshal.ThrowExceptionForHR(_client.Initialize(AudioClientShareMode.Shared,
            unchecked((AudioClientStreamFlags)(AUDCLNT_STREAMFLAGS_LOOPBACK | AUTOCONVERTPCM | SRC_DEFAULT_QUALITY)), 200_000, 0, fmt, Guid.Empty));
        var iid = typeof(IAudioCaptureClient).GUID;
        Marshal.ThrowExceptionForHR(_client.GetService(iid, out object cap));
        _capture = (IAudioCaptureClient)cap;
        _thread = new Thread(Loop) { IsBackground = true };
    }

    public static async Task<ProcessCapture> StartAsync(int pid)
    {
        var p = new ActivationParams { ActivationType = 1, TargetProcessId = (uint)pid, LoopbackMode = 0 };
        IntPtr blob = Marshal.AllocHGlobal(Marshal.SizeOf<ActivationParams>());
        try
        {
            Marshal.StructureToPtr(p, blob, false);
            var pv = new PropVariantBlob { vt = 65 /* VT_BLOB */, cbSize = (uint)Marshal.SizeOf<ActivationParams>(), pBlobData = blob };
            var iid = typeof(IAudioClient).GUID;
            var handler = new Handler();
            ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iid, ref pv, handler, out _);
            // Stay off the UI thread: the activated client lives in the multithreaded apartment, and a UI (STA) thread
            // can't use it (QueryInterface fails with E_NOINTERFACE).
            var client = (IAudioClient)await handler.Done.Task.ConfigureAwait(false);
            var pc = new ProcessCapture(client);
            Marshal.ThrowExceptionForHR(pc._client.Start());
            pc._thread.Start();
            return pc;
        }
        finally { Marshal.FreeHGlobal(blob); }
    }

    /// <summary>Loopback of an output device (what it plays), e.g. {0.0.0.00000000}.{guid}.</summary>
    public static async Task<ProcessCapture> StartEndpointAsync(string mmDeviceId)
    {
        var pv = new PropVariantBlob();
        var iid = typeof(IAudioClient).GUID;
        var handler = new Handler();
        ActivateAudioInterfaceAsync(@"\\?\SWD#MMDEVAPI#" + mmDeviceId + "#{e6327cad-dcec-4949-ae8a-991e976a79d2}", ref iid, ref pv, handler, out _);
        // Stay off the UI thread: the activated client lives in the multithreaded apartment, and a UI (STA) thread
            // can't use it (QueryInterface fails with E_NOINTERFACE).
            var client = (IAudioClient)await handler.Done.Task.ConfigureAwait(false);
        var pc = new ProcessCapture(client);
        Marshal.ThrowExceptionForHR(pc._client.Start());
        pc._thread.Start();
        return pc;
    }

    void Loop()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                Thread.Sleep(5);
                while (true)
                {
                    if (_capture.GetNextPacketSize(out int frames) < 0 || frames == 0) break;
                    if (_capture.GetBuffer(out IntPtr data, out int n, out AudioClientBufferFlags flags, out _, out long qpc) < 0) break;
                    if (qpc == 0) { DeviceTimestamps = false; qpc = (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (10_000_000.0 / System.Diagnostics.Stopwatch.Frequency)); }
                    var buf = new float[n * 2];
                    if ((flags & AudioClientBufferFlags.Silent) == 0) Marshal.Copy(data, buf, 0, buf.Length);
                    _capture.ReleaseBuffer(n);
                    Samples?.Invoke(buf, buf.Length, qpc);
                }
            }
        }
        catch (Exception ex)
        {
            // A client closing mid-capture must never take LandMark down.
            LandMark.Log.Write($"Audio capture stopped: {ex.Message}");
        }
        finally
        {
            // Stopped here, on the capture thread (same apartment as the client), not from the UI thread.
            try { _client.Stop(); } catch { }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _thread.Join(500);
    }
}



