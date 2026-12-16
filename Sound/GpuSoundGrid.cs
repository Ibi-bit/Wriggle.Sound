using ILGPU;
using ILGPU.Runtime;
using ILGPU.Runtime.Cuda;
using ILGPU.Runtime.OpenCL;

namespace Wriggle.Sound;

/// <summary>GPU solver: 2.5 cm cells at 22050 Hz, on CUDA or OpenCL via ILGPU.</summary>
public sealed class GpuSoundGrid : ISoundSolver
{
    private const int PerTile = 5;
    private const int Rate = 22050;

    private readonly Context _context;
    private readonly Accelerator _device;
    private readonly int _size;
    private readonly float _courant;
    private readonly MemoryBuffer1D<float, Stride1D.Dense> _a, _b, _right, _down, _loss, _samples, _history;
    private readonly MemoryBuffer1D<int, Stride1D.Dense> _slots;
    private readonly int[] _hSlots;
    private int[] _activeCells = [];
    private readonly Action<Index1D, ArrayView<float>, ArrayView<float>, ArrayView<float>, ArrayView<float>, ArrayView<float>,
        ArrayView<int>, ArrayView<float>, ArrayView<float>, StepArgs> _kernel;
    private readonly float[] _hRight, _hDown, _hLoss;
    private readonly MemoryBuffer1D<uint, Stride1D.Dense> _image;
    private readonly MemoryBuffer1D<int, Stride1D.Dense> _wall;
    private readonly Action<Index1D, ArrayView<float>, ArrayView<int>, ArrayView<uint>> _paint;
    private bool _flipped;
    // Pinned: the driver reads and writes these directly, so the GC must not move them.
    private readonly float[] _pinSamples = GC.AllocateArray<float>(WavePhysics.MaxSources * WavePhysics.MaxSteps, pinned: true);
    private readonly float[] _pinEars = GC.AllocateArray<float>(2 * WavePhysics.MaxSteps, pinned: true);
    private uint[] _pinImage = [];

    public readonly struct StepArgs(int width, int height, int step, int steps, int left, int right, float courant)
    {
        public readonly int Width = width, Height = height, Step = step, Steps = steps, Left = left, Right = right;
        public readonly float Courant = courant;
    }

    public string Name { get; }
    public int Width { get; }
    public int Height { get; }
    public int CellsPerTile => PerTile;
    public int Upsample => 2;
    public float CrossoverHz => 1000f;
    public float OutputGain { get; set; } = 4.5f;

    public GpuSoundGrid(int tilesX, int tilesY)
    {
        _context = Context.Create(b => b.Cuda().OpenCL());
        Device? best = _context.Devices.FirstOrDefault(d => d.AcceleratorType == AcceleratorType.Cuda)
                    ?? _context.Devices.FirstOrDefault(d => d.AcceleratorType == AcceleratorType.OpenCL);
        if (best is null)
        {
            _context.Dispose();
            throw new NotSupportedException("No CUDA or OpenCL device found.");
        }

        _device = best.CreateAccelerator(_context);
        Name = $"{_device.Name} (2.5 cm)";
        Width = tilesX * PerTile;
        Height = tilesY * PerTile;
        _size = Width * Height;
        _pinImage = GC.AllocateArray<uint>(_size, pinned: true);
        float r = WavePhysics.SpeedOfSound * PerTile / (Rate * WavePhysics.TileMeters);
        _courant = r * r;

        _a = _device.Allocate1D<float>(_size);
        _b = _device.Allocate1D<float>(_size);
        _right = _device.Allocate1D<float>(_size);
        _down = _device.Allocate1D<float>(_size);
        _loss = _device.Allocate1D<float>(_size);
        _samples = _device.Allocate1D<float>(WavePhysics.MaxSources * WavePhysics.MaxSteps);
        _history = _device.Allocate1D<float>(2 * WavePhysics.MaxSteps);
        _slots = _device.Allocate1D<int>(_size);
        _hSlots = GC.AllocateArray<int>(_size, pinned: true);
        Array.Fill(_hSlots, -1);
        _slots.CopyFromCPU(_hSlots);
        _hRight = GC.AllocateArray<float>(_size, pinned: true);
        _hDown = GC.AllocateArray<float>(_size, pinned: true);
        _hLoss = GC.AllocateArray<float>(_size, pinned: true);
        _kernel = _device.LoadAutoGroupedStreamKernel<Index1D, ArrayView<float>, ArrayView<float>, ArrayView<float>, ArrayView<float>,
            ArrayView<float>, ArrayView<int>, ArrayView<float>, ArrayView<float>, StepArgs>(Step);
        _image = _device.Allocate1D<uint>(_size);
        _wall = _device.Allocate1D<int>(_size);
        _paint = _device.LoadAutoGroupedStreamKernel<Index1D, ArrayView<float>, ArrayView<int>, ArrayView<uint>>(Paint);
        Clear();
    }

