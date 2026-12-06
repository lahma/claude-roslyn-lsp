using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Protocol;

using Microsoft.Extensions.Logging;

namespace ClaudeRoslynLsp.Testing;

/// <summary>
/// A scripted stand-in for <c>roslyn-language-server</c>, speaking the same framed dialect over any
/// pair of streams.
/// </summary>
/// <remarks>
/// <para>
/// It exists because the mediation cannot be tested against nothing and should not have to be tested
/// against seventy megabytes of Microsoft's server on five release runners. What the adapter does is
/// almost entirely a response to what Roslyn <em>says</em> — a hundred and forty registrations, two
/// configuration requests, a progress stream, a readiness notification arriving seconds after the
/// solution was opened — so a fake that reproduces those, from the wire logs rather than from
/// imagination, exercises every decision the adapter makes.
/// </para>
/// <para>
/// The same class serves three callers: the in-process factory behind <c>lsp --smoke</c>, the hidden
/// <c>fake-roslyn</c> verb that the smoke test launches as a child process, and the mediation tests.
/// One implementation means the thing the tests prove and the thing the smoke test proves are the
/// same thing.
/// </para>
/// <para>
/// Deliberately <b>not</b> a Roslyn simulator. It answers a fixed set of navigation requests with
/// fixtures and everything else with <c>null</c>; it has no semantic model and no opinion about the
/// files it is told about. Anything that needs a real answer needs real Roslyn, which is what WP7's
/// live tests are for.
/// </para>
/// </remarks>
internal sealed partial class FakeRoslynServer
{
    private readonly FakeRoslynScript _script;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly List<string> _received = [];
    private readonly List<string> _rawReceived = [];

    private OutboundQueue? _outbound;
    private bool _projectInitializationSent;
    private bool _projectInitializationRequested;
    private bool _initializeAnswered;

