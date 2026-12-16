namespace Wriggle.Sound;

/// <summary>
/// Turns positioned sources into what the listener hears. The wave solver supplies everything below the
/// crossover (reflections, diffraction, wall leakage); a geometric path supplies everything above it.
/// Both halves are produced together, sample for sample, so they cannot drift apart.
/// All positions are in tiles. Not thread safe: callers serialise access.
/// </summary>
public sealed class SoundEngine
{
    public const int BlockSamples = 512;
    private const int PathCount = 2;
    private const float EarMeters = 0.1f; // centre of the head to each ear

    private struct Path
    {
        public float Delay, Gain, Smooth, Treble;
        public float State1, State2, Shadow;
    }

    private sealed class Source
    {
        public required SoundClip Clip;
        public int X, Y;
        public bool Loop;
        public float Gain, Rate = 1f;
        public bool Follow;
        public int OffsetX, OffsetY;
        public long Start;
        public bool Fresh = true;
        public bool Stopping;
        public readonly Path[] Paths = new Path[PathCount * 2];
    }

    private readonly ISoundSolver _solver;
    private readonly bool[,] _walls;
    private readonly int _tilesX, _tilesY;
    private float[] _openDistance, _nextOpenDistance;
    private Task? _pathTask;
    private readonly List<Source> _sources = [];
    private readonly int[] _cells = new int[WavePhysics.MaxSources];
    private readonly float[] _injection = new float[WavePhysics.MaxSources * WavePhysics.MaxSteps];
    private readonly float[] _history = new float[2 * WavePhysics.MaxSteps];
    /// <summary>Per tile: the tile a sound from there appears to come from (itself if visible, else e.g. a doorway).</summary>
    private int[] _apparent, _nextApparent;
    private struct LowBand { public Biquad F1, F2; public float Previous, Last, Offset; }
    private readonly LowBand[] _low = new LowBand[2];
    private readonly int[] _earCell = new int[2];
    private readonly (float X, float Y)[] _ear = new (float, float)[2]; // tiles
    private float _facing = -MathF.PI / 2;
    private readonly Dictionary<int, int> _slotOfCell = [];
    private readonly float[][] _mix = new float[Math.Max(1, Environment.ProcessorCount - 2)][];
    private bool _listenerMoved;
    private long _time; // 44.1 kHz samples produced
    private bool _materialsDirty = true, _pathsDirty = true;
    private float _wallDamping = 4000f, _airDamping = 12f;

    public int Count => _sources.Count;
    public int ListenerX { get; private set; }
    public int ListenerY { get; private set; }
    public float EchoGain { get; set; } = 1f;
    public float HighGain { get; set; } = 1f;

    /// <summary>Direction the listener faces, radians in screen coordinates. Defaults to up.</summary>
    public float Facing
    {
        get => _facing;
        set { _facing = value; PlaceEars(); }
    }

    public float WallDamping
    {
        get => _wallDamping;
        set { _wallDamping = value; _materialsDirty = true; }
    }

    public float AirDamping
    {
        get => _airDamping;
        set { _airDamping = value; _materialsDirty = true; }
    }

    public IEnumerable<(int X, int Y, string Name)> Emitters =>
        _sources.Where(s => s.Loop && !s.Stopping).Select(s => (s.X, s.Y, s.Clip.Name));

    public SoundEngine(ISoundSolver solver, bool[,] walls, int listenerX, int listenerY)
    {
        _solver = solver;
        _walls = walls;
        _tilesX = walls.GetLength(0);
        _tilesY = walls.GetLength(1);
        _openDistance = new float[_tilesX * _tilesY];
        _apparent = new int[_tilesX * _tilesY];
        _nextOpenDistance = new float[_tilesX * _tilesY];
        _nextApparent = new int[_tilesX * _tilesY];
        ListenerX = listenerX;
        ListenerY = listenerY;
        ResetLowBand();
        PlaceEars();
    }

    private void ResetLowBand()
    {
        for (int ch = 0; ch < 2; ch++)
            _low[ch] = new LowBand { F1 = Biquad.LowPass(_solver.CrossoverHz, SoundClip.Rate), F2 = Biquad.LowPass(_solver.CrossoverHz, SoundClip.Rate) };
    }

