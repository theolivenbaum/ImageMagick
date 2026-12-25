using System.Runtime.ExceptionServices;

namespace MagickSharp;

/// <summary>
/// Row scheduler, the analogue of MagickCore's OpenMP loops. Small jobs run inline so they never pay for threads.
/// </summary>
public static class RowParallel
{
    /// <summary>Samples below which an extra thread is not worth waking.</summary>
    private const long SamplesPerThread = 1 << 17;

    /// <summary>Upper bound on worker threads; initialised from MAGICKSHARP_THREADS, else the processor count.</summary>
    public static int MaxThreads { get; set; } =
        int.TryParse(Environment.GetEnvironmentVariable("MAGICKSHARP_THREADS"), out int n) && n > 0
            ? n : Environment.ProcessorCount;

    /// <summary>Threads worth using for the given amount of work.</summary>
    public static int ThreadCount(int rows, long costPerRow)
    {
        long byWork = rows * Math.Max(costPerRow, 1) / SamplesPerThread + 1;
        return (int)Math.Clamp(Math.Min(byWork, rows), 1, MaxThreads);
    }

    /// <summary>
    /// Runs <paramref name="body"/> for each row. <paramref name="costPerRow"/> is roughly the samples touched per row
    /// times the kernel cost.
    /// </summary>
    public static void For(int rows, long costPerRow, Action<int> body)
        => ForRange(rows, costPerRow, (from, to) =>
        {
            for (int y = from; y < to; y++) body(y);
        });

    /// <summary>
    /// Runs <paramref name="body"/> on row ranges [from, to). Preferred for kernels: scratch buffers can be rented
    /// once per range, and the JIT optimises the inner loop as a whole.
    /// </summary>
    public static void ForRange(int rows, long costPerRow, Action<int, int> body)
    {
        if (rows <= 0) return;
        int threads = ThreadCount(rows, costPerRow);
        if (threads == 1)
        {
            body(0, rows);
            return;
        }
        // Several chunks per thread keeps uneven rows balanced.
        int chunks = Math.Min(rows, threads * 4);
        try
        {
            Parallel.For(0, chunks, new ParallelOptions { MaxDegreeOfParallelism = threads }, i =>
                body((int)((long)rows * i / chunks), (int)((long)rows * (i + 1) / chunks)));
        }
        catch (AggregateException e)
        {
            // Callers see the same kind of exception whatever the number of threads; a bug is not masked by a bad-input error.
            e = e.Flatten();
            ExceptionDispatchInfo.Throw(e.InnerExceptions.FirstOrDefault(x => x is not MagickException) ?? e.InnerExceptions[0]);
        }
    }
}
