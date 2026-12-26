using System.Runtime.InteropServices;

namespace MagickSharp.Tool;

/// <summary>
/// Ctrl+C and termination: the work is cancelled, so that no file is left cut off, and then the signal ends the process as
/// it would have without this. A shell therefore sees that the program was interrupted, and stops its script.
/// </summary>
internal sealed class Interruption : IDisposable
{
    /// <summary>How long the work may take to stop before the process ends anyway.</summary>
    private const int GraceMs = 2000;
    private const int Interrupted = 128 + 2;

    private readonly CancellationTokenSource _source = new();
    private readonly ManualResetEventSlim _stopped = new();
    private readonly PosixSignalRegistration _interrupt, _terminate;

    public CancellationToken Token => _source.Token;

    public Interruption()
    {
        _interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        _terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
    }

    /// <summary>The runtime does what is usual for the signal when this returns.</summary>
    private void Stop(PosixSignalContext context)
    {
        _source.Cancel();
        _stopped.Wait(GraceMs);
    }

    /// <summary>Called when the work has stopped: lets the signal end the process. Returns the exit code in case it does not.</summary>
    public int Finish()
    {
        _stopped.Set();
        Thread.Sleep(GraceMs);
        return Interrupted;
    }

    public void Dispose()
    {
        // A signal that comes at the end does not have to wait.
        _stopped.Set();
        _interrupt.Dispose();
        _terminate.Dispose();
    }
}