    /// <summary>Puts each ear on a solver cell. Both bands use these same positions, so they agree on the delay per ear.</summary>
    private void PlaceEars()
    {
        int n = _solver.CellsPerTile, centre = Cell(ListenerX, ListenerY);
        int cx = centre % _solver.Width, cy = centre / _solver.Width;
        float reach = Math.Max(1f, EarMeters / WavePhysics.TileMeters * n);
        float rx = -MathF.Sin(_facing), ry = MathF.Cos(_facing);
        for (int ch = 0; ch < 2; ch++)
        {
            float side = ch == 0 ? -1f : 1f;
            int x = cx, y = cy;
            // An ear that would be inside a wall moves in towards the head until it is in air.
            for (float d = reach; d > 0.25f; d -= 0.5f)
            {
                int tx = Math.Clamp(cx + (int)MathF.Round(rx * side * d), 1, _solver.Width - 2);
                int ty = Math.Clamp(cy + (int)MathF.Round(ry * side * d), 1, _solver.Height - 2);
                if (_walls[tx / n, ty / n] && !_walls[ListenerX, ListenerY]) continue;
                x = tx;
                y = ty;
                break;
            }
            int cell = y * _solver.Width + x;
            if (cell != _earCell[ch]) _listenerMoved = true;
            _earCell[ch] = cell;
            _ear[ch] = ((x - cx) / (float)n, (y - cy) / (float)n);
        }
    }

    /// <summary>Call after changing the wall grid, e.g. when a door opens.</summary>
    public void InvalidateWalls() => _materialsDirty = _pathsDirty = true;

    public void MoveListener(int x, int y)
    {
        ListenerX = x;
        ListenerY = y;
        _pathsDirty = _listenerMoved = true;
        PlaceEars();
        foreach (Source s in _sources)
            if (s.Follow) Attach(s);
    }

    /// <summary>Plays a one-shot that stays with the listener, e.g. their own footsteps. The offset is in tiles.</summary>
    public void PlayAtListener(SoundClip clip, int offsetX, int offsetY, float gain, float rate = 1f)
    {
        if (_sources.Count >= WavePhysics.MaxSources) return;
        var source = new Source { Clip = clip, Gain = gain, Rate = rate, Follow = true, OffsetX = offsetX, OffsetY = offsetY, Start = _time };
        Attach(source);
        _sources.Add(source);
    }

    private void Attach(Source s)
    {
        int x = Math.Clamp(ListenerX + s.OffsetX, 0, _tilesX - 1), y = Math.Clamp(ListenerY + s.OffsetY, 0, _tilesY - 1);
        (s.X, s.Y) = _walls[x, y] ? (ListenerX, ListenerY) : (x, y);
    }

    /// <param name="rate">Playback speed and pitch, for one-shots.</param>
    public void Play(SoundClip clip, int x, int y, bool loop, float gain, float rate = 1f)
    {
        if (_sources.Count >= WavePhysics.MaxSources) return;
        _sources.Add(new Source { Clip = loop ? clip.Looped : clip, X = x, Y = y, Loop = loop, Gain = gain, Rate = loop ? 1f : rate, Start = _time });
    }

    public bool RemoveEmitterNear(int x, int y, int radius)
    {
        int index = _sources.FindIndex(s => s.Loop && !s.Stopping && Math.Abs(s.X - x) <= radius && Math.Abs(s.Y - y) <= radius);
        if (index < 0) return false;
        _sources[index].Stopping = true; // faded out over the next block
        return true;
    }

    public void Clear()
    {
        _sources.Clear();
        _solver.Clear();
        ResetLowBand();
    }

    private int Cell(int tileX, int tileY)
    {
        int n = _solver.CellsPerTile;
        int x = Math.Clamp(tileX * n + n / 2, 1, _solver.Width - 2);
        int y = Math.Clamp(tileY * n + n / 2, 1, _solver.Height - 2);
        return y * _solver.Width + x;
    }

