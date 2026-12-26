namespace MagickSharp;

/// <summary>
/// The cancellation token of the work that runs now. The entry points set it from their argument, and it flows to every
/// thread that works for them, so that operators and formats need no parameter for it.
/// </summary>
/// <remarks>
/// Cancelled work throws <see cref="OperationCanceledException"/>. An image that was being changed in place is then left
/// half changed: dispose it.
/// </remarks>
public static class Cancellation
{
    private static readonly AsyncLocal<Scope?> Current = new();

    /// <summary>Scopes in the process. While there are none, a check is one comparison.</summary>
    private static int s_scopes;

    /// <summary>The token to pass on to other libraries; one that never cancels if none was given.</summary>
    public static CancellationToken Token => s_scopes == 0 ? default : Current.Value?.Token ?? default;

    /// <summary>
    /// Makes <paramref name="token"/> apply to everything that is called until the result is disposed, for operators that
    /// are called directly. A token that applies already goes on doing so.
    /// </summary>
    public static IDisposable? Enter(CancellationToken token) => Enter(token, null);

    /// <param name="token">The token.</param>
    /// <param name="onCheck">Called at every check, for tests.</param>
    internal static IDisposable? Enter(CancellationToken token, Action? onCheck)
    {
        if (!token.CanBeCanceled || onCheck is null && Token == token) return null;
        return new Scope(token, onCheck);
    }

    /// <summary>Throws <see cref="OperationCanceledException"/> if cancellation was requested. Cheap enough for every row of an image.</summary>
    public static void Check()
    {
        if (s_scopes != 0) Current.Value?.Check();
    }

    private sealed class Scope : IDisposable
    {
        private readonly Scope? _outer;
        private readonly Action? _onCheck;
        private bool _left;

        public CancellationToken Token { get; }

        public Scope(CancellationToken token, Action? onCheck)
        {
            (Token, _onCheck, _outer) = (token, onCheck, Current.Value);
            Interlocked.Increment(ref s_scopes);
            Current.Value = this;
        }

        public void Check()
        {
            for (Scope? s = this; s is not null; s = s._outer)
            {
                s._onCheck?.Invoke();
                s.Token.ThrowIfCancellationRequested();
            }
        }

        public void Dispose()
        {
            if (_left) return;
            _left = true;
            Current.Value = _outer;
            Interlocked.Decrement(ref s_scopes);
        }
    }
}
