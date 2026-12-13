using System.Runtime.InteropServices;
using static LandMark.Platform.Mac.Native;

namespace LandMark.Platform.Mac;

/// <summary>
/// Client audio on macOS (14.2 and later). Each EVE client is captured with a Core Audio process tap
/// (AudioHardwareCreateProcessTap, muted: macOS silences the client's own sound while the tap exists) read
/// through a private aggregate device, and LandMark's mix is played with an AudioQueue on the chosen output.
/// Needs System Audio Recording permission (macOS asks the first time; Info.plist has
/// NSAudioCaptureUsageDescription). No routing device and no guard: a tap ends with LandMark's process, and the
/// client is heard normally again.
/// Measured with an EVE client playing music: the tap follows the client's level, the client is
/// silent while tapped and comes back when the tap ends, and the tap → speakers path added about 29 ms.
/// </summary>
public sealed unsafe class MacClientAudio : IClientAudioPlatform
{
    private const string CoreAudioLib = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";
    private const string ToolboxLib = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
    private const string ObjCLib = "/usr/lib/libobjc.A.dylib";

    private readonly HashSet<uint> _tapped = new();
    private Action? _outputsChanged;
    private GCHandle _listenerSelf;

    /// <summary>The default output changed, or devices were added or removed (Core Audio property listeners).</summary>
    public event Action? OutputsChanged
    {
        add
        {
            _outputsChanged += value;
            if (_listenerSelf.IsAllocated) return;
            _listenerSelf = GCHandle.Alloc(this);
            foreach (var sel in new[] { "dOut", "dev#" })
            {
                var a = P(sel);
                int st = AudioObjectAddPropertyListener(SystemObject, &a, &OnSystemChanged, GCHandle.ToIntPtr(_listenerSelf));
                if (st != 0) Log.Write($"Can't watch audio devices ({sel}: {st}).");
            }
        }
        remove => _outputsChanged -= value;
    }

    [UnmanagedCallersOnly]
    private static int OnSystemChanged(uint obj, uint count, PropertyAddress* addresses, nint client)
    {
        try { if (GCHandle.FromIntPtr(client).Target is MacClientAudio me) me._outputsChanged?.Invoke(); }
        catch (Exception ex) { Log.Write(ex); }
        return 0;
    }

    static MacClientAudio()
    {
        // CATapDescription lives in CoreAudio; load it so the Objective-C class can be found.
        try { NativeLibrary.Load(CoreAudioLib); } catch (Exception ex) { Log.Write("Couldn't load CoreAudio: " + ex.Message); }
    }

    // ───────────────────────────── Setup and devices ─────────────────────────────

    private static bool Supported => OperatingSystem.IsMacOSVersionAtLeast(14, 2);

    public AudioSetup CheckSetup() => Supported ? AudioSetup.NeedsPermission : AudioSetup.NotSupported;

    public string SetupNote => "";

    public IReadOnlyList<AudioDevice> OutputDevices()
    {
        var list = new List<AudioDevice>();
        try
        {
            foreach (var dev in GetIds(SystemObject, P("dev#")))
            {
                if (!HasOutput(dev)) continue;
                var uid = GetString(dev, P("uid "));
                var name = GetString(dev, P("lnam"));
                if (!string.IsNullOrEmpty(uid) && !string.IsNullOrEmpty(name)) list.Add(new AudioDevice(uid!, name!));
            }
        }
        catch (Exception ex) { Log.Write(ex); }
        return list;
    }

    public string DefaultOutputName()
    {
        var dev = GetU32(SystemObject, P("dOut"));
        return dev != 0 ? GetString(dev, P("lnam")) ?? "the default output" : "the default output";
    }

    public string? DefaultOutputId()
    {
        var dev = GetU32(SystemObject, P("dOut"));
        return dev != 0 ? GetString(dev, P("uid ")) : null;
    }

    // Routing isn't needed on a Mac: the tap itself silences the client. "Routed" means LandMark has a tap on it.
    public bool Route(uint pid) => true;
    public void Unroute(uint pid) { }
    public bool IsRouted(uint pid) { lock (_tapped) return _tapped.Contains(pid); }
    public string? RoutedElsewhere(uint pid) => null;
    public void StartGuard() { }
    public void StopGuard() { }

    // ───────────────────────────── Capture: one process tap per client ─────────────────────────────

    public IDisposable Capture(uint pid, Action<float[], int> samples) => new Tap(this, pid, samples);

    private sealed class NoAudioYet : Exception { }

