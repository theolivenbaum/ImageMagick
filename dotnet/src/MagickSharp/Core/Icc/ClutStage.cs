using System.Runtime.Intrinsics;

namespace MagickSharp.Icc;

/// <summary>
/// A colour table of 16-bit samples with 1, 3 or 4 inputs, interpolated in fixed point (cmsintrp.c). Differences times
/// weights wrap around in 32 bits, as they do in the original.
/// </summary>
internal sealed class ClutStage : IccStage
{
    /// <summary>Four values for each node, the unused ones 0.</summary>
    private readonly int[] _nodes;
    private readonly int[] _last, _step;

    /// <summary>Interpolates along each axis in turn instead of inside a tetrahedron; output tables from Lab do.</summary>
    public bool Trilinear { get; }

    /// <param name="table">Samples with the last input and then the outputs varying fastest.</param>
    public ClutStage(int[] grid, int outputs, ushort[] table) : base(StageKind.Clut, grid.Length, outputs)
    {
        _last = Array.ConvertAll(grid, g => g - 1);
        _step = new int[grid.Length];
        int count = 1;
        for (int i = grid.Length - 1; i >= 0; i--)
        {
            _step[i] = 4 * count;
            count *= grid[i];
        }
        _nodes = new int[4 * count];
        for (int n = 0; n < count; n++)
            for (int o = 0; o < outputs; o++) _nodes[4 * n + o] = table[n * outputs + o];
    }

    private ClutStage(ClutStage other, bool trilinear) : base(StageKind.Clut, other.Inputs, other.Outputs)
        => (_nodes, _last, _step, Trilinear) = (other._nodes, other._last, other._step, trilinear);

    public ClutStage WithTrilinear() => new(this, true);

    public override void Run(ReadOnlySpan<float> source, Span<float> target, Span<int> scratch, int count)
    {
        for (int c = 0; c < Inputs; c++) IccFixed.ToWords(Plane(source, c, count), scratch.Slice(c * Block, count));
        Span<int> result = scratch.Slice(MaxChannels * Block, MaxChannels * Block);
        ReadOnlySpan<int> a = scratch[..count], b = scratch.Slice(Block, count), c2 = scratch.Slice(2 * Block, count), d = scratch.Slice(3 * Block, count);
        for (int i = 0; i < count; i++)
        {
            Vector128<int> v = Inputs switch
            {
                1 => Linear(a[i]),
                3 => Trilinear ? InBox(a[i], b[i], c2[i]) : InTetrahedron(a[i], b[i], c2[i]),
                _ => InFour(a[i], b[i], c2[i], d[i]),
            };
            v.CopyTo(result.Slice(4 * i, 4));
        }
        for (int o = 0; o < Outputs; o++)
        {
            Span<float> t = Plane(target, o, count);
            for (int i = 0; i < t.Length; i++) t[i] = (float)(result[4 * i + o] / 65535.0);
        }
    }

    /// <summary>The node below a sample, the way to the next one (0 at the end) and the distance in 1/65536.</summary>
    private (int Offset, int Next, int Weight) Locate(int axis, int v)
    {
        int x = IccFixed.ToFixedDomain(v * _last[axis]);
        return ((x >> 16) * _step[axis], v == 0xffff ? 0 : _step[axis], x & 0xffff);
    }

    private Vector128<int> Node(int offset) => Vector128.Create<int>(_nodes.AsSpan(offset, 4));

    private static Vector128<int> Word(Vector128<int> v) => v & Vector128.Create(0xffff);

    private static Vector128<int> Mix(Vector128<int> low, Vector128<int> high, int rest)
        => Word(low + Vector128.ShiftRightArithmetic((high - low) * rest + Vector128.Create(0x8000), 16));

    private Vector128<int> Linear(int a)
    {
        (int x, int next, int rest) = Locate(0, a);
        return Mix(Node(x), Node(x + next), rest);
    }

    private Vector128<int> InBox(int a, int b, int c)
    {
        (int x, int nx, int rx) = Locate(0, a);
        (int y, int ny, int ry) = Locate(1, b);
        (int z, int nz, int rz) = Locate(2, c);
        int o = x + y + z;
        Vector128<int> v00 = Mix(Node(o), Node(o + nx), rx), v01 = Mix(Node(o + nz), Node(o + nx + nz), rx);
        Vector128<int> v10 = Mix(Node(o + ny), Node(o + nx + ny), rx), v11 = Mix(Node(o + ny + nz), Node(o + nx + ny + nz), rx);
        return Mix(Mix(v00, v10, ry), Mix(v01, v11, ry), rz);
    }

    private Vector128<int> InTetrahedron(int a, int b, int c)
    {
        (int x, int nx, int rx) = Locate(0, a);
        (int y, int ny, int ry) = Locate(1, b);
        (int z, int nz, int rz) = Locate(2, c);
        Vector128<int> rest = Walk(x + y + z, nx, ny, nz, rx, ry, rz, out Vector128<int> origin) + Vector128.Create(0x8001);
        return Word(origin + Vector128.ShiftRightArithmetic(rest + Vector128.ShiftRightArithmetic(rest, 16), 16));
    }

    /// <summary>
    /// Weighted differences on the way to the opposite corner, along the axis with the largest distance first. This is what
    /// all branches of the original amount to.
    /// </summary>
    private Vector128<int> Walk(int o, int n0, int n1, int n2, int r0, int r1, int r2, out Vector128<int> origin)
    {
        if (r0 < r1) (n0, n1, r0, r1) = (n1, n0, r1, r0);
        if (r1 < r2)
        {
            (n1, n2, r1, r2) = (n2, n1, r2, r1);
            if (r0 < r1) (n0, n1, r0, r1) = (n1, n0, r1, r0);
        }
        origin = Node(o);
        Vector128<int> p = Node(o + n0), q = Node(o + n0 + n1), r = Node(o + n0 + n1 + n2);
        return (p - origin) * r0 + (q - p) * r1 + (r - q) * r2;
    }

    private Vector128<int> InFour(int a, int b, int c, int d)
    {
        (int k, int nk, int rk) = Locate(0, a);
        (int x, int nx, int rx) = Locate(1, b);
        (int y, int ny, int ry) = Locate(2, c);
        (int z, int nz, int rz) = Locate(3, d);
        int o = k + x + y + z;
        return Mix(Slice(o), Slice(o + nk), rk);

        Vector128<int> Slice(int at)
        {
            Vector128<int> rest = Walk(at, nx, ny, nz, rx, ry, rz, out Vector128<int> origin);
            return Word(origin + Vector128.ShiftRightArithmetic(ToFixedDomain(rest) + Vector128.Create(0x8000), 16));
        }
    }

    /// <summary>_cmsToFixedDomain(); division in double precision is exact enough to truncate.</summary>
    private static Vector128<int> ToFixedDomain(Vector128<int> v)
    {
        (Vector128<long> low, Vector128<long> high) = Vector128.Widen(v + Vector128.Create(0x7fff));
        Vector256<double> q = Vector256.ConvertToDouble(Vector256.Create(low, high)) / Vector256.Create(65535.0);
        Vector256<long> t = Vector256.ConvertToInt64(Vector256.Truncate(q));
        return v + Vector128.Narrow(t.GetLower(), t.GetUpper());
    }
}