    /// <summary>Creates a server that will run the given script.</summary>
    /// <param name="script">What it answers and what it volunteers.</param>
    /// <param name="logger">Where it reports what it is doing. Never its own output stream.</param>
    /// <param name="time">The clock its scripted delays are measured on.</param>
    internal FakeRoslynServer(FakeRoslynScript script, ILogger logger, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(logger);

        _script = script;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Whether <c>shutdown</c> has been received, which decides what <c>exit</c> means.</summary>
    internal bool ShutdownRequested { get; private set; }

    /// <summary>
    /// Whether this server has reported <c>workspace/projectInitializationComplete</c> yet.
    /// </summary>
    /// <remarks>
    /// The canned answers key on it, because that is what the real server does: navigation issued
    /// before this point comes back empty and successful (C27). A fake that answered correctly from
    /// the first millisecond would let a broken readiness gate pass every test there is.
    /// </remarks>
    internal bool ProjectsLoaded
    {
        get
        {
            lock (_lock)
            {
                return _projectInitializationSent;
            }
        }
    }

    /// <summary>The methods this server has been sent, in order. What the tests assert against.</summary>
    internal IReadOnlyList<string> ReceivedMethods
    {
        get
        {
            lock (_lock)
            {
                return _received.ToArray();
            }
        }
    }

    /// <summary>
    /// Every message this server has been sent, verbatim, including responses.
    /// </summary>
    /// <remarks>
    /// Responses are the interesting half: the adapter answering Roslyn's registrations, its
    /// configuration requests and its unknown methods is behaviour only visible from this side of the
    /// connection, and a test that could not see it would have to take the table's word for it.
    /// </remarks>
    internal IReadOnlyList<string> ReceivedMessages
    {
        get
        {
            lock (_lock)
            {
                return _rawReceived.ToArray();
            }
        }
    }

    /// <summary>
    /// Sends <c>workspace/projectInitializationComplete</c> now, or as soon as <c>initialize</c> has
    /// been answered.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The manual half of the two load modes. A test that asserts "this request was held, and then
    /// answered" has to control the moment in between; a scripted delay would make it a race.
    /// </para>
    /// <para>
    /// A call that arrives before this server has answered <c>initialize</c> is remembered rather
    /// than sent. A test sees the server as soon as its factory created it, which is before
    /// <see cref="RunAsync"/> has an outbound queue to post on: the notification used to be marked
    /// sent and then dropped, every later call was a no-op, and the gate it was meant to open never
    /// opened — an intermittent thirty-second hang in whichever test hit the window. Sending it
    /// straight after the <c>initialize</c> answer is also the order the real server uses.
    /// </para>
    /// </remarks>
    internal void CompleteProjectInitialization()
    {
        lock (_lock)
        {
            if (_projectInitializationSent || _projectInitializationRequested)
            {
                return;
            }

            if (!_initializeAnswered)
            {
                _projectInitializationRequested = true;
                return;
            }

            _projectInitializationSent = true;
        }

        Post(ProjectInitializationComplete());
    }

    /// <summary>The notification that says the workspace has loaded.</summary>
    private static byte[] ProjectInitializationComplete() =>
        JsonRpcErrors.Notification("workspace/projectInitializationComplete", default);

    /// <summary>Runs the server until <c>exit</c> or end of stream.</summary>
    /// <param name="input">Where the adapter's messages arrive.</param>
    /// <param name="output">Where this server's messages go.</param>
    /// <param name="cancellationToken">Stops the loop.</param>
    internal async Task RunAsync(Stream input, Stream output, CancellationToken cancellationToken = default)
    {
        var reader = new LspFrameReader(input);
        var outbound = new OutboundQueue(output, "the adapter", _logger);

        lock (_lock)
        {
            _outbound = outbound;
        }

        try
        {
            while (true)
            {
                var body = await reader.ReadFrameAsync(cancellationToken).ConfigureAwait(false);

                if (body is null)
                {
                    Log.StreamEnded(_logger);
                    return;
                }

                if (Handle(body))
                {
                    return;
                }
            }
        }
        catch (LspProtocolException exception)
        {
            Log.NotFramed(_logger, exception);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Asked to stop; that is not a failure.
        }
        finally
        {
            await outbound.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Handles one message; returns true when it was <c>exit</c>, or one that ends the process.</summary>
    private bool Handle(byte[] body)
    {
        var info = LspMessageScanner.Scan(body);

        lock (_lock)
        {
            _rawReceived.Add(System.Text.Encoding.UTF8.GetString(body));
        }

        if (info.Method is not { } method)
        {
            // A response to something this server asked. Nothing here is waiting on one; the fake's
            // requests exist to be answered, not to be acted on.
            return false;
        }

        // C86, reproduced: the real server reads any params member that is present while it is still
        // deserialising the message, and one that is neither an object nor an array ends its process
        // before the method is looked at or anything is answered. A fake that survived it would let the
        // adapter forward one with every test still passing. Kept in ReceivedMessages, not in
        // ReceivedMethods: it arrived, and it was never handled.
        if (info.HasUnstructuredParams)
        {
            Log.UnstructuredParams(_logger, method);
            return true;
        }

        lock (_lock)
        {
            _received.Add(method);
        }

        var isRequest = info.Kind == LspMessageKind.Request;
        var idToken = info.IdToken(body).ToArray();

        switch (method)
        {
            case "initialize":
                Post(FakeRoslynScript.Response(idToken, _script.InitializeResult.Span));
                CompleteRequestedInitialization();
                return false;

            case "shutdown":
                ShutdownRequested = true;
                Post(JsonRpcErrors.NullResult(idToken));
                return false;

            case "exit":
                Log.Exiting(_logger, ShutdownRequested);
                return true;

            default:
                if (isRequest)
                {
                    var result = _script.Responders.TryGetValue(method, out var responder)
                        ? responder(this, body)
                        : "null"u8.ToArray();

                    // A responder that streams first and answers later — or never, as Roslyn holds a
                    // warm workspace pull (C58, C77) — answers through Answer itself.
                    if (!result.Equals(FakeRoslynScript.Deferred))
                    {
                        Post(FakeRoslynScript.Response(idToken, result.Span));
                    }
                }

                RunSteps(method);
                return false;
        }
    }

    /// <summary>Sends a load completion a test asked for before <c>initialize</c> was answered.</summary>
    private void CompleteRequestedInitialization()
    {
        lock (_lock)
        {
            _initializeAnswered = true;

            if (!_projectInitializationRequested || _projectInitializationSent)
            {
                return;
            }

            _projectInitializationSent = true;
        }

        Post(ProjectInitializationComplete());
    }

    /// <summary>Fires everything the script schedules off one method, on its own task.</summary>
    private void RunSteps(string trigger)
    {
        var steps = _script.Steps.Where(x => string.Equals(x.Trigger, trigger, StringComparison.Ordinal)).ToArray();

        if (steps.Length == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            var elapsed = TimeSpan.Zero;

            foreach (var step in steps)
            {
                if (step.Delay > elapsed)
                {
                    await Task.Delay(step.Delay - elapsed, _time).ConfigureAwait(false);
                    elapsed = step.Delay;
                }

                // Recorded before the message goes out, so a request racing it can never see the
                // notification without the state that comes with it.
                if (step.Body.AsSpan().IndexOf("projectInitializationComplete"u8) >= 0)
                {
                    lock (_lock)
                    {
                        _projectInitializationSent = true;
                    }
                }

                Post(step.Body);
            }
        });
    }

    /// <summary>Sends a message a responder volunteers: a streamed partial result (C76), say.</summary>
    /// <param name="body">The whole JSON-RPC message.</param>
    internal void Send(ReadOnlyMemory<byte> body) => Post(body);

    /// <summary>Answers a request whose responder returned <see cref="FakeRoslynScript.Deferred"/>.</summary>
    /// <param name="idToken">The request's id, exactly as it arrived.</param>
    /// <param name="result">The raw JSON result.</param>
    internal void Answer(ReadOnlyMemory<byte> idToken, ReadOnlyMemory<byte> result) =>
        Post(FakeRoslynScript.Response(idToken.Span, result.Span));

    /// <summary>Queues one message for the adapter.</summary>
    private void Post(ReadOnlyMemory<byte> body)
    {
        OutboundQueue? outbound;

        lock (_lock)
        {
            outbound = _outbound;
        }

        outbound?.Post(body);
    }

    /// <summary>Source-generated log methods (CA1873).</summary>
    private static partial class Log
    {
        [LoggerMessage(EventId = 1100, Level = LogLevel.Debug, Message = "The adapter closed the connection.")]
        internal static partial void StreamEnded(ILogger logger);

        [LoggerMessage(
            EventId = 1101,
            Level = LogLevel.Error,
            Message = "The adapter's stream is not well-framed LSP; the fake backend is stopping.")]
        internal static partial void NotFramed(ILogger logger, Exception exception);

        [LoggerMessage(
            EventId = 1102,
            Level = LogLevel.Debug,
            Message = "Fake Roslyn exiting (shutdown was requested first: {Orderly}).")]
        internal static partial void Exiting(ILogger logger, bool orderly);

        [LoggerMessage(
            EventId = 1103,
            Level = LogLevel.Error,
            Message = "Fake Roslyn exiting: '{Method}' carried params that are neither an object nor an array (C86).")]
        internal static partial void UnstructuredParams(ILogger logger, string method);
    }
}
