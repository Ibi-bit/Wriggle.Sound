using Raylib_cs;

namespace Wriggle.Sound;

/// <summary>Second-order Butterworth filter section.</summary>
public struct Biquad
{
    private float _b0, _b1, _b2, _a1, _a2, _z1, _z2;

    public static Biquad LowPass(float hz, float rate) => Make(hz, rate, false);
    public static Biquad HighPass(float hz, float rate) => Make(hz, rate, true);

    private static Biquad Make(float hz, float rate, bool high)
    {
        double w = 2 * Math.PI * hz / rate, cos = Math.Cos(w), alpha = Math.Sin(w) / Math.Sqrt(2);
        double a0 = 1 + alpha, k = high ? (1 + cos) / 2 : (1 - cos) / 2;
        return new Biquad
        {
            _b0 = (float)(k / a0),
            _b1 = (float)((high ? -2 * k : 2 * k) / a0),
            _b2 = (float)(k / a0),
            _a1 = (float)(-2 * cos / a0),
            _a2 = (float)((1 - alpha) / a0),
        };
    }

    public float Process(float x)
    {
        float y = _b0 * x + _z1;
        _z1 = _b1 * x - _a1 * y + _z2;
        _z2 = _b2 * x - _a2 * y;
        if (MathF.Abs(_z1) < 1e-20f) _z1 = 0f;
        if (MathF.Abs(_z2) < 1e-20f) _z2 = 0f;
        return y;
    }

    public readonly void Run(float[] data)
    {
        Biquad f = this;
        for (int i = 0; i < data.Length; i++) data[i] = f.Process(data[i]);
    }

    /// <summary>Forward and backward pass: no phase shift, so no delay between solver and geometric path.</summary>
    public readonly void RunZeroPhase(float[] data)
    {
        Run(data);
        Array.Reverse(data);
        Run(data);
        Array.Reverse(data);
    }
}

/// <summary>An audio file prepared for both halves of the mix.</summary>
public sealed class SoundClip
{
    public const int Rate = 44100;
    private static readonly string[] Extensions = [".wav", ".mp3", ".ogg", ".aif", ".aiff", ".pcm", ".flac", ".m4a", ".aac", ".opus", ".wma", ".mp4", ".webm", ".mkv"];

    public required string Name { get; init; }
    /// <summary>The same clip with its end crossfaded into its start, for continuous playback.</summary>
    public SoundClip Looped => _looped.Value;
    private Lazy<SoundClip> _looped = null!;
    /// <summary>Denser one-shot version for bangs. The clip itself for anything that isn't sharp.</summary>
    public SoundClip Saturated => _saturated ?? this;
    private SoundClip? _saturated;
    /// <summary>Band above the crossover, 44.1 kHz.</summary>
    public required float[] High { get; init; }
    /// <summary>Band-limited signal at the solver's step rate.</summary>
    public required float[] Grid { get; init; }
    /// <summary>Suggested playback gain. Clips are peak-normalised, which leaves bangs far too quiet next to steady sounds.</summary>
    public float DefaultLoudnessDb { get; private set; }

    /// <summary>Boost by how far the peak stands above the loudest 50 ms: ~0 dB for speech or music, up to 12 dB for a gunshot.</summary>
    private static float SuggestLoudnessDb(float[] mono, float peak)
    {
        int window = Math.Min(Rate / 20, mono.Length);
        double sum = 0, best = 0;
        for (int i = 0; i < mono.Length; i++)
        {
            sum += mono[i] * mono[i];
            if (i >= window) sum -= mono[i - window] * mono[i - window];
            best = Math.Max(best, sum);
        }
        double crest = 20 * Math.Log10(peak / Math.Sqrt(Math.Max(best / (Rate / 20), 1e-20)));
        return (float)Math.Round(Math.Clamp((crest - 7) * 1.4, 0, 12));
    }

