using System.Numerics;

namespace Wriggle.Sound;

/// <summary>
/// The easy way in: owns the solver, engine and audio output for one level.
/// Positions are in tiles (12.5 cm each), the same coordinates as the wall grid.
/// </summary>
public sealed class SoundWorld : IDisposable
{
    private readonly bool[,] _walls;
    private int _listenerX, _listenerY;

    public ISoundSolver Solver { get; }
    public SoundOutput Output { get; }
    public string? Error => Output.Error;

    /// <summary>Saturate sharp one-shots such as gunshots.</summary>
    public bool Punchy { get; set; } = true;

    /// <param name="walls">[x, y], true = wall. Copied; change it later with <see cref="SetWall"/>.</param>
    public SoundWorld(bool[,] walls, Vector2 listener = default)
    {
        _walls = (bool[,])walls.Clone();
        (_listenerX, _listenerY) = Tile(listener);
        Solver = CreateSolver(_walls.GetLength(0), _walls.GetLength(1));
        Output = new SoundOutput(Solver, new SoundEngine(Solver, _walls, _listenerX, _listenerY));
    }

    /// <summary>GPU solver if this machine has one, otherwise the CPU solver.</summary>
    public static ISoundSolver CreateSolver(int tilesX, int tilesY)
    {
        try { return new GpuSoundGrid(tilesX, tilesY); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"GPU solver unavailable, using CPU: {ex.Message}");
            return new SoundGrid(tilesX, tilesY);
        }
    }

    /// <summary>Loads and prepares a file. Do this once per sound, ideally while the level loads.</summary>
    public SoundClip Load(string path) => SoundClip.Load(path, Solver);

    /// <param name="volumeDb">On top of the clip's own suggested loudness.</param>
    public void Play(SoundClip clip, Vector2 position, float volumeDb = 0f) => Start(Punchy ? clip.Saturated : clip, position, false, volumeDb);

    /// <summary>Starts a continuous sound that emits from <paramref name="position"/> until stopped.</summary>
    public void PlayLoop(SoundClip clip, Vector2 position, float volumeDb = 0f)
    {
        _ = clip.Looped; // build it here rather than while holding the engine lock
        Start(clip, position, true, volumeDb);
    }

    private void Start(SoundClip clip, Vector2 position, bool loop, float volumeDb)
    {
        var (x, y) = Tile(position);
        float gain = MathF.Pow(10f, (clip.DefaultLoudnessDb + volumeDb) / 20f);
        Output.WithEngine(e => e.Play(clip, x, y, loop, gain));
    }

    /// <summary>Stops one continuous sound within <paramref name="radius"/> tiles. Returns false if there was none.</summary>
    public bool StopLoop(Vector2 position, int radius = 3)
    {
        var (x, y) = Tile(position);
        bool removed = false;
        Output.WithEngine(e => { removed = e.RemoveEmitterNear(x, y, radius); });
        return removed;
    }

    /// <summary>Cheap to call every frame.</summary>
    /// <param name="facing">Radians in screen coordinates: 0 = right, -PI/2 = up.</param>
    public void SetListener(Vector2 position, float facing)
    {
        var (x, y) = Tile(position);
        if ((x, y) != (_listenerX, _listenerY))
        {
            (_listenerX, _listenerY) = (x, y);
            Output.WithEngine(e => e.MoveListener(x, y));
        }
        if (facing != Output.Facing) Output.Facing = facing;
    }

    /// <summary>Loads a folder of floor materials (see the README). Do this once, while the level loads.</summary>
    public FootstepLibrary LoadFootsteps(string folder) => new(folder, Solver);

    /// <summary>Plays the listener's own footsteps. Call every frame with that character's <see cref="Footsteps"/>.</summary>
    /// <param name="moved">Tiles actually covered this frame.</param>
    public void UpdateOwnFootsteps(Footsteps steps, float dt, Vector2 moved, string material,
        bool airborne = false, bool sneaking = false, float volumeDb = 0f)
    {
        float level = MathF.Pow(10f, volumeDb / 20f);
        steps.Update(dt, moved * WavePhysics.TileMeters, material, airborne, sneaking,
            (clip, gain, rate, _) => Output.WithEngine(e => e.PlayAtListener(clip, 0, 0, gain * level, rate)));
    }

    /// <summary>Plays another character's footsteps where they are standing. One <see cref="Footsteps"/> per character.</summary>
    /// <param name="moved">Tiles actually covered this frame.</param>
    public void UpdateFootsteps(Footsteps steps, float dt, Vector2 position, Vector2 moved, string material,
        bool airborne = false, bool sneaking = false, float volumeDb = 0f)
    {
        float level = MathF.Pow(10f, volumeDb / 20f);
        var (x, y) = Tile(position);
        steps.Update(dt, moved * WavePhysics.TileMeters, material, airborne, sneaking,
            (clip, gain, rate, _) => Output.WithEngine(e => e.Play(clip, x, y, false, gain * level, rate)));
    }

    public void SetWall(int x, int y, bool solid)
    {
        if (_walls[x, y] == solid) return;
        Output.WithEngine(e =>
        {
            _walls[x, y] = solid;
            e.InvalidateWalls();
        });
    }

    private (int, int) Tile(Vector2 p) =>
        (Math.Clamp((int)MathF.Floor(p.X), 0, _walls.GetLength(0) - 1), Math.Clamp((int)MathF.Floor(p.Y), 0, _walls.GetLength(1) - 1));

    public void Dispose() => Output.Dispose();
}
