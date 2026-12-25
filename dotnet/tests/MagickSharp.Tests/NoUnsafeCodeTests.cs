using System.Text.RegularExpressions;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>
/// Backstop for the compiler settings in Directory.Build.props: catches someone relaxing them, the escape hatches they do
/// not cover (GCHandle, native memory), and native interop.
/// </summary>
public partial class NoUnsafeCodeTests
{
    [GeneratedRegex(@"\bunsafe\b\s*(\{|class|struct|static|void|partial|ref|public|private|internal)|\bUnsafe\.|MemoryMarshal\.(GetReference|GetArrayDataReference|CreateSpan|CreateReadOnlySpan)|\b(Load|Store)(Aligned\w*|NonTemporal|Unsafe|Vector\d+)?\s*\(\s*(ref\b|in\b|&)|\bDllImport|\bLibraryImport|GCHandle|\bAllocHGlobal|NativeMemory|AllowUnsafeBlocks>true|\bsafe extern")]
    private static partial Regex Forbidden { get; }

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex XmlComment { get; }

    [Fact]
    public void CompilerEnforcementIsOn()
    {
        string props = File.ReadAllText(Path.Combine(Paths.Root, "Directory.Build.props"));
        Assert.Contains("<AllowUnsafeBlocks>false</AllowUnsafeBlocks>", props);
        Assert.Contains("updated-memory-safety-rules</Features>", props);
    }

    [Fact]
    public void SourcesUseNoUnsafeConstructs()
    {
        var hits = Directory.EnumerateFiles(Paths.Root, "*.*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f) is ".cs" or ".csproj" or ".props")
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "obj" or "bin" or "artifacts"))
            .Where(f => Path.GetFileName(f) != "NoUnsafeCodeTests.cs")
            // Blank out XML comments, keeping line numbers.
            .SelectMany(f => XmlComment.Replace(File.ReadAllText(f), m => new string('\n', m.Value.Count(c => c == '\n')))
                .Split('\n').Select((l, i) => (File: f, Line: i + 1, Text: l)))
            .Where(l => !l.Text.TrimStart().StartsWith("//") && Forbidden.IsMatch(l.Text))
            .Select(l => $"{Path.GetRelativePath(Paths.Root, l.File)}:{l.Line}: {l.Text.Trim()}");
        Assert.Empty(hits);
    }
}