    public static bool IsSupported(string path) => Extensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>Loads any file raylib or ffmpeg can decode, or raw 44.1 kHz mono s16le for .pcm.</summary>
    public static SoundClip Load(string path, ISoundSolver solver)
    {
        float[] mono = Path.GetExtension(path).Equals(".pcm", StringComparison.OrdinalIgnoreCase)
            ? ReadPcm(path) : Decode(path);
        return FromSamples(Path.GetFileNameWithoutExtension(path), mono, solver);
    }

    /// <summary>Loads a one-shot at its recorded level: no normalising, loudness boost or saturation.</summary>
    public static SoundClip LoadRecorded(string path, ISoundSolver solver, float gain)
    {
        float[] mono = Decode(path);
        for (int i = 0; i < mono.Length; i++) mono[i] *= gain;
        string name = Path.GetFileNameWithoutExtension(path);
        SoundClip clip = Build(name, OneShot(mono), solver);
        clip._looped = new Lazy<SoundClip>(() => BuildLoop(name, Seamless(mono, solver.Upsample), solver));
        return clip;
    }

    public static SoundClip FromSamples(string name, float[] mono, ISoundSolver solver)
    {
        float peak = 0f;
        foreach (float v in mono) peak = MathF.Max(peak, MathF.Abs(v));
        if (peak <= 0f) throw new InvalidDataException($"{name} is empty or silent.");

        float scale = 0.5f / peak;
        for (int i = 0; i < mono.Length; i++) mono[i] *= scale;

        SoundClip clip = Build(name, OneShot(mono), solver);
        // Measured on the unsaturated signal: saturating lowers the crest factor and would cancel the boost.
        clip.DefaultLoudnessDb = SuggestLoudnessDb(mono, 0.5f);
        float driveDb = Math.Clamp(clip.DefaultLoudnessDb * 0.75f, 0f, 9f);
        if (driveDb > 0f) clip._saturated = Build(name, OneShot(Saturate(mono, driveDb)), solver);
        clip._looped = new Lazy<SoundClip>(() => BuildLoop(name, Seamless(mono, solver.Upsample), solver));
        if (clip._saturated is { } saturated)
        {
            saturated.DefaultLoudnessDb = clip.DefaultLoudnessDb;
            saturated._looped = clip._looped;
        }
        return clip;
    }

    private static float[] OneShot(float[] mono)
    {
        float[] once = (float[])mono.Clone();
        int fadeIn = Math.Min(44, once.Length / 4), fadeOut = Math.Min(441, once.Length / 2);
        for (int i = 0; i < fadeIn; i++) once[i] *= i / (float)fadeIn;
        for (int i = 0; i < fadeOut; i++) once[once.Length - 1 - i] *= i / (float)fadeOut;
        return once;
    }

    /// <summary>tanh drive at unchanged peak: brings the body of a bang up towards its crack.</summary>
    private static float[] Saturate(float[] mono, float driveDb)
    {
        float drive = MathF.Pow(10f, driveDb / 20f);
        float[] output = new float[mono.Length];
        float peak = 0f;
        for (int i = 0; i < mono.Length; i++)
        {
            output[i] = MathF.Tanh(mono[i] * 2f * drive);
            peak = MathF.Max(peak, MathF.Abs(output[i]));
        }
        for (int i = 0; i < output.Length; i++) output[i] *= 0.5f / peak;
        return output;
    }

    /// <summary>Filters with the loop wrapped around both ends, so filter state is continuous across the seam.</summary>
    private static SoundClip BuildLoop(string name, float[] loop, ISoundSolver solver)
    {
        int pad = 8192, length = loop.Length;
        float[] padded = new float[length + 2 * pad];
        for (int i = 0; i < padded.Length; i++)
            padded[i] = loop[((i - pad) % length + length) % length];
        SoundClip built = Build(name, padded, solver);
        int up = solver.Upsample;
        return new SoundClip
        {
            Name = name,
            High = built.High[pad..(pad + length)],
            Grid = built.Grid[(pad / up)..((pad + length) / up)],
        };
    }

