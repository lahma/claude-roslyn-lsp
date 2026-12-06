using System.Text.Json;

using ClaudeRoslynLsp.Adapter;

using Microsoft.Extensions.Logging;

namespace ClaudeRoslynLsp.Mcp.Engine;

/// <summary>Where one test run has got to.</summary>
internal enum TestRunState
{
    /// <summary>Asked for, and waiting for another run to end: runs go one at a time (D132).</summary>
    Queued,

    /// <summary>Its <c>textDocument/runTests</c> request is at Roslyn: building, discovering or running.</summary>
    Running,

    /// <summary>Roslyn answered: the build passed, and the tests in range ran, or there were none.</summary>
    Completed,

    /// <summary>Roslyn answered with an error — a failed build is one (C88).</summary>
    Failed,

    /// <summary>This server stopped waiting for it: the backend went, or the run reached its cap.</summary>
    Stopped,
}

/// <summary>What a <c>runTests</c> call gets from the engine: everything the run has streamed, and where it is.</summary>
/// <param name="State">Where the run has got to.</param>
/// <param name="Partials">
/// What the run keeps of its stream, in the order Roslyn sent it (C87): every stage's first message, every
/// test result and every build error, and the last messages of each stage (<see cref="TestRunHub.KeptTail"/>).
/// </param>
/// <param name="Elapsed">How long since the run was asked for.</param>
/// <param name="Joined">This call joined a run an earlier call started, rather than starting one.</param>
/// <param name="ChangedSinceStart">The engine told Roslyn a file changed after the run was asked for.</param>
/// <param name="ErrorCode">The JSON-RPC error code Roslyn answered with, when it did.</param>
/// <param name="ErrorMessage">Roslyn's own error message, when it answered with one.</param>
/// <param name="StopReason">Why this server stopped waiting, for a <see cref="TestRunState.Stopped"/> run.</param>
internal sealed record TestRunSnapshot(
    TestRunState State,
    IReadOnlyList<TestRunPartial> Partials,
    TimeSpan Elapsed,
    bool Joined = false,
    bool ChangedSinceStart = false,
    int? ErrorCode = null,
    string? ErrorMessage = null,
    string? StopReason = null)
{
    /// <summary>Whether the run is over and this is all it will say.</summary>
    internal bool Finished => State is TestRunState.Completed or TestRunState.Failed or TestRunState.Stopped;
}

/// <summary>What a waiting call is told as a run streams: enough to say how it is going, never the whole log.</summary>
/// <param name="State">Where the run has got to.</param>
/// <param name="Stage">The stage of the latest message, as Roslyn names it.</param>
/// <param name="Counts">The latest counts, once tests are running.</param>
/// <param name="Received">How many messages have arrived, kept or not.</param>
/// <param name="Elapsed">How long since the run was asked for.</param>
/// <param name="Heartbeat">Nothing arrived for <see cref="TestRunHub.Heartbeat"/>: the update says the call is alive.</param>
internal readonly record struct TestRunUpdate(
    TestRunState State,
    string? Stage,
    TestRunCounts? Counts,
    int Received,
    TimeSpan Elapsed,
    bool Heartbeat);

