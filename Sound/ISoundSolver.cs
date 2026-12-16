namespace Wriggle.Sound;

/// <summary>
/// Low-frequency wave solver. Works in blocks of steps so a GPU implementation only syncs once per block.
/// </summary>
public interface ISoundSolver : IDisposable
{
    string Name { get; }
    int Width { get; }
    int Height { get; }
    /// <summary>Solver cells per wall tile, along one axis.</summary>
    int CellsPerTile { get; }
    /// <summary>44.1 kHz output samples per solver step.</summary>
    int Upsample { get; }
    /// <summary>Frequency at which the mix hands over from the solver to the geometric path.</summary>
    float CrossoverHz { get; }
    /// <summary>Scales solver pressure to output level, calibrated against the geometric path.</summary>
    float OutputGain { get; }

    void SetMaterials(bool[,] wallTiles, float wallDamping, float airDamping);
    /// <param name="sourceCells">Cell index of each source.</param>
    /// <param name="sourceSamples">Injected pressure, laid out [source * steps + step].</param>
    /// <param name="ears">Receives the pressure after each step: left ear in [0, steps), right ear in [steps, 2 * steps).</param>
    void Run(int steps, int[] sourceCells, int sourceCount, float[] sourceSamples, int leftCell, int rightCell, float[] ears);
    /// <summary>Renders the pressure field as one RGBA pixel per solver cell.</summary>
    void ReadImage(uint[] destination);
    void Clear();
}

public static class WavePhysics
{
    public const float DisplayGain = 12f;
    public const uint WallColor = 0xFF6E5F5A;


    public const float SpeedOfSound = 343f;
    public const float TileMeters = 0.125f;
    public const int MaxSources = 512;
    public const int MaxSteps = 512;
    /// <summary>Coupling across an air/wall face. Low values reflect most of the wave.</summary>
    private const float WallCoupling = 0.12f;

    public static void BuildMaterials(bool[,] tiles, int perTile, int rate, float wallDamping, float airDamping,
        float[] right, float[] down, float[] loss)
    {
        int w = tiles.GetLength(0) * perTile, h = tiles.GetLength(1) * perTile;
        int sponge = 4 * perTile;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = y * w + x;
            bool wall = tiles[x / perTile, y / perTile];
            right[i] = x + 1 < w && tiles[(x + 1) / perTile, y / perTile] != wall ? WallCoupling : 1f;
            down[i] = y + 1 < h && tiles[x / perTile, (y + 1) / perTile] != wall ? WallCoupling : 1f;

            float damping = airDamping + (wall ? wallDamping : 0f);
            // Absorbing margin so the edge of the map behaves like open air.
            int edge = Math.Min(Math.Min(x, y), Math.Min(w - 1 - x, h - 1 - y));
            if (edge < sponge)
            {
                float t = 1f - edge / (float)sponge;
                damping += 2500f * t * t;
            }
            loss[i] = 0.5f * damping / rate;
        }
    }
}
