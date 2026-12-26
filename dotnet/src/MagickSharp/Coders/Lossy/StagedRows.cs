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
            {
                Cancellation.Check();
                foreach (Action<int> stage in stages) stage(y);
            }
            return;
        }
        object gate = new();
        int[] done = new int[stages.Length];
        bool[] busy = new bool[stages.Length];
        Exception? failure = null;
        // A helper may start late or never when the thread pool is busy. Nobody waits for one that has not started: whoever is
        // here does what is next, and only waits for a stage that another thread is working on.
        for (int i = 1; i < stages.Length; i++)
        {
            int stage = i;
            ThreadPool.QueueUserWorkItem(_ => Work(stage));
        }
        Work(0);
        if (failure != null) ExceptionDispatchInfo.Throw(failure);

        void Work(int preferred)
        {
            while (true)
            {
                int stage;
                lock (gate)
                {
                    while ((stage = Next(preferred)) < 0)
                    {
                        if (!busy.Contains(true) && (failure != null || done[^1] == rows)) return;
                        Monitor.Wait(gate);
                    }
                    busy[stage] = true;
                }
                Exception? problem = null;
                try
                {
                    Cancellation.Check();
                    stages[stage](done[stage]);
                }
                catch (Exception e) { problem = e; }
                lock (gate)
                {
                    failure ??= problem;
                    done[stage]++;
                    busy[stage] = false;
                    Monitor.PulseAll(gate);
                }
            }
        }

        // The stage to go on with, or -1 if there is nothing to do now.
        int Next(int preferred)
        {
            if (failure != null) return -1;
            for (int i = 0; i < stages.Length; i++)
            {
                int stage = (preferred + i) % stages.Length, y = done[stage];
                if (y < rows && !busy[stage] && (stage == 0 ? y - done[1] < ring : done[stage - 1] > y)) return stage;
            }
            return -1;
        }
    }
}