    /// <summary>Produces <see cref="BlockSamples"/> frames of 44.1 kHz stereo audio, interleaved left/right.</summary>
    public void Render(float[] output)
    {
        if (_materialsDirty)
        {
            _solver.SetMaterials(_walls, _wallDamping, _airDamping);
            _materialsDirty = false;
        }
        UpdateOpenDistances();

        int up = _solver.Upsample, steps = BlockSamples / up;
        long step0 = _time / up;
        // The wave equation is linear: sounds sharing a cell are summed into one solver source.
        _slotOfCell.Clear();
        foreach (Source s in _sources)
        {
            int cell = Cell(s.X, s.Y);
            if (!_slotOfCell.TryGetValue(cell, out int n))
            {
                n = _slotOfCell.Count;
                _slotOfCell.Add(cell, n);
                _cells[n] = cell;
                Array.Clear(_injection, n * steps, steps);
            }
            float[] grid = s.Clip.Grid;
            long local = step0 - s.Start / up;
            for (int t = 0; t < steps; t++)
            {
                long k = local + t;
                if (s.Loop) k %= grid.Length;
                float fade = s.Stopping ? 1f - (t + 1f) / steps : 1f;
                if (s.Loop) fade *= MathF.Min(1f, (local + t) * up / 512f);
                if (s.Rate != 1f)
                {
                    float v = Read(grid, k * (double)s.Rate, false);
                    _injection[n * steps + t] += v * s.Gain * fade;
                }
                else if (k < grid.Length) _injection[n * steps + t] += grid[k] * s.Gain * fade;
            }
        }
        _solver.Run(steps, _cells, _slotOfCell.Count, _injection, _earCell[0], _earCell[1], _history);

        float echo = _solver.OutputGain * EchoGain;
        for (int ch = 0; ch < 2; ch++)
        {
            ref LowBand band = ref _low[ch];
            for (int t = 0; t < steps; t++)
            {
                float next = _history[ch * steps + t];
                for (int u = 0; u < up; u++)
                {
                    float v = band.Previous + (next - band.Previous) * ((u + 1f) / up);
                    float low = band.F2.Process(band.F1.Process(v)) * echo;
                    // The solver is now read from another cell; carry the step over and let it decay.
                    if (_listenerMoved && t == 0 && u == 0) band.Offset = band.Last - low;
                    output[(t * up + u) * 2 + ch] = band.Last = low + band.Offset;
                    band.Offset *= 0.995f;
                }
                band.Previous = next;
            }
        }
        _listenerMoved = false;

        // Sources are independent: split them over the cores, each with its own mix buffer.
        int workers = Math.Clamp(_sources.Count / 16, 1, _mix.Length);
        if (workers == 1)
        {
            foreach (Source source in _sources) MixSource(source, output);
        }
        else
        {
            Parallel.For(0, workers, w =>
            {
                float[] buffer = _mix[w] ??= new float[2 * BlockSamples];
                Array.Clear(buffer);
                for (int n = w; n < _sources.Count; n += workers) MixSource(_sources[n], buffer);
            });
            for (int w = 0; w < workers; w++)
                for (int i = 0; i < 2 * BlockSamples; i++) output[i] += _mix[w][i];
        }

        // Keep finished one-shots alive long enough for the last delayed sample to arrive.
        _sources.RemoveAll(s => s.Stopping || (!s.Loop && _time - s.Start > s.Clip.High.Length / s.Rate + SoundClip.Rate));
        _time += BlockSamples;
    }

    private void MixSource(Source s, float[] output)
    {
        Span<Path> target = stackalloc Path[PathCount * 2];
        ComputePaths(s, target);
        for (int p = 0; p < PathCount * 2; p++)
        {
            if (s.Stopping) target[p].Gain = 0f;
            if (s.Fresh) s.Paths[p] = target[p];
            MixPath(s, ref s.Paths[p], target[p], output, p & 1);
        }
        s.Fresh = false;
    }

