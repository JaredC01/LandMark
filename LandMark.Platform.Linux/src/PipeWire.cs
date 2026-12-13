using System.Runtime.InteropServices;
using System.Text;

namespace LandMark.Platform.Linux;

/// <summary>
/// The parts of PipeWire's C library (libpipewire-0.3) that client audio uses. Exported functions are called
/// directly; core, registry, metadata and node methods are inline functions in PipeWire's headers, so they're
/// called through each object's method table (struct spa_interface: type, version, then the callbacks' funcs
/// and data). Layouts are from PipeWire 1.6's headers; they have been stable since 0.3.
/// </summary>
internal static unsafe class PipeWire
{
    private const string Lib = "libpipewire-0.3.so.0";

    public const uint IdAny = 0xffffffff;
    public const uint DirectionInput = 0, DirectionOutput = 1;
    public const uint FlagAutoconnect = 1 << 0, FlagMapBuffers = 1 << 2, FlagRtProcess = 1 << 4;
    public const string TypeNode = "PipeWire:Interface:Node";
    public const string TypeMetadata = "PipeWire:Interface:Metadata";

    [DllImport(Lib)] public static extern void pw_init(int* argc, byte*** argv);
    [DllImport(Lib)] public static extern nint pw_thread_loop_new(byte* name, nint props);
    [DllImport(Lib)] public static extern nint pw_thread_loop_get_loop(nint loop);
    [DllImport(Lib)] public static extern int pw_thread_loop_start(nint loop);
    [DllImport(Lib)] public static extern void pw_thread_loop_stop(nint loop);
    [DllImport(Lib)] public static extern void pw_thread_loop_destroy(nint loop);
    [DllImport(Lib)] public static extern void pw_thread_loop_lock(nint loop);
    [DllImport(Lib)] public static extern void pw_thread_loop_unlock(nint loop);
    [DllImport(Lib)] public static extern nint pw_context_new(nint loop, nint props, nuint userDataSize);
    [DllImport(Lib)] public static extern void pw_context_destroy(nint context);
    [DllImport(Lib)] public static extern nint pw_context_connect(nint context, nint props, nuint userDataSize);
    [DllImport(Lib)] public static extern int pw_core_disconnect(nint core);
    [DllImport(Lib)] public static extern nint pw_properties_new_string(byte* args);
    [DllImport(Lib)] public static extern void pw_properties_free(nint props);
    [DllImport(Lib)] public static extern void pw_proxy_destroy(nint proxy);
    [DllImport(Lib)] public static extern nint pw_stream_new(nint core, byte* name, nint props);
    [DllImport(Lib)] public static extern void pw_stream_add_listener(nint stream, nint hook, nint events, nint data);
    [DllImport(Lib)] public static extern int pw_stream_connect(nint stream, uint direction, uint target, uint flags, nint* parameters, uint count);
    [DllImport(Lib)] public static extern void pw_stream_destroy(nint stream);
    [DllImport(Lib)] public static extern PwBuffer* pw_stream_dequeue_buffer(nint stream);
    [DllImport(Lib)] public static extern int pw_stream_queue_buffer(nint stream, PwBuffer* buffer);

    private static bool _initialized;

    /// <summary>Loads the library and initializes it once. False if PipeWire's library isn't installed.</summary>
    public static bool Init()
    {
        if (_initialized) return true;
        try { pw_init(null, null); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Write("PipeWire's library (libpipewire-0.3) isn't available: " + ex.Message);
            return false;
        }
        _initialized = true;
        return true;
    }

    // ───────────────────────────── Method tables ─────────────────────────────

    /// <summary>The method at <paramref name="index"/> (counted after the table's version field) and the object to pass it.</summary>
    public static (nint Fn, nint Obj) Method(nint iface, int index)
    {
        var funcs = *(nint*)(iface + 16);
        var obj = *(nint*)(iface + 24);
        return (*(nint*)(funcs + 8 + 8 * index), obj);
    }

    // pw_core_methods: add_listener, hello, sync, pong, error, get_registry, create_object, destroy
    public static int CoreAddListener(nint core, nint hook, nint events, nint data)
    {
        var (fn, obj) = Method(core, 0);
        return ((delegate* unmanaged<nint, nint, nint, nint, int>)fn)(obj, hook, events, data);
    }

    public static int CoreSync(nint core, int seq)
    {
        var (fn, obj) = Method(core, 2);
        return ((delegate* unmanaged<nint, uint, int, int>)fn)(obj, 0, seq);
    }

    public static nint CoreGetRegistry(nint core)
    {
        var (fn, obj) = Method(core, 5);
        return ((delegate* unmanaged<nint, uint, nuint, nint>)fn)(obj, 3, 0);
    }

    public static nint CoreCreateObject(nint core, string factory, string type, uint version, nint dict)
    {
        var (fn, obj) = Method(core, 6);
        fixed (byte* f = Utf8(factory)) fixed (byte* t = Utf8(type))
            return ((delegate* unmanaged<nint, byte*, byte*, uint, nint, nuint, nint>)fn)(obj, f, t, version, dict, 0);
    }

    // pw_registry_methods: add_listener, bind, destroy
    public static int RegistryAddListener(nint registry, nint hook, nint events, nint data)
    {
        var (fn, obj) = Method(registry, 0);
        return ((delegate* unmanaged<nint, nint, nint, nint, int>)fn)(obj, hook, events, data);
    }