    private static float[] Seamless(float[] mono, int multiple)
    {
        int fade = Math.Min(2205, mono.Length / 4);
        // A whole number of solver steps, so both halves of the mix loop with the same period.
        int length = Math.Max(multiple, (mono.Length - fade) / multiple * multiple);
        float[] loop = new float[length];
        Array.Copy(mono, loop, Math.Min(length, mono.Length));
        for (int i = 0; i < fade && length + i < mono.Length; i++)
        {
            float t = i / (float)fade;
            loop[i] = mono[i] * MathF.Sin(t * MathF.PI / 2) + mono[length + i] * MathF.Cos(t * MathF.PI / 2);
        }
        return loop;
    }

    private static SoundClip Build(string name, float[] mono, ISoundSolver solver)
    {
        // Linkwitz-Riley high half; the engine applies the matching low half to the solver output.
        float[] high = (float[])mono.Clone();
        var hp = Biquad.HighPass(solver.CrossoverHz, Rate);
        hp.Run(high);
        hp.Run(high);

        float[] low = (float[])mono.Clone();
        float gridRate = Rate / (float)solver.Upsample;
        var antiAlias = Biquad.LowPass(MathF.Min(solver.CrossoverHz * 1.8f, gridRate * 0.35f), Rate);
        antiAlias.RunZeroPhase(low);
        antiAlias.RunZeroPhase(low);
        Biquad.HighPass(18f, Rate).RunZeroPhase(low);
        Untilt(low);
        float[] grid = new float[(low.Length + solver.Upsample - 1) / solver.Upsample];
        for (int i = 0; i < grid.Length; i++) grid[i] = low[i * solver.Upsample];

        return new SoundClip { Name = name, High = high, Grid = grid };
    }

