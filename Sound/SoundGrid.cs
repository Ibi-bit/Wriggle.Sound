namespace Wriggle.Sound;

/// <summary>CPU fallback: 12.5 cm cells at 5512.5 Hz.</summary>
public sealed class SoundGrid : ISoundSolver
{
    private const int Rate = 5512;
    private readonly int _size;
    private readonly float _courant;
    private float[] _pressure, _other;
    private readonly float[] _right, _down, _loss;
    private bool[,] _walls = new bool[0, 0];

    public string Name => "CPU (12.5 cm)";
    public int Width { get; }
    public int Height { get; }
    public int CellsPerTile => 1;
    public int Upsample => 8;
    public float CrossoverHz => 300f;
    public float OutputGain { get; set; } = 1f;

    public SoundGrid(int tilesX, int tilesY)
    {
        Width = tilesX;
        Height = tilesY;
        _size = Width * Height;
        float r = WavePhysics.SpeedOfSound * Upsample / (44100f * WavePhysics.TileMeters);
        _courant = r * r;
        _pressure = new float[_size];
        _other = new float[_size];
        _right = new float[_size];
        _down = new float[_size];
        _loss = new float[_size];
    }

    public void SetMaterials(bool[,] wallTiles, float wallDamping, float airDamping)
    {
        _walls = wallTiles;
        WavePhysics.BuildMaterials(wallTiles, 1, Rate, wallDamping, airDamping, _right, _down, _loss);
    }

    public void Run(int steps, int[] sourceCells, int sourceCount, float[] sourceSamples, int leftCell, int rightCell, float[] ears)
    {
        int w = Width;
        for (int t = 0; t < steps; t++)
        {
            float[] p = _pressure, q = _other;
            for (int y = 1; y < Height - 1; y++)
            for (int i = y * w + 1, end = y * w + w - 1; i < end; i++)
            {
                float c = p[i];
                float lap = _right[i] * (p[i + 1] - c) + _right[i - 1] * (p[i - 1] - c)
                          + _down[i] * (p[i + w] - c) + _down[i - w] * (p[i - w] - c);
                float s = _loss[i];
                q[i] = (2f * c - (1f - s) * q[i] + _courant * lap) / (1f + s);
            }
            for (int n = 0; n < sourceCount; n++)
                q[sourceCells[n]] += sourceSamples[n * steps + t];
            ears[t] = q[leftCell];
            ears[steps + t] = q[rightCell];
            (_pressure, _other) = (q, p);
        }
    }

    public void ReadImage(uint[] destination)
    {
        for (int i = 0; i < _size; i++)
        {
            float v = _pressure[i];
            float amount = MathF.Min(MathF.Sqrt(MathF.Abs(v) * WavePhysics.DisplayGain), 1f);
            uint r = (uint)((v >= 0f ? 255f : 60f) * amount);
            uint g = (uint)((v >= 0f ? 150f : 170f) * amount);
            uint b = (uint)((v >= 0f ? 50f : 255f) * amount);
            destination[i] = _walls[i % Width, i / Width] ? WavePhysics.WallColor : 0xFF000000u | (b << 16) | (g << 8) | r;
        }
    }

    public void Clear()
    {
        Array.Clear(_pressure);
        Array.Clear(_other);
    }

    public void Dispose() { }
}