/// <summary>
/// The test runs behind <c>runTests</c>: one <c>textDocument/runTests</c> request per run, streamed under
/// a token of its own, outliving the call that started it, joined by the next call for the same target,
/// and one at a time (D132).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why the run outlives the call.</b> Roslyn builds the project with <c>dotnet build</c> before it
/// discovers anything (C87), so a run takes as long as a build plus the tests, and a call that waited for
/// all of it would stand past a client's tool timeout on any real project. A call waits its budget and
/// answers with what has streamed; the run goes on, and the next call with the same target joins it and
/// gets its end. Cancelling would not have saved the work in any case: a <c>$/cancelRequest</c> answers at
/// once while the <c>dotnet build</c> child and, often, the test run carry on to their end (C89).
/// </para>
/// <para>
/// <b>Why one at a time.</b> Roslyn runs two requests side by side, so two runs are two
/// <c>dotnet build</c>s of the same project at once, writing one <c>obj</c> and <c>bin</c> (C90).
/// MSBuild coordinates nothing between two processes building one project; on the fixture both
/// happened to succeed, and on a project whose copy steps take longer one of them meets a file the
/// other holds. So a second target waits for the first run to end, and says so.
/// </para>
/// <para>
/// <b>A run is delivered once.</b> A run that ended while no call was waiting is kept for the next call
/// with its target, which gets its result and removes it; the call after that starts a new run. A kept
/// run that the engine has since told Roslyn about a changed file, or seen a file a client holds open
/// rewritten on disk (<see cref="IRoslynEngine.BuildInputCount"/>, D133), is dropped instead, because its
/// build was of code that is no longer there, and so is one nobody came for within
/// <see cref="UnwatchedExpiry"/>. A run still in flight is joined whatever changed, and the
/// answer says so: replacing it would start a second build of the same project beside the one the first
/// left running. What a run built is the code as it was when its request went out, so that is the moment
/// its change count is taken, not the moment it was asked for: a run queued behind another builds what
/// was edited meanwhile. A queued run whose turn comes after a change, with no call waiting for it, is
/// dropped rather than built for nobody.
/// </para>
/// <para>
/// <b>A run keeps what its answer reads, not its whole stream.</b> A large solution's build prints
/// thousands of lines, and a run nobody collects stays until it expires. So a run keeps every stage's
/// first message, which is what the report orders the stages by; every message that carries counts,
/// which holds the test results; every build line with an MSBuild error in it; and the last
/// <see cref="KeptTail"/> messages of each stage, which is where a failed build's summary and
/// discovery's verdict are. The counts and the errors are capped too (<see cref="KeptSignificant"/>),
/// past which they keep only their latest.
/// </para>
/// </remarks>
internal sealed partial class TestRunHub : IDisposable
{
    /// <summary>The prefix of every partial result token a run is streamed under.</summary>
    /// <remarks>
    /// Distinct from the workspace pass's, so the engine can route a <c>$/progress</c> by token alone, and
    /// from anything an attached client chooses, because a shared host routes by token (D126).
    /// </remarks>
    internal const string TokenPrefix = "claude-roslyn-lsp/run-tests/";

    /// <summary>The longest one run may hold its request open before it is let go.</summary>
    /// <remarks>
    /// Thirty minutes: a suite that takes longer is real, but it is not something an agent waits on through
    /// a tool, and the open request is what holds off the idle recycle (D100). Letting go cancels the
    /// request; what Roslyn's children were doing carries on regardless (C89).
    /// </remarks>
    internal static readonly TimeSpan RunCap = TimeSpan.FromMinutes(30);

    /// <summary>How long a waiting call goes without telling its client anything.</summary>
    /// <remarks>
    /// A test that runs for a minute streams nothing until it ends, and a client that measures a tool call
    /// by the silence on it would give up on one that is working. Ten seconds is often enough for that and
    /// rare enough to cost nothing.
    /// </remarks>
    internal static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(10);

    /// <summary>How long a run that ended with nobody waiting is kept for the call that comes back for it.</summary>
    /// <remarks>
    /// Fifteen minutes, D126's cap on a workspace pass: an agent told "the run continues" comes back within
    /// a turn or two, and one that has not by then has moved on, and its next call wants a run of the
    /// code as it is by then.
    /// </remarks>
    internal static readonly TimeSpan UnwatchedExpiry = TimeSpan.FromMinutes(15);

    /// <summary>How many of each stage's last messages a run keeps beside its first and its significant ones.</summary>
    internal const int KeptTail = 100;

    /// <summary>
    /// How many messages with counts or build errors a run keeps: ten thousand test results come in a few
    /// hundred messages, so this is a bound on a pathological stream, not on a large suite.
    /// </summary>
    internal const int KeptSignificant = 5000;

    private readonly Func<RunTestsRequest, CancellationToken, Task<JsonElement>> _send;
    private readonly Func<int> _buildInputCount;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, TestRun> _byTarget = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TestRun> _byToken = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>Creates the hub.</summary>
    /// <param name="send">Sends one <c>textDocument/runTests</c> and waits for its answer; cancelling it cancels the request.</param>
    /// <param name="buildInputCount">
    /// The engine's <see cref="IRoslynEngine.BuildInputCount"/>: what the build reads, which a write to an open
    /// document behind its client's back moves too, where the count of changes to Roslyn's text does not (D133).
    /// </param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">Where it says what it did.</param>
    internal TestRunHub(
        Func<RunTestsRequest, CancellationToken, Task<JsonElement>> send,
        Func<int> buildInputCount,
        TimeProvider time,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(buildInputCount);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _send = send;
        _buildInputCount = buildInputCount;
        _time = time;
        _logger = logger;
    }

