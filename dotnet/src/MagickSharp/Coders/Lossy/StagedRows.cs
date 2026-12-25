using System.Runtime.ExceptionServices;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// Runs stages that each process rows in order, a stage staying behind the one before it. Each stage has its own thread
/// if there are threads to spare.
/// </summary>
internal static class StagedRows
{
    /// <param name="rows">Number of rows.</param>
    /// <param name="ring">How far the first stage may run ahead of the second one.</param>
    /// <param name="parallel">False runs all stages on this thread.</param>
    /// <param name="stages">The stages; each gets the row number.</param>
    internal static void Run(int rows, int ring, bool parallel, params Action<int>[] stages)
    {
        if (!parallel || rows < 2)
        {
            for (int y = 0; y < rows; y++)
                foreach (Action<int> stage in stages) stage(y);
            return;
        }
        object gate = new();
        int[] done = new int[stages.Length];
        Exception? failure = null;
        Task[] tasks = new Task[stages.Length - 1];
        for (int i = 1; i < stages.Length; i++)
        {
            int stage = i;
            tasks[i - 1] = Task.Run(() => Work(stage));
        }
        Work(0);
        Task.WaitAll(tasks);
        if (failure != null) ExceptionDispatchInfo.Throw(failure);

        void Work(int stage)
        {
            try
            {
                for (int y = 0; y < rows; y++)
                {
                    lock (gate)
                    {
                        while (failure == null && (stage == 0 ? y - done[1] >= ring : done[stage - 1] <= y)) Monitor.Wait(gate);
                        if (failure != null) return;
                    }
                    stages[stage](y);
                    lock (gate)
                    {
                        done[stage] = y + 1;
                        Monitor.PulseAll(gate);
                    }
                }
            }
            catch (Exception e)
            {
                lock (gate)
                {
                    failure ??= e;
                    Monitor.PulseAll(gate);
                }
            }
        }
    }
}
