using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace LandMark.Audio;

/// <summary>
/// Mixes the captured sound of each EVE client into one stereo stream (48 kHz float), with per-client gain,
/// side (left / center / right) and pitch. Capture threads call <see cref="Write"/>; the playback thread calls
/// <see cref="Fill"/>. Gain and side changes fade over about 100 ms so they don't click.
/// </summary>
public sealed class AudioMixer
{
    public const int Rate = 48000;
    public static readonly WaveFormat Format = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);

    // Each client keeps about 15 ms queued. Capture and playback run on different clocks (VB-Cable vs. the
    // speakers), so the queue drifts; anything beyond 45 ms is dropped back to the target (measured 2026-11-08:
    // an 80 ms cap let the queue sit near it, for 91 ms total delay).
    private const int TargetFrames = Rate * 15 / 1000;
    private const int MaxFrames = Rate * 45 / 1000;
    private const int FadeFrames = Rate / 10;

    private readonly object _gate = new();
    private Channel[] _channels = Array.Empty<Channel>();
    private float[] _scratch = new float[4096];

    public void Add(uint pid)
    {
        lock (_gate)
        {
            if (_channels.Any(c => c.Pid == pid)) return;
            _channels = _channels.Append(new Channel(pid)).ToArray();
        }
    }

    public void Remove(uint pid)
    {
        lock (_gate) _channels = _channels.Where(c => c.Pid != pid).ToArray();
    }

    public void Clear()
    {
        lock (_gate) _channels = Array.Empty<Channel>();
    }

    public IReadOnlyList<uint> Pids => _channels.Select(c => c.Pid).ToList();

    /// <summary>Captured sound for one client (interleaved stereo).</summary>
    public void Write(uint pid, float[] samples, int count)
    {
        foreach (var c in _channels)
            if (c.Pid == pid) { c.Queue(samples, count); return; }
    }

    /// <summary>Sets where a client is heard. Gain 0 silences it.</summary>
    public void Set(uint pid, float gain, AudioSide side, int pitch)
    {
        foreach (var c in _channels)
            if (c.Pid == pid) { c.Configure(gain, side, pitch); return; }
    }

    /// <summary>Writes count floats (interleaved stereo) of the mix into buffer.</summary>
    public void Fill(float[] buffer, int count)
    {
        Array.Clear(buffer, 0, count);
        if (_scratch.Length < count) _scratch = new float[count];
        foreach (var c in _channels) c.MixInto(buffer, count, _scratch);
        for (int i = 0; i < count; i++) buffer[i] = Math.Clamp(buffer[i], -1f, 1f);
    }

    private sealed class Channel
    {
        public uint Pid { get; }
        private readonly float[] _ring = new float[Rate * 2]; // one second, stereo
        private int _read, _count;
        private readonly object _lock = new();
        private readonly SmbPitchShiftingSampleProvider _shifter;
        private int _pitch;

        // Mix matrix: out L = a*inL + b*inR, out R = c*inL + d*inR, current and target (gain included).
        private float _a, _b, _c, _d;
        private float _ta = 1, _tb, _tc, _td = 1;
        private bool _started;

        public Channel(uint pid)
        {
            Pid = pid;
            _shifter = new SmbPitchShiftingSampleProvider(new Source(this), 1024, 8, 1f);
        }

        public void Queue(float[] s, int n)
        {
            lock (_lock)
            {
                if (n > _ring.Length) { s = s[^_ring.Length..]; n = _ring.Length; }
                int over = _count + n - _ring.Length;
                if (over > 0) { _read = (_read + over) % _ring.Length; _count -= over; }
                int write = (_read + _count) % _ring.Length;
                int first = Math.Min(n, _ring.Length - write);
                Array.Copy(s, 0, _ring, write, first);
                if (n > first) Array.Copy(s, first, _ring, 0, n - first);
                _count += n;
            }
        }

        /// <summary>Takes up to n floats; pads with silence. Keeps the queue near the target.</summary>
        public int Take(float[] dst, int off, int n)
        {
            lock (_lock)
            {
                if (_count > MaxFrames * 2)
                {
                    int drop = _count - TargetFrames * 2;
                    drop -= drop % 2;
                    _read = (_read + drop) % _ring.Length;
                    _count -= drop;
                }
                int take = Math.Min(n, _count);
                take -= take % 2;
                int first = Math.Min(take, _ring.Length - _read);
                Array.Copy(_ring, _read, dst, off, first);
                if (take > first) Array.Copy(_ring, 0, dst, off + first, take - first);
                _read = (_read + take) % _ring.Length;
                _count -= take;
                if (take < n) Array.Clear(dst, off + take, n - take);
                return n;
            }
        }

        public void Configure(float gain, AudioSide side, int pitch)
        {
            const float half = 0.70710677f;
            (float a, float b, float c, float d) m = side switch
            {
                AudioSide.Left => (half, half, 0f, 0f),
                AudioSide.Right => (0f, 0f, half, half),
                _ => (1f, 0f, 0f, 1f),
            };
            _ta = m.a * gain; _tb = m.b * gain; _tc = m.c * gain; _td = m.d * gain;
            if (!_started) { _a = _ta; _b = _tb; _c = _tc; _d = _td; _started = true; }
            pitch = Math.Clamp(pitch, -12, 12);
            if (pitch != _pitch)
            {
                _pitch = pitch;
                _shifter.PitchFactor = (float)Math.Pow(2, pitch / 12.0);
            }
        }

        public void MixInto(float[] mix, int count, float[] scratch)
        {
            if (_pitch == 0) Take(scratch, 0, count);
            else _shifter.Read(scratch, 0, count);

            float step = 1f / FadeFrames;
            for (int i = 0; i + 1 < count; i += 2)
            {
                _a = Toward(_a, _ta, step); _b = Toward(_b, _tb, step);
                _c = Toward(_c, _tc, step); _d = Toward(_d, _td, step);
                float l = scratch[i], r = scratch[i + 1];
                mix[i] += _a * l + _b * r;
                mix[i + 1] += _c * l + _d * r;
            }
        }

        private static float Toward(float v, float target, float step) =>
            v < target ? Math.Min(target, v + step) : v > target ? Math.Max(target, v - step) : v;

        private sealed class Source(Channel owner) : ISampleProvider
        {
            public WaveFormat WaveFormat => Format;
            public int Read(float[] buffer, int offset, int count) => owner.Take(buffer, offset, count);
        }
    }
}
