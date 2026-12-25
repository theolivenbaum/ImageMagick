using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using F = System.Runtime.Intrinsics.Vector512<float>;

namespace MagickSharp;

/// <summary>A function applied to each sample independently.</summary>
internal interface IPointOperation
{
    F Invoke(F sample);
}

/// <summary>Runs an <see cref="IPointOperation"/> over the channels selected by -channel.</summary>
internal static class PointMap
{
    /// <summary>Applies the operation to every sample the channel mask lets through.</summary>
    public static void Apply<TOperation>(Image image, TOperation operation, int cost = 1) where TOperation : struct, IPointOperation
    {
        Span<bool> update = stackalloc bool[5];
        image.GetUpdateFlags(update);
        int bits = 0;
        for (int c = 0; c < image.Channels; c++) bits |= update[c] ? 1 << c : 0;
        Apply(image, operation, bits, cost);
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
