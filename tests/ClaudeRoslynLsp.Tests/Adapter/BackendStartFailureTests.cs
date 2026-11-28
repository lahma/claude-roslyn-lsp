using ClaudeRoslynLsp.Adapter;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Adapter;

/// <summary>
/// The one rule both owners of a Roslyn apply to a start that threw: a cancellation is the caller's
/// only when the caller's own token says so (C71).
/// </summary>
public class BackendStartFailureTests
{
    private static CancellationToken Ct => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// The exception a real HttpClient throws when its timeout fires: the shape C71 records, and a
    /// failure — not a cancellation — for a caller that never cancelled.
    /// </summary>
    /// <remarks>
    /// Taken from the runtime rather than constructed, so that a .NET that changes the shape fails
    /// here, in the test that says what the shape was, instead of quietly re-opening the bug.
    /// </remarks>
    [Test]
    public async Task AFiredHttpClientTimeoutIsAFailureThatIsNamedAsATimeout()
    {
        using var handler = new NeverAnsweringHandler();
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(200) };

        var exception = await CatchAsync(() => client.GetAsync(new Uri("http://localhost/never"), CancellationToken.None));

        var cancellation = exception as OperationCanceledException;

        Assert.That(cancellation, Is.InstanceOf<TaskCanceledException>());
        Assert.That(cancellation!.InnerException, Is.InstanceOf<TimeoutException>());

        // The trap: the exception's own token reads cancelled, though the caller's never was.
        Assert.That(cancellation.CancellationToken.IsCancellationRequested, Is.True);

        Assert.That(BackendStartFailure.IsCancellation(cancellation, CancellationToken.None), Is.False);
        Assert.That(BackendStartFailure.Describe(cancellation), Does.StartWith("the download or the start timed out: ").Using(StringComparison.Ordinal));
        Assert.That(BackendStartFailure.Describe(cancellation), Contains.Substring("HttpClient.Timeout").Using(StringComparison.Ordinal));
    }

    /// <summary>The caller cancelled, and that is all a cancellation stamped with its token is.</summary>
    [Test]
    public void ACancellationOfTheCallersOwnTokenIsACancellation()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        Assert.That(
            BackendStartFailure.IsCancellation(new OperationCanceledException(caller.Token), caller.Token),
            Is.True);

        // Whatever it carries: a caller that cancelled is not owed a failure report.
        Assert.That(
            BackendStartFailure.IsCancellation(
                new TaskCanceledException("gone", new TimeoutException(), caller.Token),
                caller.Token),
            Is.True);
    }

    /// <summary>
    /// A cancellation nobody asked for is a failure, and says so rather than repeating the runtime's
    /// bare "The operation was canceled.".
    /// </summary>
    [Test]
    public void ACancellationTheCallerDidNotAskForIsAFailure()
    {
        var exception = new OperationCanceledException();

        Assert.That(BackendStartFailure.IsCancellation(exception, CancellationToken.None), Is.False);
        Assert.That(BackendStartFailure.Describe(exception), Contains.Substring("cancelled").Using(StringComparison.Ordinal));
        Assert.That(BackendStartFailure.Describe(exception).Contains("timed out", StringComparison.Ordinal), Is.False);
    }

    /// <summary>
    /// Anything that is not a cancellation is a failure even while the caller is cancelling, as it
    /// always was, and keeps its own message.
    /// </summary>
    [Test]
    public void AnythingElseIsAFailureWhateverTheToken()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        var exception = new IOException("the pipe broke");

        Assert.That(BackendStartFailure.IsCancellation(exception, caller.Token), Is.False);
        Assert.That(BackendStartFailure.Describe(exception), Is.EqualTo("the pipe broke"));
    }

    private static async Task<Exception?> CatchAsync(Func<Task> action)
    {
        try
        {
            await action().WaitAsync(TimeSpan.FromSeconds(30), Ct).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException exception) when (!Ct.IsCancellationRequested)
        {
            return exception;
        }
    }

    /// <summary>A server that accepts the request and never answers it.</summary>
    private sealed class NeverAnsweringHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("An infinite delay ended without being cancelled.");
        }
    }
}
