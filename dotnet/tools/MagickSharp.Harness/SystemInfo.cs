using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Harness;

/// <summary>
/// CPU and memory metadata plus short synthetic probes. Printed before every benchmark so results from a different or
/// throttled VM are recognisable.
/// </summary>
public static class SystemInfo
{
    public static void Print(TextWriter o)
    {
        o.WriteLine($"machine    {CpuName()} | {Environment.ProcessorCount} logical CPUs | {MemoryGigabytes():0.0} GB RAM | {RuntimeInformation.OSDescription.Trim()}");
        o.WriteLine($"caches     {Caches()}");
        o.WriteLine($"runtime    {RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture} | server GC {GCSettings.IsServerGC} | load {LoadAverage()}");
        o.WriteLine($"simd       Vector<float>={Vector<float>.Count} 128={Vector128.IsHardwareAccelerated} 256={Vector256.IsHardwareAccelerated} 512={Vector512.IsHardwareAccelerated} "
            + $"avx2={Avx2.IsSupported} fma={Fma.IsSupported} avx512f={Avx512F.IsSupported} avx512vbmi={Avx512Vbmi.IsSupported}");
        float[] small = new float[4096];
        float[] source = ArrayPool<float>.Shared.Rent(32 << 20), target = ArrayPool<float>.Shared.Rent(32 << 20);
        source.AsSpan().Fill(1); target.AsSpan().Fill(2);
        const int n = 32 << 20;
        int cpus = Environment.ProcessorCount;
        Action scalarBody = () => ScalarMultiplyAdd(small), simdBody = () => VectorMultiplyAdd(small), integerBody = IntegerLoop;
        Action copyBody = () => source.AsSpan(0, n).CopyTo(target), readBody = () => VectorSum(source.AsSpan(0, n));
        Action parallelBody = () => Parallel.For(0, cpus, i =>
        {
            int from = (int)((long)n * i / cpus), to = (int)((long)n * (i + 1) / cpus);
            source.AsSpan(from, to - from).CopyTo(target.AsSpan(from));
        });
        WarmUp.Run([scalarBody, simdBody, integerBody, () => VectorSum(small), copyBody, parallelBody], 10);
        double scalar = Best(scalarBody, small.Length * 2.0, 200), simd = Best(simdBody, small.Length * 2.0, 200);
        double integer = Best(integerBody, 100_000, 20);
        double copy = Best(copyBody, n * 4.0, 1), read = Best(readBody, n * 4.0, 1), parallel = Best(parallelBody, n * 4.0, 1);
        ArrayPool<float>.Shared.Return(source);
        ArrayPool<float>.Shared.Return(target);
        o.WriteLine($"synthetic  scalar {scalar:0.00} GFLOP/s | simd {simd:0.0} GFLOP/s | integer {integer:0.00} Gop/s | copy {copy:0.0} GB/s | read {read:0.0} GB/s | copy x{cpus} {parallel:0.0} GB/s");
    }

    /// <summary>Best throughput of five rounds, in units per nanosecond.</summary>
    private static double Best(Action body, double units, int repeats)
    {
        double best = double.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < repeats; i++) body();
            best = Math.Min(best, Stopwatch.GetElapsedTime(start).TotalNanoseconds / repeats);
        }
        return units / best;
    }

    private static void ScalarMultiplyAdd(float[] a)
    {
        for (int i = 0; i < a.Length; i++) a[i] = a[i] * 0.999f + 0.5f;
    }

    private static void VectorMultiplyAdd(float[] a)
    {
        Vector<float> m = new(0.999f), k = new(0.5f);
        for (Span<float> s = a; s.Length >= Vector<float>.Count; s = s[Vector<float>.Count..])
            (new Vector<float>(s) * m + k).CopyTo(s);
    }

    private static float VectorSum(ReadOnlySpan<float> a)
    {
        Vector<float> s = default;
        for (; a.Length >= Vector<float>.Count; a = a[Vector<float>.Count..]) s += new Vector<float>(a);
        return Vector.Sum(s);
    }

    private static uint s_sink;

    private static void IntegerLoop()
    {
        uint x = 1;
        for (int i = 0; i < 100_000; i++) x = x * 1664525 + 1013904223;
        s_sink = x;
    }

    private static string CpuName() => ProcValue("/proc/cpuinfo", "model name") ?? RuntimeInformation.ProcessArchitecture.ToString();

    private static double MemoryGigabytes()
        => ProcValue("/proc/meminfo", "MemTotal") is { } kb ? OptionParser.Number(kb) / (1 << 20)
            : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (double)(1 << 30);

    private static string LoadAverage()
        => File.Exists("/proc/loadavg") ? string.Join(' ', File.ReadAllText("/proc/loadavg").Split(' ').Take(3)) : "?";

    private static string Caches()
    {
        const string root = "/sys/devices/system/cpu/cpu0/cache";
        if (!Directory.Exists(root)) return "?";
        return string.Join(" ", Directory.GetDirectories(root, "index*").Order().Select(d =>
            $"L{Read(d, "level")}{Read(d, "type")[..1].ToLowerInvariant()}={Read(d, "size")}"));
        static string Read(string d, string f) => File.ReadAllText(Path.Combine(d, f)).Trim();
    }

    private static string? ProcValue(string file, string key) => !File.Exists(file) ? null
        : File.ReadLines(file).FirstOrDefault(l => l.StartsWith(key, StringComparison.Ordinal))?.Split(':', 2)[1].Trim();
}
