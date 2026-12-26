using System.Diagnostics;
using System.Globalization;
using MagickSharp.Coders;

namespace MagickSharp.Harness;

public readonly record struct BenchmarkResult(TestCase Case, double OursMs, double ReferenceMs, long AllocatedBytes, string? Error)
{
    public double Ratio => OursMs / ReferenceMs;
}

/// <summary>
/// Times the same cases in both implementations: prepare everything, warm all bodies up together, then measure one body
/// at a time, never in parallel.
/// </summary>
public sealed class Benchmarker(Oracle oracle, double budgetMs) : IDisposable
{
    private readonly Dictionary<string, List<Image>> _inputs = [];
    private readonly string _directory = Directory.CreateTempSubdirectory("msharp-bench-").FullName;

    /// <summary>Yields a result per case, in order.</summary>
    public IEnumerable<BenchmarkResult> Run(IEnumerable<TestCase> cases)
    {
        List<(TestCase Case, Action? Body, string? Error)> prepared = [];
        foreach (TestCase c in cases)
        {
            try
            {
                Action body = Prepare(c);
                body();
                prepared.Add((c, body, null));
            }
            catch (Exception e) { prepared.Add((c, null, $"{e.GetType().Name}: {e.Message}")); }
        }
        WarmUp.Run([.. prepared.Where(p => p.Body is not null).Select(p => p.Body!)]);
        foreach ((TestCase c, Action? body, string? error) in prepared)
        {
            if (body is null) { yield return new(c, double.NaN, double.NaN, 0, error); continue; }
            BenchmarkResult r;
            try
            {
                (double ms, long bytes) = Measure(body);
                r = new(c, ms, Reference(c), bytes, null);
            }
            catch (Exception e) { r = new(c, double.NaN, double.NaN, 0, $"{e.GetType().Name}: {e.Message}"); }
            yield return r;
        }
    }

    /// <summary>
    /// Cancels every case at several moments. Reports how long the work went on, and anything but a cancellation that came out.
    /// </summary>
    public IEnumerable<(TestCase Case, double Ms, double LatencyMs, string? Error)> Cancel(IEnumerable<TestCase> cases, int moments)
    {
        foreach (TestCase c in cases)
        {
            double usual = double.NaN, worst = 0;
            string? error = null;
            try
            {
                Action body = Prepare(c);
                body();
                body();
                long t = Stopwatch.GetTimestamp();
                body();
                usual = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                for (int i = 0; i < moments; i++)
                {
                    using CancellationTokenSource source = new();
                    long cancelled = 0;
                    TimeSpan delay = TimeSpan.FromMilliseconds(usual * (i + 0.5) / moments);
                    long start = Stopwatch.GetTimestamp();
                    Thread canceller = new(() =>
                    {
                        if (delay.TotalMilliseconds > 3) Thread.Sleep(delay - TimeSpan.FromMilliseconds(2));
                        while (Stopwatch.GetElapsedTime(start) < delay) Thread.SpinWait(20);
                        Volatile.Write(ref cancelled, Stopwatch.GetTimestamp());
                        source.Cancel();
                    }) { Priority = ThreadPriority.Highest };
                    canceller.Start();
                    try { using (Cancellation.Enter(source.Token)) body(); }
                    catch (OperationCanceledException e) when (e.CancellationToken == source.Token) { }
                    long end = Stopwatch.GetTimestamp();
                    canceller.Join();
                    if (end > cancelled) worst = Math.Max(worst, Stopwatch.GetElapsedTime(cancelled, end).TotalMilliseconds);
                }
            }
            catch (Exception e) { error = $"{e.GetType().Name}: {e.Message} {e.StackTrace?.Split('\n')[0].Trim()}"; }
            yield return (c, usual, worst, error);
        }
    }

    /// <summary>Cancels every case at chosen checks, on small inputs. Returns what came out other than a cancellation.</summary>
    public IEnumerable<(TestCase Case, int Checks, string? Error)> Sweep(IEnumerable<TestCase> cases, int moments)
    {
        foreach (TestCase c in cases)
        {
            int checks = 0;
            string? error = null;
            try
            {
                Action body = Prepare(c);
                // Some files that are written cannot be read back.
                try { body(); }
                catch (MagickException) { continue; }
                using (CancellationTokenSource never = new())
                using (Cancellation.Enter(never.Token, () => Interlocked.Increment(ref checks))) body();
                for (int i = 0; i < Math.Min(moments, checks); i++)
                {
                    int left = (int)((long)checks * i / Math.Min(moments, checks)) + 1;
                    using CancellationTokenSource source = new();
                    try
                    {
                        using (Cancellation.Enter(source.Token, () => { if (Interlocked.Decrement(ref left) == 0) source.Cancel(); })) body();
                        // With several threads the number of checks may vary.
                        if (Volatile.Read(ref left) <= 0) error = $"finished although cancelled at check {i}";
                    }
                    catch (OperationCanceledException e) when (e.CancellationToken == source.Token) { }
                }
            }
            catch (Exception e) { error = $"{e.GetType().Name}: {e.Message} {e.StackTrace?.Split('\n')[0].Trim()}"; }
            yield return (c, checks, error);
        }
    }

    private List<Image> Input(string spec)
    {
        if (!_inputs.TryGetValue(spec, out List<Image>? images)) _inputs.Add(spec, images = TestImages.Load(spec));
        return images;
    }