    private sealed class Tap : IDisposable
    {
        private readonly MacClientAudio _owner;
        private readonly uint _pid;
        private readonly Action<float[], int> _samples;
        private uint _tapId, _aggId;
        private nint _procId;
        private GCHandle _self;
        private float[] _buf = new float[4096];
        private volatile bool _disposed;
        private readonly object _gate = new();
        private Timer? _retry;
        private bool _waitLogged;

        public Tap(MacClientAudio owner, uint pid, Action<float[], int> samples)
        {
            _owner = owner;
            _pid = pid;
            _samples = samples;
            // Off the UI thread: the first tap can wait while macOS asks for System Audio Recording permission.
            _ = Task.Run(TryStart);
        }

        /// <summary>Starts the tap. A client that hasn't opened audio yet (still logging in) is tried again every 2 s.</summary>
        private void TryStart()
        {
            lock (_gate)
            {
                if (_disposed) return;
                var pool = objc_autoreleasePoolPush();
                try
                {
                    Start();
                    _retry?.Dispose();
                    _retry = null;
                    lock (_owner._tapped) _owner._tapped.Add(_pid);
                }
                catch (NoAudioYet)
                {
                    if (!_waitLogged) Log.Write($"Client pid {_pid} hasn't opened audio yet; LandMark will tap it when it does.");
                    _waitLogged = true;
                    _retry ??= new Timer(_ => TryStart(), null, 2000, 2000);
                }
                catch (Exception ex)
                {
                    Log.Write($"Couldn't tap client pid {_pid}: {ex.Message}");
                    _retry?.Dispose();
                    _retry = null;
                    Release();
                }
                finally { objc_autoreleasePoolPop(pool); }
            }
        }

        private void Start()
        {
            // pid → Core Audio process object (exists once the client has opened audio).
            int p = (int)_pid;
            var a = P("id2p");
            uint proc = 0, size = 4;
            if (AudioObjectGetPropertyData(SystemObject, &a, 4, &p, &size, &proc) != 0 || proc == 0) throw new NoAudioYet();

            // The tap: this one process mixed to stereo, muted while tapped, private to LandMark.
            var number = SendU32(Class("NSNumber"), Sel("numberWithUnsignedInt:"), proc);
            var array = Send(Class("NSArray"), Sel("arrayWithObject:"), number);
            var desc = Send(Send(Class("CATapDescription"), Sel("alloc")), Sel("initStereoMixdownOfProcesses:"), array);
            if (desc == 0) throw new InvalidOperationException("CATapDescription isn't available.");
            try
            {
                Send(desc, Sel("setName:"), S("LandMark client audio"));
                SendLong(desc, Sel("setPrivate:"), 1);
                SendLong(desc, Sel("setMuteBehavior:"), 1); // CATapMuted
                var uuid = Str(Send(Send(desc, Sel("UUID")), Sel("UUIDString"))) ?? throw new InvalidOperationException("No tap UUID.");
                uint tap;
                Check(AudioHardwareCreateProcessTap(desc, &tap), "create the process tap");
                _tapId = tap;

                // A private aggregate device that reads the tap. 48 kHz to match LandMark's mixer.
                var tapEntry = Dict(("uid", NSString(uuid)), ("drift", Bool(true)));
                var agg = Dict(
                    ("name", NSString("LandMark client audio")),
                    ("uid", NSString(Guid.NewGuid().ToString())),
                    ("private", Bool(true)),
                    ("tapautostart", Bool(true)),
                    ("taps", Send(Class("NSArray"), Sel("arrayWithObject:"), tapEntry)));
                uint aggId;
                Check(AudioHardwareCreateAggregateDevice(agg, &aggId), "create the capture device");
                _aggId = aggId;
            }
            finally { Send(desc, Sel("release")); }

            double rate = 48000;
            var nsrt = P("nsrt");
            AudioObjectSetPropertyData(_aggId, &nsrt, 0, null, 8, &rate);
            var fmt = TapFormat(_tapId);
            Log.Write($"Tapped client pid {_pid}: {fmt.SampleRate:0} Hz, {fmt.Channels} ch.");

            _self = GCHandle.Alloc(this);
            nint procId;
            Check(AudioDeviceCreateIOProcID(_aggId, &OnInput, GCHandle.ToIntPtr(_self), &procId), "start capturing");
            _procId = procId;
            Check(AudioDeviceStart(_aggId, _procId), "start capturing");
        }

        [UnmanagedCallersOnly]
        private static int OnInput(uint dev, nint now, AudioBufferList* input, nint inTime, AudioBufferList* output, nint outTime, nint client)
        {
            try
            {
                if (GCHandle.FromIntPtr(client).Target is Tap t && !t._disposed && input != null) t.Deliver(input);
            }
            catch (Exception ex) { Log.Write(ex); }
            return 0;
        }