    public static nint RegistryBind(nint registry, uint id, string type, uint version)
    {
        var (fn, obj) = Method(registry, 1);
        fixed (byte* t = Utf8(type))
            return ((delegate* unmanaged<nint, uint, byte*, uint, nuint, nint>)fn)(obj, id, t, version, 0);
    }

    // pw_metadata_methods / pw_node_methods: add_listener first; metadata's set_property second.
    public static int ProxyAddListener(nint proxy, nint hook, nint events, nint data)
    {
        var (fn, obj) = Method(proxy, 0);
        return ((delegate* unmanaged<nint, nint, nint, nint, int>)fn)(obj, hook, events, data);
    }

    /// <summary>Sets (or with a null value, deletes) one metadata key for one object.</summary>
    public static int MetadataSet(nint metadata, uint subject, string key, string? type, string? value)
    {
        var (fn, obj) = Method(metadata, 1);
        fixed (byte* k = Utf8(key)) fixed (byte* t = type == null ? null : Utf8(type)) fixed (byte* v = value == null ? null : Utf8(value))
            return ((delegate* unmanaged<nint, uint, byte*, byte*, byte*, int>)fn)(obj, subject, k, t, v);
    }

    // ───────────────────────────── Memory helpers ─────────────────────────────

    public static byte[] Utf8(string s)
    {
        var b = new byte[Encoding.UTF8.GetByteCount(s) + 1];
        Encoding.UTF8.GetBytes(s, b);
        return b;
    }

    public static string? Str(nint p) => p == 0 ? null : Marshal.PtrToStringUTF8(p);

    /// <summary>pw_properties from "key=value" pairs (values with spaces in double quotes). The caller owns the result.</summary>
    public static nint Properties(string args)
    {
        fixed (byte* a = Utf8(args)) return pw_properties_new_string(a);
    }

    /// <summary>A zeroed block of native memory that lives until freed (hooks, event tables, format pods).</summary>
    public static nint Alloc(int size)
    {
        var p = Marshal.AllocHGlobal(size);
        new Span<byte>((void*)p, size).Clear();
        return p;
    }

    /// <summary>spa_hook_remove: unlinks a listener before its memory is freed.</summary>
    public static void RemoveHook(nint hook)
    {
        if (hook == 0) return;
        var next = *(nint*)hook;
        var prev = *(nint*)(hook + 8);
        if (next != 0 && prev != 0)
        {
            *(nint*)(prev) = next;      // prev->next = next
            *(nint*)(next + 8) = prev;  // next->prev = prev
        }
        *(nint*)hook = 0;
        *(nint*)(hook + 8) = 0;
    }

    public const int HookSize = 48;

    /// <summary>Reads a spa_dict (flags, n_items, items[] of key/value pointers) into a dictionary.</summary>
    public static Dictionary<string, string> ReadDict(nint dict)
    {
        var d = new Dictionary<string, string>();
        if (dict == 0) return d;
        uint n = *(uint*)(dict + 4);
        var items = *(nint*)(dict + 8);
        for (uint i = 0; i < n; i++)
        {
            var k = Str(*(nint*)(items + 16 * (int)i));
            var v = Str(*(nint*)(items + 16 * (int)i + 8));
            if (k != null && v != null) d[k] = v;
        }
        return d;
    }

    /// <summary>
    /// An EnumFormat pod for 48 kHz stereo interleaved float (F32_LE, FL FR). Built by hand because PipeWire's
    /// pod builder is inline C. Layout: object header, then (key, flags, value pod) per property, 8-byte aligned.
    /// </summary>
    public static nint StereoFloatFormat()
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        void Id(uint key, uint v) { w.Write(key); w.Write(0u); w.Write(4u); w.Write(3u); w.Write(v); w.Write(0u); }
        void Int(uint key, int v) { w.Write(key); w.Write(0u); w.Write(4u); w.Write(4u); w.Write(v); w.Write(0); }
        w.Write(160u); w.Write(15u);         // object pod: body size, SPA_TYPE_Object
        w.Write(0x40003u); w.Write(3u);      // SPA_TYPE_OBJECT_Format, SPA_PARAM_EnumFormat
        Id(1, 1);                            // mediaType = audio
        Id(2, 1);                            // mediaSubtype = raw
        Id(0x10001, 0x11b);                  // format = F32_LE
        Int(0x10003, 48000);                 // rate
        Int(0x10004, 2);                     // channels
        w.Write(0x10005u); w.Write(0u);      // position: array of Id
        w.Write(16u); w.Write(13u);          // array pod: body size, SPA_TYPE_Array
        w.Write(4u); w.Write(3u);            // child pod: size, SPA_TYPE_Id
        w.Write(3u); w.Write(4u);            // FL, FR
        var bytes = ms.ToArray();
        var p = Alloc(bytes.Length);
        Marshal.Copy(bytes, 0, p, bytes.Length);
        return p;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct PwBuffer
{
    public nint Buffer;     // struct spa_buffer*
    public nint UserData;
    public ulong Size;
    public ulong Requested;
    public ulong Time;
}

/// <summary>struct spa_data (40 bytes): type, flags, fd, mapoffset, maxsize, data, chunk.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SpaData
{
    public uint Type, Flags;
    public long Fd;
    public uint MapOffset, MaxSize;
    public nint Data;
    public nint Chunk;      // struct spa_chunk*: offset, size, stride, flags
}

[StructLayout(LayoutKind.Sequential)]
internal struct SpaChunk { public uint Offset, Size; public int Stride, Flags; }
