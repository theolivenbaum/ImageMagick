using MagickSharp.Operators;
using Xunit;

namespace MagickSharp.Tests;

public class RandomTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(99_999)]
    [InlineData(1_048_577)]
    public void SkippingEqualsTakingValues(int count)
    {
        FilterRandom skipped = FilterRandom.FromSeed("42"), taken = skipped.Clone(), filled = skipped.Clone();
        skipped.Skip(count);
        for (int i = 0; i < count; i++) taken.Next();
        filled.Next(new double[count]);
        double expected = taken.Next();
        Assert.Equal(expected, skipped.Next());
        Assert.Equal(expected, filled.Next());
    }
}
