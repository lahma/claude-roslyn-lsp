using ClaudeRoslynLsp.Adapter;

namespace ClaudeRoslynLsp.Tests.Adapter;

/// <summary>A backend whose start never finishes until the test ends it as its caller cancelling.</summary>
/// <remarks>
/// <para>
/// What a real caller cancellation looks like from the owner's side: the token it passed is
/// cancelled, and the start ends with a cancellation stamped with that token. The tests that use it
/// prove such a start is still left alone — not reported as a failure — after the timeout fix.
/// </para>
/// <para>
/// The start is a <see cref="TaskCompletionSource{TResult}"/> created <em>without</em>
/// <see cref="TaskCreationOptions.RunContinuationsAsynchronously"/>, on purpose: ending it runs the
/// owner's handling of the outcome inline, so when <see cref="EndWithTheCallersCancellation"/>
/// returns that handling is over, and an assertion after it is not racing it.
/// </para>
/// </remarks>
internal sealed class NeverStartingRoslynFactory : IRoslynConnectionFactory
{
    private readonly TaskCompletionSource<RoslynConnection> _start = new();
    private readonly TaskCompletionSource _called = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private CancellationToken _token;

    /// <summary>Completes once a start has been asked for.</summary>
    internal Task Called => _called.Task;

    /// <inheritdoc />
    public string Description => "a backend that is still downloading";

    /// <inheritdoc />
    public Task<RoslynConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        _token = cancellationToken;
        _called.TrySetResult();

        return _start.Task;
    }

    /// <summary>
    /// Ends the start as a download ends when its caller cancels it: with the caller's own token, once
    /// that token has been cancelled.
    /// </summary>
    internal void EndWithTheCallersCancellation()
    {
        if (!_token.IsCancellationRequested)
        {
            throw new InvalidOperationException("The caller has not cancelled the start it was given.");
        }

        _start.TrySetCanceled(_token);
    }
}
