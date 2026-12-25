using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using MagickSharp.Operators;
using V = System.Runtime.Intrinsics.Vector512<double>;
using F = System.Runtime.Intrinsics.Vector512<float>;

namespace MagickSharp;

/// <summary>A function applied to each sample independently.</summary>
internal interface IPointOperation
{
    F Invoke(F sample);
}

/// <summary>A per-sample function in double precision, like the C code.</summary>
internal interface IDoubleOperation
{
    V Invoke(V sample);
}

/// <summary>Adapts an <see cref="IDoubleOperation"/> to float samples. NaN results become 0 as in ClampToQuantum.</summary>
internal struct Widened<TOperation>(TOperation operation) : IPointOperation where TOperation : struct, IDoubleOperation
{
    private TOperation _operation = operation;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public F Invoke(F sample)
    {
        (V low, V high) = Vector512.Widen(sample);
        return VectorMath.NaNToZero(Vector512.Narrow(_operation.Invoke(low), _operation.Invoke(high)));
    }
}

/// <summary>Runs an <see cref="IPointOperation"/> over the channels selected by -channel.</summary>
internal static class PointMap
{
    /// <summary>Applies the operation to every sample the channel mask lets through.</summary>
    public static void Apply<TOperation>(Image image, TOperation operation, int cost = 1) where TOperation : struct, IPointOperation
    {
        if (image.MetaChannels > 0) MetaPlanes.Update(image, plane => Apply(plane, operation, 1, cost));
        Apply(image, operation, UpdateBits(image), cost);
    }

    /// <summary>Double-precision variant of <see cref="Apply{TOperation}(Image, TOperation, int)"/>.</summary>
    public static void ApplyDouble<TOperation>(Image image, TOperation operation, int cost = 2) where TOperation : struct, IDoubleOperation
        => Apply(image, new Widened<TOperation>(operation), cost);

    /// <summary>Bit c is set when channel c may be modified.</summary>
    public static int UpdateBits(Image image)
    {
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        int bits = 0;
        for (int c = 0; c < image.Channels; c++) bits |= update[c] ? 1 << c : 0;
        return bits;
    }

    /// <summary>Applies the operation to the channels whose bit is set in <paramref name="channelBits"/>.</summary>
    public static void Apply<TOperation>(Image image, TOperation operation, int channelBits, int cost) where TOperation : struct, IPointOperation
    {
        if (channelBits == 0) return;
        bool all = channelBits == (1 << image.Channels) - 1;
        RowParallel.ForRange(image.Height, (long)image.Stride * cost, (from, to) =>
        {
            Span<F> masks = stackalloc F[5];
            masks = masks[..image.Channels];
            BuildMasks(channelBits, masks);
            TOperation op = operation;
            for (int y = from; y < to; y++)
            {
                Span<float> row = image.MutableRow(y);
                if (all) Row(row, ref op);
                else MaskedRow(row, masks, ref op);
            }
        });
        image.Synchronize();
    }

    /// <summary>All-ones lanes for selected channels; one vector per channel count covers the repeating pattern.</summary>
    public static void BuildMasks(int channelBits, Span<F> masks)
    {
        Span<float> t = stackalloc float[F.Count];
        for (int i = 0; i < masks.Length; i++)
        {
            for (int j = 0; j < t.Length; j++)
                t[j] = (channelBits >> ((i * F.Count + j) % masks.Length) & 1) != 0 ? BitConverter.Int32BitsToSingle(-1) : 0f;
            masks[i] = Vector512.Create<float>(t);
        }
    }

    private static void Row<TOperation>(Span<float> row, ref TOperation operation) where TOperation : struct, IPointOperation
    {
        TOperation op = operation;
        while (row.Length >= F.Count)
        {
            op.Invoke(Vector512.Create<float>(row)).CopyTo(row);
            row = row[F.Count..];
        }
        if (row.IsEmpty) return;
        Span<float> t = stackalloc float[F.Count];
        t.Clear();
        row.CopyTo(t);
        op.Invoke(Vector512.Create<float>(t)).CopyTo(t);
        t[..row.Length].CopyTo(row);
    }

    private static void MaskedRow<TOperation>(Span<float> row, ReadOnlySpan<F> masks, ref TOperation operation)
        where TOperation : struct, IPointOperation
    {
        TOperation op = operation;
        int phase = 0;
        while (row.Length >= F.Count)
        {
            F v = Vector512.Create<float>(row);
            Vector512.ConditionalSelect(masks[phase], op.Invoke(v), v).CopyTo(row);
            row = row[F.Count..];
            if (++phase == masks.Length) phase = 0;
        }
        if (row.IsEmpty) return;
        Span<float> t = stackalloc float[F.Count];
        t.Clear();
        row.CopyTo(t);
        F last = Vector512.Create<float>(t);
        Vector512.ConditionalSelect(masks[phase], op.Invoke(last), last).CopyTo(t);
        t[..row.Length].CopyTo(row);
    }
}