    private void MixPath(Source s, ref Path path, Path target, float[] output, int channel)
    {
        if (path.Gain < 1e-6f && target.Gain < 1e-6f)
        {
            path.Delay = target.Delay;
            path.Smooth = target.Smooth;
            path.Gain = target.Gain;
            path.Treble = target.Treble;
            path.State1 = path.State2 = path.Shadow = 0f;
            return;
        }

        float[] data = s.Clip.High;
        bool jumped = MathF.Abs(path.Delay - target.Delay) > 0.5f;
        for (int i = 0; i < BlockSamples; i++)
        {
            float mix = (i + 1f) / BlockSamples;
            long now = _time + i - s.Start;
            float x = Read(data, (now - target.Delay) * (double)s.Rate, s.Loop);
            if (jumped) x = x * mix + Read(data, (now - path.Delay) * (double)s.Rate, s.Loop) * (1f - mix);
            float a = path.Smooth + (target.Smooth - path.Smooth) * mix;
            path.State1 += (x - path.State1) * a;
            path.State2 += (path.State1 - path.State2) * a;
            // Head shadow: a shelf that takes treble off the ear facing away.
            float y = path.State2;
            path.Shadow += (y - path.Shadow) * ShadowSmooth;
            float treble = path.Treble + (target.Treble - path.Treble) * mix;
            y = path.Shadow + treble * (y - path.Shadow);
            output[i * 2 + channel] += y * (path.Gain + (target.Gain - path.Gain) * mix) * s.Gain * HighGain;
        }
        path.Delay = target.Delay;
        path.Smooth = target.Smooth;
        path.Gain = target.Gain;
        path.Treble = target.Treble;
    }

    private static readonly float ShadowSmooth = 1f - MathF.Exp(-2f * MathF.PI * 2500f / SoundClip.Rate);

    private static float Read(float[] data, double position, bool loop)
    {
        if (position < 0) return 0f;
        long k = (long)position;
        float frac = (float)(position - k);
        if (loop)
        {
            float a = data[k % data.Length];
            float fadeIn = MathF.Min(1f, (float)(position / 512));
            return (a + (data[(k + 1) % data.Length] - a) * frac) * fadeIn;
        }
        if (k >= data.Length - 1) return 0f;
        return data[k] + (data[k + 1] - data[k]) * frac;
    }

    /// <summary>Fills [direct left, direct right, doorway left, doorway right].</summary>
    private void ComputePaths(Source s, Span<Path> paths)
    {
        float dx = s.X - ListenerX, dy = s.Y - ListenerY;
        float tiles = MathF.Sqrt(dx * dx + dy * dy);
        float meters = tiles * WavePhysics.TileMeters;
        float wall = WallMeters(s.X, s.Y, tiles);

        int tile = s.Y * _tilesX + s.X;
        float open = _openDistance[tile] * WavePhysics.TileMeters;
        bool detoured = wall > 0f && float.IsFinite(open);
        open = detoured ? MathF.Max(open, meters) : meters;
        float detour = open - meters;
        // The doorway path arrives from the doorway, not from the source.
        int from = detoured ? _apparent[tile] : tile;
        float ax = from % _tilesX - ListenerX, ay = from / _tilesX - ListenerY;
        float away = MathF.Sqrt(ax * ax + ay * ay);
        if (away > 0f) { ax /= away; ay /= away; }

        for (int ch = 0; ch < 2; ch++)
        {
            var (ex, ey) = _ear[ch];
            float direct = MathF.Sqrt((dx - ex) * (dx - ex) + (dy - ey) * (dy - ey)) * WavePhysics.TileMeters;
            // Straight line, through whatever is in the way. Walls remove level and, more so, treble.
            paths[ch] = MakePath(direct, meters, MathF.Exp(-_wallDamping * wall / WavePhysics.SpeedOfSound),
                wall > 0f ? 2500f * MathF.Exp(-6f * wall) : 20000f, Treble(dx, dy, tiles, ch));
            // Shortest route through open air (doorways), when the straight line is blocked.
            paths[2 + ch] = detoured
                ? MakePath(open - (ax * ex + ay * ey) * WavePhysics.TileMeters, open, 0.7f * MathF.Exp(-0.25f * detour),
                    7000f / (1f + detour), Treble(ax * away, ay * away, away, ch))
                : MakePath(direct, meters, 0f, 20000f, 1f);
        }
    }

    /// <summary>How much treble reaches this ear from direction (x, y): all of it on the near side, 30% fully shadowed.</summary>
    private float Treble(float x, float y, float length, int channel)
    {
        if (length <= 0f) return 1f;
        float right = (-MathF.Sin(_facing) * x + MathF.Cos(_facing) * y) / length;
        float shadow = Math.Clamp(channel == 0 ? right : -right, 0f, 1f);
        float nearby = MathF.Min(1f, length * WavePhysics.TileMeters / 0.4f);
        return 1f - 0.7f * shadow * nearby;
    }

