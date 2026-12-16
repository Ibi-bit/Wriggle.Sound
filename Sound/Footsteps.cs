using System.Numerics;

namespace Wriggle.Sound;

public enum StepEvent { Walk, Run, Wander, Land }

/// <summary>Footstep recordings, one folder per floor material. See the module README.</summary>
public sealed class FootstepLibrary
{
    // One scale for the whole pack: levels between materials and between takes are part of the recordings.
    private const float PackGain = 0.25f;
    private readonly Dictionary<string, SoundClip[][]> _materials = [];
    private readonly Random _random = new();
    private SoundClip? _last;

    public IReadOnlyList<string> Materials { get; }

    public FootstepLibrary(string folder, ISoundSolver solver)
    {
        if (Directory.Exists(folder))
            foreach (string dir in Directory.GetDirectories(folder))
            {
                string[] files = Directory.GetFiles(dir).Where(SoundClip.IsSupported).Order().ToArray();
                var events = Enum.GetValues<StepEvent>().Select(e => files
                    .Where(f => Path.GetFileName(f).Contains($"_{e}", StringComparison.OrdinalIgnoreCase))
                    .Select(f => Load(f, solver)).OfType<SoundClip>().ToArray()).ToArray();
                if (events[(int)StepEvent.Walk].Length > 0) _materials[Path.GetFileName(dir)] = events;
            }
        Materials = _materials.Keys.Order().ToArray();
    }

    private static SoundClip? Load(string path, ISoundSolver solver)
    {
        try { return SoundClip.LoadRecorded(path, solver, PackGain); }
        catch (Exception ex) { Console.Error.WriteLine($"Skipped {path}: {ex.Message}"); return null; }
    }

    public SoundClip? Pick(string material, StepEvent e)
    {
        if (!_materials.TryGetValue(material, out var events)) return null;
        SoundClip[] takes = events[(int)e];
        if (takes.Length == 0 && e == StepEvent.Land) takes = events[(int)StepEvent.Run];
        if (takes.Length == 0 && e != StepEvent.Wander) takes = events[(int)StepEvent.Walk];
        if (takes.Length == 0) return null;
        int i = _random.Next(takes.Length);
        if (takes[i] == _last) i = (i + 1) % takes.Length;
        return _last = takes[i];
    }
}

/// <summary>
/// Turns one character's movement into footsteps, the way Presence Footsteps does: steps fire on distance
/// covered, with a scuff on stopping or turning back and a double hit on landing. One instance per character.
/// </summary>
public sealed class Footsteps(FootstepLibrary library)
{
    public float WalkStride = 0.75f;
    public float RunStride = 1.25f;
    public float RunSpeed = 3f;
    private float _distance, _still = 1f, _moving, _landEcho = -1f;
    private Vector2 _direction;
    private bool _right, _wasAirborne;

    /// <param name="moved">Metres actually covered this frame.</param>
    /// <param name="play">Receives the clip, gain, playback rate and which foot (-1 left, 1 right).</param>
    public void Update(float dt, Vector2 moved, string material, bool airborne, bool sneaking,
        Action<SoundClip, float, float, int> play)
    {
        if (dt <= 0f) return;
        if (_landEcho >= 0f && (_landEcho -= dt) < 0f) Emit(material, StepEvent.Land, 0.95f, play);

        if (airborne != _wasAirborne)
        {
            _wasAirborne = airborne;
            if (airborne) Emit(material, StepEvent.Wander, 0.8f, play);
            else
            {
                Emit(material, StepEvent.Land, 1f, play);
                _right = !_right;
                _landEcho = 0.05f;
            }
            _distance = 0f;
        }
        if (airborne) return;

        float length = moved.Length();
        if (length < 0.2f * dt)
        {
            if (_still == 0f && _moving > 0.25f && !sneaking) Emit(material, StepEvent.Wander, 0.7f, play);
            _still += dt;
            _moving = 0f;
            return;
        }

        // After a real pause, the first foot comes down early instead of a full stride in.
        if (_still > 0.2f) _distance = WalkStride * 0.65f;
        Vector2 direction = moved / length;
        if (_still == 0f && _moving > 0.25f && Vector2.Dot(direction, _direction) < -0.3f && !sneaking)
            Emit(material, StepEvent.Wander, 0.7f, play);
        _direction = direction;
        _still = 0f;
        _moving += dt;

        bool running = length / dt > RunSpeed;
        _distance += length;
        float stride = running ? RunStride : WalkStride;
        if (_distance < stride) return;
        _distance = 0f;
        _right = !_right;
        if (!sneaking) Emit(material, running ? StepEvent.Run : StepEvent.Walk, 1f, play);
    }

    private void Emit(string material, StepEvent e, float gain, Action<SoundClip, float, float, int> play)
    {
        if (library.Pick(material, e) is not { } clip) return;
        float volume = 0.9f + 0.1f * Random.Shared.NextSingle();
        float rate = 0.95f + 0.1f * Random.Shared.NextSingle();
        play(clip, gain * volume, rate, _right ? 1 : -1);
    }
}
