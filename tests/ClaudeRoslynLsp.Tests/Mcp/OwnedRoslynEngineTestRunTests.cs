using System.Collections.Concurrent;

using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Testing;
using ClaudeRoslynLsp.Tests.Adapter;
using ClaudeRoslynLsp.Tests.Testing;

using Microsoft.Extensions.Logging.Abstractions;

using NUnit.Framework;

using static ClaudeRoslynLsp.Tests.Testing.ScriptedTestRun;

namespace ClaudeRoslynLsp.Tests.Mcp;

/// <summary>
/// The test runs behind <c>runTests</c> (D132), over the restartable fake streaming as the pinned server
/// does (C87, C88) on the hand-moved clock: collected, answered at the budget, joined, one at a time,
/// delivered once, and let go with the backend.
/// </summary>
public class OwnedRoslynEngineTestRunTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>Every message arrives through <c>$/progress</c>, in order, and the run is complete when Roslyn answers.</summary>
    [Test]
    public async Task ARunIsStreamedAndCompleteWhenRoslynAnswers()
    {
        await using var harness = await RunHarness.StartAsync(static run =>
            run.Plan = _ => (FakeRoslynScript.OnePassingTest, End.Answer));

        var answer = await harness.Engine.RunTestsAsync(harness.Uri, harness.Class, Budget, null, Cancellation);

        Assert.That(answer.State, Is.EqualTo(TestRunState.Completed));
        Assert.That(answer.Joined, Is.False);
        Assert.That(answer.Partials, Has.Count.EqualTo(FakeRoslynScript.OnePassingTest.Count));
        Assert.That(answer.Partials[^1].Progress!.TestsPassed, Is.EqualTo(1));
        Assert.That(answer.Partials[0].Stage, Is.EqualTo("Building project..."));

        var run = harness.Runs.Runs.Single();
        Assert.That(run.Token, Does.StartWith(TestRunHub.TokenPrefix).Using(StringComparison.Ordinal));
        Assert.That(run.Request, Contains.Substring("\"runSettingsPath\":null").Using(StringComparison.Ordinal));
        Assert.That(run.Request, Contains.Substring("\"attachDebugger\":false").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A call answers at its budget with what has streamed, and the run goes on; the next call for the same
    /// range joins it rather than asking again, and gets its end; the call after that starts a run of its own.
    /// </summary>
    [Test]
    public async Task ACallAnswersAtItsBudgetAndTheNextCallJoinsTheRun()
    {
        var all = FakeRoslynScript.OnePassingTest;

        await using var harness = await RunHarness.StartAsync(run =>
            run.Plan = index => index == 0 ? (all.Take(3).ToArray(), End.Hold) : (all, End.Answer));

        var updates = new ConcurrentQueue<TestRunUpdate>();
        var waiting = harness.Engine.RunTestsAsync(harness.Uri, harness.Class, Budget, updates.Enqueue, Cancellation);

        await SessionHarness.WaitAsync(() => updates.Any(static update => update.Received == 3), Cancellation);
        await harness.Time.WaitForTimerAsync(Budget, Cancellation);
        harness.Time.Advance(Budget);

        var partial = await waiting.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(partial.State, Is.EqualTo(TestRunState.Running));
        Assert.That(partial.Partials, Has.Count.EqualTo(3));
        Assert.That(partial.Elapsed, Is.EqualTo(Budget));

        harness.Runs.Continue(0, all.Skip(3).ToArray(), End.Answer);

        var joined = await harness.Engine
            .RunTestsAsync(harness.Uri, harness.Class, TimeSpan.FromMinutes(5), null, Cancellation)
            .WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(joined.State, Is.EqualTo(TestRunState.Completed));
        Assert.That(joined.Joined, Is.True);
        Assert.That(joined.Partials, Has.Count.EqualTo(all.Count));
        Assert.That(harness.Engine.TestRunRequests, Is.EqualTo(1), "the second call joined the run");

        var again = await harness.Engine
            .RunTestsAsync(harness.Uri, harness.Class, Budget, null, Cancellation)
            .WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(again.Joined, Is.False);
        Assert.That(harness.Engine.TestRunRequests, Is.EqualTo(2), "a delivered run is not delivered twice");
    }

    /// <summary>
    /// The client giving up ends its wait and never the run (D132, C89): nothing is cancelled at Roslyn, and
    /// the next call joins the same run.
    /// </summary>
    [Test]
    public async Task TheClientsCancellationEndsTheWaitNotTheRun()
    {
        await using var harness = await RunHarness.StartAsync(static run =>
            run.Plan = _ => ([], End.Hold));

        using var client = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var waiting = harness.Engine.RunTestsAsync(harness.Uri, harness.Class, TimeSpan.FromMinutes(5), null, client.Token);

        await SessionHarness.WaitAsync(() => harness.Runs.Runs.Count == 1, Cancellation);
        await client.CancelAsync();

        Assert.That(
            async () => await waiting.WaitAsync(TimeSpan.FromSeconds(30), Cancellation),
            Throws.InstanceOf<OperationCanceledException>());

        harness.Runs.Continue(0, FakeRoslynScript.OnePassingTest, End.Answer);

        var joined = await harness.Engine
            .RunTestsAsync(harness.Uri, harness.Class, TimeSpan.FromMinutes(5), null, Cancellation)
            .WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(joined.State, Is.EqualTo(TestRunState.Completed));
        Assert.That(joined.Joined, Is.True);
        Assert.That(harness.Factory.Latest!.ReceivedMethods, Has.No.Member("$/cancelRequest"));
    }

    /// <summary>
    /// A second target waits for the first run to end rather than building beside it (C90), and says it is
    /// queued; it runs once the first has ended.
    /// </summary>
    [Test]
    public async Task ASecondTargetWaitsForTheFirstRun()
    {
        await using var harness = await RunHarness.StartAsync(static run =>
            run.Plan = index => index == 0
                ? ([Partial("Building project...", "  Determining projects to restore...")], End.Hold)
                : (FakeRoslynScript.OnePassingTest, End.Answer));

        var first = harness.Engine.RunTestsAsync(harness.Uri, harness.Class, TimeSpan.FromMinutes(5), null, Cancellation);
        await SessionHarness.WaitAsync(() => harness.Runs.Runs.Count == 1, Cancellation);

        var second = harness.Engine.RunTestsAsync(harness.Uri, harness.Method, Budget, null, Cancellation);
        await harness.Time.WaitForTimerAsync(Budget, Cancellation);
        harness.Time.Advance(Budget);

        var queued = await second.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(queued.State, Is.EqualTo(TestRunState.Queued));
        Assert.That(queued.Partials, Is.Empty);
        Assert.That(harness.Runs.Runs, Has.Count.EqualTo(1), "the second run was sent while the first was building");

        harness.Runs.Continue(0, FakeRoslynScript.OnePassingTest.Skip(1).ToArray(), End.Answer);
        Assert.That((await first.WaitAsync(TimeSpan.FromSeconds(30), Cancellation)).State, Is.EqualTo(TestRunState.Completed));

        var ran = await harness.Engine
            .RunTestsAsync(harness.Uri, harness.Method, TimeSpan.FromMinutes(5), null, Cancellation)
            .WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(ran.State, Is.EqualTo(TestRunState.Completed));
        Assert.That(ran.Joined, Is.True);
        Assert.That(harness.Runs.Runs, Has.Count.EqualTo(2));
        Assert.That(harness.Runs.Runs[1].Request, Contains.Substring("\"line\":7").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A failed build is Roslyn's -32000, and what the run streamed before it is all there is of the build's
    /// output (C88).
    /// </summary>
    [Test]
    public async Task AFailedBuildKeepsTheOutputThatStreamedBeforeIt()
    {
        const string Error =
            @"/w/Hello.App/Program.cs(22,17): error CS0029: Cannot implicitly convert type 'string' to 'int' [/w/Hello.App/Hello.App.csproj]";

        await using var harness = await RunHarness.StartAsync(static run =>
            run.Plan = _ => (
                [
                    Partial("Building project...", "  Determining projects to restore..."),
                    Partial("Building project...", Error),
                    Partial("Building project...", "Build FAILED."),
                ],
                End.FailBuild));

        var answer = await harness.Engine.RunTestsAsync(harness.Uri, harness.Class, Budget, null, Cancellation);

        Assert.That(answer.State, Is.EqualTo(TestRunState.Failed));
        Assert.That(answer.ErrorCode, Is.EqualTo(-32000));
        Assert.That(answer.ErrorMessage, Is.EqualTo(BuildFailed));
        Assert.That(answer.Partials.Select(static partial => partial.Message), Has.Member(Error));
    }

    /// <summary>
    /// A run that ended unwatched is delivered to the next call, unless the engine told Roslyn a file changed
    /// since it was asked for: then its build was of code that is gone, and a new run starts.
    /// </summary>
    [Test]
    public async Task AnEndedRunOvertakenByAChangeIsNotDelivered()
    {
        await using var harness = await RunHarness.StartAsync(static run =>
            run.Plan = index => index == 0 ? ([], End.Hold) : (FakeRoslynScript.OnePassingTest, End.Answer));

        var waiting = harness.Engine.RunTestsAsync(harness.Uri, harness.Class, Budget, null, Cancellation);
        await SessionHarness.WaitAsync(() => harness.Runs.Runs.Count == 1, Cancellation);
        await harness.Time.WaitForTimerAsync(Budget, Cancellation);
        harness.Time.Advance(Budget);
        Assert.That((await waiting.WaitAsync(TimeSpan.FromSeconds(30), Cancellation)).State, Is.EqualTo(TestRunState.Running));

        harness.Runs.Continue(0, FakeRoslynScript.OnePassingTest, End.Answer);
        await SessionHarness.WaitAsync(() => harness.Engine.TestRunsInFlight == 0, Cancellation);

        await harness.Engine.NotifyFilesChangedAsync(
            [new FileChange(harness.Uri, FileChangeType.Changed)],
            Cancellation);

        var fresh = await harness.Engine
            .RunTestsAsync(harness.Uri, harness.Class, TimeSpan.FromMinutes(5), null, Cancellation)
            .WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(fresh.Joined, Is.False);
        Assert.That(fresh.ChangedSinceStart, Is.False);
        Assert.That(harness.Runs.Runs, Has.Count.EqualTo(2));
    }

    /// <summary>
    /// A run still in flight when a file changes is joined all the same — replacing it would build beside
    /// it — and the answer says it may not include the change.
    /// </summary>
    [Test]
    public async Task ARunInFlightWhenAFileChangesIsJoinedAndSaysSo()
    {
        await using var harness = await RunHarness.StartAsync(static run =>
            run.Plan = _ => ([], End.Hold));

        var first = harness.Engine.RunTestsAsync(harness.Uri, harness.Class, TimeSpan.FromMinutes(5), null, Cancellation);
        await SessionHarness.WaitAsync(() => harness.Runs.Runs.Count == 1, Cancellation);

        await harness.Engine.NotifyFilesChangedAsync(
            [new FileChange(harness.Uri, FileChangeType.Changed)],
            Cancellation);

        harness.Runs.Continue(0, FakeRoslynScript.OnePassingTest, End.Answer);
        await first.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That((await first).ChangedSinceStart, Is.True);
        Assert.That(harness.Runs.Runs, Has.Count.EqualTo(1));
    }

    /// <summary>
    /// A message that arrives after its run ended — Roslyn streams on after a cancel (C89) — reaches no run,
    /// and in particular not the next run of the same target.
    /// </summary>
    [Test]
    public async Task AMessageAfterItsRunEndedIsDropped()
    {
        await using var harness = await RunHarness.StartAsync(static run =>
            run.Plan = index => index == 0 ? (FakeRoslynScript.OnePassingTest, End.Answer) : ([], End.Hold));

        await harness.Engine.RunTestsAsync(harness.Uri, harness.Class, Budget, null, Cancellation);

        var second = harness.Engine.RunTestsAsync(harness.Uri, harness.Class, TimeSpan.FromMinutes(5), null, Cancellation);
        await SessionHarness.WaitAsync(() => harness.Runs.Runs.Count == 2, Cancellation);

        harness.Runs.Continue(0, [Partial("Running tests...", "late")], End.Hold);
        harness.Runs.Continue(1, [Partial("Building project...", "Build succeeded.")], End.Answer);

        var answer = await second.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(answer.Partials.Select(static partial => partial.Message), Is.EqualTo(["Build succeeded."]));
    }

    /// <summary>A backend that goes away takes its runs with it: they stop, and say why.</summary>
    [Test]
    public async Task ABackendThatGoesAwayStopsItsRun()
    {
        await using var harness = await RunHarness.StartAsync(static run =>
            run.Plan = _ => ([Partial("Building project...", "  Determining projects to restore...")], End.Hold));

        var updates = new ConcurrentQueue<TestRunUpdate>();
        var waiting = harness.Engine.RunTestsAsync(harness.Uri, harness.Class, TimeSpan.FromMinutes(5), updates.Enqueue, Cancellation);
        await SessionHarness.WaitAsync(() => updates.Any(static update => update.Received == 1), Cancellation);

        harness.Factory.Kill();

        var answer = await waiting.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(answer.State, Is.EqualTo(TestRunState.Stopped));
        Assert.That(answer.StopReason, Is.Not.Null.And.Not.Empty);
        Assert.That(answer.Partials, Has.Count.EqualTo(1));
    }

    /// <summary>
    /// A run queued behind another builds the code as it is when its turn comes, so an edit made while it
    /// waited is in what it built, and its answer does not say the files changed after it.
    /// </summary>
    [Test]
    public async Task ARunQueuedBehindAnotherAnswersForTheCodeItBuilt()
    {
        await using var harness = await RunHarness.StartAsync(static run =>
            run.Plan = index => index == 0 ? ([], End.Hold) : (FakeRoslynScript.OnePassingTest, End.Answer));

        var first = harness.Engine.RunTestsAsync(harness.Uri, harness.Class, TimeSpan.FromHours(2), null, Cancellation);
        await SessionHarness.WaitAsync(() => harness.Runs.Runs.Count == 1, Cancellation);

        var second = harness.Engine.RunTestsAsync(harness.Uri, harness.Method, TimeSpan.FromHours(2), null, Cancellation);

        await harness.Engine.NotifyFilesChangedAsync([new FileChange(harness.Uri, FileChangeType.Changed)], Cancellation);
        harness.Runs.Continue(0, FakeRoslynScript.OnePassingTest, End.Answer);

        Assert.That((await first.WaitAsync(TimeSpan.FromSeconds(30), Cancellation)).ChangedSinceStart, Is.True);

        var answer = await second.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(answer.State, Is.EqualTo(TestRunState.Completed));
        Assert.That(answer.ChangedSinceStart, Is.False, "the run built after the edit, so it includes it");
    }

    /// <summary>
    /// The thirty-minute cap starts when the request goes out: a run that waited its turn for twenty
    /// minutes is not let go ten minutes into its own run.
    /// </summary>
    [Test]
    public async Task TheCapCountsFromTheRequestNotFromTheQueue()
    {
        await using var harness = await RunHarness.StartAsync(static run =>
            run.Plan = _ => ([], End.Hold));

        var first = harness.Engine.RunTestsAsync(harness.Uri, harness.Class, TimeSpan.FromHours(2), null, Cancellation);
        await SessionHarness.WaitAsync(() => harness.Runs.Runs.Count == 1, Cancellation);

        var second = harness.Engine.RunTestsAsync(harness.Uri, harness.Method, TimeSpan.FromHours(2), null, Cancellation);

        harness.Time.Advance(TimeSpan.FromMinutes(20));
        harness.Runs.Continue(0, FakeRoslynScript.OnePassingTest, End.Answer);
        await first.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        await SessionHarness.WaitAsync(() => harness.Runs.Runs.Count == 2, Cancellation);

        // Thirty-five minutes after it was asked for, fifteen into its own run.
        harness.Time.Advance(TimeSpan.FromMinutes(15));
        harness.Runs.Continue(1, FakeRoslynScript.OnePassingTest, End.Answer);

        var answer = await second.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(answer.State, Is.EqualTo(TestRunState.Completed), answer.StopReason);
    }

    /// <summary>
    /// A queued run whose turn comes after a change, with no call waiting for it, is not built for nobody;
    /// the next call for it starts a run of the code as it is then.
    /// </summary>
    [Test]
    public async Task AQueuedRunOvertakenByAChangeWithNobodyWaitingIsNotBuilt()
    {
        await using var harness = await RunHarness.StartAsync(static run =>
            run.Plan = index => index == 0 ? ([], End.Hold) : (FakeRoslynScript.OnePassingTest, End.Answer));

        var first = harness.Engine.RunTestsAsync(harness.Uri, harness.Class, TimeSpan.FromHours(2), null, Cancellation);
        await SessionHarness.WaitAsync(() => harness.Runs.Runs.Count == 1, Cancellation);

        var waiting = harness.Engine.RunTestsAsync(harness.Uri, harness.Method, Budget, null, Cancellation);
        await harness.Time.WaitForTimerAsync(Budget, Cancellation);
        harness.Time.Advance(Budget);
        Assert.That((await waiting.WaitAsync(TimeSpan.FromSeconds(30), Cancellation)).State, Is.EqualTo(TestRunState.Queued));

        await harness.Engine.NotifyFilesChangedAsync([new FileChange(harness.Uri, FileChangeType.Changed)], Cancellation);
        harness.Runs.Continue(0, FakeRoslynScript.OnePassingTest, End.Answer);
        await first.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        await SessionHarness.WaitAsync(() => harness.Engine.TestRunsInFlight == 0, Cancellation);

        Assert.That(harness.Runs.Runs, Has.Count.EqualTo(1), "the queued run was built although nobody waited and the code had moved");

        var fresh = await harness.Engine
            .RunTestsAsync(harness.Uri, harness.Method, TimeSpan.FromMinutes(5), null, Cancellation)
            .WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(fresh.Joined, Is.False);
        Assert.That(fresh.State, Is.EqualTo(TestRunState.Completed));
        Assert.That(harness.Runs.Runs, Has.Count.EqualTo(2));
    }

    /// <summary>
    /// A run keeps what its answer reads: every stage's first message, every build error, every message with
    /// counts, and each stage's last <see cref="TestRunHub.KeptTail"/> — not a large build's every line.
    /// </summary>
    [Test]
    public async Task ARunKeepsWhatItsAnswerReadsNotItsWholeStream()
    {
        const string Error = "/w/App/Program.cs(3,9): error CS0029: Cannot implicitly convert type 'string' to 'int' [/w/App/App.csproj]";

        var stream = new List<string> { Partial("Building project...", "  Determining projects to restore...") };
        stream.AddRange(Enumerable.Range(0, 500).Select(static index => Partial("Building project...", $"  line {index}")));
        stream.Add(Partial("Building project...", Error));
        stream.AddRange(Enumerable.Range(500, 500).Select(static index => Partial("Building project...", $"  line {index}")));
        stream.Add(Partial("Discovering tests...", "Starting test discovery"));
        stream.AddRange(Enumerable.Range(0, 300).Select(static index => Partial("Discovering tests...", $"log {index}")));
        stream.AddRange(FakeRoslynScript.OnePassingTest.Skip(5));

        await using var harness = await RunHarness.StartAsync(run => run.Plan = _ => (stream, End.Answer));

        var updates = new ConcurrentQueue<TestRunUpdate>();
        var answer = await harness.Engine.RunTestsAsync(harness.Uri, harness.Class, Budget, updates.Enqueue, Cancellation);
        var messages = answer.Partials.Select(static partial => partial.Message).ToList();

        Assert.That(answer.State, Is.EqualTo(TestRunState.Completed));
        Assert.That(updates.Max(static update => update.Received), Is.EqualTo(stream.Count));

        // Three firsts, the error, the run's two later messages, and a hundred of each stage's last lines.
        Assert.That(answer.Partials, Has.Count.EqualTo(3 + 1 + 2 + (2 * TestRunHub.KeptTail)));
        Assert.That(messages[0], Is.EqualTo("  Determining projects to restore..."));
        Assert.That(messages, Has.Member(Error));
        Assert.That(messages, Has.Member("  line 999").And.No.Member("  line 0"));
        Assert.That(messages, Has.Member("log 299").And.No.Member("log 0"));
        Assert.That(answer.Partials[^1].Progress!.TestsPassed, Is.EqualTo(1));
    }

    /// <summary>
    /// A run that ended with nobody waiting is kept for the call that comes back for it, and not past
    /// <see cref="TestRunHub.UnwatchedExpiry"/>: then the next call runs the tests again.
    /// </summary>
    [Test]
    public async Task ARunNobodyCameBackForExpires()
    {
        await using var harness = await RunHarness.StartAsync(static run =>
            run.Plan = index => index == 0 ? ([], End.Hold) : (FakeRoslynScript.OnePassingTest, End.Answer));

        var waiting = harness.Engine.RunTestsAsync(harness.Uri, harness.Class, Budget, null, Cancellation);
        await SessionHarness.WaitAsync(() => harness.Runs.Runs.Count == 1, Cancellation);
        await harness.Time.WaitForTimerAsync(Budget, Cancellation);
        harness.Time.Advance(Budget);
        await waiting.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        harness.Runs.Continue(0, FakeRoslynScript.OnePassingTest, End.Answer);
        await SessionHarness.WaitAsync(() => harness.Engine.TestRunsInFlight == 0, Cancellation);

        harness.Time.Advance(TestRunHub.UnwatchedExpiry);

        var fresh = await harness.Engine
            .RunTestsAsync(harness.Uri, harness.Class, TimeSpan.FromMinutes(5), null, Cancellation)
            .WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(fresh.Joined, Is.False, "a run nobody came back for in time was delivered");
        Assert.That(harness.Runs.Runs, Has.Count.EqualTo(2));
    }

    /// <summary>
    /// One <see cref="OwnedRoslynEngine"/> over the restartable fake, loaded, with a test file whose class
    /// and method ranges the tests run.
    /// </summary>
    private sealed class RunHarness : IAsyncDisposable
    {
        private readonly TempWorkspace _workspace;

        private RunHarness(Action<ScriptedTestRun> plan)
        {
            _workspace = TempWorkspace.Create("engine-test-run");

            var solution = _workspace.File_(
                "Fixture.slnx",
                """<Solution><Project Path="Tests/Tests.csproj" /></Solution>""");

            _workspace.File_("Tests/Tests.csproj", "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            Uri = new Uri(_workspace.File_("Tests/ShapeTests.cs", "public class ShapeTests { }\n")).AbsoluteUri;

            plan(Runs);

            Factory = new RestartableFakeRoslynFactory(() =>
            {
                var script = FakeRoslynScript.Roslyn512Startup(projectLoadDelay: null);

                return new FakeRoslynScript
                {
                    InitializeResult = script.InitializeResult,
                    Steps = script.Steps,
                    ProjectLoadDelay = script.ProjectLoadDelay,
                    Responders = new Dictionary<string, FakeRoslynResponder>(script.Responders, StringComparer.Ordinal)
                    {
                        ["textDocument/runTests"] = Runs.Respond,
                    },
                };
            });

            Engine = new OwnedRoslynEngine(
                Factory,
                ClaudeRoslynLspOptions.FromEnvironment(static _ => null),
                () => WorkspaceSelection.FromPath(solution),
                _workspace.Root,
                Time,
                NullLogger.Instance);
        }

        internal TestTimeProvider Time { get; } = new();

        internal ScriptedTestRun Runs { get; } = new();

        internal RestartableFakeRoslynFactory Factory { get; }

        internal OwnedRoslynEngine Engine { get; }

        internal string Uri { get; }

        /// <summary>The whole class.</summary>
        internal LspRange Class { get; } = LspRange.FromOneBased(5, 1, 12, 2);

        /// <summary>One of its methods.</summary>
        internal LspRange Method { get; } = LspRange.FromOneBased(8, 5, 8, 33);

        internal static async Task<RunHarness> StartAsync(Action<ScriptedTestRun> plan)
        {
            var harness = new RunHarness(plan);

            harness.Engine.Start();
            await SessionHarness.WaitAsync(() => harness.Factory.Latest is not null, Cancellation);
            await SessionHarness.WaitAsync(
                () => harness.Factory.Latest!.ReceivedMethods.Contains("solution/open"),
                Cancellation);

            harness.Factory.Latest!.CompleteProjectInitialization();

            var ready = await harness.Engine.EnsureReadyAsync(TimeSpan.FromMinutes(5), Cancellation);
            Assert.That(ready.Status, Is.EqualTo(WorkspaceLoadStatus.Ready));

            return harness;
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
            _workspace.Dispose();
        }
    }
}
