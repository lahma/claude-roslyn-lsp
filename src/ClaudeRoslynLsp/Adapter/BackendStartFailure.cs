namespace ClaudeRoslynLsp.Adapter;

/// <summary>
/// Tells a backend start that was cancelled from one that failed, for both owners of a Roslyn.
/// </summary>
/// <remarks>
/// <para>
/// Shared for D75's reason: there are two owners — the mediation (<see cref="AdapterSession"/>) and
/// the MCP half's owned engine — and both start a backend in the background, many times over (the
/// first start, a crash's relaunch under D57, a dormant backend's wake under D96). A start that
/// throws is turned into the gate's <c>Failed</c> state with its reason (D51), and a start the owner
/// itself cancelled is not, because nobody is waiting for an answer to it any more.
/// </para>
/// <para>
/// <b>The caller's own token decides, never the exception's.</b> A download that outlives
/// <see cref="HttpClient.Timeout"/> ends as a <see cref="TaskCanceledException"/> whose
/// <see cref="OperationCanceledException.CancellationToken"/> <em>reads cancelled</em> — HttpClient
/// stamps it with its internal linked token — while the caller passed one that never was (C71). Both
/// owners used to let every <see cref="OperationCanceledException"/> through as a cancellation, so a
/// timed-out start escaped into a task nobody observed: the gate stayed <c>Starting</c>, the MCP tools
/// answered <c>loading</c> until the readiness budget ran out, and nothing ever said why.
/// </para>
/// </remarks>
internal static class BackendStartFailure
{
    /// <summary>
    /// Whether <paramref name="exception"/> is the caller's own cancellation rather than a failure.
    /// </summary>
    /// <param name="exception">What the start threw.</param>
    /// <param name="cancellationToken">The token the caller started it with.</param>
    /// <returns>
    /// True only for an <see cref="OperationCanceledException"/> while that token is cancelled. Any
    /// other exception is a failure whatever the token says, as it always was: a backend that broke
    /// while its session was being torn down still broke.
    /// </returns>
    internal static bool IsCancellation(Exception exception, CancellationToken cancellationToken) =>
        exception is OperationCanceledException && cancellationToken.IsCancellationRequested;

    /// <summary>What a failed start says about itself, inside the owner's own sentence.</summary>
    /// <remarks>
    /// A cancellation nobody asked for is named for what it is, because its own message is the
    /// runtime's "The operation was canceled.", which read in a failure report sends the reader
    /// looking for whoever cancelled. A timeout is the one such cancellation with a known cause: its
    /// inner exception is a <see cref="TimeoutException"/>, as HttpClient's is (C71).
    /// </remarks>
    /// <param name="exception">What the start threw.</param>
    internal static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            OperationCanceledException { InnerException: TimeoutException } =>
                $"the download or the start timed out: {exception.Message}",
            OperationCanceledException =>
                $"the download or the start was cancelled, though nothing here asked for that: {exception.Message}",
            _ => exception.Message,
        };
    }
}
