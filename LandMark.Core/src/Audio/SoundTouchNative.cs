using System.Runtime.InteropServices;

namespace LandMark.Audio;

/// <summary>The float, interleaved SoundTouch C API. Bind all exports on the settings thread, including
/// the playback and teardown calls. Keep the library loaded for the lifetime of the process.</summary>
internal sealed class SoundTouchNative
{
    internal static readonly Lazy<SoundTouchNative?> Default = new(() => Load(
        OperatingSystem.IsWindows() ? "SoundTouchDLL_x64.dll" :
        OperatingSystem.IsMacOS() ? "libSoundTouchDLL.dylib" : "libSoundTouchDLL.so"));

    internal static SoundTouchNative? Load(string name)
    {
        if (!NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, name), out var library) &&
            !NativeLibrary.TryLoad(name, typeof(SoundTouchNative).Assembly, DllImportSearchPath.SafeDirectories, out library))
            return null;
        try
        {
            // 2.3.3 changed setSampleRate, setChannels and putSamples to return int; an older library would
            // leave those results undefined, so only 2.3.3 and later (version id 20303) are used.
            var version = Marshal.GetDelegateForFunctionPointer<GetVersionId>(
                NativeLibrary.GetExport(library, "soundtouch_getVersionId"));
            if (version() >= 20303) return new SoundTouchNative(library);
            NativeLibrary.Free(library);
            return null;
        }
        catch (EntryPointNotFoundException)
        {
            NativeLibrary.Free(library);
            return null;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint GetVersionId();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint CreateInstance();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void DestroyInstance(nint handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SetFormat(Processor handle, uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetPitch(Processor handle, float semitones);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SetSetting(Processor handle, int id, int value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Clear(Processor handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PutSamples(Processor handle, in float input, uint frames);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint ReceiveSamples(Processor handle, ref float output, uint frames);

    private readonly CreateInstance _create;
    private readonly DestroyInstance _destroy;
    private readonly SetFormat _sampleRate, _channels;
    private readonly SetPitch _pitch;
    private readonly SetSetting _setting;
    private readonly Clear _clear;
    private readonly PutSamples _put;
    private readonly ReceiveSamples _receive;

    private SoundTouchNative(nint library)
    {
        T Bind<T>(string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, "soundtouch_" + name));
        _create = Bind<CreateInstance>("createInstance");
        _destroy = Bind<DestroyInstance>("destroyInstance");
        _sampleRate = Bind<SetFormat>("setSampleRate");
        _channels = Bind<SetFormat>("setChannels");
        _pitch = Bind<SetPitch>("setPitchSemiTones");
        _setting = Bind<SetSetting>("setSetting");
        _clear = Bind<Clear>("clear");
        _put = Bind<PutSamples>("putSamples");
        _receive = Bind<ReceiveSamples>("receiveSamples");
    }

    // Grow the native FIFOs before handoff, with room for a 100 ms block plus buffered input/output.
    private static readonly float[] Silence = new float[2 * (AudioMixer.Rate / 10 + 4096)];

    internal Processor? Create(int pitch, int leadIn)
    {
        const int sequenceMs = 3, seekWindowMs = 4, overlapMs = 5;
        var processor = new Processor(this);
        if (!processor.IsInvalid && _sampleRate(processor, AudioMixer.Rate) != 0 && _channels(processor, 2) != 0)
        {
            _pitch(processor, pitch);
            if (_setting(processor, sequenceMs, 30) != 0 && _setting(processor, seekWindowMs, 12) != 0 &&
                _setting(processor, overlapMs, 8) != 0 && processor.Put(Silence, Silence.Length / 2))
            {
                _clear(processor);
                if (leadIn == 0 || processor.Put(Silence, leadIn)) return processor;
            }
        }
        processor.Dispose();
        return null;
    }

    internal sealed class Processor : SafeHandle
    {
        private readonly SoundTouchNative _api;

        internal Processor(SoundTouchNative api) : base(0, true)
        {
            _api = api;
            SetHandle(api._create());
        }

        public override bool IsInvalid => handle == 0;
        protected override bool ReleaseHandle()
        {
            _api._destroy(handle);
            return true;
        }

        // Pass the first float by reference so the runtime pins the array for just this call.
        internal bool Put(float[] input, int frames) => _api._put(this, in input[0], (uint)frames) != 0;
        internal int Receive(float[] output, int offset, int frames) =>
            (int)_api._receive(this, ref output[offset * 2], (uint)frames);
    }
}