    private static void Paint(Index1D i, ArrayView<float> p, ArrayView<int> wall, ArrayView<uint> image)
    {
        float v = p[i];
        float amount = IntrinsicMath.Min(MathF.Sqrt(IntrinsicMath.Abs(v) * WavePhysics.DisplayGain), 1f);
        uint r = (uint)((v >= 0f ? 255f : 60f) * amount);
        uint g = (uint)((v >= 0f ? 150f : 170f) * amount);
        uint b = (uint)((v >= 0f ? 50f : 255f) * amount);
        image[i] = wall[i] != 0 ? WavePhysics.WallColor : 0xFF000000u | (b << 16) | (g << 8) | r;
    }

    private static void Step(Index1D i, ArrayView<float> p, ArrayView<float> q, ArrayView<float> right, ArrayView<float> down,
        ArrayView<float> loss, ArrayView<int> slots, ArrayView<float> samples, ArrayView<float> history, StepArgs a)
    {
        int w = a.Width;
        int x = i % w, y = i / w;
        float value = 0f;
        if (x > 0 && y > 0 && x < w - 1 && y < a.Height - 1)
        {
            float c = p[i];
            float lap = right[i] * (p[i + 1] - c) + right[i - 1] * (p[i - 1] - c)
                      + down[i] * (p[i + w] - c) + down[i - w] * (p[i - w] - c);
            float s = loss[i];
            value = (2f * c - (1f - s) * q[i] + a.Courant * lap) / (1f + s);
            int slot = slots[i];
            if (slot >= 0) value += samples[slot * a.Steps + a.Step];
            q[i] = value;
        }
        if (i == a.Left) history[a.Step] = value;
        if (i == a.Right) history[a.Steps + a.Step] = value;
    }

    public void SetMaterials(bool[,] wallTiles, float wallDamping, float airDamping)
    {
        _device.Bind();
        WavePhysics.BuildMaterials(wallTiles, PerTile, Rate, wallDamping, airDamping, _hRight, _hDown, _hLoss);
        _right.CopyFromCPU(_hRight);
        _down.CopyFromCPU(_hDown);
        _loss.CopyFromCPU(_hLoss);
        int[] mask = GC.AllocateArray<int>(_size, pinned: true);
        for (int i = 0; i < _size; i++) mask[i] = wallTiles[i % Width / PerTile, i / Width / PerTile] ? 1 : 0;
        _wall.CopyFromCPU(mask);
        _device.Synchronize();
    }

    public void Run(int steps, int[] sourceCells, int sourceCount, float[] sourceSamples, int leftCell, int rightCell, float[] ears)
    {
        _device.Bind();
        // Each cell looks up its own slot, so cost does not grow with the number of sounds.
        if (!sourceCells.AsSpan(0, sourceCount).SequenceEqual(_activeCells))
        {
            foreach (int cell in _activeCells) _hSlots[cell] = -1;
            _activeCells = sourceCells.AsSpan(0, sourceCount).ToArray();
            for (int n = 0; n < sourceCount; n++) _hSlots[_activeCells[n]] = n;
            _slots.CopyFromCPU(_hSlots);
            _device.Synchronize();
        }
        if (sourceCount > 0)
        {
            Array.Copy(sourceSamples, _pinSamples, sourceCount * steps);
            _samples.View.SubView(0, sourceCount * steps).CopyFromCPU(ref _pinSamples[0], sourceCount * steps);
            _device.Synchronize();
        }
        for (int t = 0; t < steps; t++)
        {
            var (p, q) = _flipped ? (_b, _a) : (_a, _b);
            _kernel(_size, p.View, q.View, _right.View, _down.View, _loss.View, _slots.View, _samples.View, _history.View,
                new StepArgs(Width, Height, t, steps, leftCell, rightCell, _courant));
            _flipped = !_flipped;
        }
        _history.View.SubView(0, 2 * steps).CopyToCPU(ref _pinEars[0], 2 * steps);
        _device.Synchronize();
        Array.Copy(_pinEars, ears, 2 * steps);
    }

    public void ReadImage(uint[] destination)
    {
        _device.Bind();
        _paint(_size, (_flipped ? _b : _a).View, _wall.View, _image.View);
        _image.CopyToCPU(_pinImage);
        _device.Synchronize();
        _pinImage.CopyTo(destination, 0);
    }

    public void Clear()
    {
        _device.Bind();
        _a.MemSetToZero();
        _b.MemSetToZero();
        _device.Synchronize();
    }

    public void Dispose()
    {
        _device.Bind();
        foreach (IDisposable d in new IDisposable[] { _a, _b, _right, _down, _loss, _samples, _history, _slots, _image, _wall })
            d.Dispose();
        _device.Dispose();
        _context.Dispose();
    }
}