    /// <param name="earMeters">Distance to this ear: sets the arrival time.</param>
    /// <param name="meters">Distance to the centre of the head: sets the level.</param>
    private static Path MakePath(float earMeters, float meters, float gain, float cutoffHz, float treble) => new()
    {
        // Whole samples: interpolating a fractional delay low-passes the direct sound and dulls transients.
        Delay = MathF.Round(MathF.Max(0f, earMeters) / WavePhysics.SpeedOfSound * SoundClip.Rate),
        Gain = gain / (1f + meters * 0.5f),
        Smooth = cutoffHz >= 20000f ? 1f : 1f - MathF.Exp(-2f * MathF.PI * cutoffHz / SoundClip.Rate),
        Treble = treble,
    };

    private float WallMeters(int x, int y, float length) => WallMeters(x, y, length, ListenerX, ListenerY);

    private float WallMeters(int x, int y, float length, int listenerX, int listenerY)
    {
        if (length < 0.0001f) return 0f;
        int samples = Math.Max(1, (int)MathF.Ceiling(length * 4f));
        int hits = 0;
        for (int i = 0; i < samples; i++)
        {
            float t = (i + 0.5f) / samples;
            int cx = (int)MathF.Floor(x + 0.5f + (listenerX - x) * t);
            int cy = (int)MathF.Floor(y + 0.5f + (listenerY - y) * t);
            if (_walls[cx, cy]) hits++;
        }
        return hits * length / samples * WavePhysics.TileMeters;
    }

    /// <summary>The search is too slow for the audio thread while walking, so only the first one blocks.</summary>
    private void UpdateOpenDistances()
    {
        if (_pathTask is { IsCompleted: true })
        {
            _pathTask.GetAwaiter().GetResult();
            _pathTask = null;
            (_openDistance, _nextOpenDistance) = (_nextOpenDistance, _openDistance);
            (_apparent, _nextApparent) = (_nextApparent, _apparent);
        }
        if (!_pathsDirty || _pathTask is not null) return;
        _pathsDirty = false;
        int x = ListenerX, y = ListenerY;
        if (_time == 0) ComputeOpenDistances(x, y, _openDistance, _apparent);
        else
        {
            float[] distances = _nextOpenDistance;
            int[] apparent = _nextApparent;
            _pathTask = Task.Run(() => ComputeOpenDistances(x, y, distances, apparent));
        }
    }

    private void ComputeOpenDistances(int listenerX, int listenerY, float[] openDistance, int[] apparentFrom)
    {
        Array.Fill(openDistance, float.PositiveInfinity);
        var queue = new PriorityQueue<int, float>();
        int start = listenerY * _tilesX + listenerX;
        for (int i = 0; i < apparentFrom.Length; i++) apparentFrom[i] = i;
        openDistance[start] = 0f;
        queue.Enqueue(start, 0f);
        while (queue.TryDequeue(out int node, out float distance))
        {
            if (distance > openDistance[node]) continue;
            int x = node % _tilesX, y = node / _tilesX;
            for (int oy = -1; oy <= 1; oy++)
            for (int ox = -1; ox <= 1; ox++)
            {
                int nx = x + ox, ny = y + oy;
                if ((ox == 0 && oy == 0) || nx < 0 || ny < 0 || nx >= _tilesX || ny >= _tilesY) continue;
                if (_walls[nx, ny] || (ox != 0 && oy != 0 && (_walls[x, ny] || _walls[nx, y]))) continue;
                float d = distance + (ox != 0 && oy != 0 ? 1.4142f : 1f);
                int next = ny * _tilesX + nx;
                if (d < openDistance[next])
                {
                    openDistance[next] = d;
                    float reach = MathF.Sqrt((nx - listenerX) * (nx - listenerX) + (ny - listenerY) * (ny - listenerY));
                    apparentFrom[next] = WallMeters(nx, ny, reach, listenerX, listenerY) > 0f ? apparentFrom[node] : next;
                    queue.Enqueue(next, d);
                }
            }
        }
    }
}
