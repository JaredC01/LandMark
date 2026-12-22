using System.Collections.Concurrent;
using NAudio.Wave;

namespace LandMark.Audio;

/// <summary>
/// Mixes the captured sound of each EVE client into one stereo stream (48 kHz float), with per-client gain,
/// side (left / center / right) and pitch. Capture threads call <see cref="Write"/>; the playback thread calls
/// <see cref="Fill"/>. Gain and side changes fade over about 100 ms so they don't click, and a pitch change
/// crossfades from the old pitch to the new one over the same time. Only one Fill runs at a time: while an
/// output is being replaced, the old and new outputs' callbacks can overlap, and the one that would run second
/// plays silence for that buffer instead of sharing the channels' playback state. A removed client's channel (and
/// its native pitch processors) is freed only when no Fill is mixing, and removing a client never makes a Fill
/// skip its buffer.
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
    private volatile Channel[] _channels = Array.Empty<Channel>();
    private float[] _scratch = new float[4096];
    // 0: idle. 1: a Fill is mixing. 2: retired channels are being freed (a few native frees; Fill waits for it).
    private int _mixing;
    private readonly ConcurrentQueue<Channel> _retired = new();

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
        lock (_gate)
        {
            if (_channels.FirstOrDefault(c => c.Pid == pid) is not { } removed) return;
            // Unpublish first: a channel becomes freeable only once no new Fill can read it.
            _channels = _channels.Where(c => c != removed).ToArray();
            _retired.Enqueue(removed);
        }
        Release();
    }

    public void Clear()
    {
        lock (_gate)
        {
            // Unpublish first: a channel becomes freeable only once no new Fill can read it.
            var removed = _channels;
            _channels = Array.Empty<Channel>();
            foreach (var c in removed) _retired.Enqueue(c);
        }
        Release();
    }

    /// <summary>Frees retired channels now if no Fill is mixing; otherwise the running Fill frees them when it ends.
    /// A Fill reads the channel list only while it holds <see cref="_mixing"/>, so a retired channel is never in use
    /// once it can be freed.</summary>
    private void Release()
    {
        // Every owner rechecks after going idle: a channel retired while another owner (a Fill or a Release) held
        // _mixing is freed by whichever of them looks last, so nothing stays queued once playback stops.
        while (!_retired.IsEmpty && Interlocked.CompareExchange(ref _mixing, 2, 0) == 0)
        {
            try { Drain(); }
            finally { Interlocked.Exchange(ref _mixing, 0); }
        }
    }

    private void Drain()
    {
        while (_retired.TryDequeue(out var c)) c.Dispose();
    }

    /// <summary>Captured sound for one client (interleaved stereo).</summary>
    public void Write(uint pid, float[] samples, int count)
    {
        foreach (var c in _channels)
            if (c.Pid == pid) { c.Queue(samples, count); return; }
    }

    /// <summary>Sets where a client is heard. Gain 0 silences it.</summary>
    public void Set(uint pid, float gain, AudioSide side, int pitch)
    {
        lock (_gate)
            foreach (var c in _channels)
                if (c.Pid == pid) { c.Configure(gain, side, pitch); return; }
    }

    /// <summary>Writes count floats (interleaved stereo) of the mix into buffer.</summary>
    public void Fill(float[] buffer, int count)
    {
        Array.Clear(buffer, 0, count);
        var spin = new SpinWait();
        while (true)
        {
            int was = Interlocked.CompareExchange(ref _mixing, 1, 0);
            if (was == 0) break;
            if (was == 1) return; // another output's callback is mixing (output handover)
            spin.SpinOnce(-1); // retired channels are being freed: wait, never skip this buffer for it
        }
        try
        {
            if (_scratch.Length < count) _scratch = new float[count];
            foreach (var c in _channels) c.MixInto(buffer, count, _scratch);
            for (int i = 0; i < count; i++) buffer[i] = Math.Clamp(buffer[i], -1f, 1f);
            Drain();
        }
        finally { Interlocked.Exchange(ref _mixing, 0); }
        // A channel retired while this Fill was mixing, after its Drain: free it now (its Release found us busy).
        Release();
    }

    private sealed class Channel : IDisposable
    {
        public uint Pid { get; }
        private readonly float[] _ring = new float[Rate * 2]; // one second, stereo
        private int _read, _count;
        private readonly object _lock = new();

        // The settings thread (Configure) only hands things over: a new pitch path through _pending, then the mix
        // matrix through _target (in that order, so the first matrix playback sees comes with its first pitch).
        // Everything else belongs to the playback thread (MixInto). A channel plays nothing until its first
        // Configure, so a client is never heard at a default volume, side or pitch. Its first pitch starts at
        // once; later changes crossfade from the old path to the new one over FadeFrames, and a change asked for
        // during a crossfade waits for it to end (the newest one wins; one that matches the pitch already
        // playing is dropped, so the same pitch never fades against a second copy of itself).
        private int _pitch;                       // settings thread: the pitch last asked for
        private PitchPath? _pending;              // settings thread writes, playback thread takes
        private Target? _target;                  // settings thread writes, playback thread reads
        private PitchPath _path = PitchPath.Bypass;
        private PitchPath? _from;                 // the path fading out
        private int _fadeLeft;                    // frames of the crossfade still to play
        private float[] _in = new float[4096], _old = new float[4096];

        // Mix matrix: out L = a*inL + b*inR, out R = c*inL + d*inR (gain included), current values; playback thread.
        private float _a, _b, _c, _d;
        private bool _live;

        private sealed record Target(float A, float B, float C, float D);

        public Channel(uint pid) => Pid = pid;

        public void Dispose()
        {
            _pending?.Dispose();
            _from?.Dispose();
            _path.Dispose();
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
            pitch = Math.Clamp(pitch, -12, 12);
            if (pitch != _pitch)
            {
                _pitch = pitch;
                Interlocked.Exchange(ref _pending, PitchPath.Create(pitch))?.Dispose();
            }
            Volatile.Write(ref _target, new Target(m.a * gain, m.b * gain, m.c * gain, m.d * gain));
        }

        public void MixInto(float[] mix, int count, float[] scratch)
        {
            if (Volatile.Read(ref _target) is not { } t) return; // not configured yet
            if (!_live)
            {
                // First block: start at the target matrix and pitch, no fade.
                _a = t.A; _b = t.B; _c = t.C; _d = t.D;
                if (Interlocked.Exchange(ref _pending, null) is { } first) _path = first;
                _live = true;
            }
            else if (_fadeLeft == 0 && Interlocked.Exchange(ref _pending, null) is { } next)
            {
                if (next.Pitch == _path.Pitch) next.Dispose();
                else
                {
                    _from = _path;
                    _path = next;
                    _fadeLeft = FadeFrames;
                }
            }
            if (_in.Length < count) { _in = new float[count]; _old = new float[count]; }
            Take(_in, 0, count);
            int frames = count / 2;
            int startup = _path.Process(_in, scratch, frames);
            if (_from != null)
            {
                _from.Process(_in, _old, frames);
                // Keep the old path at full level through the new FIFO's silence and filter lead-in.
                // Start the full 100 ms ramp at that sample, even in the middle of a callback.
                Array.Copy(_old, scratch, startup * 2);
                for (int i = startup * 2; i + 1 < count && _fadeLeft > 0; i += 2)
                {
                    float w = 1f - (float)_fadeLeft / FadeFrames; // the new path's share
                    _fadeLeft--;
                    scratch[i] = scratch[i] * w + _old[i] * (1 - w);
                    scratch[i + 1] = scratch[i + 1] * w + _old[i + 1] * (1 - w);
                }
                if (_fadeLeft == 0)
                {
                    _from.Dispose();
                    _from = null;
                }
            }

            float step = 1f / FadeFrames;
            for (int i = 0; i + 1 < count; i += 2)
            {
                _a = Toward(_a, t.A, step); _b = Toward(_b, t.B, step);
                _c = Toward(_c, t.C, step); _d = Toward(_d, t.D, step);
                float l = scratch[i], r = scratch[i + 1];
                mix[i] += _a * l + _b * r;
                mix[i + 1] += _c * l + _d * r;
            }
        }

        private static float Toward(float v, float target, float step) =>
            v < target ? Math.Min(target, v + step) : v > target ? Math.Max(target, v - step) : v;

    }

    /// <summary>One stereo processor per pitch. Created on the settings thread and handed off once
    /// to playback. SoundTouch's own output FIFO retains every frame we don't request yet.</summary>
    internal sealed class PitchPath : IDisposable
    {
        public static readonly PitchPath Bypass = new(0, null, 0);
        private static int _warned;
        private readonly SoundTouchNative.Processor? _processor;
        private int _padding, _filterLead;
        private bool _starting = true;
        public int Pitch { get; }

        private PitchPath(int pitch, SoundTouchNative.Processor? processor, int padding)
        {
            Pitch = pitch;
            _processor = processor;
            _padding = padding;
            _filterLead = 128; // covers the resampled input lead-in and filter transient at every pitch
        }

        public static PitchPath Create(int pitch, Func<SoundTouchNative?>? resolve = null)
        {
            if (pitch == 0) return Bypass;

            // 2.3.3, 48 kHz, 30/12/8 ms: across all pitches the largest post-startup deficit
            // (frames submitted minus frames produced just before a burst) is 1761, at +1.
            // From -2 up, the first burst can need 2016 frames. Supply the extra 96 up front
            // so four 480-frame callbacks suffice. Count those zeros towards the same budget.
            // Plus 48 frames (1 ms) of headroom: the worst case has none (a review measured 0 frames to spare at +1).
            const int deficit = 1761 + 48;
            int leadIn = pitch >= -2 ? 96 : 0;
            var api = resolve == null ? SoundTouchNative.Default.Value : resolve();
            if (api?.Create(pitch, leadIn) is { } processor)
                return new PitchPath(pitch, processor, deficit - leadIn);

            if (Interlocked.Exchange(ref _warned, 1) == 0)
                Log.Write("SoundTouch unavailable. Client audio will play at normal pitch.");
            return Bypass;
        }

        public void Dispose() => _processor?.Dispose();

        /// <summary>Writes exactly count stereo frames. Returns the length of the startup prefix to
        /// exclude from a crossfade. Leave headroom intact until the mixer's final gain and clamp.</summary>
        public int Process(float[] input, float[] output, int count)
        {
            if (count < 0 || count > input.Length / 2 || count > output.Length / 2)
                throw new ArgumentOutOfRangeException(nameof(count));
            if (_processor == null) { Array.Copy(input, output, count * 2); return 0; }
            if (count == 0) return 0;

            _processor.Put(input, count);
            int pad = Math.Min(count, _padding);
            _padding -= pad;
            Array.Clear(output, 0, pad * 2);
            if (pad == count) return count;

            int received = _processor.Receive(output, pad, count - pad);
            int written = pad + received;
            if (written < count) Array.Clear(output, written * 2, (count - written) * 2);
            // Small or irregular callbacks may end just before the very first burst. Extend
            // startup only until it arrives. Never wait or retry a short read on playback.
            if (_starting && received == 0) return count;
            _starting = false;
            int lead = Math.Min(received, _filterLead);
            _filterLead -= lead;
            // A short read while still starting leaves zeros at the end of this block: keep the old path for the
            // whole block, so a crossfade never starts into those zeros and then snaps back to the old path.
            if (written < count && (lead > 0 || _filterLead > 0)) return count;
            return pad + lead;
        }
    }
}
