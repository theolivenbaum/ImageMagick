using Xunit;

[assembly: AssemblyFixture(typeof(MagickSharp.Tests.PoolCheckFixture))]

namespace MagickSharp.Tests;

public class PoolCheckTests
{
    [Fact]
    public void SharedPoolIsTheRuntimesUnlessChecking()
        => Assert.Equal(PoolCheck.Enabled, !ReferenceEquals(ArrayPool<float>.Shared, System.Buffers.ArrayPool<float>.Shared));

    [Fact]
    public void RentedAndReturnedBuffersArePoisoned()
    {
        CheckedPool<float> floats = new();
        float[] a = floats.Rent(100);
        Assert.All(a, static v => Assert.True(float.IsNaN(v)));
        a.AsSpan().Clear();
        floats.Return(a);
        Assert.All(a, static v => Assert.True(float.IsNaN(v)));
        // Unlike a signed array, which is an unsigned one to the runtime only.
        Assert.DoesNotContain(0, new CheckedPool<int>().Rent(20));
        Assert.DoesNotContain((short)0, new CheckedPool<short>().Rent(20));
        Assert.DoesNotContain(0.0, new CheckedPool<double>().Rent(20));
    }

    [Fact]
    public void MisuseIsReported()
    {
        CheckedPool<sbyte> pool = new();
        sbyte[] twice = pool.Rent(33), late = pool.Rent(77);
        pool.Return(twice);
        pool.Return(twice);
        pool.Return(new sbyte[55]);
        pool.Return(late);
        late[3] = 1;
        // Tests run side by side, so other problems may be in the list; those are not lost.
        string[] all = PoolCheck.Collect(), own = [.. all.Where(static p => p.StartsWith("SByte[", StringComparison.Ordinal))];
        foreach (string p in all.Except(own)) PoolCheck.Problems.Enqueue(p);
        Assert.Equal(["SByte[128] written", "SByte[55] was", "SByte[64] returned"],
            own.Select(static p => string.Join(' ', p.Split(' ')[..2])).Order(StringComparer.Ordinal));
    }
}

/// <summary>With MAGICKSHARP_CHECK_POOLS=1, fails the run if any test misused a pool.</summary>
public sealed class PoolCheckFixture : IDisposable
{
    public void Dispose()
    {
        if (!PoolCheck.Enabled) return;
        string[] problems = PoolCheck.Collect();
        if (problems.Length > 0) throw new InvalidOperationException($"{problems.Length} pool problems:\n{string.Join('\n', problems.Distinct())}");
    }
}
