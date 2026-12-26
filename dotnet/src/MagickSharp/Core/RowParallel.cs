using System.Runtime.ExceptionServices;

namespace MagickSharp;

/// <summary>
/// Row scheduler, the analogue of MagickCore's OpenMP loops. Small jobs run inline so they never pay for threads.
/// </summary>
public static class RowParallel
{
    /// <summary>Samples below which an extra thread is not worth waking.</summary>
    private const long SamplesPerThread = 1 << 17;

    /// <summary>Samples between two looks at the cancellation token: a few milliseconds of work. Tests change it.</summary>
    internal static long SamplesPerCheck { get; set; } = 1 << 21;

    /// <summary>Upper bound on worker threads; initialised from MAGICKSHARP_THREADS, else the processor count.</summary>
    public static int MaxThreads { get; set; } =
        int.TryParse(Environment.GetEnvironmentVariable("MAGICKSHARP_THREADS"), out int n) && n > 0
            ? n : Environment.ProcessorCount;

    [ThreadStatic] private static bool t_inOrder;

    /// <summary>
    /// Runs an operator whose rows must follow one another on this thread, because they draw from one random sequence.
    /// </summary>
    internal static void InOrder(Action body)
    {
        bool before = t_inOrder;
        t_inOrder = true;
        try { body(); }
        finally { t_inOrder = before; }
    }

    /// <summary>Threads worth using for the given amount of work.</summary>
    public static int ThreadCount(int rows, long costPerRow)
    {
        if (t_inOrder) return 1;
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
            for (int y = from; y < to; y++)
            {
                Cancellation.Check();
                body(y);
            }
        });

    /// <summary>
    /// Runs <paramref name="body"/> on row ranges [from, to). Preferred for kernels: scratch buffers can be rented
    /// once per range, and the JIT optimises the inner loop as a whole.
    /// </summary>
    public static void ForRange(int rows, long costPerRow, Action<int, int> body)
    {
        if (rows <= 0) return;
        int threads = ThreadCount(rows, costPerRow);
        bool cancellable = Cancellation.Token.CanBeCanceled;
        if (cancellable) Cancellation.Check();
        // Several chunks per thread keep uneven rows balanced. Work that can be cancelled is cut finer, to stop soon.
        int chunks = threads == 1 ? 1 : Math.Min(rows, threads * 4);
        if (cancellable && !t_inOrder) chunks = (int)Math.Clamp(rows * Math.Max(costPerRow, 1) / SamplesPerCheck, chunks, rows);
        if (threads == 1)
        {
            if (chunks == 1) body(0, rows);
            else for (int i = 0; i < chunks; i++) Chunk(i);
            return;
        }
        Run(chunks, threads, Chunk);

        void Chunk(int i)
        {
            if (cancellable) Cancellation.Check();
            body((int)((long)rows * i / chunks), (int)((long)rows * (i + 1) / chunks));
        }
    }

    /// <summary>Runs independent jobs on up to <paramref name="threads"/> threads and throws what one of them threw.</summary>
    public static void Run(int count, int threads, Action<int> job)
    {
        try { Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = threads }, job); }
        catch (AggregateException e)
        {
            // Callers see the same kind of exception whatever the number of threads; a bug is not masked by a bad-input error.
            e = e.Flatten();
            ExceptionDispatchInfo.Throw(e.InnerExceptions.FirstOrDefault(static x => x is not (MagickException or OperationCanceledException))
                ?? e.InnerExceptions.FirstOrDefault(static x => x is OperationCanceledException) ?? e.InnerExceptions[0]);
        }
    }
}
