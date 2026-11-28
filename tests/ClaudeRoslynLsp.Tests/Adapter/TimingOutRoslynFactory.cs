using ClaudeRoslynLsp.Adapter;

namespace ClaudeRoslynLsp.Tests.Adapter;

/// <summary>
/// A backend whose start ends the way a download that outlived <see cref="HttpClient.Timeout"/> ends:
/// as a cancellation nobody asked for.
/// </summary>
/// <remarks>
/// Shaped as HttpClient shapes it (C71) — a <see cref="TaskCanceledException"/> carrying its message,
/// a <see cref="TimeoutException"/> inside, and a token of its own that reads cancelled — while the
/// caller's token never is. That last detail is the one a filter on the exception's own token gets
/// wrong, so the fake reproduces it rather than throwing a plain cancellation.
/// </remarks>
internal sealed class TimingOutRoslynFactory : IRoslynConnectionFactory
{
    /// <summary>HttpClient's own sentence for a fired timeout, at the downloader's twenty minutes.</summary>
    internal const string TimeoutMessage =
        "The request was canceled due to the configured HttpClient.Timeout of 1200 seconds elapsing.";

    private int _attempts;

    /// <summary>How many starts have been asked for.</summary>
    internal int Attempts => Volatile.Read(ref _attempts);

    /// <inheritdoc />
    public string Description => "a backend whose download times out";

    /// <inheritdoc />
    public async Task<RoslynConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _attempts);

        // Asynchronously, as the real chain throws it: from inside an awaited download.
        await Task.Yield();

        throw new TaskCanceledException(
            TimeoutMessage,
            new TimeoutException("The operation was canceled."),
            new CancellationToken(canceled: true));
    }
}