        /// <summary>Passes the tap's sound on as interleaved stereo floats (interleaving if it comes as two buffers).</summary>
        private void Deliver(AudioBufferList* list)
        {
            int nb = (int)list->NumberBuffers;
            if (nb == 0) return;
            var b0 = (&list->Buffers)[0];
            if (nb == 1)
            {
                int ch = Math.Max(1, (int)b0.NumberChannels);
                int frames = (int)(b0.DataByteSize / 4) / ch;
                int n = frames * 2;
                if (_buf.Length < n) _buf = new float[n];
                var src = (float*)b0.Data;
                if (src == null) return;
                if (ch == 2) new Span<float>(src, n).CopyTo(_buf);
                else for (int f = 0; f < frames; f++) { _buf[2 * f] = src[f * ch]; _buf[2 * f + 1] = src[f * ch + Math.Min(1, ch - 1)]; }
                _samples(_buf, n);
            }
            else
            {
                var b1 = (&list->Buffers)[1];
                var l = (float*)b0.Data; var r = (float*)b1.Data;
                if (l == null || r == null) return;
                int frames = (int)Math.Min(b0.DataByteSize, b1.DataByteSize) / 4;
                int n = frames * 2;
                if (_buf.Length < n) _buf = new float[n];
                for (int f = 0; f < frames; f++) { _buf[2 * f] = l[f]; _buf[2 * f + 1] = r[f]; }
                _samples(_buf, n);
            }
        }

        /// <summary>Removes whatever was created (the client is heard normally again once the tap is gone).</summary>
        private void Release()
        {
            if (_aggId != 0 && _procId != 0)
            {
                AudioDeviceStop(_aggId, _procId);
                AudioDeviceDestroyIOProcID(_aggId, _procId);
            }
            _procId = 0;
            if (_aggId != 0) AudioHardwareDestroyAggregateDevice(_aggId);
            _aggId = 0;
            if (_tapId != 0) AudioHardwareDestroyProcessTap(_tapId);
            _tapId = 0;
            if (_self.IsAllocated) _self.Free();
        }

        public void Dispose()
        {
            _disposed = true;
            lock (_gate)
            {
                _retry?.Dispose();
                _retry = null;
                bool was;
                lock (_owner._tapped) was = _owner._tapped.Remove(_pid);
                Release();
                if (was) Log.Write($"Stopped tapping client pid {_pid}; it plays normally again.");
            }
        }
    }

    // ───────────────────────────── Playback: an AudioQueue on the chosen output ─────────────────────────────

    public IDisposable Play(string? deviceId, Action<float[], int> fill)
    {
        var player = new Player(deviceId, fill) { DeviceId = string.IsNullOrEmpty(deviceId) ? DefaultOutputId() : deviceId };
        var name = string.IsNullOrEmpty(deviceId) ? "the default output" : OutputDevices().FirstOrDefault(d => d.Id == deviceId)?.Name ?? deviceId;
        Log.Write($"Client audio plays on {name}.");
        return player;
    }

    private sealed class Player : IAudioOutput
    {
        /// <summary>The device asked for (the default's UID at the time, for the default), so LandMark reopens only when that changes.</summary>
        public string? DeviceId { get; init; }
        public bool Alive => !_stopping;

        // Three 10 ms buffers: low delay, and the queue converts to the device's own rate and channels.
        private const int Frames = 480;
        private const int Buffers = 3;
        private readonly Action<float[], int> _fill;
        private readonly float[] _mix = new float[Frames * 2];
        private nint _queue;
        private GCHandle _self;
        private volatile bool _stopping;

        public Player(string? deviceUid, Action<float[], int> fill)
        {
            _fill = fill;
            var fmt = new AudioStreamBasicDescription
            {
                SampleRate = 48000,
                FormatId = FourCC("lpcm"),
                FormatFlags = 1 | 8, // float, packed (interleaved)
                BytesPerPacket = 8,
                FramesPerPacket = 1,
                BytesPerFrame = 8,
                ChannelsPerFrame = 2,
                BitsPerChannel = 32,
            };
            var pool = objc_autoreleasePoolPush();
            try { Open(deviceUid, fmt); }
            catch { Dispose(); throw; }
            finally { objc_autoreleasePoolPop(pool); }
        }

