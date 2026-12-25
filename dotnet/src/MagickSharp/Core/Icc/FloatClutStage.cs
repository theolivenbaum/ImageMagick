namespace MagickSharp.Icc;

/// <summary>A colour table of floating-point samples with any number of inputs (the *Float functions of cmsintrp.c).</summary>
internal sealed class FloatClutStage : IccStage
{
    private readonly float[] _table;
    private readonly int[] _last, _step;

    /// <param name="table">Samples with the last input and then the outputs varying fastest.</param>
    public FloatClutStage(int[] grid, int outputs, float[] table) : base(StageKind.Clut, grid.Length, outputs)
    {
        _table = table;
        _last = Array.ConvertAll(grid, g => g - 1);
        _step = new int[grid.Length];
        int step = outputs;
        for (int i = grid.Length - 1; i >= 0; i--)
        {
            _step[i] = step;
            step *= grid[i];
        }
    }

    /// <summary>fclamp()</summary>
    public static float Clamp(float v) => !(v >= 1.0e-9f) ? 0f : v > 1f ? 1f : v;

    public override void Run(ReadOnlySpan<float> source, Span<float> target, Span<int> scratch, int count)
    {
        Span<int> next = stackalloc int[MaxChannels];
        Span<float> rest = stackalloc float[MaxChannels], result = stackalloc float[MaxChannels];
        // Pairs of colours to mix along the axes before the last three; one less than the number of those is ever in use.
        Span<float> stack = stackalloc float[MaxChannels * MaxChannels];
        next = next[..Inputs];
        result = result[..Outputs];
        for (int i = 0; i < count; i++)
        {
            int origin = 0;
            for (int c = 0; c < Inputs; c++)
            {
                float v = Clamp(source[c * Block + i]), x = v * _last[c];
                // The fast rounding of the original, used only outside the innermost three axes, sees 16 fraction bits.
                int cell = Inputs == 2 || c < Inputs - 3 ? Math.Min((int)Math.Floor(Math.Round(x * 65536.0) / 65536.0), _last[c]) : (int)MathF.Floor(x);
                rest[c] = x - cell;
                next[c] = cell == _last[c] ? 0 : _step[c];
                origin += cell * _step[c];
            }
            Evaluate(origin, 0, next, rest, stack, result);
            for (int o = 0; o < result.Length; o++) target[o * Block + i] = result[o];
        }
    }

    private void Evaluate(int origin, int axis, ReadOnlySpan<int> next, ReadOnlySpan<float> rest, Span<float> stack, Span<float> result)
    {
        switch (next.Length - axis)
        {
            case 1:
                Mix(_table.AsSpan(origin, result.Length), _table.AsSpan(origin + next[axis], result.Length), rest[axis], result);
                return;
            case 2:
                Box(origin, next[axis], next[axis + 1], rest[axis], rest[axis + 1], result);
                return;
            case 3:
                Tetrahedron(origin, next[axis], next[axis + 1], next[axis + 2], rest[axis], rest[axis + 1], rest[axis + 2], result);
                return;
        }
        Span<float> high = stack[..result.Length];
        stack = stack[MaxChannels..];
        Evaluate(origin, axis + 1, next, rest, stack, result);
        Evaluate(origin + next[axis], axis + 1, next, rest, stack, high);
        Mix(result, high, rest[axis], result);
    }

    private static void Mix(ReadOnlySpan<float> low, ReadOnlySpan<float> high, float rest, Span<float> result)
    {
        for (int o = 0; o < result.Length; o++) result[o] = low[o] + (high[o] - low[o]) * rest;
    }

    /// <summary>BilinearInterpFloat()</summary>
    private void Box(int at, int nx, int ny, float x, float y, Span<float> result)
    {
        float[] t = _table;
        for (int o = 0; o < result.Length; o++, at++)
        {
            float low = t[at] + (t[at + nx] - t[at]) * x, high = t[at + ny] + (t[at + nx + ny] - t[at + ny]) * x;
            result[o] = low + (high - low) * y;
        }
    }

    /// <summary>TetrahedralInterpFloat(): the three steps to the opposite corner, the axis with the largest distance first.</summary>
    private void Tetrahedron(int at, int nx, int ny, int nz, float x, float y, float z, Span<float> result)
    {
        float[] t = _table;
        int xy = nx + ny, xz = nx + nz, yz = ny + nz, all = xy + nz;
        // Where the step along each axis starts and ends. They are added in the order of the axes, as rounding depends on it.
        (int fx, int tx, int fy, int ty, int fz, int tz) = x >= y && y >= z ? (0, nx, nx, xy, xy, all)
            : x >= z && z >= y ? (0, nx, xz, all, nx, xz)
            : z >= x && x >= y ? (nz, xz, xz, all, 0, nz)
            : y >= x && x >= z ? (ny, xy, 0, ny, xy, all)
            : y >= z && z >= x ? (yz, all, 0, ny, ny, yz)
            : (yz, all, nz, yz, 0, nz);
        for (int o = 0; o < result.Length; o++, at++)
            result[o] = t[at] + (t[at + tx] - t[at + fx]) * x + (t[at + ty] - t[at + fy]) * y + (t[at + tz] - t[at + fz]) * z;
    }
}