    private string EncodedFile(TestCase c)
    {
        if (c.Kind == "file") return Path.Combine(Paths.Repository, c.Input);
        string directory = Path.Combine(_directory, c.Name);
        string file = Path.Combine(directory, "reference." + c.Arguments[0].ToLowerInvariant());
        if (File.Exists(file)) return file;
        Directory.CreateDirectory(directory);
        return Validator.EncodeWithOracle(c, oracle, directory, c.BenchmarkInput);
    }

    private Action Prepare(TestCase c)
    {
        switch (c.Kind)
        {
            case "op":
            {
                List<Image> images = Input(c.BenchmarkInput);
                // Clones are copy-on-write, exactly as in the oracle.
                return () =>
                {
                    foreach (Image i in CommandLine.Apply(images.Select(i => i.Clone()), c.Arguments)) i.Dispose();
                };
            }
            case "raw":
            {
                string[] tokens = Validator.RawTokens(c, EncodedFile(c), c.BenchmarkInput);
                List<Image> images = Input(Validator.RawPlaceholder);
                return () =>
                {
                    foreach (Image i in CommandLine.Apply(images.Select(i => i.Clone()), tokens)) i.Dispose();
                };
            }
            case "copy":
            {
                string[] tokens = Validator.CopyTokens(c, EncodedFile(c), c.BenchmarkInput, CopyTarget("ours"));
                List<Image> images = Input(Validator.RawPlaceholder);
                return () =>
                {
                    foreach (Image i in CommandLine.Apply(images.Select(i => i.Clone()), tokens)) i.Dispose();
                };
            }
            case "file" when Validator.HasOptions(c):
            {
                string[] tokens = Validator.FileTokens(c, Path.Combine(Paths.Repository, c.Input));
                List<Image> images = Input(Validator.RawPlaceholder);
                return () =>
                {
                    foreach (Image i in CommandLine.Apply(images.Select(i => i.Clone()), tokens)) i.Dispose();
                };
            }
            case "read" or "file":
            {
                byte[] data = File.ReadAllBytes(EncodedFile(c));
                string? format = c.Kind == "read" ? c.Arguments[0] : ImageFile.Sniff(data) is null ? Path.GetExtension(c.Input)[1..] : null;
                return () =>
                {
                    foreach (Image i in ImageFile.Read(data, format)) i.Dispose();
                };
            }
            case "write":
            {
                MagickSettings settings = new();
                List<Image> images = CommandLine.Apply(Input(c.BenchmarkInput).Select(i => i.Clone()), c.Arguments.AsSpan(1), settings);
                return () =>
                {
                    using PooledBufferWriter w = new();
                    ImageFile.Write(images, w, c.Arguments[0], settings);
                };
            }
            default: throw new FormatException($"unknown case kind '{c.Kind}'");
        }
    }

    /// <summary>The file that "copy" cases write again and again.</summary>
    private string CopyTarget(string side) => Path.Combine(_directory, "copy-" + side);

    private double Reference(TestCase c)
    {
        string budget = budgetMs.ToString(CultureInfo.InvariantCulture);
        string[] answer = c.Kind switch
        {
            "op" => oracle.Send(["bench", TestImages.Materialize(c.BenchmarkInput), budget, .. c.Arguments]),
            "raw" => oracle.Send(["bench", TestImages.Materialize(Validator.RawPlaceholder), budget,
                .. Validator.RawTokens(c, EncodedFile(c), c.BenchmarkInput)]),
            "copy" => oracle.Send(["bench", TestImages.Materialize(Validator.RawPlaceholder), budget,
                .. Validator.CopyTokens(c, EncodedFile(c), c.BenchmarkInput, CopyTarget("theirs"))]),
            "file" when Validator.HasOptions(c) => oracle.Send(["bench", TestImages.Materialize(Validator.RawPlaceholder), budget,
                .. Validator.FileTokens(c, Path.Combine(Paths.Repository, c.Input))]),
            "write" => oracle.Send(["benchwrite", TestImages.Materialize(c.BenchmarkInput), c.Arguments[0], budget, .. c.Arguments[1..]]),
            _ => BenchRead(c, budget),
        };
        return double.Parse(answer[0], CultureInfo.InvariantCulture);
    }

    /// <summary>Decodes from memory by magic number, or by name where the format has none.</summary>
    private string[] BenchRead(TestCase c, string budget)
    {
        try { return oracle.Send("benchread", EncodedFile(c), budget); }
        catch (InvalidOperationException) when (c.Kind == "read") { return oracle.Send("benchread", EncodedFile(c), budget, c.Arguments[0]); }
    }

    private (double Ms, long Bytes) Measure(Action body)
    {
        body();
        GC.Collect();
        List<double> samples = [];
        long before = GC.GetTotalAllocatedBytes(precise: true);
        double total = 0;
        while (samples.Count < 3 || total < budgetMs)
        {
            long t = Stopwatch.GetTimestamp();
            body();
            double ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            samples.Add(ms);
            total += ms;
        }
        long bytes = (GC.GetTotalAllocatedBytes(precise: true) - before) / samples.Count;
        samples.Sort();
        return (samples[samples.Count / 2], bytes);
    }

    public void Dispose()
    {
        foreach (List<Image> images in _inputs.Values) foreach (Image i in images) i.Dispose();
        Directory.Delete(_directory, recursive: true);
    }
}