    /// <summary>
    /// A 2D wave field boosts bass relative to a 3D room; this applies the opposite slope, unity at 800 Hz.
    /// Run forward and backward, so it adds no phase shift against the geometric path.
    /// </summary>
    private static void Untilt(float[] data)
    {
        const double ratio = 1.75;
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (double zero in new[] { 50.0, 200.0, 800.0 })
            {
                double wz = Math.Tan(Math.PI * zero / Rate), wp = Math.Tan(Math.PI * zero * ratio / Rate);
                double ref_ = Math.Tan(Math.PI * 800 / Rate);
                double gain = Math.Sqrt((ref_ * ref_ + wp * wp) / (ref_ * ref_ + wz * wz));
                float b0 = (float)(gain * (1 + wz) / (1 + wp)), b1 = (float)(gain * (wz - 1) / (1 + wp)), a1 = (float)((wp - 1) / (1 + wp));
                float x1 = 0f, y1 = 0f;
                for (int i = 0; i < data.Length; i++)
                {
                    float x = data[i];
                    y1 = b0 * x + b1 * x1 - a1 * y1;
                    x1 = x;
                    data[i] = y1;
                }
            }
            Array.Reverse(data);
        }
    }

    private static float[] ReadPcm(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        float[] data = new float[bytes.Length / 2];
        for (int i = 0; i < data.Length; i++) data[i] = BitConverter.ToInt16(bytes, i * 2) / 32768f;
        return data;
    }

    private static float[] DecodeWithFfmpeg(string path)
    {
        var info = new System.Diagnostics.ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true };
        foreach (string arg in new[] { "-v", "error", "-nostdin", "-i", path, "-vn", "-t", "600", "-ac", "1", "-ar", "44100", "-f", "f32le", "-" })
            info.ArgumentList.Add(arg);
        try
        {
            using var process = System.Diagnostics.Process.Start(info)!;
            using var bytes = new MemoryStream();
            process.StandardOutput.BaseStream.CopyTo(bytes);
            process.WaitForExit();
            if (process.ExitCode == 0 && bytes.Length >= 4)
                return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)).ToArray();
        }
        catch (System.ComponentModel.Win32Exception) { } // ffmpeg not installed
        throw new InvalidDataException($"Could not decode {Path.GetFileName(path)} (wav, mp3 and ogg work as they are; other formats need ffmpeg on PATH).");
    }

    /// <summary>mp3 encoders pad both ends and note how much in the LAME header, which raylib doesn't read.</summary>
    private static float[] TrimMp3Padding(string path, float[] samples)
    {
        byte[] head = new byte[4];
        using var file = File.OpenRead(path);
        if (file.ReadAtLeast(head, 4, false) < 4) return samples;
        long start = 0;
        if (head.AsSpan(0, 3).SequenceEqual("ID3"u8))
        {
            byte[] size = new byte[6];
            if (file.ReadAtLeast(size, 6, false) < 6) return samples;
            start = 10 + (size[2] << 21 | size[3] << 14 | size[4] << 7 | size[5]);
        }
        file.Position = start;
        byte[] frame = new byte[512];
        int got = file.ReadAtLeast(frame, frame.Length, false);
        int tag = frame.AsSpan(0, got).IndexOf("Xing"u8);
        if (tag < 0) tag = frame.AsSpan(0, got).IndexOf("Info"u8);
        if (tag < 4 || tag + 8 > got) return samples;

        int flags = frame[tag + 7];
        int lame = tag + 8 + ((flags & 1) != 0 ? 4 : 0) + ((flags & 2) != 0 ? 4 : 0) + ((flags & 4) != 0 ? 100 : 0) + ((flags & 8) != 0 ? 4 : 0);
        if ((flags & 1) == 0 || lame + 24 > got) return samples;
        int frames = frame[tag + 8] << 24 | frame[tag + 9] << 16 | frame[tag + 10] << 8 | frame[tag + 11];
        int perFrame = (frame[1] >> 3 & 3) == 3 ? 1152 : 576; // MPEG-1, otherwise MPEG-2
        int delay = frame[lame + 21] << 4 | frame[lame + 22] >> 4;
        int padding = (frame[lame + 22] & 15) << 8 | frame[lame + 23];

        // The header frame itself decodes as silence, and the decoder adds 529 samples of its own.
        int from = perFrame + delay + 529;
        long length = (long)frames * perFrame - delay - padding;
        if (length <= 0 || from >= samples.Length) return samples;
        return samples[from..(int)Math.Min(samples.Length, from + length)];
    }

    // What raylib's stock build reads. Everything else goes to ffmpeg.
    private static readonly string[] NativeExtensions = [".wav", ".mp3", ".ogg"];

    private static unsafe float[] Decode(string path)
    {
        if (!NativeExtensions.Contains(Path.GetExtension(path).ToLowerInvariant())) return DecodeWithFfmpeg(path);
        Wave wave = Raylib.LoadWave(path);
        if (wave.Data == null || wave.SampleCount == 0) return DecodeWithFfmpeg(path);

        float[] source;
        int frequency = (int)wave.SampleRate;
        try
        {
            int channels = (int)wave.Channels;
            // ten minutes is plenty
            int frames = (int)Math.Min(wave.SampleCount, frequency * 600L);
            float* samples = Raylib.LoadWaveSamples(wave);
            source = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                float sum = 0f;
                for (int c = 0; c < channels; c++) sum += samples[i * channels + c];
                source[i] = sum / channels;
            }
            Raylib.UnloadWaveSamples(samples);
        }
        finally
        {
            Raylib.UnloadWave(wave);
        }

        if (Path.GetExtension(path).Equals(".mp3", StringComparison.OrdinalIgnoreCase)) source = TrimMp3Padding(path, source);
        if (frequency == Rate) return source;
        if (frequency > Rate)
        {
            var lp = Biquad.LowPass(Rate * 0.45f, frequency);
            lp.RunZeroPhase(source);
        }
        double step = frequency / (double)Rate;
        float[] output = new float[(int)(source.Length / step)];
        for (int i = 0; i < output.Length; i++)
        {
            double pos = i * step;
            int k = (int)pos;
            float next = k + 1 < source.Length ? source[k + 1] : source[k];
            output[i] = source[k] + (next - source[k]) * (float)(pos - k);
        }
        return output;
    }
}
