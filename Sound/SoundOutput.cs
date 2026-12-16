using Raylib_cs;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Wriggle.Sound;

/// <summary>
/// Runs a <see cref="SoundEngine"/> on its own thread, paced by the audio device, and plays the result through a raylib audio stream.
/// Call <c>Raylib.InitAudioDevice()</c> first. Only one can be open at a time.
/// The ring holds finished audio in simulation time; time scale is applied as playback speed.
/// </summary>
public sealed class SoundOutput : IDisposable
{
    private const int RingCapacity = 32768;
    private const float MaxTargetSeconds = 0.25f;
    private float _targetSeconds = 0.09f;

    private readonly object _ringLock = new();
    private readonly object _engineLock = new();
    private readonly float[] _ring = new float[RingCapacity * 2]; // interleaved stereo; indices and counts are in frames
    private int _readIndex, _count;
    private double _fraction;
    private float _fade, _heldLeft, _heldRight, _limit = 1f;
    private bool _starved = true;
    private float _envelope;
    public int Underruns { get; private set; }

    private readonly ISoundSolver _solver;
    private readonly SoundEngine _engine;
    private readonly Thread _worker;
    // raylib's stream callback has no user pointer, so it finds its instance here.
    private static SoundOutput? _active;
    private readonly uint[] _image;
    private readonly uint[] _imageBack;
    private int _imageVersion;
    private volatile bool _imageStale = true;
    private volatile (int X, int Y, string Name)[] _emitters = [];
    private volatile int _soundCount;

    /// <summary>Snapshots for drawing, so the UI never waits for the simulation.</summary>
    public (int X, int Y, string Name)[] Emitters => _emitters;
    public int SoundCount => _soundCount;
    private AudioStream _stream;
    private bool _streamLoaded;
    private volatile bool _disposed, _paused;
    private volatile float _volume = 1f, _timeScale = 1f;
    private volatile bool _softClip = true;

    /// <summary>Rounds off short peaks ahead of the limiter, so a bang isn't simply turned down.</summary>
    public bool SoftClip
    {
        get => _softClip;
        set => _softClip = value;
    }

    // Linear up to the knee. Only for short peaks: the envelope in AudioCallback holds sustained sound at or below the knee.
    private static float Clip(float x)
    {
        const float knee = 0.5f, room = 0.45f;
        float a = MathF.Abs(x);
        return a <= knee ? x : MathF.CopySign(knee + room * MathF.Tanh((a - knee) / room), x);
    }

    public bool IsReady { get; }
    public string? Error { get; private set; }

    public float Volume
    {
        get => _volume;
        set => _volume = MathF.Max(0f, value);
    }

    public float TimeScale
    {
        get => _timeScale;
        set => _timeScale = Math.Clamp(value, 0.01f, 4f);
    }

    private float _facing = -MathF.PI / 2;

    /// <summary>Direction the listener faces, radians in screen coordinates.</summary>
    public float Facing
    {
        get => _facing;
        set
        {
            _facing = value;
            lock (_engineLock) _engine.Facing = value;
        }
    }

    public bool Paused
    {
        set => _paused = value;
    }

    public SoundOutput(ISoundSolver solver, SoundEngine engine)
    {
        _solver = solver;
        _engine = engine;
        _image = new uint[solver.Width * solver.Height];
        _imageBack = new uint[_image.Length];
        _worker = new Thread(Work) { IsBackground = true, Name = "Sound simulation" };
        if (!Raylib.IsAudioDeviceReady())
            Error = "No audio device. Call Raylib.InitAudioDevice() first.";
        else if (Interlocked.CompareExchange(ref _active, this, null) != null)
            Error = "Another SoundOutput is already open. Dispose it first.";
        else
        {
            _stream = Raylib.LoadAudioStream(SoundClip.Rate, 16, 2);
            _streamLoaded = IsReady = Raylib.IsAudioStreamValid(_stream);
            if (!IsReady)
            {
                _active = null;
                Error = "raylib could not open an audio stream.";
            }
        }

        if (IsReady)
        {
            // The first render compiles the GPU kernels. Doing that here, not on the worker,
            // stops it racing with clips the caller loads straight after this returns.
            engine.Render(new float[SoundEngine.BlockSamples * 2]);
            _worker.Start();
            unsafe { Raylib.SetAudioStreamCallback(_stream, &StreamCallback); }
            // raylib pans a centred stereo stream at constant power, which takes 3 dB off both ears.
            Raylib.SetAudioStreamVolume(_stream, MathF.Sqrt(2f));
            Raylib.PlayAudioStream(_stream);
        }
    }

    public T WithEngine<T>(Func<SoundEngine, T> action)
    {
        lock (_engineLock) return action(_engine);
    }

    public void WithEngine(Action<SoundEngine> action)
    {
        lock (_engineLock)
        {
            action(_engine);
            Publish();
        }
    }

    private void Publish()
    {
        _emitters = _engine.Emitters.ToArray();
        _soundCount = _engine.Count;
    }

    /// <summary>Copies the visualiser image if it has changed since <paramref name="version"/>.</summary>
    public bool TryGetImage(ref int version, Span<uint> destination)
    {
        lock (_image)
        {
            if (version == _imageVersion) return false;
            version = _imageVersion;
            _image.CopyTo(destination);
            return true;
        }
    }