        private void Open(string? deviceUid, AudioStreamBasicDescription fmt)
        {
            _self = GCHandle.Alloc(this);
            nint q;
            Check(AudioQueueNewOutput(&fmt, &OnBuffer, GCHandle.ToIntPtr(_self), 0, 0, 0, &q), "open the output");
            _queue = q;
            if (!string.IsNullOrEmpty(deviceUid))
            {
                var uid = NSString(deviceUid);
                int st = AudioQueueSetProperty(_queue, FourCC("aqcd"), &uid, (uint)sizeof(nint));
                if (st != 0) Log.Write($"Couldn't play on the chosen output ({st}); using the default output.");
            }
            for (int i = 0; i < Buffers; i++)
            {
                AudioQueueBuffer* buf;
                Check(AudioQueueAllocateBuffer(_queue, Frames * 8, &buf), "open the output");
                FillBuffer(buf);
            }
            Check(AudioQueueStart(_queue, 0), "start playback");
        }

        [UnmanagedCallersOnly]
        private static void OnBuffer(nint user, nint queue, AudioQueueBuffer* buf)
        {
            try
            {
                if (GCHandle.FromIntPtr(user).Target is Player p && !p._stopping) p.FillBuffer(buf);
            }
            catch (Exception ex) { Log.Write(ex); }
        }

        private void FillBuffer(AudioQueueBuffer* buf)
        {
            _fill(_mix, _mix.Length);
            new ReadOnlySpan<float>(_mix).CopyTo(new Span<float>((void*)buf->AudioData, _mix.Length));
            buf->AudioDataByteSize = (uint)(_mix.Length * 4);
            AudioQueueEnqueueBuffer(_queue, buf, 0, 0);
        }

        public void Dispose()
        {
            if (_stopping) return;
            _stopping = true;
            if (_queue != 0)
            {
                AudioQueueStop(_queue, 1);
                AudioQueueDispose(_queue, 1);
                _queue = 0;
            }
            if (_self.IsAllocated) _self.Free();
        }
    }

    public void Dispose()
    {
        if (!_listenerSelf.IsAllocated) return;
        foreach (var sel in new[] { "dOut", "dev#" })
        {
            var a = P(sel);
            AudioObjectRemovePropertyListener(SystemObject, &a, &OnSystemChanged, GCHandle.ToIntPtr(_listenerSelf));
        }
        _listenerSelf.Free();
    }

    // ───────────────────────────── Core Audio helpers ─────────────────────────────

    private const uint SystemObject = 1;

    private static uint FourCC(string s) => (uint)(s[0] << 24 | s[1] << 16 | s[2] << 8 | s[3]);

    private static PropertyAddress P(string selector, string scope = "glob") =>
        new() { Selector = FourCC(selector), Scope = FourCC(scope), Element = 0 };

    private static void Check(int status, string what)
    {
        if (status != 0) throw new InvalidOperationException($"Couldn't {what} (Core Audio error {status}).");
    }

    private static uint GetU32(uint obj, PropertyAddress a)
    {
        uint v = 0, size = 4;
        return AudioObjectGetPropertyData(obj, &a, 0, null, &size, &v) == 0 ? v : 0;
    }

    private static string? GetString(uint obj, PropertyAddress a)
    {
        nint s = 0; uint size = (uint)sizeof(nint);
        if (AudioObjectGetPropertyData(obj, &a, 0, null, &size, &s) != 0 || s == 0) return null;
        try { return Str(s); } finally { CFRelease(s); }
    }

    private static uint[] GetIds(uint obj, PropertyAddress a)
    {
        uint size = 0;
        if (AudioObjectGetPropertyDataSize(obj, &a, 0, null, &size) != 0 || size == 0) return Array.Empty<uint>();
        var ids = new uint[size / 4];
        fixed (uint* p = ids) if (AudioObjectGetPropertyData(obj, &a, 0, null, &size, p) != 0) return Array.Empty<uint>();
        return ids;
    }

    private static bool HasOutput(uint dev)
    {
        var a = P("stm#", "outp");
        uint size = 0;
        return AudioObjectGetPropertyDataSize(dev, &a, 0, null, &size) == 0 && size > 0;
    }

    private static (double SampleRate, uint Channels) TapFormat(uint tap)
    {
        var a = P("tfmt");
        var f = new AudioStreamBasicDescription();
        uint size = (uint)sizeof(AudioStreamBasicDescription);
        AudioObjectGetPropertyData(tap, &a, 0, null, &size, &f);
        return (f.SampleRate, f.ChannelsPerFrame);
    }

    // Objective-C objects for the aggregate device's description (NSDictionary is toll-free bridged to CFDictionary).
    /// <summary>An autoreleased NSString (not cached: UUIDs are new every time).</summary>
    private static nint NSString(string s)
    {
        nint cf;
        fixed (char* c = s) cf = CFStringCreateWithCharacters(0, c, s.Length);
        return Send(cf, Sel("autorelease"));
    }
    private static nint Bool(bool b) => SendLong(Class("NSNumber"), Sel("numberWithBool:"), b ? 1 : 0);