    /// <summary>How many requests the hub has sent: what a test of joining counts.</summary>
    internal int RequestsSent => Volatile.Read(ref _requestsSent);

    private int _requestsSent;

    /// <summary>How many runs have not ended: what a test waits on to know a run ended unwatched.</summary>
    internal int InFlight
    {
        get
        {
            lock (_lock)
            {
                return _byToken.Count;
            }
        }
    }

    /// <summary>
    /// Starts a run of the tests in a range, or joins the one already going for it, and waits up to
    /// <paramref name="budget"/> for it to end.
    /// </summary>
    /// <param name="uri">The document.</param>
    /// <param name="range">The range whose tests run.</param>
    /// <param name="budget">How long this call waits.</param>
    /// <param name="onUpdate">Told as the run streams, and every <see cref="Heartbeat"/> of silence.</param>
    /// <param name="cancellationToken">The client's cancellation. It ends the wait, never the run.</param>
    internal async Task<TestRunSnapshot> RunAsync(
        string uri,
        LspRange range,
        TimeSpan budget,
        Action<TestRunUpdate>? onUpdate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(range);

        var target = Target(uri, range);
        var started = _time.GetTimestamp();
        TestRun run;
        bool joined;

        lock (_lock)
        {
            var epoch = _buildInputCount();
            ForgetStale(epoch, _time.GetTimestamp());

            if (_byTarget.TryGetValue(target, out var existing))
            {
                run = existing;
                joined = true;
            }
            else
            {
                // The cap is armed when the request goes out (MarkRunning), so a run that waited its turn
                // gets the whole of it.
                run = new TestRun(
                    target,
                    TokenPrefix + Guid.NewGuid().ToString("N"),
                    uri,
                    range,
                    epoch,
                    started,
                    new CancellationTokenSource(Timeout.InfiniteTimeSpan, _time));

                _byTarget[target] = run;
                _byToken[run.Token] = run;
                joined = false;
            }

            // Counted before the run can be driven, so its turn never finds it unwatched while a call is
            // on its way to wait for it.
            run.Watch(+1);
        }

        if (joined)
        {
            Log.Joined(_logger, run.Token);
        }
        else
        {
            Log.Asked(_logger, run.Token, uri);
            _ = Task.Run(() => DriveAsync(run), CancellationToken.None);
        }

        try
        {
            await WaitAsync(run, started, budget, onUpdate, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            run.Watch(-1);
        }

        var snapshot = run.Snapshot(joined, _buildInputCount(), _time);

        if (snapshot.Finished)
        {
            lock (_lock)
            {
                // Delivered: the next call for this target starts a run of its own.
                if (_byTarget.TryGetValue(target, out var current) && ReferenceEquals(current, run))
                {
                    _byTarget.Remove(target);
                }
            }
        }

        return snapshot;
    }

    /// <summary>One streamed message, off the engine's read loop (C87).</summary>
    /// <param name="token">The token it came under.</param>
    /// <param name="value">One <c>RunTestsPartialResult</c>, or an array of them.</param>
    /// <returns>Whether a run took it: a run that has ended, or one this hub never started, does not.</returns>
    internal bool OnPartial(string token, JsonElement value)
    {
        TestRun? run;

        lock (_lock)
        {
            _byToken.TryGetValue(token, out run);
        }

        if (run is null)
        {
            // C89: a run Roslyn was told to stop can stream on, and those results describe a run nobody
            // is waiting for any more.
            Log.PartialDropped(_logger, token);
            return false;
        }

        TestRunPartial[]? partials;

        try
        {
            partials = value.ValueKind switch
            {
                JsonValueKind.Object => value.Deserialize(RoslynEngineJsonContext.Default.TestRunPartial) is { } one ? [one] : null,
                JsonValueKind.Array => value.Deserialize(RoslynEngineJsonContext.Default.TestRunPartialArray),
                _ => null,
            };
        }
        catch (JsonException)
        {
            partials = null;
        }

        return partials is not null && run.Append(partials);
    }

    /// <summary>Lets every run that has not ended go, and tells Roslyn to stop each one in flight.</summary>
    /// <param name="reason">Why, for the answer of a call that joins one.</param>
    internal void StopAll(string reason)
    {
        TestRun[] runs;

        lock (_lock)
        {
            runs = [.. _byToken.Values];
        }

        foreach (var run in runs)
        {
            run.Stop(reason);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        StopAll("the server is shutting down");
    }

    /// <summary>The key two calls about the same tests share: the document and the exact range.</summary>
    private static string Target(string uri, LspRange range) =>
        string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{uri}#{range.Start.Line}:{range.Start.Character}-{range.End.Line}:{range.End.Character}");

    /// <summary>
    /// Drops every ended run the engine has since told Roslyn about a change for, and every one nobody came
    /// for within <see cref="UnwatchedExpiry"/>.
    /// </summary>
    private void ForgetStale(int epoch, long now)
    {
        foreach (var stale in _byTarget.Values.Where(run => run.IsStale(epoch, now, _time)).ToArray())
        {
            _byTarget.Remove(stale.Target);
        }
    }

    /// <summary>Lets a run that ended unwatched go once <see cref="UnwatchedExpiry"/> has passed.</summary>
    private void Expire(TestRun run)
    {
        lock (_lock)
        {
            if (_byTarget.TryGetValue(run.Target, out var current) && ReferenceEquals(current, run))
            {
                _byTarget.Remove(run.Target);
            }
        }

        run.DisposeExpiry();
    }

    /// <summary>Waits for the run to end, the budget to run out, or the client to give up.</summary>
    private async Task WaitAsync(
        TestRun run,
        long started,
        TimeSpan budget,
        Action<TestRunUpdate>? onUpdate,
        CancellationToken cancellationToken)
    {
        var seen = 0;

        while (true)
        {
            // Taken before the checks, so a message arriving between them is not lost.
            var (changed, version, finished) = run.Watch();

            if (version != seen)
            {
                seen = version;
                onUpdate?.Invoke(run.Update(heartbeat: false, _time));
            }

            if (finished)
            {
                return;
            }

            var remaining = budget - _time.GetElapsedTime(started);

            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            try
            {
                await changed
                    .WaitAsync(remaining < Heartbeat ? remaining : Heartbeat, _time, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                if (budget - _time.GetElapsedTime(started) > TimeSpan.Zero)
                {
                    onUpdate?.Invoke(run.Update(heartbeat: true, _time));
                }
            }
        }
    }

    /// <summary>Waits for the run's turn, sends its request, and records how it ended.</summary>
    private async Task DriveAsync(TestRun run)
    {
        var cancellation = run.Cancellation.Token;

        try
        {
            await _turn.WaitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            End(run, TestRunState.Stopped, stopReason: run.StopReason ?? "it was let go before its turn came");
            return;
        }

        try
        {
            var epoch = _buildInputCount();

            if (!run.IsWatched && epoch != run.ChangeEpoch)
            {
                // Its turn came after a change and nobody is waiting: building it would test code that
                // moved on, for nobody (D132). The next call starts a run of what is there now.
                lock (_lock)
                {
                    if (_byTarget.TryGetValue(run.Target, out var current) && ReferenceEquals(current, run))
                    {
                        _byTarget.Remove(run.Target);
                    }
                }

                End(run, TestRunState.Stopped, stopReason: "files changed while it waited its turn, and no call was waiting for it");
                return;
            }

            // The code the build reads is the code as it is now, so this is the change count the run answers
            // for, and the 30 minutes start here.
            run.MarkRunning(epoch, RunCap);
            Interlocked.Increment(ref _requestsSent);

            var result = await _send(
                new RunTestsRequest
                {
                    TextDocument = new TextDocumentRef { Uri = run.Uri },
                    Range = run.Range,
                    PartialResultToken = run.Token,
                },
                cancellation).ConfigureAwait(false);

            // C87: under a token everything was streamed and the response is an empty array; a build that
            // buffered would put every message here instead, and it is read the same way.
            if (result.ValueKind == JsonValueKind.Array
                && result.Deserialize(RoslynEngineJsonContext.Default.TestRunPartialArray) is { Length: > 0 } buffered)
            {
                run.Append(buffered);
            }

            End(run, TestRunState.Completed);
        }
        catch (RoslynRequestException exception)
        {
            // C88: a failed build is -32000 "Failed to run build, see test output for details", and the
            // output it means is what streamed before it.
            End(run, TestRunState.Failed, exception.Code, exception.RoslynMessage);
        }
        catch (OperationCanceledException)
        {
            End(
                run,
                TestRunState.Stopped,
                stopReason: run.StopReason ?? $"it reached the {RunCap.TotalMinutes:0}-minute limit one run is given");
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidDataException)
        {
            // The backend went away (D57, D96) or answered something unreadable.
            End(run, TestRunState.Stopped, stopReason: $"the language server stopped answering it ({exception.Message})");
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>Ends a run: it takes no more messages, and every call waiting on it wakes.</summary>
    private void End(
        TestRun run,
        TestRunState state,
        int? errorCode = null,
        string? errorMessage = null,
        string? stopReason = null)
    {
        lock (_lock)
        {
            _byToken.Remove(run.Token);
        }

        run.End(state, errorCode, errorMessage, stopReason, _time.GetTimestamp());
        Log.Ended(_logger, run.Token, state, stopReason ?? errorMessage ?? string.Empty);

        // Kept for the call that comes back for it, and no longer: a delivered run is gone already, and
        // the timer then finds nothing to remove.
        run.ArmExpiry(_time.CreateTimer(
            static state => ((ExpiryState) state!).Hub.Expire(((ExpiryState) state).Run),
            new ExpiryState(this, run),
            UnwatchedExpiry,
            Timeout.InfiniteTimeSpan));
    }

    /// <summary>What an expiry timer needs to find its run again.</summary>
    private sealed record ExpiryState(TestRunHub Hub, TestRun Run);

    /// <summary>One run: its request's token, what it keeps of its stream, and how it ended.</summary>
    private sealed class TestRun(
        string target,
        string token,
        string uri,
        LspRange range,
        int askedEpoch,
        long asked,
        CancellationTokenSource cancellation)
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<string, Kept> _firsts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Queue<Kept>> _tails = new(StringComparer.Ordinal);
        private readonly Queue<Kept> _significant = new();
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TestRunState _state = TestRunState.Queued;
        private int _version;
        private int _received;
        private int _watchers;
        private bool _sent;
        private string? _lastStage;
        private TestRunCounts? _lastCounts;
        private int? _errorCode;
        private string? _errorMessage;
        private long? _ended;
        private ITimer? _expiry;

        internal string Target { get; } = target;

        internal string Token { get; } = token;

        internal string Uri { get; } = uri;

        internal LspRange Range { get; } = range;

        /// <summary>The change count the run answers for: when it was asked for, and then when its request went out.</summary>
        internal int ChangeEpoch { get; private set; } = askedEpoch;

        internal CancellationTokenSource Cancellation { get; } = cancellation;

        /// <summary>Why this server let the run go, once it has.</summary>
        internal string? StopReason { get; private set; }

        internal bool IsWatched => Volatile.Read(ref _watchers) > 0;

        internal bool IsFinished
        {
            get
            {
                lock (_lock)
                {
                    return _state is TestRunState.Completed or TestRunState.Failed or TestRunState.Stopped;
                }
            }
        }

        /// <summary>A call starts (+1) or stops (-1) waiting on the run.</summary>
        internal void Watch(int delta) => Interlocked.Add(ref _watchers, delta);

        /// <summary>Whether an ended run should be let go: a change since its build, or nobody came in time.</summary>
        internal bool IsStale(int epoch, long now, TimeProvider time)
        {
            lock (_lock)
            {
                return _state is TestRunState.Completed or TestRunState.Failed or TestRunState.Stopped
                       && (ChangeEpoch != epoch
                           || (_ended is { } ended && time.GetElapsedTime(ended, now) >= UnwatchedExpiry));
            }
        }

        /// <summary>The signal the next change completes, the version it replaces, and whether the run has ended.</summary>
        internal (Task Changed, int Version, bool Finished) Watch()
        {
            lock (_lock)
            {
                return (_changed.Task, _version, _state is TestRunState.Completed or TestRunState.Failed or TestRunState.Stopped);
            }
        }

        /// <summary>The request is going out: the run answers for <paramref name="epoch"/>, and its cap starts.</summary>
        internal void MarkRunning(int epoch, TimeSpan cap)
        {
            Change(() =>
            {
                _state = TestRunState.Running;
                _sent = true;
                ChangeEpoch = epoch;
            });

            Cancellation.CancelAfter(cap);
        }

        /// <summary>Adds streamed messages, unless the run has ended, keeping what the answer reads.</summary>
        internal bool Append(IReadOnlyList<TestRunPartial> partials)
        {
            var taken = false;

            Change(() =>
            {
                if (_state is TestRunState.Completed or TestRunState.Failed or TestRunState.Stopped)
                {
                    return false;
                }

                foreach (var partial in partials)
                {
                    Keep(partial);
                }

                taken = true;
                return true;
            });

            return taken;
        }

        internal void End(TestRunState state, int? errorCode, string? errorMessage, string? stopReason, long ended)
        {
            Change(() =>
            {
                _state = state;
                _errorCode = errorCode;
                _errorMessage = errorMessage;
                _ended = ended;
                StopReason ??= stopReason;
            });

            Cancellation.Dispose();
        }

        internal void ArmExpiry(ITimer timer)
        {
            lock (_lock)
            {
                _expiry = timer;
            }
        }

        internal void DisposeExpiry()
        {
            ITimer? timer;

            lock (_lock)
            {
                timer = _expiry;
                _expiry = null;
            }

            timer?.Dispose();
        }

        /// <summary>Asks the run to stop: its request is cancelled, and Roslyn told so.</summary>
        internal void Stop(string reason)
        {
            lock (_lock)
            {
                StopReason ??= reason;
            }

            try
            {
                Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // It ended on its own in the meantime.
            }
        }

        /// <param name="joined">Whether the call joined a run an earlier call started.</param>
        /// <param name="epoch">The change count now.</param>
        /// <param name="time">The clock.</param>
        internal TestRunSnapshot Snapshot(bool joined, int epoch, TimeProvider time)
        {
            lock (_lock)
            {
                // A run that never sent its request built nothing, so nothing it built can be out of date.
                var changed = _sent && ChangeEpoch != epoch;

                return new TestRunSnapshot(
                    _state,
                    KeptInOrder(),
                    Elapsed(time),
                    joined,
                    changed,
                    _errorCode,
                    _errorMessage,
                    StopReason);
            }
        }

        internal TestRunUpdate Update(bool heartbeat, TimeProvider time)
        {
            lock (_lock)
            {
                return new TestRunUpdate(_state, _lastStage, _lastCounts, _received, Elapsed(time), heartbeat);
            }
        }

        private void Keep(TestRunPartial partial)
        {
            var kept = new Kept(_received++, partial);
            _lastStage = partial.Stage;

            if (partial.Progress is { } counts)
            {
                _lastCounts = counts;
            }

            if (_firsts.TryAdd(partial.Stage, kept))
            {
                return;
            }

            if (partial.Progress is not null || partial.Message.Contains(": error ", StringComparison.Ordinal))
            {
                _significant.Enqueue(kept);

                if (_significant.Count > KeptSignificant)
                {
                    _significant.Dequeue();
                }

                return;
            }

            if (!_tails.TryGetValue(partial.Stage, out var tail))
            {
                tail = new Queue<Kept>();
                _tails[partial.Stage] = tail;
            }

            tail.Enqueue(kept);

            if (tail.Count > KeptTail)
            {
                tail.Dequeue();
            }
        }

        private TestRunPartial[] KeptInOrder() =>
        [
            .. _firsts.Values
                .Concat(_significant)
                .Concat(_tails.Values.SelectMany(static tail => tail))
                .OrderBy(static kept => kept.Sequence)
                .Select(static kept => kept.Partial),
        ];

        private TimeSpan Elapsed(TimeProvider time) =>
            _ended is { } ended ? time.GetElapsedTime(asked, ended) : time.GetElapsedTime(asked);

        private void Change(Action change) =>
            Change(() =>
            {
                change();
                return true;
            });

        private void Change(Func<bool> change)
        {
            TaskCompletionSource signal;

            lock (_lock)
            {
                if (!change())
                {
                    return;
                }

                _version++;
                signal = _changed;
                _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            signal.TrySetResult();
        }

        /// <summary>One message kept, with its place in the stream.</summary>
        private readonly record struct Kept(int Sequence, TestRunPartial Partial);
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 5700, Level = LogLevel.Information, Message = "Test run {Token} asked for {Uri}.")]
        internal static partial void Asked(ILogger logger, string token, string uri);

        [LoggerMessage(EventId = 5701, Level = LogLevel.Debug, Message = "A call joined test run {Token}.")]
        internal static partial void Joined(ILogger logger, string token);

        [LoggerMessage(EventId = 5702, Level = LogLevel.Information, Message = "Test run {Token} ended {State}. {Detail}")]
        internal static partial void Ended(ILogger logger, string token, TestRunState state, string detail);

        [LoggerMessage(
            EventId = 5703,
            Level = LogLevel.Debug,
            Message = "A test-run message under {Token} was dropped: no run is waiting for it (C89).")]
        internal static partial void PartialDropped(ILogger logger, string token);
    }
}