    private void UpdateImage()
    {
        _imageStale = false;
        _solver.ReadImage(_imageBack);
        lock (_image)
        {
            _imageBack.CopyTo(_image, 0);
            _imageVersion++;
        }
    }

    public void Clear()
    {
        lock (_engineLock)
        {
            _engine.Clear();
            lock (_ringLock) _count = 0;
            _imageStale = true;
            Publish();
        }
    }

    private void Work()
    {
        float[] block = new float[SoundEngine.BlockSamples * 2];
        var sinceField = Stopwatch.StartNew();
        try
        {
            while (!_disposed)
            {
                if (_paused && _imageStale)
                    lock (_engineLock) UpdateImage();
                int queued;
                lock (_ringLock) queued = _count;
                if (_paused || queued >= (int)(SoundClip.Rate * _targetSeconds * Math.Max(1f, _timeScale)))
                {
                    Thread.Sleep(2);
                    continue;
                }

                lock (_engineLock)
                {
                    _engine.Render(block);
                    Publish();
                    if (_imageStale || sinceField.ElapsedMilliseconds >= 15)
                    {
                        sinceField.Restart();
                        UpdateImage();
                    }
                    lock (_ringLock)
                    {
                        for (int i = 0; i < SoundEngine.BlockSamples; i++)
                        {
                            int at = (_readIndex + _count + i) % RingCapacity * 2;
                            _ring[at] = block[i * 2];
                            _ring[at + 1] = block[i * 2 + 1];
                        }
                        _count += SoundEngine.BlockSamples;
                    }
                }
                // Give the UI thread a chance at the engine lock.
                Thread.Yield();
            }
        }
        catch (Exception ex)
        {
            Error = $"Simulation stopped: {ex.Message}";
            Console.Error.WriteLine(ex);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void StreamCallback(void* buffer, uint frames)
    {
        var pcm = new Span<short>(buffer, (int)frames * 2);
        // An exception escaping into native code would kill the game.
        try
        {
            if (_active is { _disposed: false } output) output.AudioCallback(pcm);
            else pcm.Clear();
        }
        catch { pcm.Clear(); }
    }

    private void AudioCallback(Span<short> pcm)
    {
        int sampleCount = pcm.Length;
        float volume = _volume, step = _timeScale;

        lock (_ringLock)
        {
            for (int i = 0; i < sampleCount / 2; i++)
            {
                // Never cut to or from silence in one sample: fade out ahead of a pause or an empty ring.
                if (_starved && _count >= RingCapacity / 16) _starved = false;
                if (!_starved && _count < 2)
                {
                    _starved = true;
                    if (!_paused)
                    {
                        Underruns++;
                        // This machine needs more headroom: trade a little latency for no dropouts.
                        _targetSeconds = MathF.Min(MaxTargetSeconds, _targetSeconds + 0.03f);
                    }
                }
                bool silent = _paused || _starved || _count < 256 * Math.Max(1f, step);
                _fade = Math.Clamp(_fade + (silent ? -1f : 1f) / 192f, 0f, 1f);
                if (_starved || (_paused && _fade <= 0f))
                {
                    _heldLeft *= 0.99f;
                    _heldRight *= 0.99f;
                    pcm[i * 2] = (short)(_heldLeft * short.MaxValue);
                    pcm[i * 2 + 1] = (short)(_heldRight * short.MaxValue);
                    continue;
                }

                int now = _readIndex * 2, after = (_readIndex + 1) % RingCapacity * 2;
                float t = (float)_fraction, scale = volume * _fade;
                float left = (_ring[now] + (_ring[after] - _ring[now]) * t) * scale;
                float right = (_ring[now + 1] + (_ring[after + 1] - _ring[now + 1]) * t) * scale;

                if (_softClip)
                {
                    // Too slow to catch a bang, quick enough to turn sustained loudness down before it is clipped.
                    float level = MathF.Max(MathF.Abs(left), MathF.Abs(right));
                    _envelope = level > _envelope ? _envelope + (level - _envelope) * 0.002f : _envelope * 0.99995f;
                    if (_envelope > 0.5f)
                    {
                        left *= 0.5f / _envelope;
                        right *= 0.5f / _envelope;
                    }
                    left = Clip(left);
                    right = Clip(right);
                }

                // Limiter, linked across both ears so ducking does not shift the image.
                float peak = MathF.Max(MathF.Abs(left), MathF.Abs(right));
                if (peak * _limit > 0.9f) _limit = 0.9f / peak;
                else _limit += (1f - _limit) * 0.00005f;
                _heldLeft = Math.Clamp(left * _limit, -1f, 1f);
                _heldRight = Math.Clamp(right * _limit, -1f, 1f);
                pcm[i * 2] = (short)(_heldLeft * short.MaxValue);
                pcm[i * 2 + 1] = (short)(_heldRight * short.MaxValue);

                _fraction += step;
                int advance = Math.Min((int)_fraction, _count);
                _fraction -= (int)_fraction;
                _readIndex = (_readIndex + advance) % RingCapacity;
                _count -= advance;
            }
        }

    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_worker.IsAlive) _worker.Join();
        if (_streamLoaded)
        {
            // Closing the device already stopped the callback and freed its side of things.
            if (Raylib.IsAudioDeviceReady()) Raylib.UnloadAudioStream(_stream);
            _streamLoaded = false;
        }
        Interlocked.CompareExchange(ref _active, null, this);
        _solver.Dispose();
    }
}