    private static nint Dict(params (string Key, nint Value)[] items)
    {
        var d = Send(Class("NSMutableDictionary"), Sel("dictionary"));
        foreach (var (key, value) in items) Send2(d, Sel("setObject:forKey:"), value, S(key));
        return d;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyAddress { public uint Selector, Scope, Element; }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioStreamBasicDescription
    {
        public double SampleRate;
        public uint FormatId, FormatFlags, BytesPerPacket, FramesPerPacket, BytesPerFrame, ChannelsPerFrame, BitsPerChannel, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioBuffer { public uint NumberChannels, DataByteSize; public nint Data; }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioBufferList { public uint NumberBuffers; private uint _pad; public AudioBuffer Buffers; }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioQueueBuffer
    {
        public uint AudioDataBytesCapacity;
        public nint AudioData;
        public uint AudioDataByteSize;
        public nint UserData;
        public uint PacketDescriptionCapacity;
        public nint PacketDescriptions;
        public uint PacketDescriptionCount;
    }

    [DllImport(CoreAudioLib)] private static extern int AudioObjectGetPropertyData(uint obj, PropertyAddress* a, uint qualSize, void* qual, uint* size, void* data);
    [DllImport(CoreAudioLib)] private static extern int AudioObjectGetPropertyDataSize(uint obj, PropertyAddress* a, uint qualSize, void* qual, uint* size);
    [DllImport(CoreAudioLib)] private static extern int AudioObjectSetPropertyData(uint obj, PropertyAddress* a, uint qualSize, void* qual, uint size, void* data);
    [DllImport(CoreAudioLib)] private static extern int AudioObjectAddPropertyListener(uint obj, PropertyAddress* a, delegate* unmanaged<uint, uint, PropertyAddress*, nint, int> proc, nint client);
    [DllImport(CoreAudioLib)] private static extern int AudioObjectRemovePropertyListener(uint obj, PropertyAddress* a, delegate* unmanaged<uint, uint, PropertyAddress*, nint, int> proc, nint client);
    [DllImport(CoreAudioLib)] private static extern int AudioHardwareCreateProcessTap(nint description, uint* tap);
    [DllImport(CoreAudioLib)] private static extern int AudioHardwareDestroyProcessTap(uint tap);
    [DllImport(CoreAudioLib)] private static extern int AudioHardwareCreateAggregateDevice(nint description, uint* device);
    [DllImport(CoreAudioLib)] private static extern int AudioHardwareDestroyAggregateDevice(uint device);
    [DllImport(CoreAudioLib)] private static extern int AudioDeviceCreateIOProcID(uint device, delegate* unmanaged<uint, nint, AudioBufferList*, nint, AudioBufferList*, nint, nint, int> proc, nint client, nint* procId);
    [DllImport(CoreAudioLib)] private static extern int AudioDeviceDestroyIOProcID(uint device, nint procId);
    [DllImport(CoreAudioLib)] private static extern int AudioDeviceStart(uint device, nint procId);
    [DllImport(CoreAudioLib)] private static extern int AudioDeviceStop(uint device, nint procId);

    [DllImport(ToolboxLib)] private static extern int AudioQueueNewOutput(AudioStreamBasicDescription* format, delegate* unmanaged<nint, nint, AudioQueueBuffer*, void> callback, nint user, nint runLoop, nint runLoopMode, uint flags, nint* queue);
    [DllImport(ToolboxLib)] private static extern int AudioQueueAllocateBuffer(nint queue, uint size, AudioQueueBuffer** buffer);
    [DllImport(ToolboxLib)] private static extern int AudioQueueEnqueueBuffer(nint queue, AudioQueueBuffer* buffer, uint packets, nint packetDescs);
    [DllImport(ToolboxLib)] private static extern int AudioQueueSetProperty(nint queue, uint id, void* data, uint size);
    [DllImport(ToolboxLib)] private static extern int AudioQueueStart(nint queue, nint startTime);
    [DllImport(ToolboxLib)] private static extern int AudioQueueStop(nint queue, byte immediate);
    [DllImport(ToolboxLib)] private static extern int AudioQueueDispose(nint queue, byte immediate);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")] private static extern nint SendU32(nint receiver, nint sel, uint arg);
    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")] private static extern nint SendLong(nint receiver, nint sel, long arg);
    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")] private static extern nint Send2(nint receiver, nint sel, nint a, nint b);
}
