using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Every case file, validated pixel by pixel against the original ImageMagick.</summary>
public class ReferenceTests
{
    public static TheoryData<string> Areas() => [.. TestCase.Areas()];

    [Theory]
    [MemberData(nameof(Areas))]
    public void MatchesOriginal(string area)
    {
        List<CaseResult> results = Validator.Run(TestCase.Load(area));
        Assert.NotEmpty(results);
        string failures = string.Join('\n', results.Where(r => !r.Passed).Select(r => $"{r.Case.Name}: {r.Detail}"));
        Assert.True(failures.Length == 0, failures);
    }
}
