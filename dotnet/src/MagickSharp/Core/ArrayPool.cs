using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace MagickSharp;

/// <summary>
/// Stands in for System.Buffers.ArrayPool: inside this namespace the plain name means this class. It is the shared pool of
/// the runtime, unless <see cref="PoolCheck"/> is on. The JIT sees through the read-only field, so it costs nothing.
/// </summary>
internal static class ArrayPool<T>
{
    public static readonly System.Buffers.ArrayPool<T> Shared = PoolCheck.Enabled ? new CheckedPool<T>() : System.Buffers.ArrayPool<T>.Shared;
}

/// <summary>
/// A debug mode for tests, switched on by the environment variable MAGICKSHARP_CHECK_POOLS=1. Rented buffers hold NaN (or a
/// bit pattern for whole numbers) instead of zeros or old data, and arrays that are returned twice, that were never rented or
/// that are written to after they went back are reported in <see cref="Problems"/>.
/// </summary>
internal static class PoolCheck
{
    public static bool Enabled { get; } = Environment.GetEnvironmentVariable("MAGICKSHARP_CHECK_POOLS") == "1";

    public static ConcurrentQueue<string> Problems { get; } = [];

    /// <summary>Arrays handed out, which shows that a run did go through the checks.</summary>
    public static long Rented => Interlocked.Read(ref s_rented);
    private static long s_rented;

    internal static void Count() => Interlocked.Increment(ref s_rented);

    private static readonly ConcurrentBag<Action> Pools = [];

    internal static void Register(Action verify) => Pools.Add(verify);

    /// <summary>Looks at the returned buffers too, and gives all problems found since the last call.</summary>
    public static string[] Collect()
    {
        foreach (Action verify in Pools) verify();
        List<string> found = [];
        while (Problems.TryDequeue(out string? p)) found.Add(p);
        return [.. found];
    }
}

internal sealed class CheckedPool<T> : System.Buffers.ArrayPool<T>
{
    private const byte Pattern = 0xA5;
    /// <summary>Returned arrays are kept this long, in elements altogether, to notice writes to them.</summary>
    private const long Kept = 1 << 24;

    private sealed class State
    {
        public StackTrace? Returned;
    }

    private readonly ConditionalWeakTable<T[], State> _states = [];
    private readonly Queue<(T[] Array, StackTrace Returned)> _quarantine = [];
    private long _kept;

    public CheckedPool() => PoolCheck.Register(() => Shrink(0));

    public override T[] Rent(int minimumLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minimumLength);
        PoolCheck.Count();
        if (minimumLength == 0) return [];
        // As generous as the shared pool, whose arrays are longer than asked for.
        T[] array = new T[minimumLength <= 1 << 30 ? (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(minimumLength, 16)) : minimumLength];
        Poison(array);
        _states.Add(array, new());
        return array;
    }

    public override void Return(T[] array, bool clearArray = false)
    {
        if (array.Length == 0) return;
        StackTrace here = new(1);
        if (!_states.TryGetValue(array, out State? state))
        {
            PoolCheck.Problems.Enqueue($"{typeof(T).Name}[{array.Length}] was never rented:\n{here}");
            return;
        }
        if (Interlocked.CompareExchange(ref state.Returned, here, null) is { } earlier)
        {
            PoolCheck.Problems.Enqueue($"{typeof(T).Name}[{array.Length}] returned twice:\n{here}first by:\n{earlier}");
            return;
        }
        Poison(array);
        lock (_quarantine)
        {
            _quarantine.Enqueue((array, here));
            _kept += array.Length;
        }
        Shrink(Kept);
    }

    private void Shrink(long limit)
    {
        while (true)
        {
            (T[] Array, StackTrace Returned) oldest;
            lock (_quarantine)
            {
                if (_kept <= limit || !_quarantine.TryDequeue(out oldest)) return;
                _kept -= oldest.Array.Length;
            }
            if (!IsPoisoned(oldest.Array))
                PoolCheck.Problems.Enqueue($"{typeof(T).Name}[{oldest.Array.Length}] written to after its return:\n{oldest.Returned}");
        }
    }

    private static void Poison(T[] array)
    {
        switch ((object)array)
        {
            case float[] a: a.AsSpan().Fill(float.NaN); break;
            case double[] a: a.AsSpan().Fill(double.NaN); break;
            // An array of unsigned numbers also matches the signed type of its size, and the other way round.
            case byte[] a: a.AsSpan().Fill(Pattern); break;
            case ushort[] a: a.AsSpan().Fill(Pattern * 0x101); break;
            case uint[] a: a.AsSpan().Fill(Pattern * 0x1010101u); break;
            case ulong[] a: a.AsSpan().Fill(Pattern * 0x101010101010101ul); break;
        }
    }

    private static bool IsPoisoned(T[] array) => (object)array switch
    {
        float[] a => !a.AsSpan().ContainsAnyExcept(float.NaN),
        double[] a => !a.AsSpan().ContainsAnyExcept(double.NaN),
        byte[] a => !a.AsSpan().ContainsAnyExcept(Pattern),
        ushort[] a => !a.AsSpan().ContainsAnyExcept((ushort)(Pattern * 0x101)),
        uint[] a => !a.AsSpan().ContainsAnyExcept(Pattern * 0x1010101u),
        ulong[] a => !a.AsSpan().ContainsAnyExcept(Pattern * 0x101010101010101ul),
        _ => true,
    };
}
