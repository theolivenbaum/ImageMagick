using System.Diagnostics;

namespace MagickSharp.Harness;

/// <summary>
/// Brings code to its final JIT tier before timing. Measured on .NET 11: the runtime starts counting calls only after a
/// 100 ms lull, promotes at 30 calls, compiles in the background and, with PGO, goes through an instrumented tier; a
/// small vector loop needed six rounds of 35 calls plus a pause to go from 1.5 to its final ~20 GFLOP/s.
/// Bodies are interleaved so that the pauses are shared by all of them.
/// </summary>
public static class WarmUp
{
    private const int Rounds = 9;
    private const int CallsPerRound = 35;
    private const int PauseMs = 120;

    /// <param name="roundLimitMs">Per body and round; slow bodies are promoted through their inner calls and OSR.</param>
    public static void Run(IReadOnlyList<Action> bodies, double roundLimitMs = 60)
    {
        for (int round = 0; round < Rounds; round++)
        {
            foreach (Action body in bodies)
            {
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < CallsPerRound; i++)
                {
                    body();
                    if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > roundLimitMs) break;
                }
            }
            Thread.Sleep(PauseMs);
        }
    }
}
